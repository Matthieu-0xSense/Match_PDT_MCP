"""PC simulation build of the generated C code, with the project's own makefile."""

from __future__ import annotations

import glob
import os
import re
import subprocess
import tempfile
import time

import pdt_build
from parser import HDB_PATH

_MAX_LINES = 30


def _code_folder(ecu: str) -> tuple[str, str]:
    paths = [p for p in pdt_build.settings()["ecu_paths"] if p["code"]]
    names = ", ".join(p["ecu"] for p in paths)
    found = [p for p in paths if p["ecu"].lower() == ecu.lower()] if ecu else paths
    if len(found) != 1:
        raise ValueError(f"ECU '{ecu}' not found. ECUs: {names}" if ecu else f"pass 'ecu'. ECUs: {names}")
    return found[0]["ecu"], os.path.normpath(found[0]["code"])


def _generated_folders(code: str) -> list[str]:
    """AUTO_CEN_* folders holding generated code; old projects have them one level higher."""
    found = [p for depth in ("*", "*/*") for p in glob.glob(os.path.join(code, "src", depth, "AUTO_CEN_*"))]
    return [p for p in found if glob.glob(os.path.join(p, "*.c"))]


def _makefile(code: str, ecu_type: str) -> tuple[str, str]:
    """Makefile (relative to the code folder) and ECU_TYPE."""
    makefiles = {}
    for path in glob.glob(os.path.join(code, "env", "cen*", "Pc", "main_*_pc.mk")):
        with open(path, encoding="latin-1") as f:
            for name in re.findall(r"\(ECU_TYPE\)\s*,\s*(\w+)\s*\)", f.read()):
                makefiles[name] = os.path.relpath(path, code)
    if not makefiles:
        raise ValueError(f"no PC makefile (env/cen*/Pc/main_*_pc.mk) in {code}")
    generated = {os.path.basename(p)[len("AUTO_CEN_"):].upper() for p in _generated_folders(code)}
    fits = sorted(({ecu_type.upper()} if ecu_type else generated) & set(makefiles))
    if len(fits) != 1:
        raise ValueError(f"pass 'ecu_type', one of: {', '.join(sorted(makefiles))} "
                         f"(generated code: {', '.join(sorted(generated)) or 'none'})")
    return makefiles[fits[0]], fits[0]


def _running(folder: str) -> str | None:
    """Windows refuses to open a running .exe for writing."""
    for exe in glob.glob(os.path.join(folder, "*.exe")):
        try:
            with open(exe, "r+b"):
                pass
        except PermissionError:
            return exe
    return None


def _make(code: str, makefile: str, ecu_type: str, target: str, deadline: float, log) -> int:
    command = [os.path.join(code, "env", "_com", "make.exe"), "-f", makefile.replace("\\", "/"),
               f"ECU_TYPE={ecu_type}", target]
    process = subprocess.Popen(command, cwd=code, stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT)
    try:
        return process.wait(max(1.0, deadline - time.time()))
    except subprocess.TimeoutExpired:
        # make's children keep running when only make is stopped.
        subprocess.run(["taskkill", "/T", "/F", "/PID", str(process.pid)], capture_output=True)
        raise


def build(ecu: str, ecu_type: str, clean: bool, timeout: int) -> str:
    if not HDB_PATH:
        return "Error: HDB_PATH not set"
    name, code = _code_folder(ecu)
    makefile, ecu_type = _makefile(code, ecu_type)
    output = os.path.join(code, "_debug", "cen_pc", ecu_type)
    if exe := _running(output):
        return f"Error: {exe} is running or locked. Stop the simulation first."

    start = time.time()
    log_path = os.path.join(tempfile.gettempdir(), f"match_pc_build_{name}.log")
    code_result, stage = 0, "clean"
    with open(log_path, "wb") as log:
        try:
            for stage in ("clean", "all") if clean else ("all",):
                code_result = _make(code, makefile, ecu_type, stage, start + timeout, log)
                if code_result:
                    break
        except subprocess.TimeoutExpired:
            return f"PC BUILD STOPPED after {timeout} s at '{stage}'. Log: {log_path}"
    with open(log_path, encoding="latin-1") as f:
        lines = [x.rstrip() for x in f]

    exes = [p for p in glob.glob(os.path.join(output, "*.exe")) if not clean or os.path.getmtime(p) >= start - 2]
    ok = code_result == 0 and bool(exes)
    seconds = round(time.time() - start)
    out = [f"OK — {name} compiled for {ecu_type} in {seconds} s: {exes[0]}" if ok
           else f"PC BUILD FAILED at '{stage}' (make returned {code_result}) after {seconds} s"]
    errors = [x for x in lines if re.search(r"\berror\b|undefined reference|\*\*\*.*(Error|No rule|Stop)|cannot find", x, re.I)]
    warnings = [x for x in lines if re.search(r"\bwarning:", x, re.I)]
    for title, group in (("Errors", [] if ok else errors), ("Warnings", warnings)):
        if group:
            out.append(f"{title} ({len(group)}):")
            out += [f"  {x}" for x in group[:_MAX_LINES]]
    if not ok and not errors:
        out += ["Last lines:"] + [f"  {x}" for x in lines[-15:]]

    generated = [os.path.getmtime(p) for d in _generated_folders(code) for p in glob.glob(os.path.join(d, "*.[ch]"))]
    if generated and os.path.getmtime(HDB_PATH) > max(generated) + 60:
        out.append("  Note: the .hdb was saved after this code was generated. Run build_project first if the project changed.")
    root = os.path.normcase(os.path.dirname(os.path.abspath(HDB_PATH)))
    if not os.path.normcase(code).startswith(root + os.sep):
        out.append(f"  Note: the code folder is outside this project's folder: {code}")
    out.append(f"  Log: {log_path}")
    return "\n".join(out)
