"""Determine which physical bank the original's Engine-A BG window actually reads.

VRAMCNT (original, identical in port):
    F=0x81  E=1 MST=1 OFS=0  -> Engine A BG, physical 0x90000 (16 KB)
    G=0x89  E=1 MST=1 OFS=1  -> Engine A BG, physical 0x94000 (16 KB)

So 0x06000000 (Engine A BG) should expose physical 0x90000..0x97FFF.

But we previously observed the ramp at BOTH physical 0x00000 and 0x08000. Two readings:
  (a) the ramp genuinely exists at 0x90000 too (BG data written there), or
  (b) melonDS' CPU window for Engine A BG maps differently than GBATEK says.

This script reads the SAME logical address through the CPU window and then finds, inside
a full physical dump, which bytes match -- but GDB cannot dump physical VRAM directly.

Instead: use the CPU windows for each AREA and record a fingerprint, then compare against
the previously captured port-side physical pages to see which physical page backs
0x06000000.
"""

from __future__ import annotations

import hashlib
import sys

from controller import Session, halt_and_sample

AREAS = [
    ("Engine A BG", 0x06000000, 0x8000),
    ("Engine A OBJ", 0x06400000, 0x4000),
    ("Engine B BG", 0x06200000, 0x8000),
    ("Engine B OBJ", 0x06600000, 0x4000),
]


def fp(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()[:16]


def main() -> int:
    with Session(port=3333) as c:
        h = halt_and_sample(c)
        print(f"# original pc=0x{h.pc:08X}")

        print("\n# area fingerprints (first 0x100 bytes + full-area hash):")
        for name, addr, size in AREAS:
            try:
                head = c.read_memory(addr, 0x40)
                full = c.read_memory(addr, size)
                nz = sum(1 for i in range(0, len(full) - 1, 2)
                         if full[i] or full[i + 1])
                print(f"  {name:14s} head={head[:16].hex()} nz={nz:5d} fp={fp(full)}")
            except Exception as exc:  # noqa: BLE001
                print(f"  {name:14s} {type(exc).__name__}")

        # The decisive comparison: does the Engine A BG area equal what the port had in
        # its physical 0x90000? We cannot read port memory from here, so instead record
        # a distinctive fingerprint of the original's BG area for later comparison.
        print("\n# Engine A BG full 0x8000 fingerprint (for cross-checking port data):")
        bg = c.read_memory(0x06000000, 0x8000)
        print(f"  sha256={hashlib.sha256(bg).hexdigest()}")
        print(f"  first 0x40 = {bg[:0x40].hex()}")
        print(f"  at 0x4000  = {bg[0x4000:0x4040].hex()}")

        # Also dump BG0 map + the tile it references, to confirm traffic.
        bg0cnt = int.from_bytes(c.read_memory(0x04000008, 2), "little")
        char_base = (bg0cnt >> 2) & 0xF
        map_base = (bg0cnt >> 8) & 0x1F
        print(f"\n# BG0CNT=0x{bg0cnt:04X} charBase=0x{char_base * 0x4000:05X} "
              f"mapBase=0x{map_base * 0x800:05X}")
        mapdata = c.read_memory(0x06000000 + map_base * 0x800, 0x20)
        print(f"  map entries: {mapdata.hex()}")

    return 0


if __name__ == "__main__":
    sys.exit(main())
