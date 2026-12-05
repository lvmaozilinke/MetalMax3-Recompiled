"""Check whether the guest is actually executing, by sampling PC over time."""

from __future__ import annotations

import sys
import time

from controller import Session

# LR observed on attach: the ROM address the BIOS SWI will return to.
RETURN_ADDR = 0x020009C0


def main() -> int:
    with Session(port=3333) as c:
        print("=== PC over time (interrupt sampling) ===")
        for i in range(6):
            regs = c.read_registers()
            print(f"  sample {i}: pc=0x{regs['pc']:08X} lr=0x{regs['lr']:08X} "
                  f"sp=0x{regs['sp']:08X} cpsr=0x{regs['cpsr']:08X}")
            # let the emulator run a little
            try:
                c.continue_(deadline_s=0.6)
            except Exception:  # noqa: BLE001 - timeout means it kept running
                c.interrupt()
            time.sleep(0.1)
        print("\nRESULT: sampled")
    return 0


if __name__ == "__main__":
    sys.exit(main())
