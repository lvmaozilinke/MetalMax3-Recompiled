"""合并中文版，按 COP 和 MSG 表长生成每图的扩展候选段。"""
import hashlib
from map_rom import R, npc_group, members, d, records, json, struct

tables = {}
for name, data in members('xls/npc').items():
    pos = 0
    while pos < len(data):
        tag, size = struct.unpack_from('<4sI', data, pos)
        pos += 8
        if pos + size > len(data):
            raise ValueError(name)
        if tag == b'NPCT':
            if size % 32:
                raise ValueError(name)
            tables[name[:-4]] = data[pos:pos+size]
        pos += size

# 世界地图分区加载，汇总所有分区供查阅，不将全图当作普通子地图。
world = {i for name, blob in members('World').items() if name.endswith('.COP')
         for i, kind, *_ in records(blob) if kind == 0x1004}
rows = []
for m in json.loads((R/'NativeMapCatalog.json').read_bytes()):
    code = m['Code'].upper()
    cop = d.get(code+'_ATT.COP')
    group = npc_group(m['Id'])
    table = tables.get(group, b'')
    count = len(table)//32
    used = sorted({i for i, kind, *_ in records(cop) if kind == 0x1004}) if cop else []
    if not m["Id"]:
        used = sorted(world)
    # 保留原版表外 COP 编号，世界地图另有独立加载流程。
    first = max(count, max(used, default=-1)+1) if cop and count and m['Id'] else 0
    # 首字在装载时变化，和 NativeNpcLifecycle 的运行时校验保持一致。
    table = b"".join(bytes(4)+table[i+4:i+32] for i in range(0,len(table),32))
    rows.append(dict(Map=m['Id'], Code=code, Group=group, Count=count, Used=used,
                     First=first, Digest=hashlib.sha256(table).hexdigest().upper() if table else ''))
(R/'NativeNpcRanges.json').write_text('[\n'+',\n'.join(json.dumps(r) for r in rows)+'\n]\n', encoding='utf8')
print(len(rows), sum(bool(r['First']) for r in rows))
