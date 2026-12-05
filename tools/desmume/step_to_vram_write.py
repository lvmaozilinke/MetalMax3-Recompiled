"""Step forward from 0x02003730 until VRAM becomes non-zero, recording each PC.

We have established:
    at pc=0x02003730  VRAM is all zero
    at pc=0x0200373C  VRAM = b000 b100 b200 ...

This script breaks at 0x02003730, then single-steps and after each step reports the PC
and the VRAM head. The instruction immediately preceding the first non-zero observation
is the VRAM writer.
"""

from __future__ import annotations

import sys

from controller import Session

START = 0x02003730
VRAM = 0x06000000


def main() -> int:
    with Session(port=3333, timeout=10.0) as c:
        print(f"# startup pc=0x{c.read_registers()['pc']:08X}")
        print(f"# breakpoint 0x{START:08X} -> {c.insert_breakpoint(START)}")

        try:
            c.continue_(deadline_s=25.0)
        except Exception as exc:  # noqa: BLE001
            print(f"# no hit: {type(exc).__name__}")
            return 1

        regs = c.read_registers()
        print(f"# hit pc=0x{regs['pc']:08X} vram={c.read_memory(VRAM, 0x10).hex()}")

        try:
            c.remove_breakpoint(START)
        except Exception:  # noqa: BLE001
            pass

        print("\n# === single-stepping ===")
        prev_pc = regs["pc"]
        prev_vram = c.read_memory(VRAM, 0x10)
        for i in range(24):
            try:
                c.step(deadline_s=5.0)
            except Exception as exc:  # noqa: BLE001
                print(f"  step {i}: {type(exc).__name__}")
                break

            regs = c.read_registers()
            vram = c.read_memory(VRAM, 0x10)
            mark = ""
            if vram != prev_vram:
                mark = "   <<< VRAM CHANGED"

            print(f"  {i:2d}: pc=0x{regs['pc']:08X} lr=0x{regs['lr']:08X} "
                  f"r0=0x{regs['r0']:08X} r1=0x{regs['r1']:08X} r2=0x{regs['r2']:08X} "
                  f"r4=0x{regs['r4']:08X} vram={vram.hex()}{mark}")

            if vram != prev_vram:
                print(f"\n# writer is the instruction executed just before pc=0x{regs['pc']:08X}")
                print(f"# previous pc was 0x{prev_pc:08X}")
                break

            prev_pc = regs["pc"]
            prev_vram = vram

    return 0


if __name__ == "__main__":
    sys.exit(main())
