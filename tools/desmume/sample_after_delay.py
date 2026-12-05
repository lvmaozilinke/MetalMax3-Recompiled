"""Sample the cores after a configurable boot delay.

Purpose: distinguish "the game parks here permanently" from "the game was merely
between interrupts when we halted". Reads MM3_BOOT_DELAY (seconds) and reports
ARM9 PC/LR/VCOUNT plus DISPSTAT, so two runs with different delays can be compared.

Caveat this script is designed to expose: halting a running core via 0x03 can land
between interrupts, and IF may already have been consumed. A *different* PC at a
longer delay is the proof that the guest is still progressing.
"""

from __future__ import annotations

import os
import sys
import time

from controller import Session

DISPSTAT = 0x04000004
VCOUNT = 0x04000006
IE = 0x04000210
IF = 0x04000214
IME = 0x04000208


def main() -> int:
    delay = float(os.environ.get("MM3_BOOT_DELAY", "30"))
    print(f"sleeping {delay:.0f}s before attaching...")
    time.sleep(delay)

    with Session(port=3333) as c:
        c.interrupt()
        r = c.read_registers()
        disp = int.from_bytes(c.read_memory(DISPSTAT, 2), "little")
        vc = int.from_bytes(c.read_memory(VCOUNT, 2), "little")
        ime = int.from_bytes(c.read_memory(IME, 2), "little")
        ie = int.from_bytes(c.read_memory(IE, 4), "little")
        iff = int.from_bytes(c.read_memory(IF, 4), "little")
        print(f"RESULT delay={delay:.0f} pc=0x{r['pc']:08X} lr=0x{r['lr']:08X} "
              f"cpsr=0x{r['cpsr']:08X} VCOUNT={vc} DISPSTAT=0x{disp:04X} "
              f"IME={ime} IE=0x{ie:08X} IF=0x{iff:08X} and=0x{ie & iff:08X}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
