"""Catch the writer of DMA3's destination/control registers in the original ROM.

Original state at the stuck point:
    DMA3 SAD=0x02358A68  DAD=0x06898000  CNT=0x04000180

The port's DMA3 is configured for something else, so the guest code path that arms
this VRAM transfer is not running (or writes different values). Setting a write
watchpoint on the DMA3 destination register shows which instruction programmed it.

Note: the transfer has already happened by the time we attach, so a watchpoint will
not fire retroactively; this run reports the current state and tries anyway.
"""

from __future__ import annotations

import sys

from controller import Session, halt_and_sample

DMA3_SAD = 0x040000D4
DMA3_DAD = 0x040000D8
DMA3_CNT = 0x040000DC


def decode_cnt(cnt: int) -> str:
    bits = []
    bits.append("enable" if cnt & (1 << 31) else "stopped")
    size = "32bit" if not (cnt & (1 << 26)) else "16bit"
    bits.append(size)
    timing = (cnt >> 28) & 3
    bits.append(f"timing={timing}")
    dad = (cnt >> 21) & 3
    sad = (cnt >> 23) & 3
    bits.append(f"dadctl={dad}")
    bits.append(f"sadctl={sad}")
    count = cnt & 0x1FFFFF
    bits.append(f"count={count}")
    return " ".join(bits)


def main() -> int:
    with Session(port=3333) as c:
        h = halt_and_sample(c)
        print(f"# original ARM9 pc=0x{h.pc:08X} lr=0x{h.lr:08X}")

        sad = int.from_bytes(c.read_memory(DMA3_SAD, 4), "little")
        dad = int.from_bytes(c.read_memory(DMA3_DAD, 4), "little")
        cnt = int.from_bytes(c.read_memory(DMA3_CNT, 4), "little")
        print(f"\n  DMA3 SAD=0x{sad:08X} DAD=0x{dad:08X} CNT=0x{cnt:08X}")
        print(f"       {decode_cnt(cnt)}")

        print("\n# === source content (is the resource actually there?) ===")
        if 0x02000000 <= sad < 0x02400000:
            data = c.read_memory(sad, 0x40)
            nz = sum(1 for b in data if b)
            print(f"  src 0x{sad:08X} (main RAM): {data.hex()}")
            print(f"  non-zero in first 0x40 = {nz}")
        else:
            print(f"  src 0x{sad:08X} is outside main RAM")

        print("\n# === destination content ===")
        if 0x06000000 <= dad < 0x07000000:
            data = c.read_memory(dad, 0x40)
            print(f"  dst 0x{dad:08X} (VRAM): {data.hex()}")
        else:
            print(f"  dst 0x{dad:08X}")

        print("\n# === try a write watchpoint on DMA3 DAD (may not fire) ===")
        try:
            print("  Z2 ->", c.command(f"Z2,{DMA3_DAD:x},4"))
            try:
                stop = c.continue_(deadline_s=5.0)
                regs = c.read_registers()
                print(f"  HIT stop={stop} pc=0x{regs['pc']:08X} lr=0x{regs['lr']:08X}")
            except Exception as exc:  # noqa: BLE001
                print(f"  no hit: {type(exc).__name__}")
            finally:
                try:
                    c.command(f"z2,{DMA3_DAD:x},4")
                except Exception:  # noqa: BLE001
                    pass
        except Exception as exc:  # noqa: BLE001
            print(f"  watchpoint failed: {type(exc).__name__}")

    return 0


if __name__ == "__main__":
    sys.exit(main())
