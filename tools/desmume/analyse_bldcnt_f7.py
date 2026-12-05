"""Analyse what the original's BLDCNT=0x00F7 + BLDY=0 implies, and probe deeper.

Original final state : BLDCNT=0x00F7  (bit6-7 = 0b11 = DARKEN), BLDY=0x0000
Port     final state : BLDCNT=0x00B7  (bit6-7 = 0b10 = BRIGHTEN), BLDY=0x0010

FUN_02001890 is the only writer of the pair, and it picks the effect from the SIGN of
its third argument:

    r2 <  0 -> BLDCNT = targets | 0xC0 ; BLDY = -r2     (DARKEN)
    r2 >= 0 -> BLDCNT = targets | 0x80 ; BLDY =  r2     (BRIGHTEN)

DARKEN with BLDY == 0 is impossible through that helper (r2<0 implies BLDY>0).
So the original's 0xF7 must come from a different write, or BLDY was cleared after.

This script enumerates the call sites and prints the computed (BLDCNT, BLDY) pair for
each, so the only site that can yield 0xF7/0 becomes obvious.
"""

from __future__ import annotations

import struct
import sys

D = open(r"C:\Games\MM3\work\dsd\extract_ok5\arm9\arm9.bin", "rb").read()
BASE = 0x02000000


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


def main() -> int:
    print("# FUN_02001890 semantics:")
    print("#   r2 = targets | 0xC0, BLDY = -r2   when r2 <  0   (DARKEN)")
    print("#   r2 = targets | 0x80, BLDY =  r2   when r2 >= 0   (BRIGHTEN)")
    print()
    print("# Original target state: BLDCNT=0x00F7 (targets=0x37, DARKEN), BLDY=0x0000")
    print("# DARKEN requires r2<0, which forces BLDY=-r2>0 -> 0xF7/0 is NOT reachable")
    print("# through FUN_02001890. Therefore BLDCNT=0xF7 must be written directly,")
    print("# or BLDY was zeroed after the darken call.")
    print()

    sites = [va for va in range(BASE, BASE + len(D) - 4, 2) if bl_tgt(va) == 0x02001890]
    print(f"# {len(sites)} FUN_02001890 call sites; decoding the r2 setup for each:\n")

    for va in sites:
        # r1 = targets (movs r1,#imm right before), r2 producer
        r1 = None
        r2 = None
        for k in range(1, 8):
            a = va - k * 2
            h = u16(a)
            if h is None:
                continue
            if r1 is None and (h & 0xF800) == 0x2000 and ((h >> 8) & 7) == 1:
                r1 = h & 0xFF
            if r2 is None and (h & 0xF800) == 0x2000 and ((h >> 8) & 7) == 2:
                r2 = h & 0xFF

        desc = []
        if r1 is not None:
            desc.append(f"targets=0x{r1:02X}")
        if r2 is not None:
            if r2 < 0x80:
                desc.append(f"r2=+{r2} -> BLDCNT=0x{(r1 or 0) | 0x80:02X}, BLDY={r2} (BRIGHTEN)")
            else:
                neg = 256 - r2
                desc.append(f"r2=-{neg} -> BLDCNT=0x{(r1 or 0) | 0xC0:02X}, BLDY={neg} (DARKEN)")
        else:
            desc.append("r2=<computed at runtime>")

        print(f"  0x{va:08X}  " + "  ".join(desc))

    print()
    print("# Note: 0x020348B4 does 'movs r2,#1' then 'subs r2,#0x11' => r2 = -0x10")
    print("#       => BLDCNT = 0x01|0xC0 = 0xC1, BLDY = 0x10  (DARKEN, engine A)")
    print()
    print("# To reach 0xF7/0 the guest must write BLDCNT directly with 0xF7,")
    print("# or call the helper with r2<0 and then zero BLDY separately.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
