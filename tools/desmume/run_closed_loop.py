"""Prove the minimal loop end-to-end in one process.

attach -> halt (0x03) -> sample -> resume -> halt -> sample
Shows PC changing between halts, which proves we control execution.
"""

from __future__ import annotations

import sys

from controller import Session, halt_and_sample, resume_for


def show(tag: str, hit) -> None:
    print(f"  {tag}: pc=0x{hit.pc:08X} lr=0x{hit.lr:08X} sp=0x{hit.sp:08X} "
          f"cpsr=0x{hit.cpsr:08X}")


def main() -> int:
    with Session(port=3333) as c:
        print("=== attach + halt ===")
        h0 = halt_and_sample(c)
        show("halt#0", h0)

        print("\n=== resume 1.5s, then halt ===")
        resume_for(c, 1.5)
        h1 = halt_and_sample(c)
        show("halt#1", h1)

        print("\n=== resume 1.5s, then halt ===")
        resume_for(c, 1.5)
        h2 = halt_and_sample(c)
        show("halt#2", h2)

        moved = (h0.pc != h1.pc) or (h1.pc != h2.pc)
        print(f"\nPC changed across halts: {moved}")

        # Memory read on live RAM.
        mem = c.read_memory(0x02121880, 16)
        print(f"live RAM @0x02121880: {mem.hex()}")

    print("\nRESULT:", "PASS" if moved else "FAIL (target not executing)")
    return 0 if moved else 1


if __name__ == "__main__":
    sys.exit(main())
