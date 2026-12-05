"""Locate the VRAM writer by bisecting with EXECUTION breakpoints.

melonDS' GDB stub accepts Z2/Z3 watchpoints but never fires them (verified: a watchpoint
on 0x040001A4, which boot code definitely writes, also produced no hit). So watchpoints
are unusable here and earlier "no hit" observations prove nothing.

Reliable method: execution breakpoints. We know VRAM is zero at pc=0x02008170 and was
already threaded through a long boot. Set execution breakpoints at a ladder of addresses
along the boot path and find the first one where VRAM is non-zero; that brackets the
writer.

The ladder is chosen from the observed pc progression:
    0x02000800 (entry) -> 0x02000998 -> 0x0200A510 -> 0x02003730 -> 0x02008170 -> ...
"""

from __future__ import annotations

import sys

from controller import Session

VRAM = 0x06000000

LADDER = [
    0x02000800, 0x02000998, 0x020009CC, 0x0200A510, 0x0200A51A,
    0x02003730, 0x0200373C, 0x02008170, 0x02008198, 0x02009BF4,
    0x02004994, 0x02003464, 0x02004CAC,
]


def main() -> int:
    with Session(port=3333, timeout=10.0) as c:
        print(f"# startup pc=0x{c.read_registers()['pc']:08X}")
        print(f"# VRAM[0..0x10] = {c.read_memory(VRAM, 0x10).hex()}")

        first_nonzero = None
        for addr in LADDER:
            reply = c.insert_breakpoint(addr)
            if reply != "OK":
                print(f"  0x{addr:08X}: breakpoint rejected ({reply})")
                continue

            hit = False
            for _ in range(3):
                try:
                    c.continue_(deadline_s=10.0)
                    hit = True
                    break
                except Exception:  # noqa: BLE001
                    # timeout: still running, keep waiting once more
                    continue

            regs = c.read_registers()
            vram = c.read_memory(VRAM, 0x10)
            nonzero = vram != b"\x00" * 0x10
            print(f"  0x{addr:08X}: hit={hit} pc=0x{regs['pc']:08X} "
                  f"vram={vram.hex()} nonzero={nonzero}")

            try:
                c.remove_breakpoint(addr)
            except Exception:  # noqa: BLE001
                pass

            if nonzero and first_nonzero is None:
                first_nonzero = addr
                print(f"  -> VRAM first non-zero at/ before 0x{addr:08X}")
                break

            if not hit:
                break

        print()
        if first_nonzero:
            print(f"# VRAM becomes populated by the time pc reaches 0x{first_nonzero:08X}")
        else:
            print("# no ladder point observed VRAM populated")

    return 0


if __name__ == "__main__":
    sys.exit(main())
