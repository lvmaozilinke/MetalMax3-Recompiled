"""Decode how BLDCNT's effect bits (bit6-7) are produced, in both binaries.

Original ROM final state:  BLDCNT=0x00F7  -> bit6-7 = 0b11 = 3 = DARKEN, BLDY=0
Port     final state:      BLDCNT=0x00B7  -> bit6-7 = 0b10 = 2 = BRIGHTEN, BLDY=16

FUN_02001890 is the only writer of BLDCNT+BLDY, and it selects the effect purely from
the SIGN of its third argument:

    if (fadeValue < 0) { BLDCNT = targets | 0xC0; BLDY = -fadeValue; }   // DARKEN
    else               { BLDCNT = targets | 0x80; BLDY =  fadeValue; }   // BRIGHTEN

So the original must call it with a NEGATIVE value somewhere that the port does not.
This script lists every FUN_02001890 call site with the instruction context that
computes its r2, so the negative producers stand out.
"""

from __future__ import annotations

import struct
import sys

D = open(r"C:\Games\MM3\work\dsd\extract_ok5\arm9\arm9.bin", "rb").read()
BASE = 0x02000000
NAMES = ["r0", "r1", "r2", "r3", "r4", "r5", "r6", "r7"]


def u16(v: int) -> int | None:
    o = v - BASE
    return struct.unpack_from("<H", D, o)[0] if 0 <= o and o + 2 <= len(D) else None


def u32(v: int) -> int | None:
    o = v - BASE
    return struct.unpack_from("<I", D, o)[0] if 0 <= o and o + 4 <= len(D) else None


def bl_tgt(va: int) -> int | None:
    h1, h2 = u16(va), u16(va + 2)
    if h1 is None or h2 is None:
        return None
    if (h1 & 0xF800) != 0xF000 or (h2 & 0xF800) != 0xF800:
        return None
    S = (h1 >> 10) & 1
    I1 = 1 - (((h2 >> 13) & 1) ^ S)
    I2 = 1 - (((h2 >> 11) & 1) ^ S)
    imm = (S << 24) | (I1 << 23) | (I2 << 22) | ((h1 & 0x3FF) << 12) | ((h2 & 0x7FF) << 1)
    if imm & 0x1000000:
        imm -= 0x2000000
    return va + 4 + imm


def describe(va: int) -> str:
    h = u16(va)
    if h is None:
        return "?"
    if (h & 0xF800) == 0x4800:
        pc = (va + 4) & ~3
        return "ldr r%d,=0x%08X" % ((h >> 8) & 7, u32(pc + (h & 0xFF) * 4) or 0)
    if (h & 0xF800) == 0x6800:
        return "ldr %s,[%s,#0x%02X]" % (NAMES[h & 7], NAMES[(h >> 3) & 7], ((h >> 6) & 0x1F) * 4)
    if (h & 0xF800) == 0x6000:
        return "str %s,[%s,#0x%02X]" % (NAMES[h & 7], NAMES[(h >> 3) & 7], ((h >> 6) & 0x1F) * 4)
    if (h & 0xF800) == 0x2000:
        return "movs %s,#0x%02X" % (NAMES[(h >> 8) & 7], h & 0xFF)
    if h & 0xFE00 == 0x1000:
        return "asr %s,%s,#0x%02X" % (NAMES[h & 7], NAMES[(h >> 3) & 7], (h >> 6) & 0x1F)
    if h & 0xFE00 == 0x1400:
        return "lsl %s,%s,#0x%02X" % (NAMES[h & 7], NAMES[(h >> 3) & 7], (h >> 6) & 0x1F)
    if h == 0x4252:
        return "negs r2,r2   <-- may flip sign"
    if h & 0xFFC0 == 0x4240:
        return "negs %s,%s" % (NAMES[h & 7], NAMES[(h >> 3) & 7])
    return "0x%04X" % h


def main() -> int:
    sites = [va for va in range(BASE, BASE + len(D) - 4, 2) if bl_tgt(va) == 0x02001890]
    print(f"# {len(sites)} call sites of FUN_02001890 (the BLDCNT/BLDY writer)\n")

    for va in sites:
        owner = None
        for back in range(0, 0x400, 2):
            # crude: report the nearest preceding 0xB5xx push as the function head
            h = u16(va - back)
            if h is not None and (h & 0xFF00) == 0xB500:
                owner = va - back
                break
        print(f"site 0x{va:08X} (fn ~0x{owner:08X})" if owner else f"site 0x{va:08X}")
        for k in range(-10, 2):
            a = va + k * 2
            print(f"    0x{a:08X}  {describe(a)}")
        print()
    return 0


if __name__ == "__main__":
    sys.exit(main())
