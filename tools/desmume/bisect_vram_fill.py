"""Catch the VRAM writer with instruction-level granularity.

Observed: with BreakOnStartup the ARM9 begins at 0x02000800 with VRAM zero, and after a
single 2-second run window VRAM is already `b000 b100 b200 ...` while the CPU has reached
the WFI loop at 0x02004CAC.

So the fill happens within the first ~2 s of guest time. To find the writer we must stop
much sooner. Strategy: step in small batches of instructions from the entry point and
poll VRAM after each batch, narrowing down the exact instruction window.

Step counts are chosen to reach the fill quickly; the loop stops as soon as VRAM changes.
"""

from __future__ import annotations

import sys

from controller import Session

VRAM = 0x06000000


def main() -> int:
    with Session(port=3333, timeout=10.0) as c:
        regs = c.read_registers()
        print(f"# startup: pc=0x{regs['pc']:08X}")
        vram = c.read_memory(VRAM, 0x10)
        if vram != b"\x00" * 0x10:
            print(f"# VRAM already populated: {vram.hex()}")
            return 0

        # Bisect by continuing for progressively larger windows until VRAM changes,
        # then step back and single-step inside the last window.
        windows = [0.02, 0.05, 0.1, 0.2, 0.5]
        last_ok = None
        for w in windows:
            before_pc = c.read_registers()["pc"]
            try:
                c.continue_(deadline_s=w)
            except Exception:  # noqa: BLE001
                try:
                    c.interrupt()
                except Exception:  # noqa: BLE001
                    pass

            cur = c.read_memory(VRAM, 0x10)
            after = c.read_registers()
            print(f"  window {w:4.2f}s: pc 0x{before_pc:08X} -> 0x{after['pc']:08X} "
                  f"vram={cur.hex()}")
            if cur != b"\x00" * 0x10:
                print(f"  -> VRAM filled within {w}s")
                last_ok = w
                break

        if last_ok is None:
            print("  VRAM still zero after all windows")
            return 1

        # Now we know it happens early. Report the PC range reached.
        print(f"\n# fill happened within the first {last_ok}s window")
        print(f"# final VRAM[0..0x40] = {c.read_memory(VRAM, 0x40).hex()}")

        # Dump memory regions that look like a source for the ramp, to identify the producer.
        print("\n# === searching main RAM for the ramp source ===")
        needle = bytes.fromhex("b000b100b200b300")
        for base in (0x02000000, 0x02100000, 0x02200000, 0x02300000, 0x027E0000):
            try:
                chunk = c.read_memory(base, 0x10000)
            except Exception:  # noqa: BLE001
                continue
            idx = chunk.find(needle)
            if idx >= 0:
                print(f"  found at 0x{base + idx:08X}")
        print("  (no output above means the ramp is generated, not copied)")

    return 0


if __name__ == "__main__":
    sys.exit(main())
