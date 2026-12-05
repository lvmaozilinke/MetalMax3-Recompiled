"""Final diagnosis: is the GPU producing VBlank, and is ARM7 alive?

If DISPSTAT.VBlank is set but IF.bit0 is not, the interrupt request is being
generated but never latched into IF -> the problem is in IRQ delivery.
If DISPSTAT.VBlank is clear, the GPU is not advancing at all.
Also inspect ARM7 (port 3334) to see whether the IPC partner is stuck.
"""

from __future__ import annotations

import sys

from controller import Session
from gdb_client import GdbClient

DISPSTAT = 0x04000004
VCOUNT = 0x04000006
IE9 = 0x04000210
IF9 = 0x04000214
IME = 0x04000208
POWCNT1 = 0x04000304


def main() -> int:
    print("=== ARM9 state ===")
    with Session(port=3333) as c:
        c.interrupt()
        r = c.read_registers()
        print(f"pc=0x{r['pc']:08X} lr=0x{r['lr']:08X} cpsr=0x{r['cpsr']:08X}")

        disp = int.from_bytes(c.read_memory(DISPSTAT, 2), "little")
        vc = int.from_bytes(c.read_memory(VCOUNT, 2), "little")
        ime = int.from_bytes(c.read_memory(IME, 2), "little")
        ie = int.from_bytes(c.read_memory(IE9, 4), "little")
        iff = int.from_bytes(c.read_memory(IF9, 4), "little")
        pow1 = int.from_bytes(c.read_memory(POWCNT1, 2), "little")

        print(f"DISPSTAT=0x{disp:04X}  (bit0 VBlankIRQ={disp & 1}, bit1 HBlankIRQ={(disp >> 1) & 1}, "
              f"bit3 VBlankFlag={(disp >> 3) & 1})")
        print(f"VCOUNT={vc}")
        print(f"IME=0x{ime:04X} IE=0x{ie:08X} IF=0x{iff:08X} IE&IF=0x{ie & iff:08X}")
        print(f"POWCNT1=0x{pow1:04X}")

        print("\n=== key question: is VBlank being generated? ===")
        if disp & 0x8:
            print("  DISPSTAT.bit3 (VBlank flag) = 1  -> GPU reached VBlank")
        else:
            print("  DISPSTAT.bit3 = 0  -> GPU has NOT reached VBlank")

        print("\n=== RTC / other IRQ sources (IE bits set) ===")
        names = {0: "VBlank", 1: "HBlank", 2: "VCount", 3: "Timer0", 4: "Timer1",
                 5: "Timer2", 6: "Timer3", 7: "Serial", 8: "DMA0", 9: "DMA1",
                 10: "DMA2", 11: "DMA3", 12: "Keypad", 13: "GBA slot",
                 16: "IPC sync", 17: "IPC send", 18: "IPC recv",
                 19: "NDS cart", 20: "GBA cart"}
        for bit, nm in names.items():
            if ie & (1 << bit):
                state = "PENDING" if iff & (1 << bit) else "not pending"
                print(f"  IE.{bit:2d} {nm:10s} set, {state}")

    print("\n=== ARM7 state (port 3334) ===")
    d = GdbClient(port=3334, timeout=8.0)
    try:
        print("connect:", d.connect())
        d.interrupt()
        r7 = d.read_registers()
        print(f"pc=0x{r7['pc']:08X} lr=0x{r7['lr']:08X} cpsr=0x{r7['cpsr']:08X} "
              f"r0=0x{r7['r0']:08X}")
    except Exception as exc:  # noqa: BLE001
        print(f"  ARM7 attach failed: {type(exc).__name__}: {exc}")
    finally:
        try:
            d.close()
        except Exception:  # noqa: BLE001
            pass

    return 0


if __name__ == "__main__":
    sys.exit(main())
