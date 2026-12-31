#!/usr/bin/env python3
"""只读统计 MM2R 的角色/装备相关 pack 与 Battle 子目录清单。

仅使用 Python 标准库，复用 tools/compare_mm2r_assets.py 的 read_nds_fs 与
parse_pak_meta，不修改 ROM 或源码。默认读取：
    C:\\Games\\MM2R\\重装机兵2R意译版（臭鼬蓝蛙）.nds

统计内容：
  1. Char/pack_data.pak 成员总数、魔数分布、前 30 个成员 size/offset/magic。
  2. Battle/PC/ 全部一级子目录及每个子目录 pack_data.pak 的成员对数与大小。
  3. Battle/enemy/ 前 40 个一级子目录及各 pack 统计，另含总目录数与总字节数。
  4. Tank/pack_data.pak 成员总数与魔数分布。
  5. xls/data/pack_data.pak 中所有 nam_candidate 候选成员的前 20 条可读
     UTF-16LE 字符串样本（跳过空串，每条截断到 32 字符）。

用法：
    python tools/dump_mm2r_character_and_gear.py [mm2r.nds] [--json report.json]
"""
from __future__ import annotations

import argparse
import json
import struct
import sys
from pathlib import Path

try:
    from compare_mm2r_assets import parse_pak_meta, read_nds_fs
except ImportError:  # 兼容 `python -m tools.dump_mm2r_character_and_gear`
    from tools.compare_mm2r_assets import parse_pak_meta, read_nds_fs


DEFAULT_ROM = Path(r"C:\Games\MM2R\重装机兵2R意译版（臭鼬蓝蛙）.nds")
DEFAULT_OUTPUT = (
    Path(__file__).resolve().parent / "reports" / "mm2r_character_gear_summary.json"
)
CHAR_PAK_PATH = "Char/pack_data.pak"
TANK_PAK_PATH = "Tank/pack_data.pak"
XLS_PAK_PATH = "xls/data/pack_data.pak"
BATTLE_PC_PREFIX = "Battle/PC/"
BATTLE_ENEMY_PREFIX = "Battle/enemy/"
PACK_FILE_NAME = "pack_data.pak"


def immediate_subdirs(dirs: list[str], parent: str) -> list[str]:
    """返回指定目录的完整一级子目录路径（不含父目录自身与更深层目录）。"""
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


def split_pak_members(blob: bytes) -> tuple[bool, list[dict], int]:
    """按参考脚本的头部与 (size, offset) 成对规则返回 (valid, members, raw_count)。"""
    if len(blob) < 8:
        return False, [], 0
    count, table_off, _reserved, _name_pool_size = struct.unpack_from("<HHHH", blob, 0)
    if table_off == 0 or table_off + count * 4 > len(blob):
        return False, [], count

    values = struct.unpack_from(f"<{count}I", blob, table_off) if count else ()
    members: list[dict] = []
    for i in range(0, count - 1, 2):
        size, offset = values[i], values[i + 1]
        head = blob[offset:offset + 4] if offset + 4 <= len(blob) else b""
        magic = (
            head.decode("ascii", "replace")
            if len(head) == 4 and all(32 <= b < 127 for b in head)
            else head.hex()
        )
        members.append({
            "index": len(members),
            "size": size,
            "offset": offset,
            "magic": magic,
        })
    return True, members, count


def magic_distribution(members: list[dict]) -> dict[str, int]:
    """统计非零大小成员的魔数分布，规则与 parse_pak_meta 的 top_magics 一致。"""
    counts: dict[str, int] = {}
    for m in members:
        if m["size"] > 0:
            counts[m["magic"]] = counts.get(m["magic"], 0) + 1
    return dict(sorted(counts.items(), key=lambda kv: (-kv[1], kv[0])))


def collect_named_pack(data: bytes, files: dict, pak_path: str) -> tuple[dict, list[dict]]:
    """收集指定 pack 的头部/魔数统计，返回 (summary, members)。"""
    loc = files.get(pak_path)
    if loc is None:
        return {
            "path": pak_path,
            "present": False,
            "valid": False,
            "pack_size_bytes": 0,
            "raw_count": 0,
            "member_count": 0,
            "member_pairs": 0,
            "magic_distribution": {},
        }, []

    off, end = loc
    blob = data[off:end]
    meta = parse_pak_meta(blob)
    _valid, members, raw_count = split_pak_members(blob)
    entry = {
        "path": pak_path,
        "present": True,
        "valid": bool(meta.get("valid")),
        "pack_size_bytes": len(blob),
        "raw_count": meta.get("raw_count", raw_count),
        "member_count": len(members),
        "member_pairs": meta.get("member_pairs", len(members)),
        "magic_distribution": magic_distribution(members),
    }
    return entry, members


def collect_battle_dirs(
    data: bytes,
    files: dict,
    dirs: list[str],
    prefix: str,
) -> tuple[list[str], list[dict]]:
    """收集某 Battle 目录下全部一级子目录及其直接包含的 pack_data.pak 统计。"""
    subdirs = immediate_subdirs(dirs, prefix)
    packs: list[dict] = []
    for d in subdirs:
        pak_path = d + PACK_FILE_NAME
        loc = files.get(pak_path)
        entry: dict = {"dir": d, "pak_path": pak_path}
        if loc is None:
            entry.update({
                "pack_present": False,
                "valid": False,
                "raw_count": 0,
                "member_count": 0,
                "member_pairs": 0,
                "pack_size_bytes": 0,
                "total_member_size_bytes": 0,
            })
        else:
            off, end = loc
            blob = data[off:end]
            valid, members, raw_count = split_pak_members(blob)
            entry.update({
                "pack_present": True,
                "valid": valid,
                "raw_count": raw_count,
                "member_count": len(members),
                "member_pairs": len(members),
                "pack_size_bytes": len(blob),
                "total_member_size_bytes": sum(m["size"] for m in members),
            })
        packs.append(entry)
    return subdirs, packs


def _u16_payload(raw: bytes) -> tuple[bytes | None, tuple[int, ...] | None]:
    """返回去掉开头 BOM 后按 u16 对齐的 (字节, code units)。"""
    even_len = len(raw) - (len(raw) % 2)
    if even_len < 2:
        return None, None
    body = raw[:even_len]
    units = struct.unpack_from(f"<{even_len // 2}H", body, 0)
    if units and units[0] == 0xFEFF:
        body = body[2:]
        units = units[1:]
    if not units:
        return None, None
    return body, units


def analyze_u16_strings(raw: bytes) -> dict:
    """与 dump_mm2r_xls_summary.py 一致的 u16 字符串切分与 .NAM 候选判定。"""
    body, units = _u16_payload(raw)
    if body is None or units is None:
        return {"count": 0, "candidate": False, "printable_ratio": 0.0}
    text = body.decode("utf-16le", errors="replace")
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


def extract_u16_samples(raw: bytes, limit: int = 20, max_chars: int = 32) -> list[str]:
    """提取前 limit 条可读的非空 UTF-16LE 字符串，每条截断到 max_chars 字符。"""
    body, _units = _u16_payload(raw)
    if body is None:
        return []
    text = body.decode("utf-16le", errors="replace")
    samples: list[str] = []
    for part in text.split("\x00"):
        if not part:
            continue
        if not all(ch.isprintable() or ch.isspace() for ch in part):
            continue
        samples.append(part[:max_chars])
        if len(samples) >= limit:
            break
    return samples


def collect_xls_nam_candidates(data: bytes, files: dict) -> dict:
    """列出 xls/data/pack_data.pak 中所有 nam_candidate 候选及其字符串样本。"""
    result: dict = {
        "path": XLS_PAK_PATH,
        "present": False,
        "valid": False,
        "pack_size_bytes": 0,
        "member_count": 0,
        "candidate_count": 0,
        "sampling": {"max_strings_per_member": 20, "max_chars_per_string": 32},
        "candidates": [],
    }
    loc = files.get(XLS_PAK_PATH)
    if loc is None:
        return result

    off, end = loc
    blob = data[off:end]
    valid, members, _raw_count = split_pak_members(blob)
    result.update({
        "present": True,
        "valid": valid,
        "pack_size_bytes": len(blob),
        "member_count": len(members),
    })

    candidates: list[dict] = []
    for m in members:
        offset, size = m["offset"], m["size"]
        start = min(offset, len(blob))
        finish = min(len(blob), offset + size)
        raw = blob[start:finish]
        analysis = analyze_u16_strings(raw)
        if not analysis["candidate"]:
            continue
        candidates.append({
            "index": m["index"],
            "offset": offset,
            "size": size,
            "first_16_bytes_hex": raw[:16].hex(),
            "u16_strings_estimate": analysis["count"],
            "u16_printable_ratio": analysis["printable_ratio"],
            "samples": extract_u16_samples(raw, limit=20, max_chars=32),
        })
    result["candidate_count"] = len(candidates)
    result["candidates"] = candidates
    return result


def build_summary(rom_path: Path) -> dict:
    rom_path = Path(rom_path)
    if not rom_path.is_file():
        raise FileNotFoundError(f"MM2R ROM not found: {rom_path}")
    data, dirs, files = read_nds_fs(rom_path)

    # 1. Char/pack_data.pak
    char_pack, char_members = collect_named_pack(data, files, CHAR_PAK_PATH)
    char_pack["first_30_members"] = [
        {
            "index": m["index"],
            "size": m["size"],
            "offset": m["offset"],
            "magic": m["magic"],
        }
        for m in char_members[:30]
    ]

    # 2. Battle/PC/ 全部一级子目录
    pc_subdirs, pc_packs = collect_battle_dirs(
        data, files, dirs, BATTLE_PC_PREFIX
    )
    pc_found = [p for p in pc_packs if p["pack_present"]]
    battle_pc = {
        "prefix": BATTLE_PC_PREFIX,
        "subdir_count": len(pc_subdirs),
        "subdirs": pc_subdirs,
        "packs_found": len(pc_found),
        "packs_missing": len(pc_packs) - len(pc_found),
        "total_pack_bytes": sum(p["pack_size_bytes"] for p in pc_found),
        "total_member_bytes": sum(p["total_member_size_bytes"] for p in pc_found),
        "packs": pc_packs,
    }

    # 3. Battle/enemy/ 前 40 个一级子目录与总计
    enemy_subdirs, enemy_packs = collect_battle_dirs(
        data, files, dirs, BATTLE_ENEMY_PREFIX
    )
    enemy_found = [p for p in enemy_packs if p["pack_present"]]
    battle_enemy = {
        "prefix": BATTLE_ENEMY_PREFIX,
        "total_dir_count": len(enemy_subdirs),
        "packs_found": len(enemy_found),
        "packs_missing": len(enemy_packs) - len(enemy_found),
        "total_pack_bytes": sum(p["pack_size_bytes"] for p in enemy_found),
        "total_member_bytes": sum(p["total_member_size_bytes"] for p in enemy_found),
        "first_40_limit": 40,
        "first_40": enemy_packs[:40],
    }

    # 4. Tank/pack_data.pak
    tank_pack, _tank_members = collect_named_pack(data, files, TANK_PAK_PATH)

    # 5. xls/data/pack_data.pak 的 nam_candidate 字符串样本
    xls_nam_candidates = collect_xls_nam_candidates(data, files)

    return {
        "schema_version": 1,
        "tool": "tools/dump_mm2r_character_and_gear.py",
        "rom": str(rom_path),
        "rom_size": len(data),
        "char_pack": char_pack,
        "battle_pc": battle_pc,
        "battle_enemy": battle_enemy,
        "tank_pack": tank_pack,
        "xls_nam_candidates": xls_nam_candidates,
    }


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        try:
            sys.stdout.reconfigure(encoding="utf-8", errors="replace")
        except (AttributeError, OSError):
            pass

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "rom", nargs="?", type=Path, default=DEFAULT_ROM,
        help="MM2R NDS ROM 路径",
    )
    parser.add_argument(
        "--json", dest="json_path", type=Path, default=DEFAULT_OUTPUT,
        help="输出 JSON 路径",
    )
    args = parser.parse_args(argv)

    try:
        summary = build_summary(args.rom)
        out_path = args.json_path
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(
            json.dumps(summary, ensure_ascii=False, indent=2) + "\n",
            encoding="utf-8",
        )
    except (OSError, struct.error) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1

    char_pack = summary["char_pack"]
    tank_pack = summary["tank_pack"]
    battle_pc = summary["battle_pc"]
    battle_enemy = summary["battle_enemy"]
    xls_candidates = summary["xls_nam_candidates"]
    print(f"Char pack members: {char_pack['member_count']} | "
          f"Tank pack members: {tank_pack['member_count']}")
    print(f"Battle/PC dirs: {battle_pc['subdir_count']} | "
          f"Battle/enemy dirs: {battle_enemy['total_dir_count']} | "
          f"enemy pack bytes: {battle_enemy['total_pack_bytes']:,}")
    print(f"xls nam_candidate members: {xls_candidates['candidate_count']}")
    print(f"Saved JSON summary to {out_path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
