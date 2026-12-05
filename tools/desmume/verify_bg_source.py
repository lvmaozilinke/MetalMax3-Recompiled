"""Verify where the ORIGINAL ROM's BG data actually lives.

VRAMCNT decoding (GBATEK):
    A=0x83  E=1 MST=3 OFS=0   -> texture,   bank A physical 0x00000
    B=0x8B  E=1 MST=3 OFS=1   -> texture,   bank B physical 0x20000
    C=0x84  E=1 MST=0 OFS=0   -> LCDC,      bank C physical 0x40000
    D=0x93  E=1 MST=3 OFS=2   -> texture,   bank D physical 0x60000
    E=0x83  E=1 MST=3 OFS=0   -> texture,   bank E physical 0x80000
    F=0x81  E=1 MST=1 OFS=0   -> Engine A BG, bank F physical 0x90000 (0x4000)
    G=0x89  E=1 MST=1 OFS=1   -> Engine A BG, bank G physical 0x94000 (0x4000)
    H=0x03  E=0 MST=3 OFS=0   -> disabled
    I=0x82  E=1 MST=2 OFS=0   -> OBJ,       bank I physical 0xA0000

So Engine A BG is only 32 KB: F(0x90000..0x93FFF) + G(0x94000..0x97FFF).

The ramp b000 b100 ... at physical 0x00000 is therefore TEXTURE data (bank A), not BG.
This script checks the original's physical content at every bank to see which one holds
what, and whether the BG window (0x06000000) reads from F/G or from A.
"""

from __future__ import annotations

import sys

from controller import Session, halt_and_sample

# CPU windows that map each VRAM area for the ARM9.
WINDOWS = [
    ("Engine A BG", 0x06000000),
    ("Engine A OBJ", 0x06400000),
    ("Engine B BG", 0x06200000),
    ("Engine A BG extpal", 0x06800000),
    ("LCDC", 0x06894000),
]


def main() -> int:
    with Session(port=3333) as c:
        h = halt_and_sample(c)
        print(f"# original ARM9 pc=0x{h.pc:08X}")

        print("\n# === VRAMCNT ===")
        for i in range(9):
            v = c.read_memory(0x04000240 + i, 1)[0]
            en = (v >> 7) & 1
            mst = v & 3
            ofs = (v >> 3) & 3
            print(f"  {chr(ord('A') + i)}: 0x{v:02X}  E={en} MST={mst} OFS={ofs}")

        print("\n# === CPU windows: what does each area expose? ===")
        for name, addr in WINDOWS:
            try:
                data = c.read_memory(addr, 0x20)
                words = [int.from_bytes(data[i:i + 2], "little") for i in range(0, 0x20, 2)]
                nz = sum(1 for w in words if w)
                print(f"  {name:22s} 0x{addr:08X}: nz={nz:2d}  {data.hex()}")
            except Exception as exc:  # noqa: BLE001
                print(f"  {name:22s} 0x{addr:08X}: {type(exc).__name__}")

        print("\n# === BG0 map entry (what tile does BG0 show at 0,0?) ===")
        map0 = c.read_memory(0x06000000, 4)
        entry = int.from_bytes(map0[0:2], "little")
        print(f"  BG0CNT=0x{int.from_bytes(c.read_memory(0x04000008, 2), 'little'):04X}")
        print(f"  map[0] = {map0.hex()} -> tile={entry & 0x3FF} pal={(entry >> 12) & 0xF} "
              f"flipX={(entry >> 10) & 1} flipY={(entry >> 11) & 1}")

        # charBase from BG0CNT points into the 32KB Engine A BG area.
        bg0cnt = int.from_bytes(c.read_memory(0x04000008, 2), "little")
        char_base = (bg0cnt >> 2) & 0xF
        map_base = (bg0cnt >> 8) & 0x1F
        print(f"\n  BG0 charBase = 0x{char_base * 0x4000:05X}  mapBase = 0x{map_base * 0x800:05X}")
        print(f"  => BG0 tiles live at 0x0600{char_base * 0x4000:04X}")
        print(f"  => BG0 map  lives at 0x0600{map_base * 0x800:04X}")

    return 0


if __name__ == "__main__":
    sys.exit(main())
