"""Compare VRAM mapping (VRAMCNT_*) and BG bases between original and port.

If the port's VRAMCNT configuration differs from the original, guest writes to
0x06000000 can land in a different physical bank, which would explain why the port's
BG area reads as zero while the original is full.

VRAMCNT_A..I live at 0x04000240..0x04000248 (one byte each).
"""

from __future__ import annotations

import sys

from controller import Session

VRAMCNT = {
    "A": 0x04000240, "B": 0x04000241, "C": 0x04000242, "D": 0x04000243,
    "E": 0x04000244, "F": 0x04000245, "G": 0x04000246, "H": 0x04000247,
    "I": 0x04000248,
}

# Expected VRAM mapping for the MM3 title screen configuration.
# (Values read from the original ROM in this run.)
PORT_VRAMCNT = {}   # filled from the port log if known


def main() -> int:
    with Session(port=3333) as c:
        c.interrupt()
        r = c.read_registers()
        print(f"# original ARM9 pc=0x{r['pc']:08X}")

        print("\n# === VRAMCNT (0x04000240..0x04000248) ===")
        for name, addr in VRAMCNT.items():
            v = c.read_memory(addr, 1)[0]
            print(f"  VRAMCNT_{name} = 0x{v:02X}")

        print("\n# === BG control / base registers ===")
        for name, addr in (("DISPCNT", 0x04000000), ("DISPSTAT", 0x04000004),
                           ("BG0CNT", 0x04000008), ("BG1CNT", 0x0400000A),
                           ("BG2CNT", 0x0400000C), ("BG3CNT", 0x0400000E),
                           ("BG0HOFS", 0x04000010), ("BG0VOFS", 0x04000012),
                           ("BG2HOFS", 0x04000018), ("BG2VOFS", 0x0400001A)):
            v = int.from_bytes(c.read_memory(addr, 2), "little")
            print(f"  {name:9s} = 0x{v:04X}")

        print("\n# === VRAM banks: where does data actually live? ===")
        # VRAM is 656 KB. Read the first 32 bytes of each 128 KB bank window in the
        # CPU view (0x06000000..0x060A4000 is the mapped window regardless of bank).
        for off in range(0, 0xA4000, 0x20000):
            chunk = c.read_memory(0x06000000 + off, 32)
            nz = sum(1 for b in chunk if b)
            print(f"  CPU 0x06{off // 0x10000:02X}0000: {chunk.hex()}  nz={nz}")

        print("\n# === full non-zero census per 0x2000 page (first 16 pages) ===")
        for page in range(16):
            data = c.read_memory(0x06000000 + page * 0x2000, 0x2000)
            nz = sum(1 for b in data if b)
            print(f"  page {page:2d} (0x{page * 0x2000:05X}): {nz:5d} non-zero")

    return 0


if __name__ == "__main__":
    sys.exit(main())
