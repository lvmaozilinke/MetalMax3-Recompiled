"""Diagnose why the guest parks on WFI: read the interrupt controller and DISPSTAT.

If IE/IME are armed but IF never sets, the interrupt source the game waits on is
not being raised; if IF is set but the CPU does not leave WFI, delivery is broken.
"""

from __future__ import annotations

import sys
import time

from controller import Session, halt_and_sample, resume_for

IME = 0x04000208
IE = 0x04000210
IF = 0x04000214
DISPSTAT = 0x04000004
VCOUNT = 0x04000006


def snapshot(tag: str, c) -> None:
    ime = c.read_u32(IME) & 0xFFFF
    ie = c.read_u32(IE) & 0xFFFFFFFF
    iff = c.read_u32(IF) & 0xFFFFFFFF
    disp = c.read_u32(DISPSTAT) & 0xFFFF
    vcount = c.read_u32(VCOUNT) & 0xFFFF
    print(f"  {tag}: IME=0x{ime:04X} IE=0x{ie:08X} IF=0x{iff:08X} "
          f"DISPSTAT=0x{disp:04X} VCOUNT={vcount}")


def main() -> int:
    with Session(port=3333) as c:
        print("=== interrupt state at attach ===")
        h = halt_and_sample(c)
        print(f"  pc=0x{h.pc:08X} lr=0x{h.lr:08X} cpsr=0x{h.cpsr:08X}")
        snapshot("t0", c)

        print("\n=== sample loop (0.4s runs) ===")
        pcs = []
        for i in range(8):
            resume_for(c, 0.4)
            h = halt_and_sample(c)
            pcs.append(h.pc)
            print(f"  #{i}: pc=0x{h.pc:08X} lr=0x{h.lr:08X}", end="")
            snapshot("", c)

        print(f"\ndistinct PCs: {len(set(pcs))} -> {[hex(p) for p in pcs]}")
        print("\n=== VCOUNT progression (is the display clock advancing?) ===")
        vals = []
        for i in range(5):
            vals.append(c.read_u32(VCOUNT) & 0xFFFF)
            resume_for(c, 0.25)
        print("  VCOUNT samples:", vals)

    return 0


if __name__ == "__main__":
    sys.exit(main())
