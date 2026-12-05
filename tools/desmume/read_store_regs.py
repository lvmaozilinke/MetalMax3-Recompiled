"""Read the live register file at the exact instruction that writes VRAM.

From the previous run:
    BEFORE: pc=0x0200A51A  VRAM zero
    AFTER : pc=0x0200373C  VRAM = b000 b100 b200 ...

So execution passed through the 0x0200A51E..0x0200A522 store and then jumped to
0x0200373C. The store is `str r2,[r4,r1]` with r1 = r6*4 and r6 counting up to 0x80.

Rather than guessing r4 from the literal (0x021164A0, a cartridge-FIFO buffer), this
script halts at 0x0200A522 and reads the LIVE registers to see where the store targets.

Approach: set a breakpoint at 0x0200A522 and continue from startup.
"""

from __future__ import annotations

import sys

from controller import Session

STORE = 0x0200A522
VRAM = 0x06000000


def main() -> int:
    with Session(port=3333, timeout=10.0) as c:
        regs = c.read_registers()
        print(f"# startup pc=0x{regs['pc']:08X}")

        reply = c.insert_breakpoint(STORE)
        print(f"# breakpoint at 0x{STORE:08X} -> {reply}")
        if reply != "OK":
            return 1

        try:
            stop = c.continue_(deadline_s=20.0)
        except Exception as exc:  # noqa: BLE001
            print(f"# no hit: {type(exc).__name__}")
            return 1

        regs = c.read_registers()
        print(f"\n# HIT at 0x{STORE:08X}  stop={stop}")
        print(f"#   pc=0x{regs['pc']:08X} lr=0x{regs['lr']:08X} sp=0x{regs['sp']:08X}")
        for name in ("r0", "r1", "r2", "r3", "r4", "r5", "r6", "r7"):
            print(f"#   {name}=0x{regs[name]:08X}")

        # The store is str r2,[r4,r1]: effective address = r4 + r1
        ea = (regs["r4"] + regs["r1"]) & 0xFFFFFFFF
        print(f"\n#   store target = r4 + r1 = 0x{regs['r4']:08X} + 0x{regs['r1']:08X} = 0x{ea:08X}")
        print(f"#   value        = r2 = 0x{regs['r2']:08X}")
        if 0x06000000 <= ea < 0x07000000:
            print("#   -> THIS IS THE VRAM WRITER")
        else:
            print("#   -> NOT VRAM (the write goes elsewhere)")

        print(f"\n# VRAM[0..0x10] now = {c.read_memory(VRAM, 0x10).hex()}")

        try:
            c.remove_breakpoint(STORE)
        except Exception:  # noqa: BLE001
            pass

    return 0


if __name__ == "__main__":
    sys.exit(main())
