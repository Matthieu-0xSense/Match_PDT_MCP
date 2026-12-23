"""Code generation through the PDT application (see pdt_build.ps1 for the why)."""

from __future__ import annotations

import glob
import json
import os
import re
import subprocess
import time

import helper_v2
from parser import HDB_PATH, _resolve_pdt_dir, clear_cache

MODES = ("project", "all_ecus", "service_files")
_SCRIPT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "pdt_build.ps1")
# (file signature, settings). Reading them may start the helper, which takes ~25 s.
_cache: tuple | None = None


def settings() -> dict:
    """Build settings and output folders, reused while the .hdb is unchanged."""
    global _cache
    sig = helper_v2.file_sig(HDB_PATH)
    if sig is None or _cache is None or _cache[0] != sig:
        _cache = (sig, helper_v2.call("get_build_config"))
    return _cache[1]


def _written_since(folder: str, start: float) -> list[str]:
    found = []
    for base, _, names in os.walk(folder):
        for name in names:
            path = os.path.join(base, name)
            try:
                if os.path.getmtime(path) >= start:
                    found.append(path)
            except OSError:
                pass
    return sorted(found)


def _generated_version(files: list[str]) -> str | None:
    """Software version in a generated Cfg_Ver.c."""
    for path in files:
        if os.path.basename(path) != "Cfg_Ver.c":
            continue
        with open(path, encoding="latin-1") as f:
            block = f.read().partition("FrameSoftware Version Information")[2]
        parts = [re.search(rf"(\d+)U?\s*,\s*//\s*{name}\b", block)
                 for name in ("u8Major", "u8Minor", "u8Index", "u16DevStp")]
        if all(parts):
            return ".".join(p.group(1) for p in parts)
    return None


def _code_builder_errors(since: float) -> list[str]:
    """Why code generation stopped; PDT's dialog only says that it did."""
    path = os.path.join(os.environ.get("ProgramData", r"C:\ProgramData"), "Hydac", "PDT", "Output",
                        "CodeBuilderOutput", "PdtCodeBuilder.log")
    try:
        if os.path.getmtime(path) < since:
            return []
        with open(path, encoding="latin-1") as f:
            lines = f.read().splitlines()
    except OSError:
        return []
    # "failed" warnings name the object, the errors only the value.
    return [" ".join(x.split()) for x in lines
            if "\tERROR\t" in x or ("\tWARN\t" in x and "failed" in x)][-10:]


def build(mode: str, timeout: int, increment_version: bool = False) -> str:
    global _cache
    if mode not in MODES:
        return f"Invalid mode '{mode}'. Must be one of: {', '.join(MODES)}"
    if not HDB_PATH:
        return "Error: HDB_PATH not set"
    pdt_dir = _resolve_pdt_dir(HDB_PATH)
    exes = glob.glob(os.path.join(pdt_dir, "PDT*.exe"))
    if len(exes) != 1:
        return f"Error: expected one PDT*.exe in {pdt_dir}, found {len(exes)}"

    current = settings()
    # PDT is about to own the file.
    helper_v2.invalidate("build")

    command = ["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", _SCRIPT,
               "-PdtExe", exes[0], "-Hdb", os.path.abspath(HDB_PATH), "-Mode", mode,
               "-TimeoutSec", str(timeout)]
    if increment_version:
        command.append("-Increment")
    start = time.time()
    done = subprocess.run(command, capture_output=True, text=True, encoding="utf-8",
                          stdin=subprocess.DEVNULL, timeout=timeout + 60)
    clear_cache()
    lines = [x for x in done.stdout.splitlines() if x.startswith("{")]
    if not lines:
        return f"Error: build script failed:\n{done.stderr.strip()[-1500:]}"
    result = json.loads(lines[-1])
    if result["status"] == "ok" and result["saved"]:
        # The remembered versions are out of date now.
        _cache = None

    folders = {f"{p['ecu']} code": p["code"] for p in current["ecu_paths"]}
    folders["Service files"] = current["output_path"]
    written = {label: _written_since(path, start) for label, path in folders.items() if path}
    files = [f for group in written.values() for f in group]

    if result["status"] == "ok" and not files:
        result["status"] = "failed"
        result["message"] = "PDT reported no problem, but no file was written to the output folders"
    if result["status"] == "ok":
        out = [f"OK — PDT built '{mode}' in {result['build_seconds']} s"]
    else:
        out = [f"BUILD FAILED at '{result['stage']}': {result['message']}"]
    for text in result["dialogs"]:
        out.append(f"  PDT dialog: {text}")
    for text in result["log_errors"]:
        out.append(f"  PDT log: {text}")
    known = {e["ecu"]: e.get("version") for e in current["ecus"]}
    for path in current["ecu_paths"]:
        ecu = path["ecu"]
        if version := _generated_version(written.get(f"{ecu} code", [])):
            out.append(f"  {ecu} software version in generated code: {version}")
            if not increment_version and known.get(ecu) and version != known[ecu]:
                out.append(f"  WARNING: the project has {known[ecu]} for {ecu}. Do not use this code; build again.")
    if result["saved"]:
        out.append("  Project saved with the incremented version.")
    for label, group in written.items():
        out.append(f"  {label}: {len(group)} files written in {folders[label]}")
    root = os.path.normcase(os.path.dirname(os.path.abspath(HDB_PATH)))
    for label, path in folders.items():
        if path and not os.path.normcase(os.path.abspath(path)).startswith(root):
            out.append(f"  Note: '{label}' is outside this project's folder.")
    if result["status"] != "ok":
        out += [f"  Code builder: {text}" for text in _code_builder_errors(start)]
        out.append("Run validate_project too: some of PDT's warnings also stop code generation.")
    return "\n".join(out)
