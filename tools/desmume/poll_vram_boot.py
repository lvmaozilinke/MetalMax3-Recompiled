"""Determine whether the VRAM fill is a DMA transfer, by inspecting DMA state at the moment
VRAM first becomes non-zero.

Break-on-startup lets us watch the boot from instruction 0. A CPU write watchpoint on
0x06000000 does NOT fire, yet VRAM ends up filled with b000 b100 b200 ...  That is the
signature of a DMA transfer (DMA is a bus master and bypasses CPU watchpoints).

This script:
  1. halts at startup
  2. single-steps / continues in small windows while polling VRAM and all 4 DMA channels
  3. reports the exact DMA configuration at the moment VRAM becomes non-zero
"""

from __future__ import annotations

import sys
import time

from controller import Session

VRAM = 0x06000000
DMA_BASE = (0x040000B0, 0x040000BC, 0x040000C8, 0x040000D4)


def dma_state(c) -> list[str]:
    out = []
    for ch, base in enumerate(DMA_BASE):
        try:
            sad = int.from_bytes(c.read_memory(base, 4), "little")
            dad = int.from_bytes(c.read_memory(base + 4, 4), "little")
            cnt = int.from_bytes(c.read_memory(base + 8, 4), "little")
            out.append(f"dma{ch}:S=0x{sad:08X},D=0x{dad:08X},C=0x{cnt:08X}")
        except Exception as exc:  # noqa: BLE001
            out.append(f"dma{ch}:{type(exc).__name__}")
    return out


def main() -> int:
    with Session(port=3333, timeout=10.0) as c:
        regs = c.read_registers()
        print(f"# startup: pc=0x{regs['pc']:08X}")
        print(f"# VRAM[0..0x10] = {c.read_memory(VRAM, 0x10).hex()}")

        prev = c.read_memory(VRAM, 0x10)
        print("\n# === polling VRAM while continuing in 2s windows ===")
        for i in range(20):
            try:
                c.continue_(deadline_s=2.0)
            except Exception:  # noqa: BLE001
                # timeout means it kept running: interrupt and sample
                try:
                    c.interrupt()
                except Exception:  # noqa: BLE001
                    pass

            try:
                cur = c.read_memory(VRAM, 0x10)
                regs = c.read_registers()
            except Exception as exc:  # noqa: BLE001
                print(f"  #{i}: sample failed {type(exc).__name__}")
                break

            if cur != prev:
                print(f"  #{i}: VRAM CHANGED at pc=0x{regs['pc']:08X} lr=0x{regs['lr']:08X}")
                print(f"        before = {prev.hex()}")
                print(f"        after  = {cur.hex()}")
                for line in dma_state(c):
                    print(f"        {line}")
                prev = cur
                if cur != b"\x00" * 0x10:
                    print("  -> VRAM is now populated; DMA state captured above")
                    break
            elif i % 5 == 0:
                print(f"  #{i}: pc=0x{regs['pc']:08X} vram={cur.hex()}")

        print(f"\n# final VRAM[0..0x20] = {c.read_memory(VRAM, 0x20).hex()}")
        print("# final DMA:")
        for line in dma_state(c):
            print(f"  {line}")

    return 0


if __name__ == "__main__":
    sys.exit(main())
