#!/usr/bin/env python3
"""Dump members of a Metal Max 3 `pack_data.pak` archive without the modkit.

Usage:
    python tools/export_pak_members.py dist/data/mm3.nds xls/data/pack_data.pak out_dir

The PAK layout used by this game is:
    u16 member_count, u16 data_table_offset, u16 reserved, u16 name_pool_size
    name_pool_size bytes of NUL-terminated ASCII name fragments
    data table: member_count u32 values, alternating (size, offset) pairs
"""
import argparse
import json
import struct
from pathlib import Path

from ndspy.rom import NintendoDSRom


def parse_pak(data: bytes):
    count, table_off, _, name_pool_size = struct.unpack_from('<HHHH', data, 0)
    name_pool = data[8:8 + name_pool_size]
    names = []
    pos = 0
    while pos < len(name_pool):
        end = name_pool.find(b'\0', pos)
        if end < 0:
            break
        names.append(name_pool[pos:end].decode('ascii', 'replace'))
        pos = end + 1

    values = struct.unpack_from('<%dI' % count, data, table_off)
    members = []
    for i in range(0, count - 1, 2):
        size, offset = values[i], values[i + 1]
        members.append(dict(Index=len(members), Offset=offset, Size=size,
                            Data=data[offset:offset + size].hex()))
    return dict(NameFragments=names, DataTableOffset=table_off,
                NamePoolSize=name_pool_size, Members=members)


def nam_strings(blob: bytes):
    """Split a NAM blob into NUL-terminated u16 glyph sequences."""
    out = []
    pos = 0
    while pos + 2 <= len(blob):
        end = pos
        while end + 2 <= len(blob) and struct.unpack_from('<H', blob, end)[0] != 0:
            end += 2
        if end >= len(blob):
            break
        glyphs = list(struct.unpack_from('<%dH' % ((end - pos) // 2), blob, pos))
        out.append(dict(ByteOffset=pos, Glyphs=glyphs))
        pos = end + 2
    return out


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('rom', type=Path)
    parser.add_argument('member', help='ROM path of the PAK file, e.g. xls/data/pack_data.pak')
    parser.add_argument('out', type=Path)
    args = parser.parse_args()

    rom = NintendoDSRom.fromFile(str(args.rom))
    pak = parse_pak(rom.getFileByName(args.member))
    args.out.mkdir(parents=True, exist_ok=True)
    (args.out / 'pak_index.json').write_text(
        json.dumps(pak, ensure_ascii=False, indent=2), encoding='utf-8')

    for member in pak['Members']:
        blob = bytes.fromhex(member['Data'])
        strings = nam_strings(blob)
        if len(strings) >= 5:
            path = args.out / f'member_{member["Index"]:02d}_nam.json'
            path.write_text(json.dumps(strings, ensure_ascii=False), encoding='utf-8')
    print(f'members={len(pak["Members"])} fragments={len(pak["NameFragments"])}')


if __name__ == '__main__':
    main()
