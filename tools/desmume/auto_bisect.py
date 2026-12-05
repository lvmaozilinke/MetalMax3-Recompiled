"""Automated execution-breakpoint bisection for the VRAM fill window.

melonDS' stub does not implement watchpoints (verified), so the only reliable locator is
execution breakpoints. We have a bracket where VRAM is still zero and a later point where
it is populated:

    LO = 0x02008198   VRAM zero
    HI = 0x02009BF4   VRAM populated (address not reached; cpu ended at WFI)

But those are absolute addresses along one path, not a monotone range, so a plain binary
search over addresses does not work. Instead this script re-runs the boot for each
candidate breakpoint: hitting it and reading VRAM tells us whether that point is before or
after the fill.

Since each candidate needs a fresh emulator, the script takes a list of candidates and
prints a table. Run it, then choose the next midpoint from the output.
"""

from __future__ import annotations

import subprocess
import sys
import time

from controller import Session

VRAM = 0x06000000
MELONDS = r"C:\Games\MM3\melonDS.exe"
ROM = r"C:\Users\WETALWAX\Documents\重装机兵3优化\重装机兵3(汉化)联机对战修复版.nds"
WORKDIR = r"C:\Games\MM3"

# Candidates along the observed boot path between LO and the WFI loop.
CANDIDATES = [
    0x0200819C, 0x0200989C, 0x0200A328, 0x02002F80,
    0x0200314E, 0x02003BC8, 0x0200499C, 0x020049AC,
    0x02003470, 0x0200A876, 0x02003744, 0x02003750,
]


def restart_emulator() -> None:
    subprocess.run(["taskkill", "/F", "/IM", "melonDS.exe"],
                   capture_output=True, text=True)
    time.sleep(2.0)
    subprocess.Popen([MELONDS, ROM], cwd=WORKDIR,
                     stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    time.sleep(9.0)


def probe(addr: int) -> str:
    """Restart, break at addr, report VRAM state. Returns a one-line description."""
    restart_emulator()
    try:
        with Session(port=3333, timeout=8.0) as c:
            c.read_registers()
            reply = c.insert_breakpoint(addr)
            if reply != "OK":
                return f"0x{addr:08X}  bp-rejected({reply})"

            hit = True
            try:
                c.continue_(deadline_s=12.0)
            except Exception:  # noqa: BLE001
                hit = False

            regs = c.read_registers()
            vram = c.read_memory(VRAM, 0x10)
            populated = vram != b"\x00" * 0x10
            return (f"0x{addr:08X}  hit={hit}  pc=0x{regs['pc']:08X}  "
                    f"populated={populated}  vram={vram.hex()}")
    except Exception as exc:  # noqa: BLE001
        return f"0x{addr:08X}  error {type(exc).__name__}"


def main() -> int:
    if len(sys.argv) > 1:
        addrs = [int(x, 16) for x in sys.argv[1:]]
    else:
        addrs = CANDIDATES

    print("# execution-breakpoint probe (each candidate restarts the emulator)")
    print(f"# {len(addrs)} candidates\n")
    for addr in addrs:
        print(probe(addr))

    print("\n# done")
    return 0


if __name__ == "__main__":
    sys.exit(main())
