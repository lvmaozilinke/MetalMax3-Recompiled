#!/usr/bin/env python3
"""从 ROM 导出战车道具型号目录，保留原版表项及偏移。

装备槽和货舱格都用物品 ID。这里按 FUN_02075D08 的类别映射挑出
战车道具（表类型 8），再按 FUN_0207604C 的方式读取成员 4。
已卸下的装备也可能放进货舱，它们的型号数据仍在战车装备目录。

输出示例（当前中文 ROM）：
  663 装甲包LL：重量 0，使用判定值 100，效果号 45。
  672 接地链：重量 0.01 t，使用判定值 0，效果号 46。
  678 废铁：重量 0.75 t，使用判定值和效果号均为 0。
同名道具可有多条记录，例如废铁有不同的重量和价格，查找时要用
itemId。itemsById 包含专用战车道具，也保留 ROM 中的预留条目；
是否能通过正常流程取得，要再查商店、掉落或事件。成员第 0 行是
名为「空」的占位，单列为 emptyRecord。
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
        # 物品表每条 12 字节，全部是小端 u16。
        # +00 名称在名称表内的字节偏移，用于读取以零结尾的字形串。
        # +02 原版物品类别，用于选择战车道具表。
        # +04 价格原值。商店界面里的最终金额由商店逻辑处理。
        # +06 尚未解码，保留在 itemRecordHex。
        # +08 原始标志位，尚未逐位解释。
        # +0A 战车道具表行号，乘以 6 即得成员内字节偏移。
        item_offset = item_id * 12
        name_offset, category, price, _, flags, row = struct.unpack_from('<6H', item_table, item_offset)
        if category not in cargo_categories:
            continue
        offset = row * CARGO_STRIDE
        # 战车道具表每条 6 字节，由 FUN_0207604C 读取。
        # +00 u16 基础重量，单位 0.01 t，75 表示 0.75 t。
        # +02 u8 使用判定值。FUN_0207E5xx 路径在该值介于 1 和 99
        # 时，与 0–99 的随机值比较；0 和 100 走各自的分支。
        # 不能仅凭这里的值断定道具能否使用、使用次数或最终效果。
        # +03 u8 使用效果编号。0x0208074C 读取后进入原版分派；
        # 编号用于选择逻辑。例如装甲包 LL 的 45 并非回复 45 点。
        # +04 u16 含义未确认，按小端原值导出。
        weight, threshold, effect, trailing = struct.unpack_from('<HBBH', cargo_table, offset)
        glyphs = read_nam_string(names, name_offset)
        item = {
            'itemId': item_id,  # 与货舱格中的 ID 对应
            'name': ''.join(glyph_map.get(str(glyph), '?') for glyph in glyphs),  # 缺字显示 ?
            'nameGlyphs': glyphs,  # 原始字形编号，可用于补字库
            'category': category,  # 游戏内部分类编号
            'priceField': price,  # 物品表价格原值
            'itemFlags': flags,  # 物品表标志位原值
            'baseStats': {
                'weightHundredths': weight,
                'useCheckThreshold': threshold,
                'useEffectCode': effect,
                'unknownU16At04': trailing,
            },
            'source': {
                # PakOffset 均以归档起点为基准。成员和行号从 0 开始。
                # RecordHex 保存整条记录的原始字节，可用于复核和补解码。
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
        # count 统计 itemsById 内的条目，不含「空」记录。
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
