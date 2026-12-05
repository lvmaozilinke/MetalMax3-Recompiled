"""Compare ARM9 vs ARM7 halt state to find which core is blocking the other.

ARM9 is parked on WFI waiting for an IRQ whose IE&IF is empty, while ARM7 sits at
pc=0x00001158 (BIOS area) with r0=0x04000000. If ARM7 is also waiting, the two
cores are deadlocked on IPC and neither can produce the interrupt the other needs.
"""

from __future__ import annotations

import sys

from controller import Session
from gdb_client import GdbClient

DISPSTAT = 0x04000004
VCOUNT = 0x04000006
IE9 = 0x04000210
IF9 = 0x04000214
IME = 0x04000208


def dump_arm9() -> None:
    print("=== ARM9 (3333) ===")
    with Session(port=3333) as c:
        c.interrupt()
        r = c.read_registers()
        print(f"  pc=0x{r['pc']:08X} lr=0x{r['lr']:08X} sp=0x{r['sp']:08X} cpsr=0x{r['cpsr']:08X}")
        print("  r0..r3: " + " ".join(f"{r[n]:08X}" for n in ("r0", "r1", "r2", "r3")))
        disp = int.from_bytes(c.read_memory(DISPSTAT, 2), "little")
        vc = int.from_bytes(c.read_memory(VCOUNT, 2), "little")
        ime = int.from_bytes(c.read_memory(IME, 2), "little")
        ie = int.from_bytes(c.read_memory(IE9, 4), "little")
        iff = int.from_bytes(c.read_memory(IF9, 4), "little")
        print(f"  DISPSTAT=0x{disp:04X} VCOUNT={vc} IME={ime} IE=0x{ie:08X} IF=0x{iff:08X}")
        print(f"  IE&IF=0x{ie & iff:08X}")

        # IPCFIFO receive status: 0x04100000 (ARM9 -> ARM7 send), 0x04100010 (recv)
        ipc_send_cnt = int.from_bytes(c.read_memory(0x04000184, 2), "little")
        print(f"  IPCSYNC=0x{int.from_bytes(c.read_memory(0x04000180, 2), 'little'):04X} "
              f"IPCFIFOCNT=0x{ipc_send_cnt:04X}")


def dump_arm7() -> None:
    print("\n=== ARM7 (3334) ===")
    d = GdbClient(port=3334, timeout=8.0)
    try:
        d.connect()
        d.interrupt()
        r = d.read_registers()
        print(f"  pc=0x{r['pc']:08X} lr=0x{r['lr']:08X} sp=0x{r['sp']:08X} cpsr=0x{r['cpsr']:08X}")
        print("  r0..r3: " + " ".join(f"{r[n]:08X}" for n in ("r0", "r1", "r2", "r3")))
        # ARM7 has its own IRQ registers at 0x0380FFF8/0x0380FFF9 style; read IE/IF/IME
        ie7 = int.from_bytes(d.read_memory(0x0380FFF8, 4), "little") if False else None
        ime7 = int.from_bytes(d.read_memory(0x04000208, 2), "little")
        ie7v = int.from_bytes(d.read_memory(0x04000210, 4), "little")
        if7 = int.from_bytes(d.read_memory(0x04000214, 4), "little")
        print(f"  (ARM7 view) IME={ime7} IE=0x{ie7v:08X} IF=0x{if7:08X} IE&IF=0x{ie7v & if7:08X}")
        # ARM7 halted flag is not directly readable; report pc region.
        print(f"  pc region: {'BIOS' if r['pc'] < 0x02000000 else 'main RAM'}")
    finally:
        try:
            d.close()
        except Exception:  # noqa: BLE001
            pass


def main() -> int:
    dump_arm9()
    dumps = True
    try:
        dump_arm7()
    except Exception as exc:  # noqa: BLE001
        print(f"  ARM7 dump failed: {type(exc).__name__}: {exc}")
        dumps = False
    return 0 if dumps else 1


if __name__ == "__main__":
    sys.exit(main())
