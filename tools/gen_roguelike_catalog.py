"""Build the read-only original-game catalog used by the roguelike editors.

Values come from the extracted MM3 ROM tables.  Display names are only admitted
when a workbook monster row and that monster's three native drop slots agree.
"""
from pathlib import Path
import json, re, struct
import openpyxl

ROOT = Path(__file__).resolve().parents[1]
TABLES = ROOT / 'build/rom_tables'
BOOK = Path(r'C:\Users\WETALWAX\Documents\MMProject\MetalMaxRoguelike\Doc\原版数据表格\重装机兵3\重装机兵3数据.xlsx')

def read_items():
    arr = (TABLES / 'ITEMLIST.ARR').read_bytes()
    nam = (TABLES / 'ITEMLIST.NAM').read_bytes()
    out = []
    for i in range(len(arr) // 12):
        name_off, cat, _, price, f0, f1, detail = struct.unpack_from('<HBBIBBH', arr, i * 12)
        # NAM records store u16 glyph IDs ending in 0x0000.  The ITEMLIST name
        # field is already a byte offset into that pool (it is not *2).  The
        # glyph text itself is not Unicode; only expose its count here.
        pos = name_off
        glyph_count = 0
        while pos + 1 < len(nam) and struct.unpack_from('<H', nam, pos)[0] and glyph_count < 64:
            glyph_count += 1; pos += 2
        out.append(dict(id=i, cat=cat, price=price, flags=[f0, f1], detail=detail, glyphCount=glyph_count, name=''))
    return out

def read_monsters():
    arr = (TABLES / 'ENE_MONSTER.ARR').read_bytes()
    out = []
    for i in range(len(arr) // 108):
        r = arr[i*108:(i+1)*108]
        stats = list(struct.unpack_from('<6H', r, 4))
        drops = [list(struct.unpack_from('<HH', r, off)) for off in (0x60, 0x64, 0x68)]
        out.append(dict(id=i, lvl=r[0x15], hp=stats[0], atk=stats[1], defense=stats[2], spd=stats[3],
                        exp=stats[4], money=stats[5], drops=[d for d in drops if d[0]], name=''))
    return out

def clean_drop(s):
    s = str(s or '').strip()
    if not s or s == '-': return ''
    s = s.split('\n')[0].strip()
    s = re.sub(r'\s*[（(][^()（）]*[)）]\s*$', '', s).strip()
    return s

w = openpyxl.load_workbook(BOOK, read_only=True, data_only=True)
items = read_items(); monsters = read_monsters(); mon = {m['id']: m for m in monsters}
names = {}; conflicts = set(); matched = 0
ws = w['怪物列表']
for row in ws.iter_rows(min_row=2, values_only=True):
    try: mid = int(row[0])
    except (TypeError, ValueError): continue
    m = mon.get(mid)
    if not m or m['name']: continue
    cn = str(row[3] or '').strip()
    if cn: m['name'] = cn
    # Columns 11..13 are the three physical drop slots; later columns describe habitat/affinities.
    ds = [clean_drop(row[c]) for c in range(11, min(len(row), 14))]
    ds = [d for d in ds if d]
    ids = [d[0] for d in m['drops']]
    if len(ds) != len(ids): continue
    matched += 1
    for iid, nm in zip(ids, ds):
        if iid <= 0 or iid >= len(items) or not nm: continue
        old = names.get(iid)
        if old and old != nm: conflicts.add(iid)
        else: names[iid] = nm
for iid in conflicts: names.pop(iid, None)
for iid, nm in names.items(): items[iid]['name'] = nm
catalog = dict(source='MM3 ROM tables + physical workbook; see tools/gen_roguelike_catalog.py', items=items, monsters=monsters)
dst = ROOT / 'src/host/Roguelike/roguelike_catalog.json'
dst.write_text(json.dumps(catalog, ensure_ascii=False, separators=(',', ':')), encoding='utf-8')
print('items', len(items), 'named', len(names), 'monsters', len(monsters), 'named monsters', sum(bool(m['name']) for m in monsters), 'aligned drop rows', matched, 'ambiguous names rejected', len(conflicts), 'bytes', dst.stat().st_size)
