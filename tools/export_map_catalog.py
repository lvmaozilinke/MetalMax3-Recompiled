"""导出 MM3 合并中文版地图表和 COP 对象。无第三方依赖，在仓库根目录运行。"""
import csv
from map_rom import R, struct, json, d, xls, table, members, records
glyph = json.loads((R / 'NativeGlyphMap.json').read_text('utf-8-sig'))
# LC12.NFTR 字形人工校对，仅覆盖地图名称中的缺字，不改全局码表。
glyph.update({str(k): v for k, v in {21636: '锈', 21047: '嚯', 21375: '博', 21299: '质', 25239: '寨', 26066: '攀', 25265: '墟', 20506: '试'}.items()})
if len(table) != 363 * 20:
    raise ValueError('不支持的 MAP_INFO 布局')
result = []
for i in range(363):
    name, code = struct.unpack_from('<HH', table, i * 20 + 2)
    key = xls['MAP_INFOA.NAM'][code:].split(b'\x00')[0].decode('ascii')
    text = ''
    while (g := struct.unpack_from('<H', xls['MAP_INFOW.NAM'], name)[0]):
        text += glyph[str(g)]
        name += 2
    resource = key.upper() + '_ATT.COP'
    blob = d.get(resource)
    points = []
    if blob:
        for number, kind, x, y, z, flags in records(blob):
            if kind == 0x1002:
                points.append(dict(Id=number, X=x, Y=y, Z=z, Flags=flags))
    result.append(dict(Id=i, Code=key, Name=text, HasCop=bool(blob), Entrances=points))
# 保留同名异图和未映射的资源。世界分区号不等同于入口号。
world = members('World')
with open('docs/research/dialog-display/MapObjects.csv', 'w', newline='', encoding='utf-8-sig') as stream:
    writer = csv.writer(stream, lineterminator='\n')
    writer.writerow(['资源', '对象编号', '类型', 'X', 'Y', 'Z', '原始标志'])
    for group, archive in [('SubMap', d), ('World', world)]:
        for path, blob in archive.items():
            if path.endswith('.COP'):
                for number, kind, x, y, z, flags in records(blob):
                    writer.writerow([group + '/' + path, number, hex(kind), x, y, z, hex(flags)])
with open('docs/research/dialog-display/MapEntrances.csv', 'w', newline='', encoding='utf-8-sig') as stream:
    writer = csv.writer(stream, lineterminator='\n')
    writer.writerow(['地图ID', '代码', '名称', '入口对象ID', 'X', 'Y', 'Z', '原始标志', '资源状态'])
    for row in result:
        for entry in row['Entrances'] or [{}]:
            writer.writerow([row['Id'], row['Code'], row['Name'], *[entry.get(k, '') for k in ('Id', 'X', 'Y', 'Z', 'Flags')], '存在' if row['HasCop'] else '无同名COP'])
(R / 'NativeMapCatalog.json').write_text('[\n' + ',\n'.join((json.dumps(row, ensure_ascii=False) for row in result)) + '\n]\n', 'utf8')
print(len(result), sum((len(row['Entrances']) for row in result)))
