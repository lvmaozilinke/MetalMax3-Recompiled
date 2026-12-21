#!/usr/bin/env python3
"""Export MM3 native encounter metadata using the MM3 modkit's ROM and PAK readers."""

import argparse
from collections import Counter, defaultdict
import csv
import json
from pathlib import Path
import struct
import sys


def u16(data, offset):
    return struct.unpack_from('<H', data, offset)[0]


def read_terrain(rom, pak_members, backgrounds):
    terrain = {}
    for archive in ('World', 'SubMap'):
        for name, data in pak_members(rom.getFileByName(f'{archive}/pack_data.pak')).items():
            if not name.endswith('_ATT.COL') or data[:8] != b'LOC.200V':
                continue
            entries = Counter()
            for chunk in range(struct.unpack_from('<I', data, 8)[0]):
                size, offset = struct.unpack_from('<II', data, 32 + chunk * 8)
                records = u16(data, offset)
                if 20 + 12 * records > size or offset + size > len(data):
                    raise ValueError(f'Invalid terrain chunk in {name}')
                for index in range(records):
                    flags, background, area = struct.unpack_from('<HBB', data, offset + 20 + 12 * index)
                    if flags & 0x7D80 == 0 and background in backgrounds:
                        entries[area, background] += 1
            code = name.removesuffix('_ATT.COL')
            terrain['WORLDMAP' if archive == 'World' and code == 'WORLD' else code] = entries
    return terrain


def build_catalog(rom, pak_members, native_string, sdat, names):
    section = rom.loadArm9().sections[0]
    arm9 = section.data
    if section.ramAddress != 0x02000000:
        raise ValueError('Unsupported ARM9 address')
    data = pak_members(rom.getFileByName('xls/data/pack_data.pak'))
    map_assets = pak_members(rom.getFileByName('Battle/MAP/pack_data.pak'))
    backgrounds = {i for i in range(1, 256) if f'BGB{i:02d}.MOG' in map_assets and f'BGB{i:02d}.FMA' in map_assets}
    terrain = read_terrain(rom, pak_members, backgrounds)
    area_backgrounds = defaultdict(Counter)
    for entries in terrain.values():
        for (area, background), count in entries.items():
            if area:
                area_backgrounds[area][background] += count

    # FUN_0208883C branches begin with MOVS r0, #BGM.
    tracks = {i: arm9[0x88856 + u16(arm9, 0x88854 + 2 * i)] for i in range(28)}
    formations = {}
    enemy_formations = defaultdict(list)
    for i in range(1, 266):
        offset = 0xE9F68 + i * 22
        groups = [dict(MonsterId=monster, Count=count)
                  for monster, count in struct.iter_unpack('<HH', arm9[offset:offset + 16]) if monster and count]
        music_type, layout, bg = arm9[offset + 18:offset + 21]
        formation = dict(Id=i, Enemies=groups, Layout=layout, BackgroundId=bg if bg in backgrounds else None,
                         BgmId=tracks.get(music_type, 6))
        formations[i] = formation
        for monster in {group['MonsterId'] for group in groups}:
            enemy_formations[monster].append(formation)

    enemy_areas = defaultdict(set)
    for area in range(1, 123):
        offset = 0xE8D24 + area * 38
        rule = 0x10C218 + arm9[offset] * 112
        for slot in range(16):
            kind, weight = arm9[rule + slot], arm9[rule + 16 + slot]
            entry = u16(arm9, offset + 6 + slot * 2)
            if weight and kind < 3 and 1 <= entry <= 514:
                enemy_areas[entry].add(area)
            elif weight and kind == 3 and entry in formations:
                for group in formations[entry]['Enemies']:
                    enemy_areas[group['MonsterId']].add(area)

    bounties = []
    enemy_bounties = defaultdict(list)
    for bounty in range(1, 31):
        offset = 0xE65F0 + bounty * 16
        formation = arm9[offset + 8]
        if bounty == 12 and formation == 2:
            formation = 91
        bounties.append(dict(Id=bounty, Reward=struct.unpack_from('<I', arm9, offset)[0], FormationId=formation))
        for monster in {group['MonsterId'] for group in formations[formation]['Enemies']}:
            enemy_bounties[monster].append(bounty)

    monsters, map_table = data['ENE_MONSTER.ARR'], data['MAP_INFO.ARR']
    if len(monsters) != 515 * 108 or len(map_table) != 363 * 20:
        raise ValueError('Unsupported monster or map table layout')
    enemies = []
    for i in range(1, 515):
        offset = i * 108
        glyphs = native_string(data['ENE_MONSTER.NAM'], u16(monsters, offset))
        model, hp, attack, defense, speed, experience, money = struct.unpack_from('<7H', monsters, offset + 2)
        areas = sorted(enemy_areas[i])
        choices = [area_backgrounds[area] for area in areas if area_backgrounds[area]]
        votes = Counter(max(choice, key=lambda bg: (choice[bg], -bg)) for choice in choices)
        related = enemy_formations[i]
        enemies.append(dict(Id=i, Name=names.get('Enemies', {}).get(str(i), ''), NameGlyphs=glyphs,
                            Level=monsters[offset + 21], Hp=hp, Attack=attack, Defense=defense, Speed=speed,
                            Experience=experience, Money=money, ModelId=model, ModelVariant=monsters[offset + 18],
                            Drops=[dict(ItemId=u16(monsters, offset + d), Weight=u16(monsters, offset + d + 2))
                                   for d in (96, 100, 104)], EncounterAreaIds=areas,
                            FormationIds=[row['Id'] for row in related],
                            HabitatBackgroundIds=sorted({bg for choice in choices for bg in choice}),
                            FormationBackgroundIds=sorted({row['BackgroundId'] for row in related if row['BackgroundId']}),
                            FormationBgmIds=sorted({row['BgmId'] for row in related}), BountyIds=enemy_bounties[i],
                            PreferredBackgroundId=max(votes, key=lambda bg: (votes[bg], -bg), default=None)))

    maps = []
    map_codes = data['MAP_INFOA.NAM']
    for i in range(363):
        offset = i * 20
        start = u16(map_table, offset + 4)
        code = bytes(map_codes[start:map_codes.index(0, start)]).decode('ascii')
        glyphs = native_string(data['MAP_INFOW.NAM'], u16(map_table, offset + 2))
        entries = terrain.get('WORLDMAP' if i == 0 else code.upper(), {})
        maps.append(dict(Id=i, Code=code, Name=names.get('FieldMaps', {}).get(str(i), ''), NameGlyphs=glyphs,
                         EncounterAreaIds=sorted({area for area, _ in entries if area}),
                         BackgroundIds=sorted({bg for _, bg in entries})))
    scenes = [dict(Id=i, Asset=f'BGB{i:02d}',
                   TerrainCodes=sorted(code for code, entries in terrain.items() if any(bg == i for _, bg in entries)),
                   FormationIds=[row['Id'] for row in formations.values() if row['BackgroundId'] == i])
              for i in sorted(backgrounds)]

    music = []
    sound = sdat(rom.getFileByName('mm3sound.sdat'))
    for game_id, sequence in enumerate(struct.unpack_from('<38h', arm9, 0xF922C)):
        if sequence >= 0:
            symbol, _ = sound.sequences[sequence]
            if not symbol.startswith('BGM_'):
                raise ValueError(f'Invalid BGM sequence {sequence}')
            music.append(dict(Id=game_id, SequenceId=sequence, Symbol=symbol, Kind='BGM',
                              FormationTypes=[kind for kind, track in tracks.items() if track == game_id]))
    for sequence, (symbol, _) in enumerate(sound.sequences):
        if symbol.startswith('ME_'):
            music.append(dict(Id=sequence, SequenceId=sequence, Symbol=symbol, Kind='Jingle', FormationTypes=[]))
    for stream, (symbol, _) in enumerate(sound.streams):
        music.append(dict(Id=stream, SequenceId=stream, Symbol=symbol, Kind='Stream', FormationTypes=[]))
    return dict(Enemies=enemies, FieldMaps=maps, Backgrounds=scenes, Music=music,
                Formations=list(formations.values()), Bounties=bounties)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('rom', type=Path)
    parser.add_argument('--modkit', required=True, type=Path)
    parser.add_argument('--out', required=True, type=Path)
    parser.add_argument('--names', type=Path, help='Optional display names keyed by Enemies/FieldMaps and ID')
    parser.add_argument('--csv-dir', type=Path)
    args = parser.parse_args()
    guide = args.modkit / 'vendor' / 'mm3_guide'
    sys.path[:0] = [str(guide), str(guide / 'vendor')]
    from ndspy.rom import NintendoDSRom
    from ndspy.soundArchive import SDAT
    from portable_resources import native_string, pak_members

    names = json.loads(args.names.read_text(encoding='utf-8-sig')) if args.names else {}
    catalog = build_catalog(NintendoDSRom.fromFile(str(args.rom)), pak_members, native_string, SDAT, names)
    args.out.parent.mkdir(parents=True, exist_ok=True)
    sections = []
    newline = chr(10)
    for key, rows in catalog.items():
        lines = (',' + newline).join('    ' + json.dumps(row, ensure_ascii=False, separators=(',', ':')) for row in rows)
        sections.append(f'  "{key}": [{newline}{lines}{newline}  ]')
    args.out.write_text('{' + newline + (',' + newline).join(sections) + newline + '}' + newline, encoding='utf-8')
    if args.csv_dir:
        args.csv_dir.mkdir(parents=True, exist_ok=True)
        for key, rows in catalog.items():
            with (args.csv_dir / f'{key}.csv').open('w', encoding='utf-8-sig', newline='') as file:
                writer = csv.DictWriter(file, fieldnames=rows[0].keys())
                writer.writeheader()
                for row in rows:
                    writer.writerow({k: json.dumps(v, ensure_ascii=False) if isinstance(v, list) else v for k, v in row.items()})
    print(', '.join(f'{key}={len(rows)}' for key, rows in catalog.items()))


if __name__ == '__main__':
    main()
