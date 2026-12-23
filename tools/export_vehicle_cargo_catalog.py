#!/usr/bin/env python3
"""从 ROM 导出战车道具型号目录，保留原版表项及偏移。

装备槽和货舱格都用物品 ID。这里按 FUN_02075D08 的类别映射挑出
战车道具（表类型 8），再按 FUN_0207604C 的方式读取成员 4。
已卸下的装备也可能放进货舱，它们的型号数据仍在战车装备目录。
"""

import argparse
import json
from pathlib import Path
import struct

from ndspy.rom import NintendoDSRom

from export_item_catalog import ARR_INDEX, NAM_INDEX, read_nam_string
from export_pak_members import parse_pak
from export_vehicle_equipment import ARCHIVE, GLYPH_MAP


CARGO_MEMBER = 4
CARGO_STRIDE = 6


def build_catalog(rom, glyph_map):
    arm9 = rom.loadArm9().sections[0]
    if arm9.ramAddress != 0x02000000:
        raise ValueError('Unsupported ARM9 address')
    category_kinds = struct.unpack_from('<28I', arm9.data, 0xEF850)
    cargo_categories = {index for index, kind in enumerate(category_kinds) if kind == 8}
    if cargo_categories != set(range(20, 27)):
        raise ValueError('Unsupported vehicle cargo category table')

    members = parse_pak(rom.getFileByName(ARCHIVE))['Members']
    item_table = bytes.fromhex(members[ARR_INDEX]['Data'])
    names = bytes.fromhex(members[NAM_INDEX]['Data'])
    cargo_table = bytes.fromhex(members[CARGO_MEMBER]['Data'])
    if len(item_table) % 12 or len(cargo_table) % CARGO_STRIDE:
        raise ValueError('Invalid record table size')

    items = {}
    empty_record = None
    for item_id in range(1, len(item_table) // 12):
        item_offset = item_id * 12
        name_offset, category, price, _, flags, row = struct.unpack_from('<6H', item_table, item_offset)
        if category not in cargo_categories:
            continue
        offset = row * CARGO_STRIDE
        # +00 是游戏拷入槽内重量的 u16（0.01 t）。+02 参与道具
        # 使用的判定，+03 供使用逻辑分派效果，+04 保留原值。
        weight, threshold, effect, trailing = struct.unpack_from('<HBBH', cargo_table, offset)
        glyphs = read_nam_string(names, name_offset)
        item = {
            'itemId': item_id,
            'name': ''.join(glyph_map.get(str(glyph), '?') for glyph in glyphs),
            'nameGlyphs': glyphs,
            'category': category,
            'priceField': price,
            'itemFlags': flags,
            'baseStats': {
                'weightHundredths': weight,
                'useCheckThreshold': threshold,
                'useEffectCode': effect,
                'unknownU16At04': trailing,
            },
            'source': {
                'itemRecordPakOffset': members[ARR_INDEX]['Offset'] + item_offset,
                'itemRecordHex': item_table[item_offset:item_offset + 12].hex(),
                'cargoMember': CARGO_MEMBER,
                'cargoRow': row,
                'cargoRecordPakOffset': members[CARGO_MEMBER]['Offset'] + offset,
                'cargoRecordHex': cargo_table[offset:offset + CARGO_STRIDE].hex(),
            },
        }
        if row == 0:
            empty_record = item
        else:
            items[str(item_id)] = item

    return {
        'formatVersion': 1,
        'romId': rom.idCode.decode('ascii'),
        'archive': ARCHIVE,
        'count': len(items),
        'emptyRecord': empty_record,
        'itemsById': items,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('rom', type=Path)
    parser.add_argument('out', type=Path)
    parser.add_argument('--glyph-map', type=Path, default=GLYPH_MAP)
    args = parser.parse_args()
    if args.rom.resolve() == args.out.resolve():
        parser.error('输出路径必须与 ROM 不同')
    glyph_map = json.loads(args.glyph_map.read_text(encoding='utf-8-sig'))
    catalog = build_catalog(NintendoDSRom.fromFile(str(args.rom)), glyph_map)
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(catalog, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
    print(f'导出 {catalog["count"]} 条战车道具记录')


if __name__ == '__main__':
    main()
