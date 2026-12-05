"""Verify that melonDS' GDB stub actually honors Z2/Z3 watchpoints.

Evidence so far suggests watchpoints never fire:
    Z2,0x06000000,4 -> OK, then continue -> no hit, even though VRAM becomes non-zero.

Two explanations:
  (a) the stub accepts but does not implement watchpoints
  (b) the write happens inside a DMA (not a CPU access), so no CPU watchpoint can see it

This script distinguishes them by arming a watchpoint on a location the CPU definitely
writes (the cartridge ROM control register 0x040001A4, which boot code polls/writes) and
checking whether that one fires.
"""

from __future__ import annotations

import sys

from controller import Session

# 0x040001A4 is the cartridge ROM control register; boot code writes it.
CPU_WRITTEN = 0x040001A4
VRAM = 0x06000000


def try_watch(c, kind: int, addr: int, label: str, secs: float = 12.0) -> bool:
    try:
        reply = c.command(f"Z{kind},{addr:x},4")
    except Exception as exc:  # noqa: BLE001
        print(f"  {label}: Z{kind} exception {type(exc).__name__}")
        return False

    if reply != "OK":
        print(f"  {label}: Z{kind} rejected -> {reply}")
        return False

    try:
        stop = c.continue_(deadline_s=secs)
    except Exception as exc:  # noqa: BLE001
        print(f"  {label}: no hit within {secs}s ({type(exc).__name__})")
        try:
            c.command(f"z{kind},{addr:x},4")
        except Exception:  # noqa: BLE001
            pass
        return False

    regs = c.read_registers()
    print(f"  {label}: HIT stop={stop} pc=0x{regs['pc']:08X} lr=0x{regs['lr']:08X}")
    try:
        c.command(f"z{kind},{addr:x},4")
    except Exception:  # noqa: BLE001
        pass
    return True


def main() -> int:
    with Session(port=3333, timeout=10.0) as c:
        print(f"# startup pc=0x{c.read_registers()['pc']:08X}")
        print(f"# VRAM[0..0x10] = {c.read_memory(VRAM, 0x10).hex()}")

        print("\n# === control test: watchpoint on a CPU-written register ===")
        cpu_ok = try_watch(c, 2, CPU_WRITTEN, "write@0x040001A4")
        if not cpu_ok:
            print("  -> a CPU-written control register ALSO produced no hit")

        print("\n# === test watchpoint on VRAM ===")
        vram_ok = try_watch(c, 2, VRAM, "write@0x06000000")

        print("\n# === conclusions ===")
        if cpu_ok and not vram_ok:
            print("  watchpoints WORK, but the VRAM fill is not a CPU write -> DMA")
        elif not cpu_ok and not vram_ok:
            print("  watchpoints do NOT work in this stub -> need a different method")
        elif cpu_ok and vram_ok:
            print("  both fired; VRAM fill is a CPU write (order-dependent)")
        else:
            print("  inconclusive")

        print(f"\n# VRAM now = {c.read_memory(VRAM, 0x10).hex()}")

    return 0


if __name__ == "__main__":
    sys.exit(main())
