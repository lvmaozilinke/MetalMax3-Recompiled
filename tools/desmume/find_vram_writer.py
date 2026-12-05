"""Find how the original ROM fills VRAM, given that FUN_02058268 skips its init.

Both the original and the port have the lazy-init guard set (0x022AB740), yet only
the original has data at 0x06000000. So the writer must be somewhere else:
  * a DMA transfer (DMA writes are invisible to a CPU-write hook), or
   * a code path the port does not take.

Approach: read the 4 DMA channel registers to see if any transfer targets VRAM, and
check the display/VRAM control state that would enable such a transfer.
"""

from __future__ import annotations

import sys

from controller import Session, halt_and_sample

DMA_REGS = {
    0: (0x040000B0, "DMA0"),
    1: (0x040000BC, "DMA1"),
    2: (0x040000C8, "DMA2"),
    3: (0x040000D4, "DMA3"),
}


def main() -> int:
    with Session(port=3333) as c:
        h = halt_and_sample(c)
        print(f"# original ARM9 pc=0x{h.pc:08X} lr=0x{h.lr:08X}")
        print(f"# VRAM[0..0x10] = {c.read_memory(0x06000000, 0x10).hex()}")

        print("\n# === DMA channels (SAD / DAD / CNT) ===")
        for ch, (base, name) in DMA_REGS.items():
            sad = int.from_bytes(c.read_memory(base, 4), "little")
            dad = int.from_bytes(c.read_memory(base + 4, 4), "little")
            cnt = int.from_bytes(c.read_memory(base + 8, 4), "little")
            en = (cnt >> 31) & 1
            note = "  <-- ENABLED" if en else ""
            print(f"  {name}: SAD=0x{sad:08X} DAD=0x{dad:08X} CNT=0x{cnt:08X}{note}")

        print("\n# === display capture / VRAM control ===")
        for addr, name in ((0x04000060, "DISP3DCNT"), (0x04000064, "DISP3DCNT+"),
                           (0x04000350, "CLEAR_COLOR"), (0x04000358, "DISPCAPCNT")):
            try:
                v = int.from_bytes(c.read_memory(addr, 4), "little")
                print(f"  {name:12s} @0x{addr:08X} = 0x{v:08X}")
            except Exception as exc:  # noqa: BLE001
                print(f"  {name:12s} read failed {type(exc).__name__}")

        print("\n# === what does 0x021959A8+0x10 (=0x06001600) point at? ===")
        p = int.from_bytes(c.read_memory(0x021959B8, 4), "little")
        print(f"  [0x021959B8] = 0x{p:08X}")
        if 0x06000000 <= p < 0x07000000:
            off = p - 0x06000000
            print(f"  -> VRAM offset 0x{off:X} ; content = {c.read_memory(p, 0x20).hex()}")

        print("\n# === scan VRAM for the 'b000 b100' pattern origin ===")
        for off in (0x0000, 0x1600, 0x8000, 0x9000):
            print(f"  0x{off:05X}: {c.read_memory(0x06000000 + off, 0x10).hex()}")

    return 0


if __name__ == "__main__":
    sys.exit(main())
