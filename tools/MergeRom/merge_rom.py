#!/usr/bin/env python3
"""
Merge Metal Max 3 multiplayer-fixed base ROM with 1.5.4 single-player enhancements
by relocating 1.5.4's conflicting code/data into Extended RAM (0x01F00000..0x01F40000)
while preserving the base ROM's multiplayer code (0x0200ABE0..0x0200B000),
main arena (0x02284380..0x02296B40), and link-compatible FAT files (90, 145).
"""

import argparse
import os
import struct
import zlib


def crc16_nds(data: bytes) -> int:
    crc = 0xFFFF
    for b in data:
        crc ^= b
        for _ in range(8):
            if crc & 1:
                crc = (crc >> 1) ^ 0xA001
            else:
                crc >>= 1
    return crc & 0xFFFF


def blz_decompress(data: bytes) -> bytes:
    header, decoded_len = struct.unpack_from("<Ii", data, len(data) - 8)
    comp_len = header & 0x00FFFFFF
    extra = (header >> 24) & 0xFF
    prefix = len(data) - comp_len
    res = bytearray(prefix + comp_len + decoded_len)
    res[:prefix] = data[:prefix]
    read = len(data) - extra
    write = len(res)
    while read > prefix:
        read -= 1
        flags = data[read]
        for _ in range(8):
            if flags & 0x80:
                read -= 1
                a = data[read]
                read -= 1
                b = data[read]
                dist = (((a << 8) | b) & 0xFFF) + 3
                length = (a >> 4) + 3
                for _ in range(length):
                    write -= 1
                    res[write] = res[write + dist]
            else:
                read -= 1
                write -= 1
                res[write] = data[read]
            flags = (flags << 1) & 0xFF
            if read <= prefix:
                break
    assert write == prefix, f"BLZ decompression failed (write={write}, prefix={prefix})"
    return bytes(res)


def load_arm9_decompressed(rom: bytes) -> tuple[bytes, int]:
    off, _entry, ram, sz = struct.unpack_from("<IIII", rom, 0x20)
    raw = rom[off : off + sz]
    idx = raw.find(b"\x21\x06\xc0\xde")
    assert idx >= 0, "NitroSDK magic not found in ARM9"
    comp_end = struct.unpack_from("<I", raw, idx - 8)[0]
    if comp_end != 0:
        return blz_decompress(raw), ram
    return raw, ram


def decode_thumb_bl(h1: int, h2: int, pc: int) -> tuple[int, bool] | None:
    if (h1 & 0xF800) == 0xF000 and (h2 & 0xE800) == 0xE800:
        s_imm = ((h1 & 0x7FF) << 11) | (h2 & 0x7FF)
        if s_imm & 0x200000:
            s_imm -= 0x400000
        is_bl = (h2 & 0x1000) != 0
        tgt = (pc + 4 + (s_imm << 1)) & 0xFFFFFFFF
        if not is_bl:
            tgt &= ~3
        return tgt, is_bl
    return None


def encode_thumb_bl(pc: int, target: int, is_bl: bool) -> tuple[int, int]:
    if not is_bl:
        # BLX target must be 4-byte aligned, pc+4 aligned down to 4
        delta = (target - ((pc + 4) & ~3)) >> 1
    else:
        delta = (target - (pc + 4)) >> 1
    assert -0x400000 <= delta < 0x400000, f"Thumb BL out of range: 0x{pc:08X} -> 0x{target:08X}"
    h1 = 0xF000 | ((delta >> 11) & 0x7FF)
    h2 = (0xF800 if is_bl else 0xE800) | (delta & 0x7FF)
    return h1, h2


MOD154_OLD = 0x02284380
MOD154_SIZE = 0x127C0
MOD154_NEW = 0x01F00000

MOD8DIR_OLD = 0x0200ABE0
MOD8DIR_SIZE = 0x0420  # 0x0200ABE0..0x0200B000
MOD8DIR_NEW = 0x01F20000


def map_addr(addr: int) -> int:
    t = addr & ~1
    lsb = addr & 1
    if MOD154_OLD <= t < MOD154_OLD + MOD154_SIZE:
        return MOD154_NEW + (t - MOD154_OLD) | lsb
    if MOD8DIR_OLD <= t < MOD8DIR_OLD + MOD8DIR_SIZE:
        return MOD8DIR_NEW + (t - MOD8DIR_OLD) | lsb
    return addr


def relocate_code_block(
    buf: bytearray,
    old_base: int,
    new_base: int,
    code_ranges: list[tuple[int, int]],
    ptr_ranges: list[tuple[int, int]],
) -> None:
    # 1. Relocate Thumb BL/BLX in code ranges
    for r0, r1 in code_ranges:
        off = r0 - old_base
        end = r1 - old_base
        i = off
        while i + 4 <= end:
            h1, h2 = struct.unpack_from("<HH", buf, i)
            dec = decode_thumb_bl(h1, h2, old_base + i)
            if dec is not None:
                orig_tgt, is_bl = dec
                # If target is inside the same moved block, relative offset is unchanged
                if not (old_base <= orig_tgt < old_base + len(buf)):
                    new_tgt = map_addr(orig_tgt)
                    nh1, nh2 = encode_thumb_bl(new_base + i, new_tgt, is_bl)
                    struct.pack_into("<HH", buf, i, nh1, nh2)
                    i += 4
                    continue
                else:
                    i += 4
                    continue
            i += 2

    # 2. Relocate 32-bit aligned pointers in ptr_ranges
    for r0, r1 in ptr_ranges:
        for va in range((r0 + 3) & ~3, r1 - 3, 4):
            i = va - old_base
            w = struct.unpack_from("<I", buf, i)[0]
            nw = map_addr(w)
            if nw != w:
                struct.pack_into("<I", buf, i, nw)


def merge_roms(base_path: str, patch_path: str, out_rom_path: str, base_xmap_path: str, out_xmap_path: str) -> None:
    with open(base_path, "rb") as f:
        rom_base = bytearray(f.read())
    with open(patch_path, "rb") as f:
        rom_154 = bytearray(f.read())

    a9_base, ram_base = load_arm9_decompressed(rom_base)
    a9_154, _ = load_arm9_decompressed(rom_154)
    assert ram_base == 0x02000000

    static_len = 0x1139C0
    main_buf = bytearray(a9_base[:static_len])

    # Identify diff ranges in main outside module_params (0x02000B88..0x02000BA0),
    # MainArenaLo (0x02003E6C..0x02003E70), and 0x0200ABE0..0x0200B000.
    i = 0
    hook_ranges = []
    while i < static_len:
        va = 0x02000000 + i
        if (0x02000B88 <= va < 0x02000BA0) or (0x02003E6C <= va < 0x02003E70) or (0x0200ABE0 <= va < 0x0200B000):
            i += 1
            continue
        if a9_base[i] != a9_154[i]:
            st = i
            while i < static_len and a9_base[i] != a9_154[i]:
                va2 = 0x02000000 + i
                if (0x02000B88 <= va2 < 0x02000BA0) or (0x02003E6C <= va2 < 0x02003E70) or (0x0200ABE0 <= va2 < 0x0200B000):
                    break
                i += 1
            hook_ranges.append((st, i))
        else:
            i += 1

    # Copy hook bytes from 1.5.4 into main_buf, then relocate any BL/PTRs pointing to mod154 or mod8dir
    for st, en in hook_ranges:
        main_buf[st:en] = a9_154[st:en]

    for st, en in hook_ranges:
        # Check aligned 32-bit pointers overlapping [st, en)
        w_start = (st // 4) * 4
        w_end = ((en + 3) // 4) * 4
        for off in range(w_start, min(w_end, static_len - 3), 4):
            w = struct.unpack_from("<I", main_buf, off)[0]
            nw = map_addr(w)
            if nw != w:
                struct.pack_into("<I", main_buf, off, nw)

        # Check Thumb BL/BLX overlapping [st, en)
        b_start = max(0, (st - 2) & ~1)
        b_end = min(static_len - 4, en)
        off = b_start
        while off <= b_end:
            h1, h2 = struct.unpack_from("<HH", main_buf, off)
            dec = decode_thumb_bl(h1, h2, 0x02000000 + off)
            if dec is not None:
                tgt, is_bl = dec
                ntgt = map_addr(tgt)
                if ntgt != tgt:
                    nh1, nh2 = encode_thumb_bl(0x02000000 + off, ntgt, is_bl)
                    struct.pack_into("<HH", main_buf, off, nh1, nh2)
                    off += 4
                    continue
            off += 2

    # ITCM from 1.5.4 (0x4A34 bytes) and DTCM from base (0x60 bytes)
    itcm_buf = bytearray(a9_154[0x1139C0 : 0x1139C0 + 0x4A34])
    dtcm_buf = bytearray(a9_base[0x1139C0 + 0x45A0 : 0x1139C0 + 0x45A0 + 0x60])

    # Relocate ITCM ext pointers/BLs if any
    relocate_code_block(
        itcm_buf,
        0x01FF8000,
        0x01FF8000,
        [(0x01FFC5A0, 0x01FFCA34)],
        [(0x01FFC5A0, 0x01FFCA34)],
    )

    # Relocate .mod154 (0x02284380..0x02296B40 -> 0x01F00000..0x01F127C0)
    mod154_off_in_154 = 0x1139C0 + 0x4A34 + 0x60
    mod154_buf = bytearray(a9_154[mod154_off_in_154 : mod154_off_in_154 + MOD154_SIZE])
    relocate_code_block(
        mod154_buf,
        MOD154_OLD,
        MOD154_NEW,
        [(0x02284380, 0x0228D000), (0x02295290, 0x02296B40)],
        [(0x02284380, 0x02296B40)],
    )

    # Relocate .mod8dir (0x0200ABE0..0x0200B000 -> 0x01F20000..0x01F20420)
    mod8dir_buf = bytearray(a9_154[0x0000ABE0 : 0x0000B000])
    relocate_code_block(
        mod8dir_buf,
        MOD8DIR_OLD,
        MOD8DIR_NEW,
        [(0x0200ABE0, 0x0200B000)],
        [(0x0200ABE0, 0x0200B000)],
    )

    # Assemble uncompressed ARM9 + 4-entry autoload_list
    autoload_start = 0x02000000 + len(main_buf)
    arm9_out = bytearray(main_buf)
    arm9_out.extend(itcm_buf)
    arm9_out.extend(dtcm_buf)
    arm9_out.extend(mod154_buf)
    arm9_out.extend(mod8dir_buf)
    while len(arm9_out) % 4 != 0:
        arm9_out.append(0)

    autoload_list_va = 0x02000000 + len(arm9_out)
    autoload_entries = [
        (0x01FF8000, len(itcm_buf), 0),
        (0x027E0000, len(dtcm_buf), 0x20),
        (MOD154_NEW, len(mod154_buf), 0),
        (MOD8DIR_NEW, len(mod8dir_buf), 0),
    ]
    for load_va, sz, bss in autoload_entries:
        arm9_out.extend(struct.pack("<III", load_va, sz, bss))
    autoload_list_end_va = 0x02000000 + len(arm9_out)

    # Update module_params in arm9_out
    mp_idx = arm9_out.find(b"\x21\x06\xc0\xde")
    assert mp_idx >= 0
    struct.pack_into("<III", arm9_out, mp_idx - 0x1C, autoload_list_va, autoload_list_end_va, autoload_start)
    struct.pack_into("<I", arm9_out, mp_idx - 8, 0)  # comp_static_end = 0 (uncompressed)

    # Rebuild NDS ROM from base header, ARM7, OVT9, OV0..3, FNT(1.5.4), FAT(merged)
    arm7_off, arm7_entry, arm7_ram, arm7_size = struct.unpack_from("<IIII", rom_base, 0x30)
    arm7_bin = rom_base[arm7_off : arm7_off + arm7_size]

    ovt9_off, ovt9_size = struct.unpack_from("<II", rom_base, 0x50)
    ovt9_bin = rom_base[ovt9_off : ovt9_off + ovt9_size]

    fnt_off_154, fnt_size_154 = struct.unpack_from("<II", rom_154, 0x40)
    fnt_bin = rom_154[fnt_off_154 : fnt_off_154 + fnt_size_154]

    fat_off_base, fat_size_base = struct.unpack_from("<II", rom_base, 0x48)
    fat_off_154, fat_size_154 = struct.unpack_from("<II", rom_154, 0x48)
    n_base = fat_size_base // 8
    n_154 = fat_size_154 // 8

    files = []
    for fid in range(n_154):
        # Keep link-compatible 90 & 145 and original files from base; take 7, 9, 77 and 183+ from 1.5.4
        if fid < n_base and fid not in (7, 9, 77):
            s, e = struct.unpack_from("<II", rom_base, fat_off_base + fid * 8)
            files.append(bytes(rom_base[s:e]))
        else:
            s, e = struct.unpack_from("<II", rom_154, fat_off_154 + fid * 8)
            files.append(bytes(rom_154[s:e]))

    # Layout new NDS ROM
    out = bytearray(rom_base[:0x4000])  # keep 0x4000-byte header + secure area

    def align4(b: bytearray, align: int = 0x200) -> int:
        while len(b) % align != 0:
            b.append(0xFF)
        return len(b)

    new_arm9_off = align4(out, 0x200)
    out.extend(arm9_out)

    new_ovt9_off = align4(out, 0x200)
    out.extend(ovt9_bin)

    new_arm7_off = align4(out, 0x200)
    out.extend(arm7_bin)

    new_fnt_off = align4(out, 0x200)
    out.extend(fnt_bin)

    new_fat_off = align4(out, 0x200)
    new_fat_size = len(files) * 8
    out.extend(b"\x00" * new_fat_size)

    for fid, fdata in enumerate(files):
        fs = align4(out, 0x200)
        out.extend(fdata)
        fe = len(out)
        struct.pack_into("<II", out, new_fat_off + fid * 8, fs, fe)

    align4(out, 4)
    # Update NDS header fields
    struct.pack_into("<I", out, 0x20, new_arm9_off)
    struct.pack_into("<I", out, 0x2C, len(arm9_out))
    struct.pack_into("<I", out, 0x30, new_arm7_off)
    struct.pack_into("<I", out, 0x3C, len(arm7_bin))
    struct.pack_into("<II", out, 0x40, new_fnt_off, len(fnt_bin))
    struct.pack_into("<II", out, 0x48, new_fat_off, new_fat_size)
    struct.pack_into("<II", out, 0x50, new_ovt9_off, len(ovt9_bin))
    struct.pack_into("<I", out, 0x80, len(out))
    struct.pack_into("<H", out, 0x15E, crc16_nds(out[:0x15E]))

    os.makedirs(os.path.dirname(os.path.abspath(out_rom_path)), exist_ok=True)
    with open(out_rom_path, "wb") as f:
        f.write(out)

    # Generate merged xmap from base xmap (keeping ALL base 0200ABE0..0200AFF4 symbols!)
    with open(base_xmap_path, "r", encoding="utf-8") as f:
        xmap = f.read()

    xmap = xmap.replace("#>00117FD8 SDK_STATIC_SIZE", f"#>00{len(arm9_out):06X} SDK_STATIC_SIZE")
    xmap = xmap.replace("#>02117FC0 SDK_AUTOLOAD_LIST", f"#>{autoload_list_va:08X} SDK_AUTOLOAD_LIST")
    xmap = xmap.replace("#>02117FD8 SDK_AUTOLOAD_LIST_END", f"#>{autoload_list_end_va:08X} SDK_AUTOLOAD_LIST_END")
    xmap = xmap.replace("#>01FFC5A0 SDK_AUTOLOAD.ITCM.END", "#>01FFCA34 SDK_AUTOLOAD.ITCM.END")
    xmap = xmap.replace("#>000045A0 SDK_AUTOLOAD.ITCM.SIZE", "#>00004A34 SDK_AUTOLOAD.ITCM.SIZE")
    xmap = xmap.replace(
        "  020FC19A 00000140 .text\tFUN_020FC19A\t(main.o)",
        "  020F91C0 00000058 .text\tFUN_020F91C0\t(main.o)\n  020FC19A 00000140 .text\tFUN_020FC19A\t(main.o)",
    )
    xmap = xmap.replace(
        "  01FFB894 00000CF8 .itcm\tFUN_01FFB894\t(itcm.o)",
        "  01FFB894 00000CF8 .itcm\tFUN_01FFB894\t(itcm.o)\n"
        "  01FFC804 00000000 .itcm\t$t\t(itcm.o)\n"
        "  01FFC804 00000060 .itcm\tFUN_01FFC804\t(itcm.o)\n"
        "  01FFC864 00000098 .itcm\tFUN_01FFC864\t(itcm.o)",
    )

    # Build .mod154 section entries (at 0x01F00000)
    mod154_funcs = {}
    for a in (0x02285410, 0x022865E0, 0x02286600, 0x0228AE40, 0x0228AEC0, 0x0228B3C0, 0x0228B400, 0x0228B7C0, 0x0228B940, 0x0228BA40, 0x0228CF6E, 0x02295290, 0x02296868):
        mod154_funcs[map_addr(a)] = "t"
    mod154_funcs[map_addr(0x02286620)] = "a"
    for r0, r1 in [(0x02284380, 0x0228D000), (0x02295290, 0x02296B40)]:
        for addr in range(r0, r1, 2):
            if addr == 0x02289014:
                continue
            idx_m = addr - MOD154_OLD
            h = struct.unpack_from("<H", mod154_buf, idx_m)[0]
            if (h & 0xFF00) == 0xB500:
                if idx_m % 4 == 0 and struct.unpack_from("<H", mod154_buf, idx_m + 2)[0] in (0x0228, 0x01F0):
                    continue
                if idx_m >= 2 and (struct.unpack_from("<H", mod154_buf, idx_m - 2)[0] & 0xF800) == 0xF000:
                    continue
                mod154_funcs.setdefault(map_addr(addr), "t")

    extra_sections = [
        "",
        "# .mod154",
        f"#>{MOD154_NEW:08X} SDK_AUTOLOAD.mod154.START (linker command file)",
        f"#>{MOD154_NEW + MOD154_SIZE:08X} SDK_AUTOLOAD.mod154.END (linker command file)",
        f"#>{MOD154_SIZE:08X} SDK_AUTOLOAD.mod154.SIZE (linker command file)",
    ]
    addrs = sorted(mod154_funcs)
    cur_mode = None
    for idx_a, a in enumerate(addrs):
        m = mod154_funcs[a]
        if m != cur_mode:
            extra_sections.append(f"  {a:08X} 00000000 .text\t${m}\t(mod154.o)")
            cur_mode = m
        end_a = addrs[idx_a + 1] if idx_a + 1 < len(addrs) else (MOD154_NEW + MOD154_SIZE)
        extra_sections.append(f"  {a:08X} {end_a - a:08X} .text\tMOD154_FUN_{a:08X}\t(mod154.o)")

    # Build .mod8dir section entries (at 0x01F20000)
    mod8dir_addrs = [
        (0x01F20002, 0x01BE, "EXT_FUN_01F20002"),  # 0x0200ABE2
        (0x01F20220, 0x0100, "EXT_FUN_01F20220"),  # 0x0200AE00
        (0x01F20320, 0x0018, "EXT_FUN_01F20320"),  # 0x0200AF00
        (0x01F20338, 0x0028, "EXT_FUN_01F20338"),  # 0x0200AF18 (noreturn)
        (0x01F20360, 0x0020, "EXT_FUN_01F20360"),  # 0x0200AF40
        (0x01F203A0, 0x0060, "EXT_FUN_01F203A0"),  # 0x0200AF80
        (0x01F20400, 0x0020, "EXT_FUN_01F20400"),  # 0x0200AFE0 (low_encounter)
    ]
    extra_sections.extend([
        "",
        "# .mod8dir",
        f"#>{MOD8DIR_NEW:08X} SDK_AUTOLOAD.mod8dir.START (linker command file)",
        f"#>{MOD8DIR_NEW + MOD8DIR_SIZE:08X} SDK_AUTOLOAD.mod8dir.END (linker command file)",
        f"#>{MOD8DIR_SIZE:08X} SDK_AUTOLOAD.mod8dir.SIZE (linker command file)",
        f"  {MOD8DIR_NEW:08X} 00000000 .text\t$t\t(mod8dir.o)",
    ])
    for a, sz_f, name in mod8dir_addrs:
        extra_sections.append(f"  {a:08X} {sz_f:08X} .text\t{name}\t(mod8dir.o)")

    with open(out_xmap_path, "w", encoding="utf-8") as f:
        f.write(xmap.rstrip() + "\n" + "\n".join(extra_sections) + "\n")

    print(f"Merged ROM written: {out_rom_path} ({len(out)} bytes)")
    print(f"Merged xMAP written: {out_xmap_path} ({len(addrs)} mod154 funcs + {len(mod8dir_addrs)} mod8dir funcs)")


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--base", required=True)
    ap.add_argument("--patch", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--base-xmap", required=True)
    ap.add_argument("--out-xmap", required=True)
    args = ap.parse_args()
    merge_roms(args.base, args.patch, args.out, args.base_xmap, args.out_xmap)
