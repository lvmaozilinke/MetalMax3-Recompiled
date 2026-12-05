"""Compare the lazy-init guard block between the original ROM and the port.

Port reading (60 s, MM3_LAZYINIT=1):
    guard 0x021959C4 = 0x022AB740   <-- NON-ZERO => FUN_02058268 skips VRAM init
    block 0x021959A8: +00=0 +04=0 +08=1 +0C=0 +10=0x06001600
                      +14=0x022AB860 +18=0x022AB8A0 +1C=0x022AB740
                      +20=0x021959E0 +24=0x0205A6AD

If the original ROM has 0 at the guard at the same point, the port is skipping an
initialization the real game performs.
"""

from __future__ import annotations

import sys

from controller import Session, halt_and_sample

BLOCK = 0x021959A8
GUARD = 0x021959C4


def main() -> int:
    with Session(port=3333) as c:
        h = halt_and_sample(c)
        print(f"# original ARM9 pc=0x{h.pc:08X} lr=0x{h.lr:08X}")

        try:
            g = int.from_bytes(c.read_memory(GUARD, 4), "little")
            print(f"\n  guard 0x{GUARD:08X} = 0x{g:08X}   "
                  f"({'SKIPS init (non-zero)' if g else 'runs init (zero)'})")
        except Exception as exc:  # noqa: BLE001
            print(f"  guard read failed: {type(exc).__name__}: {exc}")
            return 1

        print("\n  block 0x021959A8:")
        for off in range(0, 0x28, 4):
            v = int.from_bytes(c.read_memory(BLOCK + off, 4), "little")
            print(f"    +{off:02X} = 0x{v:08X}")

        # Is VRAM actually filled in the original? (sanity check)
        vram = c.read_memory(0x06000000, 0x20)
        nz = sum(1 for b in vram if b)
        print(f"\n  VRAM[0..0x20] = {vram.hex()}  nz={nz}")

        # Compare with the port's expectation.
        print("\n  port had guard = 0x022AB740 (non-zero).")
        print("  original guard = 0x%08X." % g)

    return 0


if __name__ == "__main__":
    sys.exit(main())
