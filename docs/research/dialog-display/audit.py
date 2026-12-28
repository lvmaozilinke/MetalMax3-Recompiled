"""只读核验本地中文版 LC12 和 NPC 导出。仓库根目录运行，Python 3.10+。"""
import hashlib
import json
import re
import struct
import sys
from collections import Counter, defaultdict
from pathlib import Path

sys.path.insert(0, 'tools')
from decode_npc_dialogue import decode


def resource(name):
    data = (Path('src/host/NativeGame/Resources') / (name + '.json')).read_bytes()
    print(name, hashlib.sha256(data).hexdigest()[:16])
    return json.loads(data.decode('utf-8-sig'))


def nitro_files(rom):
    fnt, _, fat = struct.unpack_from('<III', rom, 64)

    def walk(directory, prefix):
        off, index = struct.unpack_from('<IH', rom, fnt + 8 * (directory & 4095))
        p = fnt + off
        while rom[p]:
            flag = rom[p]
            n = flag & 127
            name = prefix + rom[p+1:p+1+n].decode('latin1').lower()
            p += 1 + n
            if flag & 128:
                yield from walk(struct.unpack_from('<H', rom, p)[0], name + '/')
                p += 2
            else:
                start, end = struct.unpack_from('<II', rom, fat + 8 * index)
                yield name, (index, start, end)
                index += 1
    return dict(walk(0, ''))


def chunks(data, start, end, includes_header):
    while start + 8 <= end:
        tag, size = struct.unpack_from('<4sI', data, start)
        stop = start + size + (0 if includes_header else 8)
        assert start + 8 <= stop <= end, (tag, start, stop)
        yield tag, start + 8, stop
        start = stop


def font_codes(font):
    assert font[:4] == b'RTFN'
    codes = {}
    widths = set()
    for tag, p, end in chunks(font, 16, len(font), True):
        if tag == b'PLGC':
            width, height, stride = struct.unpack_from('<BBH', font, p)
            cells = font[p+8:end]
        if tag == b'HDWC':
            first, last = struct.unpack_from('<HH', font, p)
            widths.update(range(first, last+1))
        if tag != b'PAMC':
            continue
        a, b, mode = struct.unpack_from('<HHH', font, p)
        values = [x for x, in struct.iter_unpack('<H', font[p+12:end])]
        if mode == 0:
            codes.update((i, values[0]+i-a) for i in range(a, b+1))
        elif mode == 1:
            codes.update((i, values[i-a]) for i in range(a, b+1) if values[i-a] != 65535)
        elif mode == 2:
            codes.update((values[2*i+1], values[2*i+2]) for i in range(values[0]))
        else:
            raise ValueError(mode)
    assert set(codes.values()) == widths == set(range(len(codes)))
    assert len(cells) >= stride * len(codes)
    print('cell width, height, bytes, mappings', width, height, stride, len(codes))
    return {k: cells[v*stride:(v+1)*stride] for k, v in codes.items()}


def messages(pak):
    count, table = struct.unpack_from('<HH', pak)
    for member in range(count):
        size, start = struct.unpack_from('<II', pak, table + 8*member)
        parts = {t: (a, b) for t, a, b in chunks(pak, start, start+size, False)}
        a, b = parts[b'TCRC']
        base, end = parts[b'TEXT']
        rows = sorted((off, mid) for mid, off in struct.iter_unpack('<II', pak[a:b]))
        if not rows:
            print('empty TCRC member, TEXT bytes', member, end-base)
            continue
        assert rows[0][0] == 0
        for (off, mid), (stop, _) in zip(rows, rows[1:] + [(end-base, None)]):
            assert off < stop <= end-base
            words = [w for w, in struct.iter_unpack('<H', pak[base+off:base+stop])]
            yield (member, mid, off, base+off), words


def arm_literals(rom):
    start, _, base, size = struct.unpack_from('<4I', rom, 32)
    def word(addr):
        assert base <= addr <= base + size - 4
        return struct.unpack_from('<I', rom, start + addr - base)[0]
    # Thumb LDR literal 按对齐后的 PC+4 加立即数定位，防止误用其他版本地址。
    for pc in (0x0201C060, 0x02025394, 0x020253AC, 0x02058310, 0x02058372,
               0x02058378, 0x020583D0, 0x0205848C, 0x020584CA, 0x02058A62,
               0x02058A7E, 0x0205C000, 0x0205C104, 0x0205D2BC, 0x0206FC90):
        ins = word(pc) & 65535
        assert ins & 0xF800 == 0x4800, hex(pc)
        literal = ((pc + 4) & ~3) + 4 * (ins & 255)
        print(f'{pc:08X} literal {literal:08X} -> {word(literal):08X}')
    table = word(0x0201C070)
    print('draw/clear/fill', [hex(word(table+i) & ~1) for i in (0, 4, 8)])


def audit():
    rom = Path('dist/data/mm3.nds').read_bytes()
    print('ROM SHA256', hashlib.sha256(rom).hexdigest())
    files = nitro_files(rom)

    def load(name):
        index, start, end = files[name]
        print(name, index, end-start)
        return rom[start:end]

    glyphs = resource('NativeGlyphMap')
    exported = resource('npc-dialogue-all')['messages']
    old = resource('npc-dialogue-missing-glyphs')
    print('historical missing, still absent', len(old), sum(str(x['code']) not in glyphs for x in old))
    cells = font_codes(load('lc12.nftr'))
    assert set(cells) == set(map(int, glyphs))
    by_cell = defaultdict(set)
    for k, cell in cells.items():
        by_cell[cell].add(glyphs[str(k)])
    boxes = {int(k) for k, v in glyphs.items() if v == '□'}
    print('unique labels, cells, multi-label cells, square cells', len(set(glyphs.values())),
          len(by_cell), sum(len(v)>1 for v in by_cell.values()), len({cells[k] for k in boxes}))
    rows = dict(messages(load('xls/npc/pack_data.pak')))
    ids = {k[1] for k in rows}
    freq = Counter(w for words in rows.values() for w in words)
    print('members, records, ids, words, unique words', len({k[0] for k in rows}), len(rows), len(ids), freq.total(), len(freq))
    print('outside CMAP', {k:v for k,v in freq.items() if k not in cells})
    print('square codes, occurrences, affected rows', len(boxes & freq.keys()), sum(freq[k] for k in boxes),
          sum(not boxes.isdisjoint(v) for v in rows.values()))
    labels = defaultdict(set)
    changed = []
    controls = 0
    keys = set()
    for x in exported:
        key = (x['member'], int(x['id'], 16), x['textOffset'], x['archiveOffset'])
        assert key not in keys and rows[key] == [int(t,16) for t in x['words']], key
        keys.add(key)
        labels[key[1]].add(x['word'])
        text, control = decode(x['words'], glyphs, Counter())
        controls += control
        if text != x['word']:
            changed.append(key)
    accepted = {i for i,v in labels.items() if len(v)==1 and all(t.strip() and not re.search(r'<[0-9A-Fa-f]{4}>',t) for t in v)}
    print('matched rows, members, ids, controls, accepted ids', len(keys), len({k[0] for k in keys}), len(labels), controls, len(accepted))
    print('unlisted rows, new ids, missing members', len(rows)-len(keys), len(ids-labels.keys()), sorted({k[0] for k in rows}-{k[0] for k in keys}))
    print('changed rows, of which accepted', len(changed), sum(k[1] in accepted for k in changed))
    arm_literals(rom)
    if '--details' in sys.argv:
        for member, mid, off, pos in changed:
            print(f'changed member={member} id={mid:08X} TEXT={off} PAK={pos} accepted={mid in accepted}')
        for k in sorted(boxes):
            print(f'square code={k:04X} occurrences={freq[k]}')


if __name__ == '__main__':
    audit()
