"""Read the fade-state block and VRAM in the ORIGINAL ROM.

The port differs from the original in exactly one display register: BLDY
(original 0x0000, port 0x0010). In the port, BLDY came from [0x02121890] >> 8, so
this reads that field (and neighbours) in the original to see whether the port's copy
of the block diverges or the original simply never reached that write.
"""

from __future__ import annotations

import sys

from controller import Session, halt_and_sample

FIELDS = [
    ("B00", 0x02121880),
    ("B04", 0x02121884),
    ("B08", 0x02121888),
    ("B0C", 0x0212188C),
    ("B10 fade", 0x02121890),
    ("B14", 0x02121894),
    ("B18", 0x02121898),
    ("B1C", 0x0212189C),
    ("B20 mode", 0x021218A0),
    ("B24", 0x021218A4),
]


def main() -> int:
    with Session(port=3333) as c:
        h = halt_and_sample(c)
        print(f"# ARM9 pc=0x{h.pc:08X} lr=0x{h.lr:08X}")

        print("\n# === fade-state block 0x02121880 (port had B10=0x00001000) ===")
        for name, addr in FIELDS:
            v = int.from_bytes(c.read_memory(addr, 4), "little")
            extra = ""
            if name.startswith("B10"):
                extra = "  => BLDY would be 0x%02X" % ((v >> 8) & 0x1F)
            print(f"  {name:10s} @0x{addr:08X} = 0x{v:08X}{extra}")

        bldcnt = int.from_bytes(c.read_memory(0x04000050, 2), "little")
        bldy = int.from_bytes(c.read_memory(0x04000054, 2), "little")
        print(f"\n  BLDCNT=0x{bldcnt:04X}  BLDY=0x{bldy:04X}")

        print("\n# === VRAM content (0x06000000) ===")
        for off in (0x0000, 0x2000, 0x4000, 0x6000, 0x8000):
            chunk = c.read_memory(0x06000000 + off, 32)
            print(f"  0x{off:04X}: {chunk.hex()}")

        for span, label in ((0x2000, "0x2000"), (0x8000, "0x8000"), (0x10000, "0x10000")):
            data = c.read_memory(0x06000000, span)
            nz = sum(1 for b in data if b)
            print(f"  non-zero bytes in first {label} = {nz} / {span}")

        pal = c.read_memory(0x05000000, 64)
        print(f"\n  palette[0..0x3F] = {pal.hex()}")
        print(f"  non-zero palette bytes = {sum(1 for b in pal if b)}")

        oam = c.read_memory(0x07000000, 32)
        print(f"  OAM[0..0x20] = {oam.hex()}")

    return 0


if __name__ == "__main__":
    sys.exit(main())
