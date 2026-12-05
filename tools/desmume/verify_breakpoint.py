"""Test breakpoint hit with the target parked on WFI.

The guest is spinning in FUN_02003630 and parking on WFI. Two breakpoints are set:
the loop head and the instruction right after WFI. `c` is then waited on with a
long deadline, with no intervening commands (a mid-run command would halt the core
and consume the stop reply).
"""

from __future__ import annotations

import sys

from controller import Session

LOOP_HEAD = 0x02003630
AFTER_WFI = 0x02004CB0     # ldr r0,=... right after the WFI sequence


def try_hit(c, addr: int, label: str, wait: float = 8.0) -> bool:
    print(f"\n--- {label} @0x{addr:08X} ---")
    r = c.insert_breakpoint(addr)
    print(f"  Z0 -> {r}")
    if r != "OK":
        return False
    try:
        stop = c.continue_(deadline_s=wait)
        regs = c.read_registers()
        print(f"  HIT  stop={stop}")
        print(f"  pc=0x{regs['pc']:08X} lr=0x{regs['lr']:08X} sp=0x{regs['sp']:08X} "
              f"r0=0x{regs['r0']:08X} cpsr=0x{regs['cpsr']:08X}")
        return True
    except Exception as exc:  # noqa: BLE001
        print(f"  no hit within {wait}s: {type(exc).__name__}")
        return False
    finally:
        try:
            c.remove_breakpoint(addr)
        except Exception:  # noqa: BLE001
            pass


def main() -> int:
    with Session(port=3333) as c:
        base = c.read_registers()
        print(f"attach: pc=0x{base['pc']:08X} lr=0x{base['lr']:08X}")

        if try_hit(c, LOOP_HEAD, "wait-loop head"):
            print("\nRESULT: PASS")
            return 0
        if try_hit(c, AFTER_WFI, "after-WFI"):
            print("\nRESULT: PASS")
            return 0

    print("\nRESULT: FAIL")
    return 1


if __name__ == "__main__":
    sys.exit(main())
