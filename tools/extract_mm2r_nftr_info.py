#!/usr/bin/env python3
"""只读解析 MM2R 与 MM3 的 LC12.NFTR 并对比字体块与 CMAP 覆盖。

仅使用 Python 标准库，复用 tools/compare_mm2r_assets.py 的 read_nds_fs。
默认读取：
    C:\\Games\\MM2R\\重装机兵2R意译版（臭鼬蓝蛙）.nds
    C:\\Games\\MM3\\MM3-StaticRecomp\\rom\\mm3.nds
默认输出：
    tools/reports/mm2r_vs_mm3_nftr.json

解析内容：
  - NFTR 头部：magic / bom / version / file_size / header_size / num_blocks。
  - 全部块（FINF / CGLP / CWDH / CMAP 等）的 offset、size、关键字段与 payload 预览。
  - 每个 ROM 的 CMAP 总数、区间覆盖总字数、去重覆盖字数及前 5 个区间示例。
"""
from __future__ import annotations

import argparse
import json
import struct
import sys
from pathlib import Path

try:
    from compare_mm2r_assets import read_nds_fs
except ImportError:  # 兼容 `python -m tools.extract_mm2r_nftr_info`
    from tools.compare_mm2r_assets import read_nds_fs


DEFAULT_MM2R_ROM = Path(r"C:\Games\MM2R\重装机兵2R意译版（臭鼬蓝蛙）.nds")
DEFAULT_MM3_ROM = Path(r"C:\Games\MM3\MM3-StaticRecomp\rom\mm3.nds")
DEFAULT_OUTPUT = (
    Path(__file__).resolve().parent / "reports" / "mm2r_vs_mm3_nftr.json"
)
TARGET_FILE_NAME = "LC12.NFTR"
BLOCK_HEADER_SIZE = 8
PREVIEW_BYTES = 32


def parse_block_fields(magic: str, payload: bytes) -> dict:
    """按块类型解析关键字段；未知或数据不足时仅保留 payload 预览。"""
    fields: dict = {}
    if magic == "CGLP" and len(payload) >= 4:
        fields.update({
            "cellWidth": payload[0],
            "cellHeight": payload[1],
            "cellSize": payload[2],
            "bpp": payload[3],
        })
    elif magic == "CMAP" and len(payload) >= 6:
        char_first, char_last, map_type = struct.unpack_from("<HHH", payload, 0)
        coverage = char_last - char_first + 1 if char_last >= char_first else 0
        fields.update({
            "charFirst": char_first,
            "charLast": char_last,
            "mapType": map_type,
            "coverage": coverage,
        })
    elif magic == "CWDH" and len(payload) >= 4:
        first_index, last_index = struct.unpack_from("<HH", payload, 0)
        fields.update({
            "firstIndex": first_index,
            "lastIndex": last_index,
        })
    return fields


def parse_nftr(blob: bytes) -> tuple[dict, list[dict]]:
    """解析 NFTR 头部与顺序排列的块表。"""
    if len(blob) < 16:
        raise ValueError(f"NFTR too small: {len(blob)} bytes")

    magic_raw = blob[:4]
    magic = magic_raw.decode("ascii", errors="replace")
    bom, version, file_size, header_size, num_blocks = struct.unpack_from(
        "<HHIHH", blob, 4
    )
    header = {
        "magic": magic,
        "magic_hex": magic_raw.hex(),
        "magic_valid": magic_raw == b"RTFN",
        "bom": bom,
        "bom_hex": f"0x{bom:04X}",
        "version": version,
        "version_hex": f"0x{version:04X}",
        "file_size": file_size,
        "header_size": header_size,
        "num_blocks": num_blocks,
        "actual_size": len(blob),
    }

    blocks: list[dict] = []
    pos = header_size
    for index in range(num_blocks):
        if pos + BLOCK_HEADER_SIZE > len(blob):
            blocks.append({
                "index": index,
                "offset": pos,
                "magic": "",
                "size": 0,
                "fields": {},
                "data_length": 0,
                "data_hex_preview": "",
                "error": "truncated_block_header",
            })
            break

        block_magic_raw = blob[pos:pos + 4]
        block_magic = block_magic_raw.decode("ascii", errors="replace")
        block_size = struct.unpack_from("<I", blob, pos + 4)[0]
        if block_size < BLOCK_HEADER_SIZE or pos + block_size > len(blob):
            blocks.append({
                "index": index,
                "offset": pos,
                "magic": block_magic,
                "size": block_size,
                "fields": {},
                "data_length": 0,
                "data_hex_preview": "",
                "error": "invalid_block_size",
            })
            break

        payload = blob[pos + BLOCK_HEADER_SIZE:pos + block_size]
        blocks.append({
            "index": index,
            "offset": pos,
            "magic": block_magic,
            "size": block_size,
            "fields": parse_block_fields(block_magic, payload),
            "data_length": len(payload),
            "data_hex_preview": payload[:PREVIEW_BYTES].hex(),
        })
        pos += block_size

    return header, blocks


def union_coverage(ranges: list[dict]) -> int:
    """计算全部 CMAP 区间的去重覆盖字符数。"""
    intervals = sorted(
        (r["charFirst"], r["charLast"])
        for r in ranges
        if r["charLast"] >= r["charFirst"]
    )
    if not intervals:
        return 0
    total = 0
    cur_start, cur_end = intervals[0]
    for start, end in intervals[1:]:
        if start <= cur_end + 1:
            cur_end = max(cur_end, end)
        else:
            total += cur_end - cur_start + 1
            cur_start, cur_end = start, end
    total += cur_end - cur_start + 1
    return total


def collect_rom(label: str, rom_path: Path) -> dict:
    """读取单个 ROM 的 LC12.NFTR 并汇总块与 CMAP 信息。"""
    rom_path = Path(rom_path)
    if not rom_path.is_file():
        raise FileNotFoundError(f"{label} ROM not found: {rom_path}")
    data, _dirs, files = read_nds_fs(rom_path)

    matches = sorted(
        p for p in files
        if p.rsplit("/", 1)[-1].upper() == TARGET_FILE_NAME.upper()
    )
    if not matches:
        raise FileNotFoundError(
            f"{label} ROM has no {TARGET_FILE_NAME} in NitroFS"
        )
    nftr_path = matches[0]
    off, end = files[nftr_path]
    blob = data[off:end]
    header, blocks = parse_nftr(blob)

    cmap_ranges: list[dict] = []
    for block in blocks:
        fields = block["fields"]
        if block["magic"] != "CMAP" or "charFirst" not in fields:
            continue
        cmap_ranges.append({
            "block_index": block["index"],
            "block_offset": block["offset"],
            "charFirst": fields["charFirst"],
            "charLast": fields["charLast"],
            "mapType": fields["mapType"],
            "coverage": fields["coverage"],
        })

    return {
        "label": label,
        "rom": str(rom_path),
        "rom_size": len(data),
        "path": nftr_path,
        "matched_paths": matches,
        "nftr_file_offset": off,
        "nftr_file_size": end - off,
        "header": header,
        "blocks": blocks,
        "block_magics": [b["magic"] for b in blocks],
        "cmap_count": len(cmap_ranges),
        "cmap_total_coverage": sum(r["coverage"] for r in cmap_ranges),
        "cmap_unique_coverage": union_coverage(cmap_ranges),
        "first_5_cmap_ranges": cmap_ranges[:5],
    }


def build_summary(mm2r_rom: Path, mm3_rom: Path) -> dict:
    mm2r = collect_rom("MM2R", mm2r_rom)
    mm3 = collect_rom("MM3", mm3_rom)
    return {
        "schema_version": 1,
        "tool": "tools/extract_mm2r_nftr_info.py",
        "target": TARGET_FILE_NAME,
        "mm2r": mm2r,
        "mm3": mm3,
        "comparison": {
            "nftr_file_size": {
                "mm2r": mm2r["nftr_file_size"],
                "mm3": mm3["nftr_file_size"],
                "delta_mm2r_minus_mm3": (
                    mm2r["nftr_file_size"] - mm3["nftr_file_size"]
                ),
            },
            "block_count": {
                "mm2r": len(mm2r["blocks"]),
                "mm3": len(mm3["blocks"]),
            },
            "block_magics": {
                "mm2r": mm2r["block_magics"],
                "mm3": mm3["block_magics"],
            },
            "cmap_count": {
                "mm2r": mm2r["cmap_count"],
                "mm3": mm3["cmap_count"],
            },
            "cmap_total_coverage": {
                "mm2r": mm2r["cmap_total_coverage"],
                "mm3": mm3["cmap_total_coverage"],
                "delta_mm2r_minus_mm3": (
                    mm2r["cmap_total_coverage"] - mm3["cmap_total_coverage"]
                ),
            },
            "cmap_unique_coverage": {
                "mm2r": mm2r["cmap_unique_coverage"],
                "mm3": mm3["cmap_unique_coverage"],
                "delta_mm2r_minus_mm3": (
                    mm2r["cmap_unique_coverage"] - mm3["cmap_unique_coverage"]
                ),
            },
        },
    }


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        try:
            sys.stdout.reconfigure(encoding="utf-8", errors="replace")
        except (AttributeError, OSError):
            pass

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "mm2r_rom", nargs="?", type=Path, default=DEFAULT_MM2R_ROM,
        help="MM2R NDS ROM 路径",
    )
    parser.add_argument(
        "mm3_rom", nargs="?", type=Path, default=DEFAULT_MM3_ROM,
        help="MM3 NDS ROM 路径",
    )
    parser.add_argument(
        "--json", dest="json_path", type=Path, default=DEFAULT_OUTPUT,
        help="输出 JSON 路径",
    )
    args = parser.parse_args(argv)

    try:
        summary = build_summary(args.mm2r_rom, args.mm3_rom)
        out_path = args.json_path
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(
            json.dumps(summary, ensure_ascii=False, indent=2) + "\n",
            encoding="utf-8",
        )
    except (OSError, ValueError, struct.error) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1

    for label in ("mm2r", "mm3"):
        info = summary[label]
        print(
            f"{label.upper()} {TARGET_FILE_NAME}: {info['path']} | "
            f"blocks={len(info['blocks'])} | "
            f"CMAP={info['cmap_count']} | "
            f"coverage={info['cmap_total_coverage']} "
            f"(unique={info['cmap_unique_coverage']})"
        )
    print(f"Saved JSON report to {out_path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
