"""Find who writes VRAM from an EARLY state, by sampling before the guest settles.

The original ROM has a generated ramp (00B0 00B1 00B2 ...) at 0x06000000 that is
neither a RAM resource copy nor a DMA (DMA3 is stopped with an 0xDF source).

Since the guest freezes on a WFI loop a few seconds after boot, the VRAM fill happens
during early boot. This script attaches as early as possible, watches 0x06000000 with
a write watchpoint, and continues while repeatedly re-arming to catch the writer.

Note: melonDS only accepts one GDB session and the guest may already be parked, so this
also reports whether any progress happens at all.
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
        print(f"# attach: pc=0x{r['pc']:08X} lr=0x{r['lr']:08X}")
        print(f"# VRAM[0..0x10] = {c.read_memory(VRAM, 0x10).hex()}")

        # Try to learn the VRAM state very early by resetting and re-running.
        print("\n# === attempt: software reset then catch the fill ===")
        # ARM9 reset vector write is not reliable through GDB; instead try setting PC
        # back to the entry point and continuing, with a watchpoint armed.
        print("  setting watchpoint on 0x06000000 (Z2, 4 bytes)")
        try:
            print("  Z2 ->", c.command(f"Z2,{VRAM:x},4"))
        except Exception as exc:  # noqa: BLE001
            print(f"  Z2 failed: {type(exc).__name__}")
            return 1

        # Jump the CPU back to the ROM entry to replay boot.
        entry = 0x02000800
        print(f"  setting pc := 0x{entry:08X} and continuing")
        try:
            c.command(f"P19={entry:08x}")   # reg 19 = pc in the 48-word g packet? use 'P'
        except Exception as exc:  # noqa: BLE001
            print(f"  pc write failed: {type(exc).__name__}")

        hits = 0
        t0 = time.time()
        while time.time() - t0 < 20.0:
            try:
                stop = c.continue_(deadline_s=4.0)
                hits += 1
                regs = c.read_registers()
                print(f"  HIT#{hits} stop={stop} pc=0x{regs['pc']:08X} lr=0x{regs['lr']:08X}")
                # Re-target the same watchpoint for the next 4 bytes.
                addr = VRAM + hits * 4
                try:
                    c.command(f"Z2,{addr:x},4")
                except Exception:  # noqa: BLE001
                    pass
                if hits >= 5:
                    break
            except Exception as exc:  # noqa: BLE001
                print(f"  no hit ({type(exc).__name__}), stopping")
                break

        print(f"\n  total hits: {hits}")
        try:
            c.command(f"z2,{VRAM:x},4")
        except Exception:  # noqa: BLE001
            pass

    return 0


if __name__ == "__main__":
    sys.exit(main())
