"""Decisive test: does an open GDB session stop emulation?

Measure VCOUNT inside a session, close the session, wait, then re-open and measure
again. If VCOUNT advances only while disconnected, the session itself halts the
core (which means breakpoints must be the only way to observe progress).
"""

from __future__ import annotations

import sys
import time

from controller import Session
from gdb_client import GdbClient

VCOUNT = 0x04000006


def read_vcount(c: GdbClient) -> int:
    c.interrupt()
    return int.from_bytes(c.read_memory(VCOUNT, 2), "little")


def main() -> int:
    print("=== session 1: measure, keep open, re-measure ===")
    with Session(port=3333) as c:
        v1 = read_vcount(c)
        print(f"  VCOUNT at attach: {v1}")
        time.sleep(1.5)
        v2 = read_vcount(c)
        print(f"  VCOUNT after 1.5s with session open: {v2}  (moved={v1 != v2})")

    print("\n=== session closed: let the emulator run 2s ===")
    time.sleep(2.0)

    print("=== session 2: measure again ===")
    with Session(port=3333) as c:
        v3 = read_vcount(c)
        print(f"  VCOUNT after reconnect: {v3}")

    moved_while_open = v1 != v2
    moved_across_sessions = v2 != v3
    print(f"\n  moved while session open : {moved_while_open}")
    print(f"  moved across sessions    : {moved_across_sessions}")

    if not moved_while_open and moved_across_sessions:
        print("\nCONCLUSION: an open GDB session halts the core; breakpoints are required.")
        return 0
    print("\nCONCLUSION: inconclusive")
    return 1


if __name__ == "__main__":
    sys.exit(main())
