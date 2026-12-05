"""Narrow the VRAM fill window from 0x02008198 -> 0x02009BF4.

Known bracket (execution-breakpoint bisection):
    0x02008198  VRAM all zero   (hit)
    0x02009BF4  VRAM populated  (not hit; cpu had reached WFI)

Stepping 400 instructions from 0x02008198 showed a path visiting 0x02003470,
0x0200314E, 0x0200317A, 0x020049AC, 0x02003BC8, 0x0200499C, 0x0200A876 without
touching VRAM yet.

This script runs a full boot, then walks a LARGER step budget (5000 single steps),
reporting every VRAM change. Single-step is slow but definitive.
"""

from __future__ import annotations

import sys

from controller import Session

LO = 0x02008198
VRAM = 0x06000000
MAX_STEPS = 5000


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

        print(f"\n# === stepping up to {MAX_STEPS} instructions ===")
        prev = c.read_memory(VRAM, 0x10)
        prev_pc = regs["pc"]
        visited: set[int] = set()
        for i in range(MAX_STEPS):
            try:
                c.step(deadline_s=6.0)
            except Exception as exc:  # noqa: BLE001
                print(f"  step {i}: {type(exc).__name__}")
                break

            regs = c.read_registers()
            visited.add(regs["pc"])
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
                      f"r6=0x{regs['r6']:08X} r7=0x{regs['r7']:08X}")
                print(f"      sp=0x{regs['sp']:08X} lr=0x{regs['lr']:08X}")
                print(f"      distinct pcs visited: {len(visited)}")
                lo = min(visited)
                hi = max(visited)
                print(f"      visited range: 0x{lo:08X} .. 0x{hi:08X}")
                top = sorted(visited)[:20]
                print(f"      first 20 pcs: {' '.join('0x%08X' % x for x in top)}")
                return 0

            if i % 250 == 0:
                print(f"  {i:4d}: pc=0x{regs['pc']:08X} visited={len(visited)}")

            prev_pc = regs["pc"]
            prev = cur

        print(f"\n# no VRAM change within {MAX_STEPS} steps "
              f"(visited {len(visited)} distinct pcs)")
        if visited:
            lo = min(visited)
            hi = max(visited)
            print(f"# visited range: 0x{lo:08X} .. 0x{hi:08X}")
        return 1


if __name__ == "__main__":
    sys.exit(main())
