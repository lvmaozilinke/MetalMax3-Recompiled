#!/usr/bin/env python3
"""Compare MM2R and MM3 NDS ROM NitroFS layouts and `pack_data.pak` archives.

Zero external dependencies (stdlib only). Read-only against source ROMs.

Usage:
    python tools/compare_mm2r_assets.py <mm2r.nds> <mm3.nds> [--json report.json]
"""
from __future__ import annotations

import argparse
import json
import struct
from pathlib import Path


def read_nds_fs(nds_path: Path):
    data = nds_path.read_bytes()
    fnt_off, fnt_size, fat_off, fat_size = struct.unpack_from("<IIII", data, 0x40)
    _, _, num_dirs = struct.unpack_from("<IHH", data, fnt_off)
    dirs = {}
    for i in range(num_dirs):
        dirs[0xF000 + i] = struct.unpack_from("<IHH", data, fnt_off + i * 8)

    files: dict[str, tuple[int, int]] = {}
    dir_list: list[str] = []

    def walk(did: int, prefix: str):
        eoff, fid, _ = dirs[did]
        pos = fnt_off + eoff
        while pos < fnt_off + fnt_size:
            n = data[pos]
            pos += 1
            if n == 0:
                break
            is_dir = (n & 0x80) != 0
            length = n & 0x7F
            name = data[pos:pos + length].decode("ascii", errors="replace")
            pos += length
            if is_dir:
                sub_id = struct.unpack_from("<H", data, pos)[0]
                pos += 2
                p = f"{prefix}{name}/"
                dir_list.append(p)
                walk(sub_id, p)
            else:
                off, end = struct.unpack_from("<II", data, fat_off + fid * 8)
                files[f"{prefix}{name}"] = (off, end)
                fid += 1

    walk(0xF000, "")
    return data, sorted(dir_list), files


def parse_pak_meta(blob: bytes):
    """Parse MM3/MM2R `pack_data.pak` header and member table."""
    if len(blob) < 8:
        return {"valid": False, "size": len(blob), "reason": "too_small"}
    count, table_off, reserved, name_pool_size = struct.unpack_from("<HHHH", blob, 0)
    if table_off == 0 or table_off + count * 4 > len(blob):
        return {
            "valid": False,
            "size": len(blob),
            "count": count,
            "table_off": table_off,
            "reserved": reserved,
            "name_pool_size": name_pool_size,
            "reason": "header_mismatch",
        }
    name_pool = blob[8:8 + name_pool_size]
    frags = []
    pos = 0
    while pos < len(name_pool):
        end = name_pool.find(b"\0", pos)
        if end < 0:
            break
        if end > pos:
            frags.append(name_pool[pos:end].decode("ascii", "replace"))
        pos = end + 1

    # Inspect member magic bytes
    magic_counts: dict[str, int] = {}
    members = []
    values = struct.unpack_from(f"<{count}I", blob, table_off)
    for i in range(0, count - 1, 2):
        size, offset = values[i], values[i + 1]
        head = blob[offset:offset + 4] if offset + 4 <= len(blob) else b""
        magic = head.decode("ascii", "replace") if all(32 <= b < 127 for b in head) and len(head) == 4 else head.hex()
        if size > 0:
            magic_counts[magic] = magic_counts.get(magic, 0) + 1
        members.append({"index": len(members), "offset": offset, "size": size, "magic": magic})

    return {
        "valid": True,
        "size": len(blob),
        "raw_count": count,
        "member_pairs": len(members),
        "table_off": table_off,
        "name_pool_size": name_pool_size,
        "sample_frags": frags[:20],
        "top_magics": sorted(magic_counts.items(), key=lambda x: -x[1])[:8],
        "member_sizes": [m["size"] for m in members[:16]],
    }


def collect_summary(label: str, path: Path):
    data, dirs, files = read_nds_fs(path)
    group_counts = {}
    for top in ["Battle/", "Char/", "Tank/", "World/", "SubMap/", "OBJ/", "EVENT/", "Script/", "xls/"]:
        group_counts[top] = {
            "dirs": sum(1 for d in dirs if d.startswith(top)),
            "files": sum(1 for f in files if f.startswith(top)),
        }

    key_paks = [
        "xls/data/pack_data.pak",
        "Char/pack_data.pak",
        "Tank/pack_data.pak",
        "World/pack_data.pak",
        "World/tex/pack_data.pak",
        "SubMap/pack_data.pak",
        "SubMap/tex/pack_data.pak",
        "Battle/MAP/pack_data.pak",
        "Battle/MAP/tex/pack_data.pak",
        "Battle/enemy/pack_data.pak",
    ]
    paks = {}
    for p in key_paks:
        if p in files:
            off, end = files[p]
            paks[p] = parse_pak_meta(data[off:end])

    return {
        "label": label,
        "rom": str(path),
        "rom_size": len(data),
        "dir_count": len(dirs),
        "file_count": len(files),
        "groups": group_counts,
        "paks": paks,
        "battle_enemy_subdirs": [d for d in dirs if d.startswith("Battle/enemy/")][:20],
        "battle_pc_subdirs": [d for d in dirs if d.startswith("Battle/PC/")][:20],
        "xls_npc_subdirs": [d for d in dirs if d.startswith("xls/npc/")][:20],
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mm2r_rom", type=Path)
    parser.add_argument("mm3_rom", type=Path)
    parser.add_argument("--json", type=Path, default=None, help="Optional output path for JSON report")
    args = parser.parse_args()

    r2 = collect_summary("MM2R", args.mm2r_rom)
    r3 = collect_summary("MM3", args.mm3_rom)

    print(f"MM2R: {r2['rom_size']:,} bytes | {r2['dir_count']} dirs | {r2['file_count']} files")
    print(f"MM3 : {r3['rom_size']:,} bytes | {r3['dir_count']} dirs | {r3['file_count']} files")
    print()
    print("== Directory / File counts by subsystem ==")
    for top in r2["groups"]:
        g2, g3 = r2["groups"][top], r3["groups"][top]
        print(f"  {top:10s}  MM2R: {g2['dirs']:3d}d/{g2['files']:3d}f  |  MM3: {g3['dirs']:3d}d/{g3['files']:3d}f")

    print()
    print("== Key pack_data.pak header & magic comparison ==")
    for p in r2["paks"]:
        m2 = r2["paks"][p]
        m3 = r3["paks"].get(p)
        s2 = f"valid={m2['valid']} pairs={m2.get('member_pairs','-')} size={m2['size']:,} magics={m2.get('top_magics',[])[:4]}"
        s3 = f"valid={m3['valid']} pairs={m3.get('member_pairs','-')} size={m3['size']:,} magics={m3.get('top_magics',[])[:4]}" if m3 else "MISSING"
        print(f"  [{p}]")
        print(f"    MM2R: {s2}")
        print(f"    MM3 : {s3}")

    print()
    print("== Sample xls/data/pack_data.pak name fragments ==")
    print("  MM2R:", r2["paks"]["xls/data/pack_data.pak"].get("sample_frags", [])[:15])
    print("  MM3 :", r3["paks"]["xls/data/pack_data.pak"].get("sample_frags", [])[:15])

    if args.json:
        args.json.parent.mkdir(parents=True, exist_ok=True)
        args.json.write_text(json.dumps({"mm2r": r2, "mm3": r3}, ensure_ascii=False, indent=2), encoding="utf-8")
        print(f"\nSaved JSON report to {args.json}")


if __name__ == "__main__":
    main()
