"""Check whether VRAMCNT_H=0x82 is transient in the original ROM.

Port final state : VRAMCNT_H = 0x82 (enabled, MST=2)
Original final   : VRAMCNT_H = 0x03 (disabled)

If the original also goes through 0x82 during boot and later writes 0x03 while the port
never does, the missing 0x03 write is the bug. This reads the byte repeatedly and also
inspects what MST-2 on bank H implies for the page table.

Note the port's page mapping is already wrong (0x06000000 -> phys 0x90000), so this
also checks whether forcing 0x03 *and* re-running MapPages would fix it.
"""

from __future__ import annotations

import sys

from controller import Session, halt_and_sample

VRAMCNT_H = 0x04000247
VRAMCNT_I = 0x04000248


def main() -> int:
    with Session(port=3333) as c:
        h = halt_and_sample(c)
        print(f"# original ARM9 pc=0x{h.pc:08X} lr=0x{h.lr:08X}")

        print("\n# === VRAMCNT bytes ===")
        for i in range(9):
            v = c.read_memory(0x04000240 + i, 1)[0]
            print(f"  VRAMCNT_{chr(ord('A') + i)} = 0x{v:02X}")

        print("\n# === VRAM content by physical offset (via CPU windows) ===")
        # The CPU window 0x06000000 maps according to VRAMCNT; read several areas.
        for area, addr in (("A BG", 0x06000000), ("A BG+0x20000", 0x06020000),
                           ("A OBJ", 0x06400000), ("B BG", 0x06200000),
                           ("LCD", 0x06800000)):
            try:
                data = c.read_memory(addr, 0x10)
                print(f"  {area:14s} 0x{addr:08X}: {data.hex()}")
            except Exception as exc:  # noqa: BLE001
                print(f"  {area:14s} 0x{addr:08X}: {type(exc).__name__}")

        print("\n# === does 0x06000000 hold the ramp in the ORIGINAL? ===")
        data = c.read_memory(0x06000000, 0x20)
        print(f"  0x06000000: {data.hex()}")
        words = [int.from_bytes(data[i:i + 2], "little") for i in range(0, 0x20, 2)]
        print(f"  deltas: {[words[i + 1] - words[i] for i in range(len(words) - 1)]}")

    return 0


if __name__ == "__main__":
    sys.exit(main())
