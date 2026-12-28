"""合并中文版。先用 index_npc_dialogue.mjs 生成同一 ROM 的脚本索引。"""
from collections import defaultdict, Counter
from map_rom import npc_group, P, R, members, records, d, json, struct, files, rom

index = json.loads(P('build/npc-dialogue-index.json').read_text('utf8'))
archives = {a['path']: a for a in index['archives']}
texts = members('xls/npc')
chars = members('Char')
glyph = json.loads((R/'NativeGlyphMap.json').read_text('utf-8-sig'))
maps = json.loads((R/'NativeMapCatalog.json').read_text('utf8'))


def decode(blob, offset):
    if offset == 0xffffffff:
        return ''
    if offset % 2 or offset >= len(blob):
        raise ValueError(('bad string offset', offset, len(blob)))
    out = []
    for pos in range(offset, len(blob)-1, 2):
        v = struct.unpack_from('<H', blob, pos)[0]
        if not v:
            break
        out.append(glyph.get(str(v), chr(v) if v in (10, 0x3000) or 32 <= v < 127 else f'<{v:04X}>'))
    return ''.join(out).strip()


def chunks(blob):
    off = 0
    while off < len(blob):
        size = struct.unpack_from('<I', blob, off+4)[0]
        end = off+8+size
        if end > len(blob):
            raise ValueError('MSG chunk overflow')
        yield blob[off:off+4], blob[off+8:end]
        off = end


# 不用回调前缀猜地图。保留资源内的消息 ID，跨包只回退到 COMMON。
blocks = {k[:-4]: dict(chunks(v)) for k,v in texts.items()}
lines = {}
for group, parts in blocks.items():
    lines[group] = {f'0x{key:08X}': decode(parts[b'TEXT'], offset)
                    for key,offset in struct.iter_unpack('<II', parts.get(b'TCRC', b''))}
functions = defaultdict(list)
by_callback = defaultdict(list)
for member in archives['/Script/pack_data.pak']['members']:
    for fn in member.get('nut', []):
        functions[member['name'][:-4],fn['name']].append((member['name'],fn))
        by_callback[fn['name']].append((member['name'],fn))

rows = {}
for m in archives['/xls/npc/pack_data.pak']['members']:
    group = m['name'][:-4]
    start = files['xls/npc/pack_data.pak'][0] + m['offset']
    if rom[start:start+m['size']] != texts[m['name']]:
        raise ValueError('ROM 与索引不一致')
    parts = blocks[group]
    for row in m['npc']['records']:
        i = row['npcIndex']
        name, flags, raw, offset, _ = struct.unpack_from('<II16sII', parts[b'NPCT'], i*32)
        callback = raw.split(bytes(1))[0].decode('ascii')
        assert callback == row.get('callback','')
        model = flags & 65535
        label = decode(parts[b'NAME'],name).replace('记录空心','记录中心')
        events = []
        direct = functions[group,callback] if callback else []
        # 地图脚本可能按分区命名。跨包只列唯一同名候选，避免混合多个实现。
        choices = by_callback[callback] if callback else []
        for script,fn in direct or (choices if len(choices)==1 else []):
            events.append(('' if direct else '跨包候选 ') + script+' / '+callback)
            for call in fn['calls']:
                key = call.get('messageKey','')
                line = lines[group].get(key) or lines['COMMON'].get(key,'')
                events.append(f"+{call['offset']} {call['command']} {key or str(call['args'])} {line}".strip())
        texture = f'NPC{model:03}.TEX'
        rows[group,i] = dict(Group=group,Local=i,Name=label,Flags=flags,Binding=callback,
            Texture=texture if texture in chars else '',Default=decode(parts[b'TEXT'],offset) if row.get('validTextOffset') else '',
            Keys=row.get('messageIds',[]),Events=events,Offset=offset)

# 一条定义可被多张图使用。孤立定义、缺少定义的对象和无地图编号的资源均保留。
output = []
used = set()
by_code = defaultdict(list)
for m in maps:
    by_code[m['Code'].upper()+'_ATT.COP'].append(m['Id'])
for source, archive in [('SubMap',d),('World',members('World'))]:
    for path,blob in sorted(archive.items()):
        if not path.endswith('.COP'):
            continue
        for i,kind,x,y,z,flags in records(blob):
            if kind != 0x1004:
                continue
            for map_id in ([0] if source=='World' else by_code.get(path,[-1])):
                group = npc_group(map_id) if map_id >= 0 else path[:3]
                item = rows.get((group,i))
                used.add((group,i))
                output.append(dict(Map=map_id,Source=path,Point=[x,y,z],Data=item,Local=i))
for pair,item in rows.items():
    if pair not in used:
        output.append(dict(Map=-1,Source='',Point=[],Data=item,Local=pair[1]))
print('cross',sum(bool(v['Events']) and v['Events'][0].startswith('跨包') for v in rows.values()))
print('definitions',len(rows),'callbacks',sum(bool(v['Binding']) for v in rows.values()),'script',sum(bool(v['Events']) for v in rows.values()),'default',sum(bool(v['Default']) for v in rows.values()))
print('rows',len(output),'maps',len({v['Map'] for v in output if v['Map']>=0}),'unplaced',len(set(rows)-used),'unmatched',Counter(v['Source'][:3] for v in output if not v['Data']))
(R/'NativeNpcCatalog.json').write_text('[\n'+',\n'.join(json.dumps(v,ensure_ascii=False,separators=(',',':')) for v in output)+'\n]\n','utf8')
