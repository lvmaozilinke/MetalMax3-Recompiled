"""Catch the VRAM writer by halting at CPU startup.

melonDS supports `Gdb.ARM9.BreakOnStartup = true`, which halts the ARM9 before it
executes the first instruction. That lets us arm a write watchpoint on 0x06000000
*before* any boot code runs, so the very first VRAM write is caught with its PC.

Without this, the guest has already filled VRAM by the time a normal attach happens,
and a watchpoint never fires (the write is in the past).
"""

from __future__ import annotations

import sys
import time

from controller import Session

VRAM = 0x06000000


def main() -> int:
    with Session(port=3333, timeout=10.0) as c:
        regs = c.read_registers()
        print(f"# halted at startup: pc=0x{regs['pc']:08X} lr=0x{regs['lr']:08X}")
        print(f"# VRAM[0..0x10] = {c.read_memory(VRAM, 0x10).hex()}  (expect zero)")

        # Arm a write watchpoint on the start of the BG window.
        armed = []
        for kind, label in ((2, "write"), (3, "read"), (4, "access")):
            try:
                reply = c.command(f"Z{kind},{VRAM:x},4")
            except Exception as exc:  # noqa: BLE001
                print(f"  Z{kind} ({label}) -> exception {type(exc).__name__}")
                continue
            print(f"  Z{kind} ({label}) -> {reply}")
            if reply == "OK":
                armed.append(kind)

        if not armed:
            print("  no watchpoint accepted")
            return 1

        print("\n# === continuing; waiting for the first VRAM write ===")
        hits = 0
        t0 = time.time()
        while hits < 8 and time.time() - t0 < 60.0:
            try:
                stop = c.continue_(deadline_s=15.0)
            except Exception as exc:  # noqa: BLE001
                print(f"  no hit: {type(exc).__name__}")
                break

            hits += 1
            regs = c.read_registers()
            data = c.read_memory(VRAM, 0x10)
            print(f"  HIT#{hits} stop={stop} pc=0x{regs['pc']:08X} lr=0x{regs['lr']:08X} "
                  f"sp=0x{regs['sp']:08X} r0=0x{regs['r0']:08X} r1=0x{regs['r1']:08X} "
                  f"r2=0x{regs['r2']:08X}")
            print(f"         VRAM now = {data.hex()}")

            if hits >= 3 and data != b"\x00" * 0x10:
                print("  -> VRAM is now non-zero; writer captured")
                break

            # Re-arm on the next 4 bytes to gather more samples.
            try:
                for kind in armed:
                    c.command(f"z{kind},{VRAM:x},4")
                for kind in armed:
                    c.command(f"Z{kind},{VRAM + hits * 4:x},4")
            except Exception:  # noqa: BLE001
                pass

        # Cleanup.
        for kind in armed:
            for off in range(0, 0x40, 4):
                try:
                    c.command(f"z{kind},{VRAM + off:x},4")
                except Exception:  # noqa: BLE001
                    pass

        print(f"\n# total hits: {hits}")
        print(f"# final VRAM[0..0x40] = {c.read_memory(VRAM, 0x40).hex()}")

    return 0


if __name__ == "__main__":
    sys.exit(main())
