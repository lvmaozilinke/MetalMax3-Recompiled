"""Resolve which instruction actually writes 0x06000000 during boot.

Previous attempt associated the fill with the window pc 0x0200A510 -> 0x0200A51E, but
disassembly there shows a cartridge-FIFO copy into RAM (r4 = 0x021164A0), not VRAM.

So the association was coincidental. The correct approach is to catch the write itself.
Since a CPU watchpoint did not fire, the writer is likely a DMA transfer. Therefore:
inspect DMA channels immediately BEFORE VRAM becomes non-zero.

This script steps the boot in small windows, and at each step records VRAM plus every
DMA channel, printing only the state just before and just after the change.
"""

from __future__ import annotations

import sys

from controller import Session

VRAM = 0x06000000
DMA_BASE = (0x040000B0, 0x040000BC, 0x040000C8, 0x040000D4)


def snapshot(c) -> tuple[bytes, list[str], int]:
    vram = c.read_memory(VRAM, 0x10)
    lines = []
    for ch, base in enumerate(DMA_BASE):
        sad = int.from_bytes(c.read_memory(base, 4), "little")
        dad = int.from_bytes(c.read_memory(base + 4, 4), "little")
        cnt = int.from_bytes(c.read_memory(base + 8, 4), "little")
        lines.append(f"dma{ch}:S=0x{sad:08X},D=0x{dad:08X},C=0x{cnt:08X}")
    return vram, lines, c.read_registers()["pc"]


def main() -> int:
    with Session(port=3333, timeout=10.0) as c:
        regs = c.read_registers()
        print(f"# startup pc=0x{regs['pc']:08X}")

        prev_vram, prev_dma, prev_pc = snapshot(c)
        print(f"# t0 pc=0x{prev_pc:08X} vram={prev_vram.hex()}")
        for line in prev_dma:
            print(f"#      {line}")

        # Small windows: 0.1 s each, up to 40 iterations.
        for i in range(40):
            try:
                c.continue_(deadline_s=0.1)
            except Exception:  # noqa: BLE001
                try:
                    c.interrupt()
                except Exception:  # noqa: BLE001
                    pass

            vram, dma, pc = snapshot(c)
            if vram != prev_vram:
                print(f"\n# === CHANGE at iteration {i} ===")
                print(f"# BEFORE pc=0x{prev_pc:08X} vram={prev_vram.hex()}")
                for line in prev_dma:
                    print(f"#        {line}")
                print(f"# AFTER  pc=0x{pc:08X} vram={vram.hex()}")
                for line in dma:
                    print(f"#        {line}")
                print("\n# -> a DMA whose DAD covers 0x06000000-0x06003FFF is the writer")
                return 0

            prev_vram, prev_dma, prev_pc = vram, dma, pc

        print("\n# no change observed within 40 x 0.1 s")
        return 1


if __name__ == "__main__":
    sys.exit(main())
