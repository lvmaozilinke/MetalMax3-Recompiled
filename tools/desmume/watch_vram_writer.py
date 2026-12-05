"""Find who writes VRAM (0x06000000) in the ORIGINAL ROM.

The original ROM holds 3392 non-zero bytes at 0x06000000 (a 16-bit ramp
b000 b100 b200 ...), while the port's VRAM is entirely zero there. Identifying the
writer in the original tells us which guest code path the port is missing.

Approach: set a write watchpoint on 0x06000000 (Z2 = write watchpoint in RSP) and
resume; the stop reply's address identifies the writer PC.
"""

from __future__ import annotations

import sys
import time

from controller import Session

VRAM = 0x06000000


def main() -> int:
    with Session(port=3333) as c:
        c.interrupt()
        r = c.read_registers()
        print(f"attach: pc=0x{r['pc']:08X} lr=0x{r['lr']:08X}")

        cur = c.read_memory(VRAM, 32)
        print(f"VRAM[0..0x20] now = {cur.hex()}")

        # Try a write watchpoint; melonDS supports Z2/Z3 for watchpoints.
        for kind in (2, 3, 4):
            cmd = f"Z{kind},{VRAM:x},2"
            try:
                reply = c.command(cmd)
            except Exception as exc:  # noqa: BLE001
                print(f"  {cmd} -> exception {type(exc).__name__}")
                continue
            print(f"  {cmd} -> {reply}")
            if reply == "OK":
                try:
                    stop = c.continue_(deadline_s=6.0)
                    regs = c.read_registers()
                    print(f"  HIT stop={stop} pc=0x{regs['pc']:08X} lr=0x{regs['lr']:08X}")
                    print(f"  VRAM now = {c.read_memory(VRAM, 32).hex()}")
                except Exception as exc:  # noqa: BLE001
                    print(f"  no hit: {type(exc).__name__}")
                finally:
                    try:
                        c.command(f"z{kind},{VRAM:x},2")
                    except Exception:  # noqa: BLE001
                        pass
                break

        # Also try a hardware breakpoint on the DMA start register write path:
        # ask Ghidra later which function writes; here just report current state.
        print(f"\nVRAM[0x0..0x40] = {c.read_memory(VRAM, 64).hex()}")

    return 0


if __name__ == "__main__":
    sys.exit(main())
