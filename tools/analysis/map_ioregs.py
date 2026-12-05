"""Map every NDS I/O-page literal in arm9.bin to its containing function.

Uses the function table exported from Ghidra (arm9_report.txt) so the mapping matches
the analysed database instead of a hand-rolled heuristic.

Rationale: NDS code reaches hardware registers with `ldr rX,=0x040000XX` followed by
`ldr/str [rX,#off]`. Ghidra's operand scan did not surface those constants, so we scan
the raw image for little-endian words in the I/O window and attribute each hit to the
function Ghidra identified as containing that address.
"""

from __future__ import annotations

import bisect
import struct
import sys

IMAGE = r"C:\Games\MM3\work\dsd\extract_ok5\arm9\arm9.bin"
BASE = 0x02000000
REPORT = r"C:\Games\MM3\work\ghidra_mm3\arm9_report.txt"
OUT = r"C:\Games\MM3\work\ghidra_mm3\arm9_ioregs.txt"

# Registers that matter for the current investigation.
WATCHED = {
    0x04000000: "DISPCNT",
    0x04000004: "DISPSTAT",
    0x04000006: "VCOUNT",
    0x04000050: "BLDCNT",
    0x04000052: "BLDALPHA",
    0x04000054: "BLDY",
    0x0400006C: "MASTER_BRIGHT",
    0x04000100: "TIMER0",
    0x04000104: "TIMER1",
    0x04000180: "IPCSYNC",
    0x04000184: "IPCFIFOCNT",
    0x04000188: "IPCFIFOSEND",
    0x04100000: "IPCFIFORECV",
    0x04000208: "IME",
    0x04000210: "IE",
    0x04000214: "IF",
    0x04000240: "VRAMCNT_A",
    0x04000280: "VRAMCNT_H",
    0x04000304: "POWCNT1",
    0x04000320: "DMA0SAD",
    0x04000358: "DISPCAPCNT",
    0x04001000: "DISPCNT_B",
    0x0400106C: "MASTER_BRIGHT_B",
}


def load_functions() -> tuple[list[int], list[int], list[str]]:
    entries: list[int] = []
    sizes: list[int] = []
    names: list[str] = []
    with open(REPORT, encoding="utf-8") as fh:
        for line in fh:
            line = line.strip()
            if not line or line.startswith("#") or line.startswith("imageBase"):
                continue
            parts = line.split()
            if len(parts) < 3:
                continue
            entries.append(int(parts[0], 16))
            sizes.append(int(parts[1]))
            names.append(parts[2])
    order = sorted(range(len(entries)), key=lambda i: entries[i])
    return ([entries[i] for i in order],
            [sizes[i] for i in order],
            [names[i] for i in order])


def owner(entries: list[int], names: list[str], addr: int) -> str:
    idx = bisect.bisect_right(entries, addr) - 1
    if idx < 0:
        return "?"
    return names[idx]


def is_arm_literal_pool(data: bytes, off: int) -> bool:
    """A literal-pool word is never inside an instruction we can decode as a branch."""
    # crude but useful: a value in the I/O page is almost certainly a pool constant
    return 0x04000000 <= struct.unpack_from("<I", data, off)[0] < 0x04010000


def main() -> int:
    data = open(IMAGE, "rb").read()
    entries, sizes, names = load_functions()
    print(f"loaded {len(entries)} functions from Ghidra report")

    found: dict[int, list[tuple[int, str]]] = {}
    for off in range(0, len(data) - 4, 2):
        val = struct.unpack_from("<I", data, off)[0]
        if 0x04000000 <= val < 0x04010000:
            va = BASE + off
            found.setdefault(val, []).append((va, owner(entries, names, va)))

    with open(OUT, "w", encoding="utf-8") as fh:
        fh.write("# NDS I/O literals in arm9.bin, attributed via Ghidra function table\n")
        fh.write(f"# image={IMAGE} base=0x{BASE:08X} size={len(data)}\n")
        fh.write(f"# distinct I/O constants: {len(found)}\n")
        for val in sorted(found):
            hits = found[val]
            label = WATCHED.get(val, "")
            fh.write(f"\n== 0x{val:08X} {label} : {len(hits)} refs ==\n")
            for va, fn in hits:
                fh.write(f"  0x{va:08X}  {fn}\n")

    print(f"wrote {OUT}")
    print(f"distinct I/O constants: {len(found)}")

    # Print the registers under investigation.
    print()
    for val, label in sorted(WATCHED.items()):
        hits = found.get(val)
        if hits:
            fns = sorted({f for _, f in hits})
            print(f"  0x{val:08X} {label:16s} {len(hits):3d} refs in {len(fns)} functions")
        else:
            print(f"  0x{val:08X} {label:16s}   0 refs")

    return 0


if __name__ == "__main__":
    sys.exit(main())
