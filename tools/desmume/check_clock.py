"""Check whether `c` actually advances emulation, using VCOUNT as a probe.

Reading VCOUNT immediately after continue (before any halt) tells us if the core
is clocking. If VCOUNT never advances, the emulator is not running the guest while
the GDB session is open.
"""

from __future__ import annotations

import socket
import sys
import time

from gdb_client import GdbClient

VCOUNT = 0x04000006
DISPSTAT = 0x04000004


def main() -> int:
    c = GdbClient(port=3333, timeout=6.0)
    print("qSupported:", c.connect())

    # Halt first so the target is in a known state.
    c.interrupt()
    regs = c.read_registers()
    print(f"halted pc=0x{regs['pc']:08X} lr=0x{regs['lr']:08X} cpsr=0x{regs['cpsr']:08X}")

    v0 = int.from_bytes(c.read_memory(VCOUNT, 2), "little")
    print("VCOUNT before continue:", v0)

    # Send c but do not wait for a stop reply; poll VCOUNT from the socket side.
    print("\nsending 'c' (no wait), polling VCOUNT...")
    c._send_frame("c")

    samples = []
    t0 = time.time()
    for i in range(10):
        time.sleep(0.25)
        try:
            v = int.from_bytes(c.read_memory(VCOUNT, 2), "little")
        except Exception as exc:  # noqa: BLE001
            print(f"  poll {i}: read failed {type(exc).__name__}")
            break
        samples.append(v)
        print(f"  poll {i}: VCOUNT={v}  ({time.time() - t0:.2f}s)")

    print("\nVCOUNT samples:", samples)
    print("advanced:", len(set(samples)) > 1)
    c.close()
    return 0 if len(set(samples)) > 1 else 1


if __name__ == "__main__":
    sys.exit(main())
