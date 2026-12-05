"""Narrow the VRAM fill to a small pc window using execution-breakpoint bisection.

Established bracket:
    pc=0x02008198  VRAM all zero
    pc=0x02009BF4  VRAM = b000 b100 b200 ...   (this address was NOT hit; cpu was at WFI)

So the fill happens while execution travels from 0x02008198 toward 0x02009BF4.

This script steps forward from 0x02008198 in single instructions but skips ahead using
temporary execution breakpoints, polling VRAM, to find the exact instruction.
"""

from __future__ import annotations

import sys

from controller import Session

LO = 0x02008198
VRAM = 0x06000000


def main() -> int:
    with Session(port=3333, timeout=10.0) as c:
        print(f"# startup pc=0x{c.read_registers()['pc']:08X}")
        print(f"# breakpoint 0x{LO:08X} -> {c.insert_breakpoint(LO)}")

        try:
            c.continue_(deadline_s=20.0)
        except Exception as exc:  # noqa: BLE001
            print(f"# no hit: {type(exc).__name__}")
            return 1

        regs = c.read_registers()
        print(f"# hit pc=0x{regs['pc']:08X} vram={c.read_memory(VRAM, 0x10).hex()}")

        try:
            c.remove_breakpoint(LO)
        except Exception:  # noqa: BLE001
            pass

        print("\n# === stepping up to 400 instructions, reporting every VRAM change ===")
        prev = c.read_memory(VRAM, 0x10)
        prev_pc = regs["pc"]
        for i in range(400):
            try:
                c.step(deadline_s=6.0)
            except Exception as exc:  # noqa: BLE001
                print(f"  step {i}: {type(exc).__name__}")
                break

            regs = c.read_registers()
            cur = c.read_memory(VRAM, 0x10)
            if cur != prev:
                print(f"\n  *** VRAM CHANGED at step {i} ***")
                print(f"      prev pc = 0x{prev_pc:08X}")
                print(f"      now  pc = 0x{regs['pc']:08X}")
                print(f"      before  = {prev.hex()}")
                print(f"      after   = {cur.hex()}")
                print(f"      r0=0x{regs['r0']:08X} r1=0x{regs['r1']:08X} "
                      f"r2=0x{regs['r2']:08X} r3=0x{regs['r3']:08X}")
                print(f"      r4=0x{regs['r4']:08X} r5=0x{regs['r5']:08X} "
                      f"r6=0x{regs['r6']:08X} r7=0x{regs['r7']:08X} "
                      f"sp=0x{regs['sp']:08X} lr=0x{regs['lr']:08X}")
                return 0

            if i % 50 == 0:
                print(f"  {i:3d}: pc=0x{regs['pc']:08X}")

            prev_pc = regs["pc"]
            prev = cur

        print("\n# no VRAM change within 400 steps")
        return 1


if __name__ == "__main__":
    sys.exit(main())
