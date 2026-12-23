#!/usr/bin/env python3
"""从 MM3 v5 即时存档导出玩家战车菜单中的装备、货物和炮弹。

读取布局与 NativeGameMemory、NativeVehicleService 一致。装备槽和
载货格用物品 ID 查项目的物品名表，并保留 ARM9 地址和原始记录。
"""

import argparse
import json
from pathlib import Path
import struct


RESOURCES = Path(__file__).resolve().parents[1] / 'src/host/NativeGame/Resources'
RAM_BASE = 0x02000000
MENU = 0x021A47F0
VEHICLE_BASE = 0x021A1B8C
VEHICLE_STRIDE = 0x256
SLOT_SIZE = 0x14
SLOT_LABELS = ('底盘', 'C装置', '引擎1', '引擎2', '装备1', '装备2', '装备3', '装备4', '装备5')


def read_ram(path):
    with path.open('rb') as stream:
        magic, version, size = struct.unpack('<IIi', stream.read(12))
        if (magic, version) != (0x4D4D3354, 5) or not 12 <= size <= 64 * 1024 * 1024:
            raise ValueError('不支持的即时存档头')
        machine = stream.read(size)
    if len(machine) != size:
        raise ValueError('即时存档的机器状态被截断')
    magic, _, count = struct.unpack_from('<IIi', machine)
    if magic != 0x4D4D3353:
        raise ValueError('无效的机器状态')
    offset = 12
    for _ in range(count):
        # BinaryWriter 字符串前缀是 7-bit 编码的 UTF-8 字节数。
        length = 0
        for shift in range(0, 35, 7):
            value = machine[offset]
            offset += 1
            length |= (value & 0x7F) << shift
            if value < 0x80:
                break
        else:
            raise ValueError('无效的状态块名称长度')
        key = machine[offset:offset + length]
        offset += length
        size = struct.unpack_from('<i', machine, offset)[0]
        offset += 4
        if size < 0 or offset + size > len(machine):
            raise ValueError('无效的状态块长度')
        if key == b'mainMemory' and size >= 0x400000:
            return machine[offset:offset + 0x400000]
        offset += size
    raise ValueError('即时存档中找不到 4 MiB 主存')


def export_vehicles(ram, catalog, glyph_map):
    def decode(glyphs):
        chars = []
        for glyph in glyphs:
            if glyph == 0:
                break
            chars.append(glyph_map.get(str(glyph), '?'))
        return ''.join(chars)

    def read(fmt, address):
        return struct.unpack_from(fmt, ram, address - RAM_BASE)

    def slot_at(address, index):
        raw = ram[address - RAM_BASE:address - RAM_BASE + SLOT_SIZE]
        item_id, = struct.unpack_from('<H', raw)
        glyphs = catalog.get(item_id, {}).get('NameGlyphs', [])
        return {
            'slot': index, 'itemId': item_id, 'name': decode(glyphs),
            'nameGlyphs': glyphs, 'address': f'0x{address:08X}', 'rawHex': raw.hex(),
        }

    vehicles = []
    for menu_row in range(12):
        if read('<I', MENU + 0xC8 + menu_row * 4)[0] != 2:
            continue
        vehicle_id, = read('<I', MENU + 0x98 + menu_row * 4)
        if vehicle_id >= 20:
            continue
        address = VEHICLE_BASE + vehicle_id * VEHICLE_STRIDE
        glyphs = read('<8H', address)
        equipment = []
        for index, label in enumerate(SLOT_LABELS):
            slot_address = address + 0x14 + index * SLOT_SIZE
            slot = slot_at(slot_address, index)
            status, = read('<B', slot_address + 6)
            slot.update(label=label, status=status if slot['itemId'] else None)
            equipment.append(slot)

        capacity, = read('<B', address + 0x20)
        cargo = [
            slot_at(address + 0xC8 + index * SLOT_SIZE, index)
            for index in range(min(capacity, 18))
        ]
        ammo = []
        for index in range(13):
            shell_id, count = read('<BB', 0x021A1DBC + vehicle_id * VEHICLE_STRIDE + index * 2)
            if shell_id:
                ammo.append({'shellId': shell_id, 'quantity': count})

        vehicles.append({
            'menuRow': menu_row, 'vehicleId': vehicle_id, 'name': decode(glyphs),
            'nameGlyphs': glyphs, 'cargoCapacity': capacity,
            'usedCargoSlots': sum(bool(slot['itemId']) for slot in cargo),
            'equipment': equipment, 'cargo': cargo, 'specialAmmo': ammo,
        })
    return vehicles


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('state', type=Path)
    parser.add_argument('out', type=Path)
    args = parser.parse_args()
    if args.state.resolve() == args.out.resolve():
        parser.error('输出路径必须与即时存档不同')
    glyphs = json.loads((RESOURCES / 'NativeGlyphMap.json').read_text(encoding='utf-8-sig'))
    catalog = json.loads((RESOURCES / 'NativeItemCatalog.json').read_text(encoding='utf-8-sig'))
    vehicles = export_vehicles(read_ram(args.state), {row['Id']: row for row in catalog}, glyphs)
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps({
        'formatVersion': 1, 'saveFile': args.state.name, 'vehicles': vehicles,
    }, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
    print(f'导出 {len(vehicles)} 辆战车')


if __name__ == '__main__':
    main()
