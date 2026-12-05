"""Verify the DISPSTAT/IE writers by looking at the actual store instructions.

The I/O-literal scan attributes a constant to whatever function *contains* the pool
word, which can be the next function when pools sit between them. This script
disassembles around each candidate site and reports whether a real store to the
register exists nearby, so the attribution can be trusted or rejected.
"""

from __future__ import annotations

import struct
import sys

IMAGE = r"C:\Games\MM3\work\dsd\extract_ok5\arm9\arm9.bin"
BASE = 0x02000000


def u16(off: int) -> int:
    return struct.unpack_from("<H", IMAGE_DATA, off)[0]


def u32(off: int) -> int:
    return struct.unpack_from("<I", IMAGE_DATA, off)[0]


IMAGE_DATA = open(IMAGE, "rb").read()

# Known I/O constants and their pool sites (address of the literal word).
POOL_SITES = {
    "DISPSTAT 0x04000004": [0x02001714, 0x02001748, 0x0200176C, 0x02004830,
                            0x02004900, 0x02024BCC, 0x0202962C],
    "IF 0x04000214": [0x02004420, 0x02008E70],
}

# ARM store encodings (word): STR / STRH / STRB with rn base.
def arm_store_info(word: int) -> str | None:
    if (word & 0x0C000000) != 0x04000000:
        return None
    i = (word >> 25) & 1
    p = (word >> 24) & 1
    u = (word >> 23) & 1
    b = (word >> 22) & 1
    w = (word >> 21) & 1
    l = (word >> 20) & 1
    if l:
        return None  # load, not store
    rn = (word >> 16) & 0xF
    rd = (word >> 12) & 0xF
    off = word & 0xFFF
    kind = "STRB" if b else ("STR" if i else "STR")
    return f"STORE {kind} r{rd},[r{rn},#{off}]"


def thumb_store_info(h1: int, h2: int) -> str | None:
    # STR (imm5): 0110 0 imm5 rn rd  = 0x6000
    if (h1 & 0xF800) == 0x6000:
        return f"STORE STR r{h1 & 7},[r{(h1 >> 3) & 7},#{(h1 >> 6) & 0x1F}]"
    # STRH (imm5): 1000 0 imm5 rn rd = 0x8000
    if (h1 & 0xF800) == 0x8000:
        return f"STORE STRH r{h1 & 7},[r{(h1 >> 3) & 7},#{(h1 >> 6) & 0x1F}]"
    return None


def scan_around(addr: int, radius: int = 0x30) -> list[str]:
    found: list[str] = []
    start = addr - radius
    for va in range(start, addr + radius, 2):
        off = va - BASE
        if off < 0 or off + 4 > len(IMAGE_DATA):
            continue
        h1 = u16(off)
        h2 = u16(off + 2) if off + 4 <= len(IMAGE_DATA) else 0
        t = thumb_store_info(h1, h2)
        if t:
            found.append(f"  0x{va:08X} {t}")
    # ARM pass (4-byte aligned)
    for va in range(start, addr + radius, 4):
        off = va - BASE
        if off < 0 or off + 4 > len(IMAGE_DATA):
            continue
        w = u32(off)
        a = arm_store_info(w)
        if a:
            found.append(f"  0x{va:08X} {a}")
    return found


def main() -> int:
    for name, sites in POOL_SITES.items():
        print(f"\n=== {name} ===")
        for site in sites:
            print(f"  pool word at 0x{site:08X} (value 0x{u32(site - BASE):08X})")
            hits = scan_around(site)
            if hits:
                for h in hits:
                    print(h)
            else:
                print("    (no store found within +/-0x30 -> attribution suspect)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
