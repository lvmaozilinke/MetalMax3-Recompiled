#!/usr/bin/env python3
"""字码表转换工具：字形码 <-> 中文，以及批量纠正目录名称。

字码表是 src/host/NativeGame/Resources/NativeGlyphMap.json，
内容为「字形码(十进制字符串) -> 单个字符」。ROM 里的名字都是以
u16 字形码序列保存的，导出脚本会把它存进 nameGlyphs 字段；
字码表更新后，无需重新解析 ROM，用本工具即可重解码所有目录。

用法：
  # 1) 输入字码，直接输出中文（支持 0x 十六进制 / 十进制，逗号或空格分隔）
  python tools/glyph_tool.py decode 0x4f1c 0x58f1 0x5193 0x5bd4 0x4f38 0x590f 0x51fd
  python tools/glyph_tool.py decode 20252,22705,20883,23412,20280,22863,20925

  # 2) 用当前字码表重新纠正目录里的 name 字段（依据 nameGlyphs）
  python tools/glyph_tool.py refresh src/host/NativeGame/Resources/vehicle-cargo-catalog.json
  python tools/glyph_tool.py refresh src/host/NativeGame/Resources/vehicle-equipment-catalog.json
  python tools/glyph_tool.py refresh a.json b.json ...      # 可一次纠正多个

  # 3) 列出目录里仍含缺字(?)的条目，便于继续补字码表
  python tools/glyph_tool.py missing src/host/NativeGame/Resources/vehicle-equipment-catalog.json

  # 4) 从目录里按 itemId 查询某件装备的解码信息（ID / 中文名 / 重量等）
  python tools/glyph_tool.py lookup src/host/NativeGame/Resources/vehicle-cargo-catalog.json 663
"""

import argparse
import json
import re
from pathlib import Path

GLYPH_MAP = Path(__file__).resolve().parents[1] / 'src/host/NativeGame/Resources/NativeGlyphMap.json'


def load_map(path=GLYPH_MAP):
    return json.loads(Path(path).read_text(encoding='utf-8-sig'))


def decode_glyphs(glyphs, glyph_map):
    """把一串字形码解码成中文；缺字以 ? 占位。"""
    return ''.join(glyph_map.get(str(int(g)), '?') for g in glyphs)


def parse_code(token):
    """把一个字码 token 解析成整数（支持 0x 十六进制与十进制）。"""
    t = token.strip().lower()
    if t.startswith('0x'):
        return int(t, 16)
    return int(t, 10)


def refresh_catalog(path, glyph_map):
    """用当前字码表重新生成目录里所有条目的 name 字段，返回统计。"""
    p = Path(path)
    data = json.loads(p.read_text(encoding='utf-8'))
    updated = 0
    missing = 0
    for container in (data.get('itemsById', {}),):
        for item in container.values():
            glyphs = item.get('nameGlyphs')
            if glyphs is None:
                continue
            name = decode_glyphs(glyphs, glyph_map)
            if name != item.get('name'):
                item['name'] = name
                updated += 1
            if '?' in name:
                missing += 1
    empty = data.get('emptyRecord')
    if empty and empty.get('nameGlyphs') is not None:
        empty['name'] = decode_glyphs(empty['nameGlyphs'], glyph_map)
    if updated:
        p.write_text(json.dumps(data, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
    print(f'{p.name}: 纠正 {updated} 条名称，仍含缺字 {missing} 条')
    return updated, missing


def list_missing(path, glyph_map):
    p = Path(path)
    data = json.loads(p.read_text(encoding='utf-8'))
    print(f'=== {p.name} 仍含缺字的条目 ===')
    for item_id, item in data.get('itemsById', {}).items():
        glyphs = item.get('nameGlyphs', [])
        name = decode_glyphs(glyphs, glyph_map)
        if '?' in name:
            codes = ' '.join(f'0x{g:04X}' for g in glyphs)
            print(f'  ID {item_id}: {name}   [{codes}]')


def lookup(path, item_id, glyph_map):
    p = Path(path)
    data = json.loads(p.read_text(encoding='utf-8'))
    item = data.get('itemsById', {}).get(str(item_id))
    if item is None:
        print(f'未找到 ID {item_id}')
        return
    name = decode_glyphs(item.get('nameGlyphs', []), glyph_map)
    print(f'ID {item_id}  {name}')
    print(f'  类别 {item.get("category")}  价格 {item.get("priceField")}')
    print(f'  baseStats {json.dumps(item.get("baseStats", {}), ensure_ascii=False)}')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--glyph-map', type=Path, default=GLYPH_MAP)
    sub = parser.add_subparsers(dest='cmd', required=True)

    p_decode = sub.add_parser('decode', help='输入字码，输出中文')
    p_decode.add_argument('codes', nargs='+', help='字码，支持 0x 十六进制或十进制')

    p_refresh = sub.add_parser('refresh', help='用当前字码表纠正目录名称')
    p_refresh.add_argument('files', nargs='+', type=Path)

    p_missing = sub.add_parser('missing', help='列出目录里仍含缺字的条目')
    p_missing.add_argument('file', type=Path)

    p_lookup = sub.add_parser('lookup', help='按 ID 查询目录条目')
    p_lookup.add_argument('file', type=Path)
    p_lookup.add_argument('item_id', type=int)

    args = parser.parse_args()
    glyph_map = load_map(args.glyph_map)

    if args.cmd == 'decode':
        tokens = []
        for raw in args.codes:
            tokens.extend(re.split(r'[,\s]+', raw.strip()))
        codes = [parse_code(t) for t in tokens if t]
        print(decode_glyphs(codes, glyph_map))
    elif args.cmd == 'refresh':
        for f in args.files:
            refresh_catalog(f, glyph_map)
    elif args.cmd == 'missing':
        list_missing(args.file, glyph_map)
    elif args.cmd == 'lookup':
        lookup(args.file, args.item_id, glyph_map)


if __name__ == '__main__':
    main()
