#!/usr/bin/env python3
"""从本地 ROM 导出战车装备型号目录。

查表顺序与原版一致。用装备槽里的物品 ID 找物品记录，取类别选择
装备表，再用物品记录里的行号取装备参数。名称用同一条物品记录
里的偏移读取。按物品 ID 输出，方便直接和存档、运行内存关联。

每个条目同时输出已解码字段和完整的两条原始记录。未解码的字节
仍保存在十六进制记录里，例如部分装备特性和底盘孔位相关数据。
这些记录也可能引用其他表。星级、改造档数、剩余弹数和损坏状态
属于具体装备实例，需要另从存档或运行内存读取。

分析其他类别可沿用同一方法。先追踪原版读取函数，确认表项之间
的索引、记录宽度、读取类型和单位。保留原始记录，再用已知物品
对照原版界面和运行内存验证，最后补上已确认的字段名。
"""

import argparse
from collections import Counter
import json
from pathlib import Path
import struct

from ndspy.rom import NintendoDSRom

from export_item_catalog import ARR_INDEX, NAM_INDEX, read_nam_string
from export_pak_members import parse_pak


ARCHIVE = 'xls/data/pack_data.pak'
RESOURCES = Path(__file__).resolve().parents[1] / 'src/host/NativeGame/Resources'
GLYPH_MAP = RESOURCES / 'NativeGlyphMap.json'
LABELS = RESOURCES / 'VehicleLabels.json'
# FUN_02075D08 用物品类别查出装备表类型。表成员号和记录宽度
# 分别对应原版武器、引擎、C 装置和底盘读取函数。
# 字典值为 (输出类别名, PAK 成员编号, 单条记录的字节数)。
TABLES = {
    4: ('weapon', 5, 20),
    5: ('engine', 10, 10),
    6: ('controlUnit', 7, 12),
    7: ('chassis', 6, 52),
}


def u16(data, offset):
    return struct.unpack_from('<H', data, offset)[0]


def decode_stats(kind, row, arm9):
    """解码已确认含义的基础字段。偏移均相对于装备记录起点。"""
    # 四类记录的 +0x02 都是小端 u16，单位 0.01 t。
    stats = {'weightHundredths': u16(row, 2)}
    if kind == 'weapon':
        # +0x08 是小端 u16 索引。原版 FUN_020744D0 按 12 字节
        # 步长查属性表，再取该位置的第一个字节作为显示属性码。
        # 回写原始记录时对应的是索引，显示属性码是查表结果。
        attribute_index = u16(row, 8)
        attribute_address = 0xEB645 + attribute_index * 12
        stats.update(
            attack=u16(row, 6),  # +0x06 u16，基础攻击力
            defense=row[4],  # +0x04 u8，基础防御力
            ammoCapacity=row[13],  # +0x0D u8，基础弹仓上限
            rangeCode=row[12],  # +0x0C u8，目标范围编号，1 表示 1 体 范围：1单体，2连射，3 3连射，4 4连射，5 扇范围小，6扇范围大，8 扇范围小，9扇范围大，10 圆范围小，11 圆范围大,13 贯通小,14 贯通大，16 迎击，17 -（游戏里显示就是-），18 二次、19 3次、20 4次、21 5次、22全体、

            attributeIndex=attribute_index,
            attributeCode=arm9[attribute_address],   # 属性：0通常，1火焰，2 激光，3电气，4 音波，5气体，6 冷气
        )
    elif kind == 'engine':
        # +0x04 u8 为基础防御，+0x06 u16 为基础载重，单位 0.01 t。
        stats.update(defense=row[4], loadCapacityHundredths=u16(row, 6))
    elif kind == 'controlUnit':
        # +0x04 u8 为基础防御。+0x0A（记录第 11 个字节）是 C 装置特性编号，
        # 见 VehicleLabels.json 的 trait 映射。
        stats.update(defense=row[4], traitId=row[10])
    return stats


def build_catalog(rom, glyph_map, labels):
    """建立 itemsById，并记录原版地址来源和该 ROM 的星级倍率。"""

    def label(group, code):
        """把原版编号转成可读标签；未收录返回空串（由界面回退为原值/编号）。"""
        return labels.get(group, {}).get(str(code), '')

    def labelled_stats(kind, stats, category):
        """给已解码字段补上可读标签，不改原始数值。"""
        out = dict(stats)
        tags = {}
        if 'rangeCode' in stats:
            tags['range'] = label('range', stats['rangeCode'])
        if 'attributeCode' in stats:
            tags['attribute'] = label('attribute', stats['attributeCode'])
        if 'traitId' in stats:
            tags['trait'] = label('trait', stats['traitId'])
        if str(category) in labels.get('category', {}):
            tags['category'] = label('category', category)
        if tags:
            out['labels'] = tags
        return out
    section = rom.loadArm9().sections[0]
    if section.ramAddress != 0x02000000:
        raise ValueError('Unsupported ARM9 address')
    arm9 = section.data
    # 下列偏移以 ARM9 的 0x02000000 为基址。星级倍率表记录
    # 0 至 3 星的百分比，例如 110 代表 110%。目录只导出基础值。
    category_kinds = struct.unpack_from('<20I', arm9, 0xEF850)
    star_percent = struct.unpack_from('<4H', arm9, 0xEF8D0)
    if category_kinds[11:] != (7, 5, 6, 4, 4, 4, 4, 4, 4) or star_percent[0] != 100:
        raise ValueError('Unsupported equipment category or star table')

    members = parse_pak(rom.getFileByName(ARCHIVE))['Members']
    items = bytes.fromhex(members[ARR_INDEX]['Data'])
    names = bytes.fromhex(members[NAM_INDEX]['Data'])
    equipment_tables = {
        index: bytes.fromhex(members[index]['Data']) for _, index, _ in TABLES.values()
    }
    records = {}
    for item_id in range(1, len(items) // 12):
        # 物品表以 12 字节为一条，首条为 ID 0 占位。
        # +0x00 名称字节偏移，+0x02 类别，+0x04 价格原值，
        # +0x06 未解码，+0x08 标志原值，+0x0A 所属装备表行号。
        # 六项均为小端 u16。价格和标志保留 ROM 原值。
        item_offset = 12 * item_id
        name_offset, category, price, _, flags, table_row = struct.unpack_from('<6H', items, item_offset)
        if category >= len(category_kinds) or category_kinds[category] not in TABLES:
            continue
        kind, member, stride = TABLES[category_kinds[category]]
        row_offset = table_row * stride
        table = equipment_tables[member]
        row = table[row_offset:row_offset + stride]
        if len(table) % stride or len(row) != stride:
            raise ValueError(f'Item {item_id} has an invalid {kind} row {table_row}')
        glyphs = read_nam_string(names, name_offset)
        # ID 是关联键，名称可能重复或有缺字。保留完整字形码，
        # 以后补字库可重新解码，无需重新定位物品。
        records[str(item_id)] = {
            'itemId': item_id,  # 存档或运行内存的装备槽可用此 ID 查找
            'name': ''.join(glyph_map.get(str(glyph), '?') for glyph in glyphs),  # 缺字以 ? 显示
            'nameGlyphs': glyphs,  # 原始名称字形码，不含结尾的零
            'kind': kind,  # 导出器给装备表分配的可读类别名
            'category': category,  # 游戏原始物品类别编号 类型：19 固定S-E、18 固定机枪、17 固定大炮、16 S-E、15 机枪、14 主炮、13 C装置、12 引擎、11 底盘
            'priceField': price,  # 物品表价格原值，卖给npc会*0.75
            'itemFlags': flags,  # 原始标志位，当前未逐位解释
            'baseStats': labelled_stats(kind, decode_stats(kind, row, arm9), category),
            'source': {
                # 两个 PakOffset 都相对于 PAK 文件起点。
                # equipmentMember 和 equipmentRow 均从 0 起算。
                # 两个 RecordHex 保留记录的每个字节，方便核对、
                # 补解码和按原始偏移生成局部修改。
                'itemRecordPakOffset': members[ARR_INDEX]['Offset'] + item_offset,
                'itemRecordHex': items[item_offset:item_offset + 12].hex(),
                'equipmentMember': member,
                'equipmentRow': table_row,
                'equipmentRecordPakOffset': members[member]['Offset'] + row_offset,
                'equipmentRecordHex': row.hex(), # 在现有 JSON 中，找到该装备的 source.equipmentRecordHex，按每两位一个字节拆开，从左数第 11 个字节就是特性。目前还没有单独导出 traitId 字段。
                # equipmentRecordHex 倒数 0100 闪避前进（增加回避、回避率），0200 闪避步行，0e00 对空能力，0a 机枪齐射，0900 大炮齐射，0b00 S-E齐射，0c00 迎击辅助，0d00 迎击能力，0800 会心一击，0700 电磁防护罩
            },
        }
    return {
        'formatVersion': 2,
        'romId': rom.idCode.decode('ascii'),
        'archive': ARCHIVE,
        'starPercent': star_percent,
        'labels': labels,  # 随目录一起导出，界面与脚本共享同一份映射
        'counts': dict(Counter(item['kind'] for item in records.values())),
        'itemsById': records,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('rom', type=Path)
    parser.add_argument('out', type=Path)
    parser.add_argument('--glyph-map', type=Path, default=GLYPH_MAP)
    parser.add_argument('--labels', type=Path, default=LABELS)
    args = parser.parse_args()
    glyph_map = json.loads(args.glyph_map.read_text(encoding='utf-8-sig'))
    labels = json.loads(args.labels.read_text(encoding='utf-8-sig'))
    catalog = build_catalog(NintendoDSRom.fromFile(str(args.rom)), glyph_map, labels)
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(catalog, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
    print(f'{len(catalog["itemsById"])} equipment items: {catalog["counts"]}')


if __name__ == '__main__':
    main()
