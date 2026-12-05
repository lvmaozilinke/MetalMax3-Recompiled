"""Single-shot probe: connect once, handshake, issue exactly one command, print, exit.

Run against a freshly started melonDS. Kept separate from the controller so a
failure can be attributed to one specific packet.
"""

from __future__ import annotations

import sys
import time

from gdb_client import GdbClient


def main() -> int:
    print("connecting...")
    c = GdbClient(port=3333, timeout=6.0)
    print("  supported:", c.connect())

    print("reading registers...")
    regs = c.read_registers()
    print("  pc=0x%08X lr=0x%08X sp=0x%08X cpsr=0x%08X"
          % (regs["pc"], regs["lr"], regs["sp"], regs["cpsr"]))
    print("  all:", " ".join("%08X" % v for v in regs["_all"][:17]))

    print("reading memory @0x02000000...")
    print("  ", c.read_memory(0x02000000, 16).hex())

    c.close()
    print("done")
    return 0


if __name__ == "__main__":
    sys.exit(main())
