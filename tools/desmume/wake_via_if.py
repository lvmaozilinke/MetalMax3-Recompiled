"""Test: force IF.bit0 (VBlank) so HaltInterrupted() returns true, then continue.

Hypothesis (from src/NDS.cpp:1450): the CPU never leaves WFI because IE & IF == 0.
Setting an IF bit that IE enables should wake it, let Execute() re-enter its main
loop, and make GdbCheckC() (breakpoint test) reachable again.
"""

from __future__ import annotations

import sys

from controller import Session

IF_REG = 0x04000214
IE_REG = 0x04000210
WFI_LOOP = 0x02003630


def main() -> int:
    with Session(port=3333) as c:
        c.interrupt()
        r = c.read_registers()
        print(f"halted: pc=0x{r['pc']:08X} lr=0x{r['lr']:08X} cpsr=0x{r['cpsr']:08X}")

        ie = int.from_bytes(c.read_memory(IE_REG, 4), "little")
        iff = int.from_bytes(c.read_memory(IF_REG, 4), "little")
        print(f"IE=0x{ie:08X} IF=0x{iff:08X} IE&IF=0x{ie & iff:08X}")

        pending = ie & iff
        if pending == 0:
            print("\nconfirmed: IE & IF == 0 -> HaltInterrupted() would return false")
            print("forcing IF bit0 (VBlank) ...")
            new_if = iff | 0x1
            c.write_memory(IF_REG, new_if.to_bytes(4, "little"))
            iff2 = int.from_bytes(c.read_memory(IF_REG, 4), "little")
            print(f"IF after write = 0x{iff2:08X}  IE&IF=0x{ie & iff2:08X}")
            if (ie & iff2) == 0:
                print("FAIL: could not set a pending interrupt")
                return 1

        # Now the CPU should be wakeable; set a breakpoint and continue.
        print(f"\nsetting breakpoint at 0x{WFI_LOOP:08X} and continuing...")
        if c.insert_breakpoint(WFI_LOOP) != "OK":
            print("FAIL: breakpoint rejected")
            return 1
        try:
            stop = c.continue_(deadline_s=10.0)
            regs = c.read_registers()
            print(f"HIT stop={stop}")
            print(f"pc=0x{regs['pc']:08X} lr=0x{regs['lr']:08X}")
            print("\nRESULT: PASS (woke the CPU and hit a breakpoint)")
            return 0
        except Exception as exc:  # noqa: BLE001
            print(f"no hit: {type(exc).__name__}")
            regs = None
            try:
                c.interrupt()
                regs = c.read_registers()
            except Exception:  # noqa: BLE001
                pass
            if regs:
                print(f"state after attempt: pc=0x{regs['pc']:08X} lr=0x{regs['lr']:08X}")
            print("\nRESULT: FAIL")
            return 1
        finally:
            try:
                c.remove_breakpoint(WFI_LOOP)
            except Exception:  # noqa: BLE001
                pass


if __name__ == "__main__":
    sys.exit(main())
