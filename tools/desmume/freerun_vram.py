"""Measure when VRAM actually becomes populated, with no breakpoints at all.

All 12 execution-breakpoint candidates showed VRAM empty, so the fill happens later than
any of those points are reached within a 12 s continue. This script simply lets the guest
run (no breakpoints) and polls VRAM/DMA at intervals, recording the first moment VRAM is
non-zero. BreakOnStartup must be OFF for a clean free-run.
"""

from __future__ import annotations

import sys
import time

from controller import Session

VRAM = 0x06000000
DMA_BASE = (0x040000B0, 0x040000BC, 0x040000C8, 0x040000D4)


def main() -> int:
    with Session(port=3333, timeout=10.0) as c:
        regs = c.read_registers()
        print(f"# pc=0x{regs['pc']:08X}")
        print(f"# VRAM[0..0x10] = {c.read_memory(VRAM, 0x10).hex()}")

        # Let it run freely; interrupt periodically and inspect.
        prev = c.read_memory(VRAM, 0x10)
        t0 = time.time()
        for i in range(30):
            # Continue without a deadline target: use a long wait then interrupt.
            import threading
            stop_flag = threading.Event()

            def interrupter() -> None:
                time.sleep(0.5)
                try:
                    c.interrupt()
                except Exception:  # noqa: BLE001
                    pass
                finally:
                    stop_flag.set()

            t = threading.Thread(target=interrupter, daemon=True)
            t.start()
            try:
                c.continue_(deadline_s=3.0)
            except Exception:  # noqa: BLE001
                pass
            stop_flag.wait(timeout=1.0)

            regs = c.read_registers()
            cur = c.read_memory(VRAM, 0x10)
            elapsed = time.time() - t0

            if cur != prev:
                print(f"\n# === VRAM changed at t={elapsed:.2f}s (poll {i}) ===")
                print(f"#   pc=0x{regs['pc']:08X} lr=0x{regs['lr']:08X}")
                print(f"#   before = {prev.hex()}")
                print(f"#   after  = {cur.hex()}")
                for ch, base in enumerate(DMA_BASE):
                    sad = int.from_bytes(c.read_memory(base, 4), "little")
                    dad = int.from_bytes(c.read_memory(base + 4, 4), "little")
                    cnt = int.from_bytes(c.read_memory(base + 8, 4), "little")
                    print(f"#   dma{ch}: S=0x{sad:08X} D=0x{dad:08X} C=0x{cnt:08X}")
                if cur != b"\x00" * 0x10:
                    print("#   -> VRAM populated")
                    return 0
            elif i % 5 == 0:
                print(f"# t={elapsed:5.2f}s pc=0x{regs['pc']:08X} vram={cur.hex()}")

            prev = cur

        print("\n# VRAM never became populated within the polling window")
        print(f"# final VRAM = {c.read_memory(VRAM, 0x10).hex()}")

    return 0


if __name__ == "__main__":
    sys.exit(main())
