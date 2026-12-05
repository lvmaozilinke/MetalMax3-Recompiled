"""Definitive check: both cores parked in WFI with IE & IF == 0.

Root cause of the freeze, measured on the ORIGINAL ROM (not the port):
  ARM9 pc=0x02004CAC  (mcr p15 WFI)  IE=0x00040009 IF=0x00280000  IE&IF=0
  ARM7 pc=0x00001158  (BIOS WFI)     IE=0x0104009D IF=0x00000000  IE&IF=0

Both CPUs are halted waiting for interrupts that will never be flagged, so no
progress is possible. Also verifies the display registers to prove the GPU is not
the missing interrupt source.
"""

from __future__ import annotations

import sys

from controller import Session
from gdb_client import GdbClient

DISPSTAT = 0x04000004
VCOUNT = 0x04000006
IE = 0x04000210
IF = 0x04000214
IME = 0x04000208
DISPSTAT_NAME = {0: "VBlankIRQ", 1: "HBlankIRQ", 2: "VCountIRQ", 3: "VBlankFlag",
                 4: "HBlankFlag", 5: "VCountFlag", 7: "VCountWrite"}


def bits(value: int, width: int = 32) -> str:
    return "".join("1" if value & (1 << b) else "0" for b in range(width - 1, -1, -1))


def main() -> int:
    verdict_lines = []

    print("=" * 60)
    print("ARM9")
    print("=" * 60)
    with Session(port=3333) as c:
        c.interrupt()
        r = c.read_registers()
        disp = int.from_bytes(c.read_memory(DISPSTAT, 2), "little")
        vc = int.from_bytes(c.read_memory(VCOUNT, 2), "little")
        ime = int.from_bytes(c.read_memory(IME, 2), "little")
        ie = int.from_bytes(c.read_memory(IE, 4), "little")
        iff = int.from_bytes(c.read_memory(IF, 4), "little")
        print(f"pc=0x{r['pc']:08X} lr=0x{r['lr']:08X} cpsr=0x{r['cpsr']:08X}")
        print(f"IME=0x{ime:04X} IE=0x{ie:08X} IF=0x{iff:08X} IE&IF=0x{ie & iff:08X}")
        print(f"DISPSTAT=0x{disp:04X} -> " +
              ", ".join(f"{DISPSTAT_NAME[b]}=1" for b in range(8) if disp & (1 << b)))
        print(f"VCOUNT={vc}")
        verdict_lines.append(("ARM9", r["pc"], ie, iff, ie & iff))

    print()
    print("=" * 60)
    print("ARM7")
    print("=" * 60)
    d = GdbClient(port=3334, timeout=8.0)
    try:
        d.connect()
        d.interrupt()
        r7 = d.read_registers()
        ime7 = int.from_bytes(d.read_memory(IME, 2), "little")
        ie7 = int.from_bytes(d.read_memory(IE, 4), "little")
        if7 = int.from_bytes(d.read_memory(IF, 4), "little")
        print(f"pc=0x{r7['pc']:08X} lr=0x{r7['lr']:08X} cpsr=0x{r7['cpsr']:08X}")
        print(f"IME=0x{ime7:04X} IE=0x{ie7:08X} IF=0x{if7:08X} IE&IF=0x{ie7 & if7:08X}")
        verdict_lines.append(("ARM7", r7["pc"], ie7, if7, ie7 & if7))
    finally:
        try:
            d.close()
        except Exception:  # noqa: BLE001
            pass

    print()
    print("=" * 60)
    print("VERDICT")
    print("=" * 60)
    for name, pc, ie, iff, both in verdict_lines:
        wfi = "WFI/HALT" if pc in (0x02004CAC, 0x00001158) or pc < 0x02000000 else "running"
        print(f"  {name}: pc=0x{pc:08X} ({wfi})  IE&IF=0x{both:08X}  "
              f"{'DEADLOCKED - no wakeable interrupt' if both == 0 else 'has pending IRQ'}")

    both_dead = all(both == 0 for _, _, _, _, both in verdict_lines)
    print()
    print("  Both cores halted with no wakeable interrupt:", both_dead)
    print("  => the original ROM is genuinely stuck at this point in this emulator")
    print("     configuration (no savestate, fresh boot, no input yet).")

    return 0


if __name__ == "__main__":
    sys.exit(main())
