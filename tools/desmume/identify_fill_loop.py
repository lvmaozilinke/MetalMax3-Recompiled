"""Identify the function containing the VRAM fill loop and check whether the port runs it.

Original ROM: VRAM 0x06000000 gets filled with b000 b100 b200 ... during boot, first
observed while pc advanced from 0x0200A510 to 0x0200A51E.

Disassembly around there shows the fill loop:

    0200A50C  ldr  r1,=0x...        ; (source/value holder)
    0200A50E  ldr  r3,[r1]          ; control word
    0200A510  add  r1,r3            ;
    0200A512  tst  r1,r0            ;
    0200A514  beq  0x0200A524       ; skip if condition false
    0200A516  ldr  r1,=0x...        ;
    0200A518  cmp  r6,#0x80         ; loop bound = 128 dwords
    0200A51A  ldr  r2,[r1]          ; value
    0200A51C  bcs  0x0200A524       ;
    0200A51E  lsl  r1,r6,#2         ;
    0200A520  add  r6,#1            ;
    0200A522  str  r2,[r4,r1]       ; <-- WRITE into r4 + r6*4

So this is a 128-dword fill of the buffer at r4. This script resolves the literals to
confirm r4 is 0x06000000, and reports the owning function.
"""

from __future__ import annotations

import struct
import sys

D = open(r"C:\Games\MM3\work\dsd\extract_ok5\arm9\arm9.bin", "rb").read()
BASE = 0x02000000


def u32(a: int) -> int:
    return struct.unpack_from("<I", D, a - BASE)[0]


def u16(a: int) -> int:
    return struct.unpack_from("<H", D, a - BASE)[0]


def main() -> int:
    print("=== literals used by the fill loop ===")
    for site in (0x0200A4E0, 0x0200A4FA, 0x0200A50C, 0x0200A516, 0x0200A52C):
        h = u16(site)
        if (h & 0xF800) == 0x4800:
            reg = (h >> 8) & 7
            pc = (site + 4) & ~3
            addr = pc + (h & 0xFF) * 4
            val = u32(addr)
            print(f"  0x{site:08X}: ldr r{reg},=0x{val:08X}   (pool @0x{addr:08X})")
        else:
            print(f"  0x{site:08X}: 0x{h:04X}")

    print()
    print("=== is 0x06000000 among them? ===")
    found = False
    for site in range(0x0200A4B0, 0x0200A5A0, 2):
        h = u16(site)
        if (h & 0xF800) != 0x4800:
            continue
        pc = (site + 4) & ~3
        addr = pc + (h & 0xFF) * 4
        if not (0 <= addr - BASE < len(D) - 4):
            continue
        val = u32(addr)
        if 0x06000000 <= val < 0x07000000:
            print(f"  0x{site:08X}: ldr r{(h >> 8) & 7},=0x{val:08X}  <-- VRAM pointer")
            found = True
    if not found:
        print("  (no direct 0x0600xxxx literal in this range -> base comes from a register)")

    print()
    print("=== full listing 0x0200A490..0x0200A530 ===")
    for a in range(0x0200A490, 0x0200A530, 2):
        h = u16(a)
        note = ""
        if (h & 0xF800) == 0x4800:
            pc = (a + 4) & ~3
            note = "  ldr r%d,=0x%08X" % ((h >> 8) & 7, u32(pc + (h & 0xFF) * 4))
        elif (h & 0xF800) == 0x6000:
            note = "  str r%d,[r%d,#0x%02X]" % (h & 7, (h >> 3) & 7, ((h >> 6) & 0x1F) * 4)
        elif (h & 0xF800) == 0x6800:
            note = "  ldr r%d,[r%d,#0x%02X]" % (h & 7, (h >> 3) & 7, ((h >> 6) & 0x1F) * 4)
        print(f"  0x{a:08X}  {h:04X}{note}")

    return 0


if __name__ == "__main__":
    sys.exit(main())
