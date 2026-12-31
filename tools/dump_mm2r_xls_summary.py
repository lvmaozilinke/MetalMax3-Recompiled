#!/usr/bin/env python3
"""只读梳理 MM2R / MM3 的 xls/data/pack_data.pak 成员与 MM2R Battle 一级子目录。

仅使用 Python 标准库，不修改 ROM 或任何源码。默认读取：
    C:\\Games\\MM2R\\重装机兵2R意译版（臭鼬蓝蛙）.nds
    C:\\Games\\MM3\\MM3-StaticRecomp\\rom\\mm3.nds

用法：
    python tools/dump_mm2r_xls_summary.py [mm2r.nds] [mm3.nds] [--json report.json]

输出 JSON 默认写入 tools/reports/mm2r_xls_inventory.json。每个成员包含：
    index / offset / size / first_16_bytes_hex / u16_strings_estimate /
    nam_candidate（以及 sha256、u16_printable_ratio、in_bounds 等辅助字段）。
"""
from __future__ import annotations

import argparse
import hashlib
import json
import struct
import sys
from pathlib import Path


DEFAULT_MM2R_ROM = Path(r"C:\Games\MM2R\重装机兵2R意译版（臭鼬蓝蛙）.nds")
DEFAULT_MM3_ROM = Path(r"C:\Games\MM3\MM3-StaticRecomp\rom\mm3.nds")
DEFAULT_OUTPUT = Path(__file__).resolve().parent / "reports" / "mm2r_xls_inventory.json"
XLS_PAK_PATH = "xls/data/pack_data.pak"
BATTLE_ENEMY_PREFIX = "Battle/enemy/"
BATTLE_PC_PREFIX = "Battle/PC/"


def read_nds_fs(nds_path: Path):
    """读取 NDS NitroFS 目录表与 FAT，返回 (ROM 字节, 排序目录列表, 文件位置表)。"""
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


def immediate_subdirs(dirs: list[str], parent: str) -> list[str]:
    """返回指定目录的完整一级子目录路径（不包含父目录自身与更深层目录）。"""
    prefix = parent if parent.endswith("/") else parent + "/"
    result: list[str] = []
    for d in dirs:
        if not d.startswith(prefix):
            continue
        rest = d[len(prefix):]
        if not rest.endswith("/"):
            continue
        name = rest[:-1]
        if name and "/" not in name:
            result.append(d)
    return sorted(set(result))


def analyze_u16_strings(raw: bytes) -> dict:
    """按 UTF-16LE 的 u16 NUL 切分，估计字符串条数并判定是否像 .NAM 文本。

    .NAM 候选要求：字节数为偶数、内容为可正常解码的 UTF-16LE、可打印字符占比
    不低于 98%，且至少有 1 条非空字符串并以 NUL 结尾（或多条字符串以 NUL 分隔）。
    """
    if len(raw) < 2:
        return {"count": 0, "candidate": False, "printable_ratio": 0.0}

    even_len = len(raw) - (len(raw) % 2)
    usable = raw[:even_len]
    units = struct.unpack_from(f"<{even_len // 2}H", usable, 0)
    if units and units[0] == 0xFEFF:  # 跳过 UTF-16LE BOM
        units = units[1:]
        usable = usable[2:]
    if not units:
        return {"count": 0, "candidate": False, "printable_ratio": 0.0}

    text = usable.decode("utf-16le", errors="replace")
    strings = [part for part in text.split("\x00") if part]
    total_chars = sum(len(part) for part in strings)
    printable_chars = sum(1 for part in strings for ch in part if ch.isprintable())
    printable_ratio = printable_chars / total_chars if total_chars else 0.0
    ends_with_nul = units[-1] == 0

    candidate = (
        len(raw) % 2 == 0
        and len(raw) >= 4
        and total_chars >= 2
        and printable_ratio >= 0.98
        and (ends_with_nul or len(strings) >= 2)
    )
    return {
        "count": len(strings),
        "candidate": candidate,
        "printable_ratio": round(printable_ratio, 4),
    }


def parse_pak_inventory(blob: bytes) -> dict:
    """解析 `pack_data.pak` 头部和成员表；成员表按参考脚本的 (size, offset) 成对读取。"""
    meta: dict = {"present": True, "valid": False, "size": len(blob)}
    if len(blob) < 8:
        meta.update({"reason": "too_small", "member_count": 0, "members": []})
        return meta

    count, table_off, reserved, name_pool_size = struct.unpack_from("<HHHH", blob, 0)
    meta.update({
        "raw_count": count,
        "table_off": table_off,
        "reserved": reserved,
        "name_pool_size": name_pool_size,
    })
    if table_off == 0 or table_off + count * 4 > len(blob):
        meta.update({
            "reason": "header_mismatch",
            "member_count": 0,
            "members": [],
        })
        return meta

    values = struct.unpack_from(f"<{count}I", blob, table_off) if count else ()
    members: list[dict] = []
    for i in range(0, count - 1, 2):
        size, offset = values[i], values[i + 1]
        start = min(offset, len(blob))
        end = min(len(blob), offset + size)
        raw = blob[start:end]
        in_bounds = offset <= len(blob) and size <= len(blob) - offset
        u16 = analyze_u16_strings(raw)
        members.append({
            "index": len(members),
            "offset": offset,
            "size": size,
            "in_bounds": in_bounds,
            "available_size": len(raw),
            "first_16_bytes_hex": raw[:16].hex(),
            "u16_strings_estimate": u16["count"],
            "nam_candidate": u16["candidate"],
            "u16_printable_ratio": u16["printable_ratio"],
            "sha256": hashlib.sha256(raw).hexdigest(),
        })

    meta.update({
        "valid": True,
        "trailing_table_word_ignored": bool(count % 2),
        "member_count": len(members),
        "members": members,
    })
    return meta


def collect_rom(label: str, rom_path: Path) -> dict:
    """收集单个 ROM 的 xls 数据包清单与 Battle 一级子目录。"""
    rom_path = Path(rom_path)
    if not rom_path.is_file():
        raise FileNotFoundError(f"{label} ROM not found: {rom_path}")
    data, dirs, files = read_nds_fs(rom_path)

    location = files.get(XLS_PAK_PATH)
    if location is None:
        pak: dict = {
            "present": False,
            "valid": False,
            "size": 0,
            "reason": "pak_missing",
            "member_count": 0,
            "members": [],
        }
    else:
        off, end = location
        pak = parse_pak_inventory(data[off:end])
        pak["nds_file_offset"] = off
        pak["nds_file_size"] = end - off

    return {
        "label": label,
        "rom": str(rom_path),
        "rom_size": len(data),
        "dir_count": len(dirs),
        "file_count": len(files),
        "xls_pak_path": XLS_PAK_PATH,
        "xls_pak": pak,
        "battle_enemy_subdirs": immediate_subdirs(dirs, BATTLE_ENEMY_PREFIX),
        "battle_pc_subdirs": immediate_subdirs(dirs, BATTLE_PC_PREFIX),
    }


def compare_inventories(mm2r: dict, mm3: dict) -> dict:
    """比较两作 xls 成员：先按索引对齐比较，再补充任意位置的 sha256 完全相同配对。"""
    members_2 = mm2r["xls_pak"].get("members", [])
    members_3 = mm3["xls_pak"].get("members", [])
    common = min(len(members_2), len(members_3))

    identical = 0
    same_size = 0
    size_changed_indices: list[int] = []
    changed_by_index: list[dict] = []
    for i in range(common):
        m2, m3 = members_2[i], members_3[i]
        same_content = (
            m2["in_bounds"]
            and m3["in_bounds"]
            and m2["sha256"] == m3["sha256"]
        )
        if m2["size"] == m3["size"]:
            same_size += 1
        else:
            size_changed_indices.append(i)
        if same_content:
            identical += 1
        else:
            changed_by_index.append({
                "index": i,
                "mm2r_size": m2["size"],
                "mm3_size": m3["size"],
                "same_size": m2["size"] == m3["size"],
                "mm2r_first_16_bytes_hex": m2["first_16_bytes_hex"],
                "mm3_first_16_bytes_hex": m3["first_16_bytes_hex"],
                "mm2r_nam_candidate": m2["nam_candidate"],
                "mm3_nam_candidate": m3["nam_candidate"],
                "mm2r_sha256": m2["sha256"],
                "mm3_sha256": m3["sha256"],
            })

    exact_pairs: list[dict] = []
    for m2 in members_2:
        if not m2["in_bounds"]:
            continue
        for m3 in members_3:
            if m3["in_bounds"] and m2["sha256"] == m3["sha256"]:
                exact_pairs.append({
                    "mm2r_index": m2["index"],
                    "mm3_index": m3["index"],
                    "size": m2["size"],
                })

    def brief(m: dict) -> dict:
        return {
            "index": m["index"],
            "offset": m["offset"],
            "size": m["size"],
            "first_16_bytes_hex": m["first_16_bytes_hex"],
            "u16_strings_estimate": m["u16_strings_estimate"],
            "nam_candidate": m["nam_candidate"],
            "sha256": m["sha256"],
        }

    return {
        "member_counts": {
            "mm2r": len(members_2),
            "mm3": len(members_3),
            "delta_mm2r_minus_mm3": len(members_2) - len(members_3),
        },
        "common_index_count": common,
        "identical_by_index_count": identical,
        "same_size_by_index_count": same_size,
        "size_changed_indices": size_changed_indices,
        "changed_by_index": changed_by_index,
        "mm2r_only": [brief(m) for m in members_2[common:]],
        "mm3_only": [brief(m) for m in members_3[common:]],
        "exact_content_match_pair_count": len(exact_pairs),
        "exact_content_matches_any_index": exact_pairs,
    }


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        try:
            sys.stdout.reconfigure(encoding="utf-8", errors="replace")
        except (AttributeError, OSError):
            pass

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mm2r_rom", nargs="?", type=Path, default=DEFAULT_MM2R_ROM,
                        help="MM2R NDS ROM 路径")
    parser.add_argument("mm3_rom", nargs="?", type=Path, default=DEFAULT_MM3_ROM,
                        help="MM3 NDS ROM 路径")
    parser.add_argument("--json", dest="json_path", type=Path, default=DEFAULT_OUTPUT,
                        help="输出 JSON 路径")
    args = parser.parse_args(argv)

    try:
        mm2r = collect_rom("MM2R", args.mm2r_rom)
        mm3 = collect_rom("MM3", args.mm3_rom)
    except (OSError, struct.error) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1

    inventory = {
        "schema_version": 1,
        "tool": "tools/dump_mm2r_xls_summary.py",
        "xls_pak_path": XLS_PAK_PATH,
        "mm2r": mm2r,
        "mm3": mm3,
        "comparison": compare_inventories(mm2r, mm3),
    }

    out_path = args.json_path
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text(
        json.dumps(inventory, ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8",
    )

    comparison = inventory["comparison"]
    counts = comparison["member_counts"]
    nam2 = sum(1 for m in mm2r["xls_pak"].get("members", []) if m["nam_candidate"])
    nam3 = sum(1 for m in mm3["xls_pak"].get("members", []) if m["nam_candidate"])
    print(f"MM2R xls members: {counts['mm2r']} (nam_candidate={nam2}) | "
          f"MM3 xls members: {counts['mm3']} (nam_candidate={nam3})")
    print(f"Index-aligned common: {comparison['common_index_count']} | "
          f"identical sha256: {comparison['identical_by_index_count']} | "
          f"changed: {len(comparison['changed_by_index'])}")
    print(f"MM2R first-level dirs: Battle/enemy={len(mm2r['battle_enemy_subdirs'])} | "
          f"Battle/PC={len(mm2r['battle_pc_subdirs'])}")
    print(f"Saved JSON inventory to {out_path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
