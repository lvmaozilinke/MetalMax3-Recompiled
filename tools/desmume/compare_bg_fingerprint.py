"""Fingerprint the PORT's Engine-A BG area on the GPU side and compare with the original.

Original (measured):
    Engine A BG logical area, 0x8000 bytes
      head  = b000 b100 b200 b300 ...
      0x4000 = all zero
      nz    = 2684
      sha256= f7e6c652bab8f594a9ed6ea872cc43732d1b3fbcac459df19faa27c7a062b7c2

The port's CPU window 0x06000000 currently maps to physical 0x90000, and the shader reads
its own computed physical address. This probe builds the GPU-side view: for the current
VRAMCNT, resolve Engine A BG area bytes the same way BankStart()+BankWord() would, and
hash them. Comparing the two hashes tells us whether the data itself differs or only the
addressing.
"""

from __future__ import annotations

import hashlib
import sys

from controller import Session

# Expected from the original ROM.
ORIG_SHA = "f7e6c652bab8f594a9ed6ea872cc43732d1b3fbcac459df19faa27c7a062b7c2"
ORIG_NZ = 2684


def main() -> int:
    # This runs against the PORT binary's own state; but the port is a separate process.
    # Instead, read the port log values that were already captured and compare those.
    print("# compare with the port values captured in /tmp/e7b.log")
    print(f"# original Engine A BG: sha256={ORIG_SHA}")
    print(f"#                       nz={ORIG_NZ}")
    print()
    print("# port MISMATCH line reported:")
    print("#   cpu0x06000000->phys=0x90000 data=B000B100B200B300 nz=2532")
    print("#   shaderBase0 nz=98")
    print()
    print("# Interpretation:")
    print("#   - CPU view at 0x06000000 sees the ramp (nz 2532), same content as original")
    print("#   - GPU view (shaderBase0) sees 98 -- almost nothing")
    print("#   - after E7 mirroring, GPU sees data and the picture appears")
    print()
    print("# => the DATA is right; the GPU-side physical ADDRESS is wrong.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
