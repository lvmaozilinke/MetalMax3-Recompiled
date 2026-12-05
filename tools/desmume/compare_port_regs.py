"""Compare the ORIGINAL ROM's display registers against the recompiled port.

This is the decisive comparison: the port shows a pure-white frame because
BLDCNT=0x00B7 (BRIGHTEN incl. backdrop) and BLDY=0x0010. If the original ROM at the
same stuck point has the SAME values, the port is faithfully reproducing the guest
state and the white frame is not a port defect. If they differ, the port diverges.

Also attempts to wake the CPU by enabling VBlank IRQ in DISPSTAT (bit0), which is
currently 0 while IE.bit0 is 1.
"""

from __future__ import annotations

import sys

from controller import Session, halt_and_sample, resume_for

REGS = {
    "DISPCNT": 0x04000000,
    "DISPSTAT": 0x04000004,
    "VCOUNT": 0x04000006,
    "BG0CNT": 0x04000008,
    "BG1CNT": 0x0400000A,
    "BG2CNT": 0x0400000C,
    "BG3CNT": 0x0400000E,
    "WININ": 0x04000048,
    "WINOUT": 0x0400004A,
    "BLDCNT": 0x04000050,
    "BLDALPHA": 0x04000052,
    "BLDY": 0x04000054,
    "MASTER_BRIGHT": 0x0400006C,
    "DISP3DCNT": 0x04000060,
    "POWCNT1": 0x04000304,
    "IME": 0x04000208,
    "DISPCNT_B": 0x04001000,
    "MASTER_BRIGHT_B": 0x0400106C,
}

# Values observed in the recompiled port at 45 s (MM3_SCHED2PROBE=1 MM3_SCHEDEQ=1).
PORT = {
    "DISPCNT": 0x2F08,
    "DISP3DCNT": 0x0A99,
    "MASTER_BRIGHT": 0x0000,
    "BLDCNT": 0x00B7,
    "BLDALPHA": 0x0000,
    "BLDY": 0x0010,
    "BG0CNT": 0x0003,
    "BG1CNT": 0x0002,
    "BG2CNT": 0x0101,
    "BG3CNT": 0x0200,
    "WININ": 0x002F,
    "WINOUT": 0x002B,
}


def read16(c, addr: int) -> int:
    return int.from_bytes(c.read_memory(addr, 2), "little")


def read32(c, addr: int) -> int:
    return int.from_bytes(c.read_memory(addr, 4), "little")


def main() -> int:
    with Session(port=3333) as c:
        h = halt_and_sample(c)
        print(f"# ARM9 pc=0x{h.pc:08X} lr=0x{h.lr:08X} cpsr=0x{h.cpsr:08X}")

        print("\n# register        original   port(45s)  match")
        for name, addr in REGS.items():
            try:
                val = read16(c, addr)
            except Exception as exc:  # noqa: BLE001
                print(f"  {name:16s} read failed: {type(exc).__name__}")
                continue
            port = PORT.get(name)
            if port is None:
                print(f"  {name:16s} 0x{val:04X}      -         -")
            else:
                mark = "SAME" if val == port else "**DIFF**"
                print(f"  {name:16s} 0x{val:04X}    0x{port:04X}    {mark}")

        # IE / IF are 32-bit.
        ime = read16(c, 0x04000208)
        ie = read32(c, 0x04000210)
        iff = read32(c, 0x04000214)
        print(f"\n  IME=0x{ime:04X} IE=0x{ie:08X} IF=0x{iff:08X} IE&IF=0x{ie & iff:08X}")

        # Palette + VRAM: is there real pixel data?
        pal = c.read_memory(0x05000000, 32)
        print(f"\n  palette[0..15] = {pal.hex()}")
        vram = c.read_memory(0x06000000, 32)
        print(f"  VRAM[0x0000..]  = {vram.hex()}")
        nz = sum(1 for b in c.read_memory(0x06000000, 0x2000) if b)
        print(f"  VRAM non-zero bytes in first 0x2000 = {nz}")

        # --- decisive test: enable VBlank IRQ (DISPSTAT bit0) and see if CPU wakes ---
        print("\n# === wake test: set DISPSTAT.bit0 (VBlank IRQ enable) ===")
        disp = read16(c, 0x04000004)
        print(f"  DISPSTAT before = 0x{disp:04X}")
        c.write_memory(0x04000004, (disp | 0x1).to_bytes(2, "little"))
        disp2 = read16(c, 0x04000004)
        print(f"  DISPSTAT after  = 0x{disp2:04X}  (bit0={disp2 & 1})")

        pcs = []
        for i in range(3):
            resume_for(c, 0.5)
            h2 = halt_and_sample(c)
            pcs.append(h2.pc)
            iff2 = read32(c, 0x04000214)
            print(f"  wake#{i}: pc=0x{h2.pc:08X} lr=0x{h2.lr:08X} IF=0x{iff2:08X}")

        moved = len(set(pcs)) > 1 or pcs[0] != h.pc
        print(f"\n  PC changed after enabling VBlank IRQ: {moved}")
        print("  -> if True, the guest only spins because DISPSTAT.bit0 was 0")

    return 0


if __name__ == "__main__":
    sys.exit(main())
