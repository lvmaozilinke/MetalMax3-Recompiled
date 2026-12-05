"""Locate the real VRAM writer by halting right after the jump to 0x0200373C.

Evidence chain so far:
    BEFORE pc=0x0200A51A  VRAM all zero
    AFTER  pc=0x0200373C  VRAM = b000 b100 b200 ...
    the store at 0x0200A522 writes RAM (0x021164A0), NOT VRAM (verified live)

So between those two PCs something fills VRAM. 0x0200373C is inside FUN_02003630's
neighbourhood (the wait loop) — but the fill must happen on the way there.

This script breaks at 0x0200373C and inspects the state, then walks backward through
candidate write sites by breaking at the preceding instructions.

Also breaks on the DMA-arming registers (0x040000D4..DC) to see if a DMA is set up
along the way.
"""

from __future__ import annotations

import sys

from controller import Session

TARGETS = [
    ("0x0200373C", 0x0200373C),
    ("0x02003730", 0x02003730),
    ("DMA3 CNT write", 0x040000DC),
]
VRAM = 0x06000000


def main() -> int:
    with Session(port=3333, timeout=10.0) as c:
        regs = c.read_registers()
        print(f"# startup pc=0x{regs['pc']:08X}")

        # Break at the observe-after point first.
        for label, addr in TARGETS:
            reply = c.insert_breakpoint(addr)
            print(f"# breakpoint {label} (0x{addr:08X}) -> {reply}")

        try:
            stop = c.continue_(deadline_s=25.0)
        except Exception as exc:  # noqa: BLE001
            print(f"# no hit: {type(exc).__name__}")
            return 1

        regs = c.read_registers()
        print(f"\n# FIRST HIT stop={stop}")
        print(f"#   pc=0x{regs['pc']:08X} lr=0x{regs['lr']:08X} sp=0x{regs['sp']:08X}")
        for name in ("r0", "r1", "r2", "r3", "r4", "r5", "r6", "r7"):
            print(f"#   {name}=0x{regs[name]:08X}")
        print(f"#   VRAM[0..0x10] = {c.read_memory(VRAM, 0x10).hex()}")

        # Check if any DMA is armed at this moment.
        print("\n# DMA state at first hit:")
        for ch, base in enumerate((0x040000B0, 0x040000BC, 0x040000C8, 0x040000D4)):
            sad = int.from_bytes(c.read_memory(base, 4), "little")
            dad = int.from_bytes(c.read_memory(base + 4, 4), "little")
            cnt = int.from_bytes(c.read_memory(base + 8, 4), "little")
            print(f"#   dma{ch}: S=0x{sad:08X} D=0x{dad:08X} C=0x{cnt:08X}")

        for _, addr in TARGETS:
            try:
                c.remove_breakpoint(addr)
            except Exception:  # noqa: BLE001
                pass

    return 0


if __name__ == "__main__":
    sys.exit(main())
