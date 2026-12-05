"""Follow the boot path into 0x02008170, where VRAM control registers appear.

From single-stepping:
    ...  pc=0x02003750 -> 0x02008170
         at 0x02008178 the register r1 became 0x04000290 (VRAMCNT_A area)

0x04000240..0x04000248 are VRAMCNT_A..I. 0x04000290 is not a standard NDS register, so
this may be an ARM9-specific mirror or an unrelated value; verify by dumping the region
and stepping further with a wide VRAM poll.
"""

from __future__ import annotations

import sys

from controller import Session

START = 0x02003730
WATCH = 0x02008170
VRAM = 0x06000000


def main() -> int:
    with Session(port=3333, timeout=10.0) as c:
        print(f"# startup pc=0x{c.read_registers()['pc']:08X}")

        # Break directly at the VRAM-control-adjacent function.
        print(f"# breakpoint 0x{WATCH:08X} -> {c.insert_breakpoint(WATCH)}")
        try:
            c.continue_(deadline_s=25.0)
        except Exception as exc:  # noqa: BLE001
            print(f"# no hit: {type(exc).__name__}")
            return 1

        regs = c.read_registers()
        print(f"# hit pc=0x{regs['pc']:08X} lr=0x{regs['lr']:08X}")
        print(f"# VRAM[0..0x10] = {c.read_memory(VRAM, 0x10).hex()}")

        print("\n# VRAMCNT_A..I at this point:")
        for i in range(9):
            v = c.read_memory(0x04000240 + i, 1)[0]
            print(f"#   {chr(ord('A') + i)} = 0x{v:02X}")

        try:
            c.remove_breakpoint(WATCH)
        except Exception:  # noqa: BLE001
            pass

        print("\n# === stepping 60 instructions, polling VRAM every step ===")
        prev = c.read_memory(VRAM, 0x10)
        for i in range(60):
            try:
                c.step(deadline_s=5.0)
            except Exception as exc:  # noqa: BLE001
                print(f"  step {i}: {type(exc).__name__}")
                break

            regs = c.read_registers()
            cur = c.read_memory(VRAM, 0x10)
            if cur != prev:
                print(f"  {i:2d}: pc=0x{regs['pc']:08X} VRAM CHANGED -> {cur.hex()}")
                print(f"      r0=0x{regs['r0']:08X} r1=0x{regs['r1']:08X} "
                      f"r2=0x{regs['r2']:08X} r4=0x{regs['r4']:08X}")
                break

            if i % 10 == 0:
                print(f"  {i:2d}: pc=0x{regs['pc']:08X} r0=0x{regs['r0']:08X} "
                      f"r1=0x{regs['r1']:08X}")

            prev = cur

    return 0


if __name__ == "__main__":
    sys.exit(main())
