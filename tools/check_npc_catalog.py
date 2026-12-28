"""在仓库根目录运行。只读检查合并中文版 NPC 目录和可选的现有即时存档。"""
from pathlib import Path
import json
import struct
import sys

rows = json.loads(Path('src/host/NativeGame/Resources/NativeNpcCatalog.json').read_text('utf8'))
located = {(e['Map'], e['Local']): e for e in rows if e['Map'] >= 0}
assert len(located) == sum(e['Map'] >= 0 for e in rows)
assert len({(e['Data']['Group'],e['Local']) for e in rows if e['Data']}) == 2805
assert all(e['Local']==e['Data']['Local'] for e in rows if e['Data'])
assert all(len(e['Point'])==(3 if e['Source'] else 0) for e in rows)
hunter = located[202, 1]['Data']
assert (hunter['Name'],hunter['Binding'],hunter['Flags'] & 65535)==('猎人办事处','H17_N1',23)
assert any('有钱人' in s for s in hunter['Events'])
assert located[163,1]['Data']['Name']=='记录中心'
assert located[164,37]['Data']['Binding']=='H01_MINTI_N3'
print(len(rows), 'catalog entries OK')


def check(path):
    blob = Path(path).read_bytes()
    start = blob.index(b'mainMemory')+14
    ram = blob[start:start+0x400000]
    def read(offset, fmt='I'):
        assert 0 <= offset <= len(ram)-struct.calcsize('<'+fmt)
        return struct.unpack_from('<'+fmt,ram,offset)[0]
    def ptr(offset):
        return read(offset)-0x02000000
    map_id = read(0x19c096,'H')
    manager, msg = ptr(0x19c0d0), ptr(0x19c0b8)
    node, count = ptr(manager+20), read(manager+28)
    assert count<=4096
    seen = set()
    for _ in range(count):
        if read(node+32,'H')==0x1004:
            local = read(node+34,'H')
            assert local < read(msg+184)
            row = ptr(msg+180)+32*local
            data = located[map_id,local]['Data']
            assert data and data['Binding'].encode('ascii')==ram[row+8:row+24].split(bytes(1))[0], local
            assert data['Flags'] & 65535 == read(row+4,'H'), local
            seen.add(local)
        node=ptr(node+12)
    print(Path(path).name, map_id, len(seen), 'matched runtime objects')


for arg in sys.argv[1:]:
    check(arg)
