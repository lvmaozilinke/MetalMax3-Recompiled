#!/usr/bin/env python3
"""Decompress ARM9 overlays ov0..ov3 into mm3_for_recomp.nds and append overlay sections to mm3_arm9_with_ov.xmap."""
import struct
from capstone import Cs, CS_ARCH_ARM, CS_MODE_ARM, CS_MODE_THUMB
from capstone.arm import ARM_OP_IMM, ARM_OP_MEM, ARM_REG_PC

ROM_IN = r"c:\Games\MM3\work\clean_experiment\host\bin\Release\net10.0\data\mm3.nds"
ROM_OUT = r"c:\Games\MM3\work\clean_experiment\recomp\mm3_for_recomp.nds"
XMAP_IN = r"c:\Games\MM3\work\clean_experiment\recomp\mm3_arm9.xmap"
XMAP_OUT = r"c:\Games\MM3\work\clean_experiment\recomp\mm3_arm9_with_ov.xmap"


def blz_decompress(comp: bytes) -> bytes:
    header, decoded_len = struct.unpack_from("<II", comp, len(comp) - 8)
    comp_len = header & 0xFFFFFF
    extra = (header >> 24) & 0xFF
    prefix = len(comp) - comp_len
    out = bytearray(comp_len + decoded_len)
    read = len(comp) - extra
    write = len(out)
    while read > prefix:
        read -= 1
        flags = comp[read]
        for _ in range(8):
            if flags & 0x80:
                a = comp[read - 1]
                b = comp[read - 2]
                read -= 2
                dist = (((a << 8) | b) & 0xFFF) + 3
                length = (a >> 4) + 3
                for _ in range(length):
                    write -= 1
                    out[write] = out[write + dist]
            else:
                read -= 1
                write -= 1
                out[write] = comp[read]
            flags = (flags << 1) & 0xFF
            if read <= prefix:
                break
    assert write == 0, f"BLZ decompression failed: write={write}"
    return bytes(comp[:prefix]) + bytes(out)


def is_thumb_bl_pair(data: bytes, off: int) -> bool:
    if off + 4 > len(data):
        return False
    h1, h2 = struct.unpack_from("<HH", data, off)
    return (h1 & 0xF800) == 0xF000 and (h2 & 0xE800) == 0xE800


def analyze_ov0(ram: int, ram_sz: int, s_init: int, s_end: int, dec: bytes):
    """ov0 has .rodata and C++ ctor object tables mixed with code; build its exact entries."""
    funcs = [
        (0x022802E0, 0x4, True),
        (0x022802E4, 0x4, True),
    ]
    # Veneers + Thumb helpers from 0x022802E8..0x02280488
    off = 0x022802E8 - ram
    while off < 0x02280488 - ram:
        h0, h1 = struct.unpack_from("<HH", dec, off)
        if h0 == 0x4B00 and h1 == 0x4718:
            funcs.append((ram + off, 8, True))
            off += 8
        elif (h0 & 0xFF00) == 0xB500:
            # Find pop {..., pc} (0xBDxx) and skip trailing 4-byte aligned literal pool
            st = ram + off
            while off < 0x02280488 - ram:
                cur = struct.unpack_from("<H", dec, off)[0]
                off += 2
                if (cur & 0xFF00) == 0xBD00:
                    break
            # Advance to next veneer or push
            while off < 0x02280488 - ram:
                n0, n1 = struct.unpack_from("<HH", dec, off)
                if (n0 == 0x4B00 and n1 == 0x4718) or (n0 & 0xFF00) == 0xB500:
                    break
                off += 2
            funcs.append((st, (ram + off) - st, True))
        else:
            off += 2

    # 5 ARM sinit wrappers (12B each) + ARM core functions (0x02280F6C..0x02281238)
    funcs.extend([
        (0x02280990, 0xC, False),
        (0x02280F38, 0xC, False),
        (0x02280F6C, 0x28, False),
        (0x02280F94, 0x3C, False),
        (0x02280FD0, 0x268, False),
        (0x02281238, 0xC, False),
        (0x02281A48, 0xC, False),
        (0x02281F08, 0xC, False),
    ])
    funcs.sort(key=lambda x: x[0])
    return funcs


def analyze_code_overlay(oid: int, ram: int, ram_sz: int, s_init: int, s_end: int, dec: bytes):
    md_arm = Cs(CS_ARCH_ARM, CS_MODE_ARM)
    md_arm.detail = True
    md_thumb = Cs(CS_ARCH_ARM, CS_MODE_THUMB)
    md_thumb.detail = True

    end_addr = ram + ram_sz
    funcs: dict[int, bool] = {}

    def add_seed(addr: int, is_thumb: bool):
        addr &= ~1
        if not (ram <= addr < end_addr):
            return
        if not is_thumb and (addr & 3) != 0:
            return
        if is_thumb and (addr & 1) != 0:
            return
        if addr not in funcs:
            funcs[addr] = is_thumb

    if ram <= s_init < s_end <= end_addr:
        for p_off in range(s_init - ram, s_end - ram, 4):
            ptr = struct.unpack_from("<I", dec, p_off)[0]
            if ptr != 0:
                add_seed(ptr & ~1, (ptr & 1) != 0)

    # Scan Thumb push {..., lr} and ARM stmdb sp!, {..., lr}
    for off in range(0, len(dec) - 2, 2):
        h = struct.unpack_from("<H", dec, off)[0]
        if (h & 0xFF00) == 0xB500 and h != 0xB500:
            add_seed(ram + off, True)
    for off in range(0, len(dec) - 4, 4):
        w = struct.unpack_from("<I", dec, off)[0]
        if (w & 0xFFFF8000) == 0xE92D0000 and (w & 0x4000) != 0:
            add_seed(ram + off, False)

    # Walk code to find called leaf functions & literal pool addresses (excluding jump table cases)
    visited = set()
    lit_addrs = set()
    changed = True
    while changed:
        changed = False
        for start in sorted(list(funcs.keys())):
            if start in visited:
                continue
            visited.add(start)
            is_thumb = funcs[start]
            queue = [start]
            seen_pc = set()
            while queue:
                pc = queue.pop()
                if pc in seen_pc or not (start <= pc < end_addr):
                    continue
                off = pc - ram
                if is_thumb:
                    if is_thumb_bl_pair(dec, off):
                        insns = list(md_thumb.disasm(dec[off:off + 4], pc))
                    else:
                        h = struct.unpack_from("<H", dec, off)[0]
                        if (h & 0xF800) in (0xE800, 0xF000, 0xF800):
                            continue
                        insns = list(md_thumb.disasm(dec[off:off + 2], pc))
                else:
                    insns = list(md_arm.disasm(dec[off:off + 4], pc))

                if not insns:
                    continue
                insn = insns[0]
                seen_pc.add(pc)

                for op in insn.operands:
                    if op.type == ARM_OP_MEM and op.mem.base == ARM_REG_PC:
                        base_pc = (pc + 4) & ~3 if is_thumb else pc + 8
                        lit_addr = base_pc + op.mem.disp
                        if ram <= lit_addr <= end_addr - 4:
                            lit_addrs.add(lit_addr)

                mnem = insn.mnemonic
                if mnem in ("bl", "blx") and len(insn.operands) == 1 and insn.operands[0].type == ARM_OP_IMM:
                    tgt = insn.operands[0].imm & ~1
                    t_th = not is_thumb if mnem == "blx" else is_thumb
                    # Do NOT split mid-function subcalls in ov1 (0x02282074..0x0228207A inside 0x02281320)
                    if oid == 1 and 0x02282074 <= tgt <= 0x0228207A:
                        queue.append(pc + insn.size)
                        continue
                    if ram <= tgt < end_addr and tgt not in funcs:
                        add_seed(tgt, t_th)
                        changed = True
                    queue.append(pc + insn.size)
                elif mnem == "b" and len(insn.operands) == 1 and insn.operands[0].type == ARM_OP_IMM:
                    tgt = insn.operands[0].imm
                    if start <= tgt < end_addr and tgt not in funcs:
                        queue.append(tgt)
                elif mnem.startswith("b") and len(insn.operands) == 1 and insn.operands[0].type == ARM_OP_IMM:
                    tgt = insn.operands[0].imm
                    if start <= tgt < end_addr and tgt not in funcs:
                        queue.append(tgt)
                    queue.append(pc + insn.size)
                elif mnem == "bx":
                    continue
                elif mnem == "pop" and "pc" in insn.op_str:
                    continue
                elif mnem.startswith("ldm") and "pc" in insn.op_str:
                    continue
                elif mnem in ("mov", "ldr", "add", "sub") and insn.op_str.startswith("pc,"):
                    continue
                else:
                    queue.append(pc + insn.size)

    for la in lit_addrs:
        funcs.pop(la, None)
        funcs.pop(la + 2, None)

    # 入口/退出是两个无序言的 Thumb bx lr。ov2 的状态机用长跳转连接同一栈帧。
    if oid in (1, 2, 3) and dec[:8] == bytes.fromhex("7047000070470000"):
        funcs[ram] = funcs[ram + 4] = True
    if oid == 2 and ram == 0x022802E0 and dec[0x249c:0x24a6] == bytes.fromhex("6868062801dafe f730fc"):
        funcs.pop(0x02280FE6, None)
        funcs.pop(0x0228277C, None)

    starts = sorted(funcs.keys())
    entries = []
    for idx, st in enumerate(starts):
        nxt = starts[idx + 1] if idx + 1 < len(starts) else end_addr
        entries.append((st, nxt - st, funcs[st]))
    return entries


def main():
    rom = bytearray(open(ROM_IN, "rb").read())
    fat_off, fat_sz = struct.unpack_from("<II", rom, 0x48)
    ovt_off, ovt_sz = struct.unpack_from("<II", rom, 0x50)
    count = ovt_sz // 32
    assert count == 4

    ov_xmap_lines = []
    for oid in range(count):
        id_, ram, ram_sz, bss_sz, s_init, s_end, fid, flags = struct.unpack_from("<8I", rom, ovt_off + oid * 32)
        f_start, f_end = struct.unpack_from("<II", rom, fat_off + fid * 8)
        dec = blz_decompress(bytes(rom[f_start:f_end]))
        assert len(dec) == ram_sz

        while len(rom) % 4 != 0:
            rom.append(0)
        new_off = len(rom)
        rom.extend(dec)
        struct.pack_into("<II", rom, fat_off + fid * 8, new_off, new_off + ram_sz)

        if id_ == 0:
            entries = analyze_ov0(ram, ram_sz, s_init, s_end, dec)
        else:
            entries = analyze_code_overlay(id_, ram, ram_sz, s_init, s_end, dec)
        arm_n = sum(1 for _, _, th in entries if not th)
        th_n = sum(1 for _, _, th in entries if th)
        print(f"ov{id_}: rom=0x{new_off:X} ram=0x{ram:08X} size=0x{ram_sz:X} -> {len(entries)} funcs ({arm_n} ARM, {th_n} Thumb)")

        ov_xmap_lines.append("")
        ov_xmap_lines.append(f"# .ov{id_}")
        ov_xmap_lines.append(f"#>{id_:08X} SDK_OVERLAY.ov{id_}.ID (linker command file)")
        ov_xmap_lines.append(f"#>{ram:08X} SDK_OVERLAY.ov{id_}.START (linker command file)")
        ov_xmap_lines.append(f"#>{ram_sz:08X} SDK_OVERLAY.ov{id_}.SIZE (linker command file)")
        cur_thumb = None
        for st, sz, th in entries:
            if cur_thumb is None or cur_thumb != th:
                marker = "$t" if th else "$a"
                ov_xmap_lines.append(f"  {st:08X} 00000000 .text\t{marker}\t(ov{id_}.o)")
                cur_thumb = th
            ov_xmap_lines.append(f"  {st:08X} {sz:08X} .text\tOV{id_}_FUN_{st:08X}\t(ov{id_}.o)")

    open(ROM_OUT, "wb").write(rom)
    base_xmap = open(XMAP_IN, "r", encoding="utf-8").read().rstrip("\n")
    open(XMAP_OUT, "w", encoding="utf-8", newline="\n").write(base_xmap + "\n" + "\n".join(ov_xmap_lines) + "\n")
    print(f"Wrote {ROM_OUT} and {XMAP_OUT}")


if __name__ == "__main__":
    main()
