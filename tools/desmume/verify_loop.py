"""Verify the minimal closed loop against the running melonDS instance."""

from __future__ import annotations

import sys

from attach import attach

ENTRY = 0x02000800
VECTOR = 0x02000000


def main() -> int:
    ok = True

    def step(name: str, fn):
        nonlocal ok
        try:
            value = fn()
            shown = value if not isinstance(value, bytes) else value.hex()
            print(f"  PASS  {name}: {shown}")
            return value
        except Exception as exc:  # noqa: BLE001
            ok = False
            print(f"  FAIL  {name}: {type(exc).__name__}: {exc}")
            return None

    print("=== ARM9 (port 3333) ===")
    c = step("attach", lambda: attach(3333))
    if c is None:
        print("RESULT: FAIL")
        return 1

    regs = step("read registers", c.read_registers)
    if regs:
        print("        pc=0x%08X lr=0x%08X sp=0x%08X cpsr=0x%08X"
              % (regs["pc"], regs["lr"], regs["sp"], regs["cpsr"]))

    step("read 16B @entry", lambda: c.read_memory(ENTRY, 16))
    step("read 16B @vectors", lambda: c.read_memory(VECTOR, 16))

    step("insert breakpoint @entry", lambda: c.insert_breakpoint(ENTRY))
    stop = step("continue (5s)", lambda: c.continue_(deadline_s=5.0))
    if stop is not None:
        print(f"        stop reply: {stop}")
        r2 = step("registers after stop", c.read_registers)
        if r2:
            print("        pc=0x%08X lr=0x%08X" % (r2["pc"], r2["lr"]))
    step("remove breakpoint", lambda: c.remove_breakpoint(ENTRY))
    try:
        c.close()
    except Exception:  # noqa: BLE001
        pass

    print()
    print("=== ARM7 (port 3334) ===")
    d = step("attach", lambda: attach(3334))
    if d is not None:
        r7 = step("read registers", d.read_registers)
        if r7:
            print("        pc=0x%08X lr=0x%08X" % (r7["pc"], r7["lr"]))
        try:
            d.close()
        except Exception:  # noqa: BLE001
            pass

    print()
    print("RESULT:", "PASS" if ok else "FAIL")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
