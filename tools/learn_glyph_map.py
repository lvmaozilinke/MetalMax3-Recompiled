#!/usr/bin/env python3
"""Learn glyph->character mappings from known item names.

Usage:
    python tools/learn_glyph_map.py mappings.json

mappings.json format: {"<item id>": "<displayed Chinese name>", ...}
The script aligns each name with the item's NameGlyphs from NativeItemCatalog.json.
Conflicting mappings are skipped and reported.
"""
import json
import sys
from collections import defaultdict
from pathlib import Path

MAP_PATH = Path('src/host/NativeGame/Resources/NativeGlyphMap.json')
CAT_PATH = Path('src/host/NativeGame/Resources/NativeItemCatalog.json')


def main():
    pairs = json.loads(Path(sys.argv[1]).read_text(encoding='utf-8'))
    catalog = json.loads(CAT_PATH.read_text(encoding='utf-8'))
    glyph_map = json.loads(MAP_PATH.read_text(encoding='utf-8'))
    votes = defaultdict(list)
    conflicts = []
    for item_id, name in pairs.items():
        row = catalog[int(item_id) - 1]
        glyphs = row['NameGlyphs']
        if len(glyphs) != len(name):
            print(f'ID {item_id}: glyph count {len(glyphs)} != name length {len(name)}: {name}')
            continue
        for code, ch in zip(glyphs, name):
            votes[code].append(ch)
    added = 0
    for code_str, chars in votes.items():
        code = int(code_str)
        char = chars[0]
        if len(set(chars)) > 1:
            conflicts.append((hex(code), chars))
            continue
        if code_str in glyph_map and glyph_map[code_str] != char:
            conflicts.append((hex(code), [glyph_map[code_str], char]))
            continue
        if code_str not in glyph_map:
            glyph_map[code_str] = char
            added += 1
    MAP_PATH.write_text(json.dumps(glyph_map, ensure_ascii=False, separators=(',', ':')),
                        encoding='utf-8')
    print(f'added={added} total={len(glyph_map)} conflicts={len(conflicts)}')
    for item in conflicts[:20]:
        print('conflict', item)


if __name__ == '__main__':
    main()
