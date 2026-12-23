"""MCP tools for blocks, pins, enumerations, database lists and CAN edits.

All of them run in dotnet-helper-v2 on PDT's own services.
"""

from __future__ import annotations

import helper_v2
from formatters import fmt_can_id
from parser import clear_cache

_MAX_ALLOWED = 12


def _edit(method: str, params: dict) -> dict:
    """Run an edit. The helper changes the project in memory and saves at the end,
    so after a failure its copy may be half changed: drop it, or the next save
    would write that to the .hdb."""
    try:
        return helper_v2.call(method, _given(params), timeout=120)
    except helper_v2.RefusedError:
        raise
    except Exception:
        helper_v2.invalidate(f"{method} failed")
        raise
    finally:
        clear_cache()


def _given(params: dict) -> dict:
    return {k: v for k, v in params.items() if v is not None}


def _choices(values: list | None) -> str:
    if not values:
        return ""
    more = f", ... ({len(values)} total)" if len(values) > _MAX_ALLOWED else ""
    return "  one of: " + ", ".join(values[:_MAX_ALLOWED]) + more


def _own_symbol(p: dict) -> bool:
    """PDT presets the symbol to the pin name; only a different one says something."""
    symbol = p.get("symbol") or ""
    return bool(symbol) and symbol not in (p["name"], "PIN_" + p["name"]) and not p["name"].startswith("SYS")\
        and not symbol.startswith("SYS_")


def _fmt_pin(p: dict) -> str:
    text = f"{p['name']:<18} {p['configuration'] or '-':<28} {', '.join(p['blocks']) or '-'}"
    if _own_symbol(p):
        text += f"  symbol={p['symbol']}"
    if p.get("configurations") is None:
        return text
    lines = [f"**{p['name']}** (pin {p['number']}, group {p['group']})",
             f"  Symbol: {p.get('symbol') or '-'}  |  Description: {p.get('description') or '-'}",
             f"  Configuration: {p['configuration']}",
             f"  Blocks: {', '.join(p['blocks']) or '-'}",
             "  Available configurations: " + ", ".join(c["name"] for c in p["configurations"])]
    for key in ("initialization", "safety_feature"):
        if p.get(key + "s"):
            lines.append(f"  {key}: {p.get(key)}{_choices(p[key + 's'])}")
    for q in p.get("parameters") or []:
        lines.append(f"  {q['name']} = {q.get('value')}{_choices(q.get('allowed'))}")
    return "\n".join(lines)


def _fmt_block(b: dict) -> str:
    ports = ", ".join(f"{p['name']}={p.get('pin') or '(no pin)'}" for p in b["ports"])
    head = f"{b['type']:<12} {b['name']}  [{b.get('application_module') or '-'}]"
    if b["ports"] and not b["active"]:
        head += "  inactive"
    if ports:
        head += f"  {ports}"
    if b.get("parameters") is None:
        return head
    lines = [head]
    for p in b["ports"]:
        if p.get("pin_types"):
            lines.append(f"  port {p['name']} accepts: {', '.join(p['pin_types'])}")
    for q in b["parameters"]:
        limits = "" if q.get("allowed") or not q.get("min") else f"  range {q['min']}..{q.get('max')}"
        fixed = "" if q["editable"] else "  (read-only)"
        lines.append(f"  {q['name']} = {q.get('value')}  ({q.get('label')}){limits}"
                     f"{_choices(q.get('allowed'))}{fixed}")
    lines += [f"  WARNING: {text}" for text in b.get("warnings") or []]
    return "\n".join(lines)


def _fmt_enum(e: dict) -> str:
    return "\n".join([f"**{e['name']}** ({e['base_type']})"]
                     + [f"  {v['name']} = {v['value']}" + (f"  {v['description']}" if v.get("description") else "")
                        for v in e["values"]])


def _fmt_signal(s: dict) -> str:
    types = s["data_type"] if s["data_type"] == s["app_data_type"] else f"{s['data_type']} -> {s['app_data_type']}"
    return (f"{s['name']}  bits {s['start_bit']}..{s['start_bit'] + s['size_bits'] - 1}  {types}  {s['unit']}"
            f"  offset={s['offset']} x{s['multiplier']}/{s['divisor']}")


def register(mcp) -> None:
    def tool(func):
        """Report failures as text, like the other tools of this server."""
        import functools

        @functools.wraps(func)
        def wrapped(*args, **kwargs):
            try:
                return func(*args, **kwargs)
            except Exception as e:  # noqa: BLE001 - shown to the caller
                return f"Error: {e}"
        return mcp.tool()(wrapped)

    # ------------------------------------------------------------------ pins

    @tool
    def list_pins(pin: str = "", used_only: bool = False, filter: str = "", ecu: str = "") -> str:
        """List controller pins with their configuration and connected blocks.

        Args:
            pin: One pin (name, symbol or number) to see its available configurations
                 and parameters. Empty lists all pins.
            used_only: Only pins with a block or a symbol.
            filter: Only pins whose line contains this text.
            ecu: ECU name. Optional when the project has a single ECU.
        """
        pins = helper_v2.call("list_pins", {"pin": pin, "ecu": ecu})["pins"]
        if not pin and used_only:
            pins = [p for p in pins if p["blocks"] or _own_symbol(p)]
        lines = [t for t in map(_fmt_pin, pins) if filter.lower() in t.lower()]
        return "\n".join(lines) or "No matching pins."

    @tool
    def configure_pin(pin: str, configuration: str = "", parameters: dict[str, str] | None = None,
                      symbol: str | None = None, description: str | None = None,
                      initialization: str = "", safety_feature: str = "", ecu: str = "") -> str:
        """Configure a controller pin and save. See list_pins(pin=...) for the options.

        Args:
            pin: Pin name, symbol or number.
            configuration: Pin configuration, e.g. a voltage input or PWM output variant.
            parameters: Electrical parameters of that configuration, by name.
            symbol: Pin symbol name. Pass "" to clear it.
            description: Free text. Pass "" to clear it.
            initialization: Pin initialization define.
            safety_feature: Pin safety feature define.
            ecu: ECU name. Optional when the project has a single ECU.
        """
        result = _edit("configure_pin", {
            "pin": pin, "configuration": configuration, "parameters": parameters, "symbol": symbol,
            "description": description, "initialization": initialization,
            "safety_feature": safety_feature, "ecu": ecu})
        return "OK — saved\n" + _fmt_pin(result)

    # ---------------------------------------------------------------- blocks

    @tool
    def list_block_types(ecu: str = "") -> str:
        """List the function block types this controller and MATCH version offer."""
        groups: dict[str, list[str]] = {}
        for t in helper_v2.call("list_block_types", {"ecu": ecu})["types"]:
            groups.setdefault(t["category"], []).append(t["type"])
        return "\n".join(f"{c}: {', '.join(t)}" for c, t in groups.items()) or "No block types."

    @tool
    def list_blocks(name: str = "", type: str = "", ecu: str = "") -> str:
        """List function blocks and the pins they use.

        Args:
            name: One block, to see all its ports and parameters with allowed values.
            type: Only blocks of this type, e.g. 'INVOLT'.
            ecu: ECU name. Optional when the project has a single ECU.
        """
        blocks = helper_v2.call("list_blocks", {"name": name, "type": type, "ecu": ecu})["blocks"]
        return "\n".join(map(_fmt_block, blocks)) or "No matching blocks."

    @tool
    def add_block(type: str, name: str, pin: str = "", port: str = "",
                  parameters: dict[str, str] | None = None, application: str = "",
                  create_errors: bool = True, ecu: str = "") -> str:
        """Add a function block (input, output, ...), optionally on a pin, and save.

        CAN message blocks come from add_can_message, error blocks from add_custom_error.

        Args:
            type: Block type from list_block_types.
            name: Block name, a C identifier.
            pin: Pin to connect (name, symbol or number). An unused pin gets a fitting
                 configuration; refine it with configure_pin.
            port: Block port for the pin. Only needed when several ports fit.
            parameters: Block parameters to set, by name. The rest keep PDT's defaults.
            application: Application or software module. Only needed when there are several.
            create_errors: Create the block's standard errors, as PDT's dialog does by default.
            ecu: ECU name. Optional when the project has a single ECU.
        """
        result = _edit("add_block", {
            "type": type, "name": name, "pin": pin, "port": port, "parameters": parameters,
            "application": application, "create_errors": int(create_errors), "ecu": ecu})
        return "OK — added and saved\n" + _fmt_block(result)

    @tool
    def update_block(name: str, parameters: dict[str, str] | None = None, new_name: str = "",
                     pin: str | None = None, port: str = "", ecu: str = "") -> str:
        """Change a function block's parameters, name or pin, and save.

        Args:
            name: Block name.
            parameters: Parameters to change, by name (see list_blocks(name=...)).
            new_name: New block name.
            pin: Pin to move the block to. Pass "" to disconnect.
            port: Block port the pin change applies to. Only needed with several ports.
            ecu: ECU name. Optional when the project has a single ECU.
        """
        if not parameters and not new_name and pin is None:
            return "No changes specified."
        result = _edit("update_block", {"name": name, "parameters": parameters, "new_name": new_name,
                                        "pin": pin, "port": port, "ecu": ecu})
        return "OK — saved\n" + _fmt_block(result)

    @tool
    def delete_block(name: str, ecu: str = "") -> str:
        """Delete a function block with its errors, release its pins, and save."""
        result = _edit("delete_block", {"name": name, "ecu": ecu})
        pins = ", ".join(result["released_pins"])
        return f"OK — deleted {result['deleted']}" + (f", released {pins}" if pins else "")

    # -------------------------------------------------------------- datapool

    @tool
    def list_enumerations() -> str:
        """List the project's user enumerations with their values."""
        return "\n".join(map(_fmt_enum, helper_v2.call("list_enumerations")["enumerations"])) \
            or "No user enumerations."

    @tool
    def add_enumeration(name: str, values: dict[str, int], description: str = "",
                        value_descriptions: dict[str, str] | None = None) -> str:
        """Create a user enumeration and save.

        Args:
            name: Enumeration type name, a C identifier.
            values: Value names and numbers, e.g. {"MODE_OFF": 0, "MODE_ON": 1}.
                    Names must be unique in the whole project; numbers are 16-bit signed.
            description: Description of the enumeration.
            value_descriptions: Optional description per value name.
        """
        return "OK — created and saved\n" + _fmt_enum(_edit("add_enumeration", {
            "name": name, "values": values, "description": description,
            "value_descriptions": value_descriptions}))

    @tool
    def update_enumeration(name: str, values: dict[str, int] | None = None, rename: dict[str, str] | None = None,
                           remove: list[str] | None = None, new_name: str = "", description: str | None = None,
                           value_descriptions: dict[str, str] | None = None) -> str:
        """Change a user enumeration and save. Everything not mentioned stays as it is.

        Refuses to remove, rename or renumber a value that is a default or limit of a
        variable or CAN signal. Does not touch your C code, which may use the old names.
        Warns about CAN signals whose range does not cover all values.

        Args:
            name: Enumeration to change.
            values: Values to add, or existing ones to renumber, e.g. {"MODE_NEW": 3}.
            rename: Value names to change, e.g. {"MODE_OLD": "MODE_NEW"}.
            remove: Value names to remove.
            new_name: New name of the enumeration type.
            description: New description.
            value_descriptions: Descriptions per value name (the new name after a rename).
        """
        r = _edit("update_enumeration", {"name": name, "values": values, "rename": rename, "remove": remove,
                                         "new_name": new_name, "description": description,
                                         "value_descriptions": value_descriptions})
        return "\n".join(["OK — saved", _fmt_enum(r["enumeration"])] + [f"  WARNING: {w}" for w in r["warnings"]])

    @tool
    def delete_enumeration(name: str) -> str:
        """Delete a user enumeration. Refused while a variable or CAN signal uses it.

        Does not look for uses in your C code.
        """
        return f"OK — deleted {_edit('delete_enumeration', {'name': name})['deleted']}"

    @tool
    def add_database_list(name: str, type: str = "DB_NVM_PAR", application: str = "", ecu: str = "") -> str:
        """Create a database list, then fill it with add_db_variable.

        Args:
            name: List name, a C identifier.
            type: DB_NVM_PAR (parameters), DB_NVM_OPT, DB_NVM_CAL, DB_NVM_MEM or DB_RAM_ECU.
            application: Application or software module. Only needed when there are several.
            ecu: ECU name. Optional when the project has a single ECU.
        """
        r = _edit("add_database_list", {"name": name, "type": type, "application": application, "ecu": ecu})
        return f"OK — created list {r['name']} ({r['type']}) on {r['ecu']}"

    # ------------------------------------------------------------------- CAN

    @tool
    def update_can_message(name: str, new_name: str = "", can_id: int | None = None, dlc: int | None = None,
                           cycle_time: int | None = None, direction: str = "",
                           description: str | None = None, ecu: str = "") -> str:
        """Change a CAN message and save. Only the arguments you pass change.

        Args:
            name: Current message name.
            new_name: New name; the generated message block is renamed too.
            can_id: New CAN ID, decimal. Above 0x7FF the message becomes extended.
            dlc: 0-8, large enough for the existing signals.
            cycle_time: Milliseconds.
            direction: SendCyclically, SendEventBased, SendCyclicallyAndEventBased,
                       SendMessageBuffer or Receive.
            description: Free text.
            ecu: ECU for 'direction'. Optional when the project has a single ECU.
        """
        r = _edit("update_can_message", {
            "name": name, "new_name": new_name, "can_id": can_id, "dlc": dlc, "cycle_time": cycle_time,
            "direction": direction, "description": description, "ecu": ecu})
        return (f"OK — {r['name']}  {fmt_can_id(r['can_id'], r['message_type'])}  DLC={r['dlc']}  {r['cycle_time']} ms, "
                f"{len(r['signals'])} signals")

    @tool
    def delete_can_message(name: str) -> str:
        """Delete a CAN message with its signals and its generated send/receive block, and save."""
        r = _edit("delete_can_message", {"name": name})
        return f"OK — deleted {r['deleted']} and {len(r['signals'])} signals"

    @tool
    def add_can_signal(message: str, name: str, start_bit: int, size_bits: int, unit: str = "[-]",
                       description: str = "new signal", data_type: str = "", app_data_type: str = "",
                       offset: int | None = None, multiplier: int | None = None,
                       divisor: int | None = None) -> str:
        """Add a signal to an existing CAN message and save.

        Args:
            message: Message name.
            name: Signal name.
            start_bit: Start bit in the message.
            size_bits: Width in bits.
            unit: Unit, e.g. '[bar]'.
            description: Free text.
            data_type: Raw type on the bus, e.g. TUINT16. Default follows the width, unsigned.
            app_data_type: Type in the application. Default is the raw type. Must hold the
                scaled range, e.g. signed with a negative offset, or PDT cannot generate code.
            offset: Application scaling offset.
            multiplier: Application scaling multiplier.
            divisor: Application scaling divisor.
        """
        return "OK — added " + _fmt_signal(_edit("add_can_signal", {
            "message": message, "name": name, "start_bit": start_bit, "size_bits": size_bits, "unit": unit,
            "description": description, "data_type": data_type, "app_data_type": app_data_type,
            "offset": offset, "multiplier": multiplier, "divisor": divisor}))

    @tool
    def update_can_signal(message: str, name: str, new_name: str = "", start_bit: int | None = None,
                          size_bits: int | None = None, unit: str | None = None,
                          description: str | None = None, data_type: str = "", app_data_type: str = "",
                          offset: int | None = None, multiplier: int | None = None,
                          divisor: int | None = None) -> str:
        """Change a CAN signal and save. Only the arguments you pass change.

        Args are those of add_can_signal, plus new_name. A new data_type also sets the
        application type unless you pass app_data_type.
        """
        return "OK — " + _fmt_signal(_edit("update_can_signal", {
            "message": message, "name": name, "new_name": new_name, "start_bit": start_bit,
            "size_bits": size_bits, "unit": unit, "description": description, "data_type": data_type,
            "app_data_type": app_data_type, "offset": offset, "multiplier": multiplier, "divisor": divisor}))

    @tool
    def delete_can_signal(message: str, name: str) -> str:
        """Delete a signal from a CAN message and save."""
        r = _edit("delete_can_signal", {"message": message, "name": name})
        return f"OK — deleted {r['deleted']} from {r['message']}"
