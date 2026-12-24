#!/usr/bin/env python3
"""Export Metal Max 3 item names / prices from xls/data/pack_data.pak.

Layout verified from the ROM:
  member 18 (0x278c0, 0x4b54) = item ARR: 12-byte records starting at byte 12
      +0 u16 name offset into member 19's NAM blob
      +2 u16 item category
      +4 u16 price
      +6 u16 unknown
      +8 u16 flags
      +10 u16 unknown
  member 19 (0x2c414, 0x601c) = item NAM: NUL-terminated u16 glyph sequences
"""
import argparse
import json
import struct
from pathlib import Path

from ndspy.rom import NintendoDSRom

ARR_INDEX = 18
NAM_INDEX = 19
SIZES = [0x6458, 0x133e, 0x49a, 0x18e, 0x16e, 0x1b80, 0x5314, 0x1e0,
         0xd944, 0x174e, 0x384, 0x1830, 0x280, 0x4de, 0x5dbe, 0x1108,
         0x134, 0x18, 0x4b54, 0x601c, 0xec, 0x1c5c, 0xc2e, 0x30e, 0xa1e, 0x388]
OFFSETS = [0x56a, 0x69c2, 0x7d00, 0x819a, 0x8328, 0x8496, 0xa016, 0xf32a,
           0xf50a, 0x1ce4e, 0x1e59c, 0x1e920, 0x20150, 0x203d0, 0x208ae,
           0x2666c, 0x27774, 0x278a8, 0x278c0, 0x2c414, 0x32430, 0x3251c,
           0x34178, 0x34da6, 0x350b4, 0x3543c]


def read_nam_string(blob: bytes, offset: int):
    end = offset
    while end + 2 <= len(blob) and struct.unpack_from('<H', blob, end)[0] != 0:
        end += 2
    if end >= len(blob):
        return []
    return list(struct.unpack_from('<%dH' % ((end - offset) // 2), blob, offset))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('rom', type=Path)
    parser.add_argument('out', type=Path)
    args = parser.parse_args()

    rom = NintendoDSRom.fromFile(str(args.rom))
    pak = rom.getFileByName('xls/data/pack_data.pak')
    arr = pak[OFFSETS[ARR_INDEX]:OFFSETS[ARR_INDEX] + SIZES[ARR_INDEX]]
    nam = pak[OFFSETS[NAM_INDEX]:OFFSETS[NAM_INDEX] + SIZES[NAM_INDEX]]

    records = []
    # 实测（玩家名单 × 存档槽位 ID × 字形长度三重核对）：背包 ID = 数组下标 + 1。
    # 注意：0x0219F918 等槽位里写的就是真实物品 ID，金手指 0x6312 的低字节 0x12=18
    # 对应游戏里显示的「变异萝卜的叶子」，即目录第 18 条。
    for item_id in range(1, (len(arr) - 12) // 12 + 1):
        base = 12 + (item_id - 1) * 12
        name_off, category, price, unknown1, flags, unknown2 = struct.unpack_from('<6H', arr, base)
        glyphs = read_nam_string(nam, name_off) if name_off < len(nam) else []
        records.append(dict(Id=item_id, NameGlyphs=glyphs, Category=category,
                            Price=price, Flags=flags))
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(records, ensure_ascii=False, separators=(',', ':')),
                        encoding='utf-8')
    print(f'items={len(records)} named={sum(1 for r in records if r["NameGlyphs"])}')


if __name__ == '__main__':
    main()
