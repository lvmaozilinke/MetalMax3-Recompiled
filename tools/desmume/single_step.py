"""Single-step the WFI-parked core.

`GdbCheckB()` runs before the instruction under CPUExecuteMode::InterpreterGDB, so
stepping does not depend on the halted main loop that blocks GdbCheckC(). This is
the reliable way to observe execution while the guest sits on WFI.
"""

from __future__ import annotations

import sys

from controller import Session


def main() -> int:
    with Session(port=3333) as c:
        c.interrupt()
        r = c.read_registers()
        print(f"start: pc=0x{r['pc']:08X} lr=0x{r['lr']:08X} cpsr=0x{r['cpsr']:08X}")

        print("\n=== single-stepping 12 instructions ===")
        seen = []
        for i in range(12):
            try:
                stop = c.step(deadline_s=5.0)
            except Exception as exc:  # noqa: BLE001
                print(f"  step {i}: FAILED {type(exc).__name__}")
                break
            r = c.read_registers()
            seen.append(r["pc"])
            print(f"  step {i:2d}: stop={stop} pc=0x{r['pc']:08X} "
                  f"lr=0x{r['lr']:08X} r0=0x{r['r0']:08X} cpsr=0x{r['cpsr']:08X}")

        print(f"\ndistinct PCs: {len(set(seen))} -> {[hex(p) for p in seen]}")
        ok = len(set(seen)) > 1
        print("\nRESULT:", "PASS (single-step advances PC)" if ok else "FAIL")
        return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
