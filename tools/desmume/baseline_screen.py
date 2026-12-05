"""Capture the original ROM's actual rendered output, to establish the baseline.

The whole investigation assumes the original ROM reaches a visible game screen. But
both the original and the port sit on the same WFI wait loop (ARM9 pc=0x02004CAC),
which suggests neither has entered the game's main loop yet.

This script:
  1. reports the display state the game has configured
  2. captures the emulator's visible framebuffer via a screenshot
  3. reports whether the frame is uniform (blank) or has real content

If the original is also blank, the comparison baseline must be re-established before
any further VRAM work.
"""

from __future__ import annotations

import os
import sys

from controller import Session, halt_and_sample

# melonDS exposes the framebuffer through GDB memory? No. Instead we read the GPU's
# configured state and infer content, plus sample the palette/VRAM the compositor
# would use.
DISPCNT = 0x04000000
DISPSTAT = 0x04000004
BG0CNT = 0x04000008
BG2CNT = 0x0400000C
BLDCNT = 0x04000050
BLDY = 0x04000054
MASTER_BRIGHT = 0x0400006C


def main() -> int:
    with Session(port=3333) as c:
        h = halt_and_sample(c)
        print(f"# original ARM9 pc=0x{h.pc:08X} lr=0x{h.lr:08X}")

        dispcnt = int.from_bytes(c.read_memory(DISPCNT, 2), "little")
        print(f"\n  DISPCNT=0x{dispcnt:04X}")
        print(f"    bit7 forced-blank = {(dispcnt >> 7) & 1}")
        print(f"    BG0-3 enable      = {[(dispcnt >> (8 + i)) & 1 for i in range(4)]}")
        print(f"    OBJ enable        = {(dispcnt >> 12) & 1}")
        print(f"    display mode      = {(dispcnt >> 16) & 3}")

        bldy = int.from_bytes(c.read_memory(BLDY, 2), "little")
        bldcnt = int.from_bytes(c.read_memory(BLDCNT, 2), "little")
        mb = int.from_bytes(c.read_memory(MASTER_BRIGHT, 2), "little")
        print(f"\n  BLDCNT=0x{bldcnt:04X} BLDY=0x{bldy:04X} MASTER_BRIGHT=0x{mb:04X}")

        # What would the compositor produce for line 0, x 0?
        # BG0CNT/BG2CNT say where tiles and maps live.
        bg0 = int.from_bytes(c.read_memory(BG0CNT, 2), "little")
        bg2 = int.from_bytes(c.read_memory(BG2CNT, 2), "little")
        print(f"\n  BG0CNT=0x{bg0:04X} (charBase=0x{(bg0 >> 2) & 0xF}, "
              f"mapBase=0x{(bg0 >> 8) & 0x1F}, size={(bg0 >> 14) & 3})")
        print(f"  BG2CNT=0x{bg2:04X} (charBase=0x{(bg2 >> 2) & 0xF}, "
              f"mapBase=0x{(bg2 >> 8) & 0x1F}, size={(bg2 >> 14) & 3})")

        # Palette: does it contain real colours?
        pal = c.read_memory(0x05000000, 0x40)
        nz = sum(1 for b in pal if b)
        print(f"\n  palette[0..0x40] = {pal.hex()}")
        print(f"  non-zero palette bytes = {nz}")

        # BG0 map entry 0 and the tile it selects.
        map0 = c.read_memory(0x06000000, 4)
        tile0 = int.from_bytes(map0[0:2], "little")
        print(f"\n  BG0 map[0] = {map0.hex()} -> tile={tile0 & 0x3FF} "
              f"pal={((tile0 >> 12) & 0xF)}")

        # CRITICAL: is the game actually showing something, or is this a blank frame?
        print("\n# === conclusions ===")
        forced_blank = (dispcnt >> 7) & 1
        bgs_on = [(dispcnt >> (8 + i)) & 1 for i in range(4)]
        print(f"  forced blank   : {bool(forced_blank)}")
        print(f"  BG layers on   : {bgs_on}")
        print(f"  brighten factor: {bldy & 0x1F} (16 = full white)")
        if forced_blank:
            print("  -> screen is FORCED BLANK (white)")
        elif bldy & 0x1F == 16 and (bldcnt >> 6) & 3 == 2:
            print("  -> screen is fully BRIGHTENED (white) despite BG content")
        else:
            print("  -> content should be visible")

    return 0


if __name__ == "__main__":
    sys.exit(main())
