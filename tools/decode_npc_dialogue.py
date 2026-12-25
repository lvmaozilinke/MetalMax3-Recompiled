#!/usr/bin/env python3
"""Add decoded word fields to the NPC dialogue archive JSON."""

import argparse
import json
from collections import Counter
from pathlib import Path


RESOURCES = Path(__file__).resolve().parents[1] / 'src/host/NativeGame/Resources'
PADDING = {0x0020, 0x3000}


def read_json(path):
    return json.loads(path.read_text(encoding='utf-8-sig'))


def decode(words, glyphs, missing):
    segments = []
    segment = []
    has_control = False
    for token in [*words, 0]:
        code = int(token, 16) if isinstance(token, str) else token
        if code == 0:
            while segment and segment[-1][0] in PADDING:
                segment.pop()
            if segment:
                segments.append(''.join(text for _, text in segment))
                segment.clear()
            continue

        if code == 0x000A:
            text = '\n'
        elif code == 0x0024 or code < 0x0020:
            # Preserve unresolved format controls for inspection, e.g. vehicle-name substitutions.
            has_control = True
            text = f'<{code:04X}>'
        elif code in PADDING:
            text = ' ' if code == 0x0020 else '\u3000'
        else:
            text = glyphs.get(str(code))
            if not text:
                missing[code] += 1
                text = f'<{code:04X}>'
        segment.append((code, text))
    return '\n'.join(segments), has_control


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('dialogue', type=Path, nargs='?', default=RESOURCES / 'npc-dialogue-all.json')
    parser.add_argument('--glyph-map', type=Path, default=RESOURCES / 'NativeGlyphMap.json')
    parser.add_argument('--output', type=Path, help='Default: update the dialogue file in place')
    args = parser.parse_args()

    glyphs = read_json(args.glyph_map)
    dialogue = read_json(args.dialogue)
    missing = Counter()
    records_with_missing = 0
    records_with_controls = 0
    for message in dialogue['messages']:
        record_missing = Counter()
        word, has_control = decode(message['words'], glyphs, record_missing)
        message['word'] = word
        records_with_controls += has_control
        records_with_missing += bool(record_missing)
        missing.update(record_missing)
        if 'preview' in message:
            preview = message.pop('preview')
            message['preview'] = preview

    output = args.output or args.dialogue
    temporary = output.with_name(output.name + '.tmp')
    temporary.write_text(json.dumps(dialogue, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
    temporary.replace(output)
    print(f"Records: {len(dialogue['messages'])}. Glyph map entries: {len(glyphs)}.")
    print(f'Records with missing glyphs: {records_with_missing}. Distinct missing codes: {len(missing)}.')
    print(f'Records with unresolved controls: {records_with_controls}.')


if __name__ == '__main__':
    main()
