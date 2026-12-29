from pathlib import Path
import base64, hashlib, json, struct, sys
here = Path(__file__).resolve().parent
sys.path[:0] = [str(here.parent/'BattleEffects'),str(here.parent)]
from adb import decode, unpack, walk_chunks

def files(node=0, prefix=''):
    offset, idx = struct.unpack_from('<IH',rom,fnt+node*8)
    pos = fnt+offset
    while rom[pos]:
        tag = rom[pos]
        pos += 1
        name = prefix+rom[pos:pos+(tag&127)].decode('ascii','replace')
        pos += tag&127
        if tag&128:
            yield from files(struct.unpack_from('<H',rom,pos)[0]&4095,name+'/')
            pos += 2
        else:
            yield name,idx
            idx += 1

def package(idx):
    start,end = struct.unpack_from('<II',rom,fat+8*idx)
    data = rom[start:end]
    _,table,_,root = struct.unpack_from('<4H',data)
    def walk(pos,prefix):
        for i in range(struct.unpack_from('<H',data,pos)[0]):
            key,node = struct.unpack_from('<HH',data,pos+2+4*i)
            name = prefix+data[key:data.index(0,key)].decode('ascii','replace')
            if node&1:
                size,off = struct.unpack_from('<II',data,table+8*(node>>1))
                yield name,(node>>1,data[off:off+size])
            else:
                yield from walk(node>>1,name)
    return dict(walk(root,''))

def tiled(x,y):
    return ((y//8)*11+x//8)*64+y%8*8+x%8

def read(group,num):
    key = group+num
    if group in ('EYE','DIM'):
        i,b = menu['ICON07.TEX' if group=='EYE' else 'ICON27.TEX']
        raw,pal = [b[o:o+n] for tag,o,n,_ in walk_chunks(b,0,len(b)) if tag in (b'TXIM',b'TXPL')]
        start = (int(num)*17+1)*32
        ids = [start+y*32+x for y in range(16) for x in range(28)]
        pixels = bytes(raw[j] if group=='EYE' else (raw[j//2]>>(4*(j%2)))&15 for j in ids)
        return 28,16,pal,pixels,(i,)
    if group=='STATUS_':
        i,b = status[key+'.NCGR']
        j,p = status[key+'.NCLR']
        if b.startswith(b'NCPS'): b = unpack(b)
        assert len(b)==7088 and len(p)==552
        return 88,80,p[40:],bytes(b[48+tiled(x,y)] for y in range(80) for x in range(88)),(i,j)
    i,b = (menu if group=='PIC' else char)[key+'.TEX']
    w,h = struct.unpack_from('<HH',b,32)
    pixels = bytearray()
    for tag,offset,n,size in walk_chunks(b,0,len(b)):
        raw = decode(b[offset:offset+n],size)
        if tag==b'TXPL': pal = raw
        if tag!=b'TXIM': continue
        stride = len(raw)//h
        for y in range(h):
            if group!='PIC':
                pixels.extend((raw[y*stride+x//2]>>(4*(x%2)))&15 for x in range(w))
            else:
                pixels.extend(raw[y*stride:y*stride+w])
    assert len(pixels)==w*h*(20 if group=='PC' else 1 if group=='PIC' else 4)
    return w,h,pal,pixels,(i,)

def enc(b):
    return base64.b64encode(b).decode()

rom = Path(sys.argv[1]).read_bytes()
if hashlib.sha1(rom).hexdigest()!='bac7455bfdb8f350e3f36e6cc7daab0e035847e0':
    raise ValueError('Expected ChineseMerged')
fnt,_,fat,_ = struct.unpack_from('<4I',rom,64)
ids = dict(files())
paths = [k+'/pack_data.pak' for k in ('Char','Menu','SubMenu/Status4')]
char,menu,status = [package(ids[k]) for k in paths]
catalog = {}
for i in [*range(7),*range(9,16)]:
    num = f'{i:02}'
    for group in ('PC','PIC','STATUS_','RPC','RPCF','EYE','DIM'):
        if i==15 and group.startswith('RPC'): continue
        w,h,p,d,indices = read(group,num)
        catalog[group+num] = dict(w=w,h=h,p=enc(p),d=enc(d))
Path(sys.argv[2]).write_text((here/'editor.html').read_text('utf8').replace('/*CATALOG*/',json.dumps(catalog)),encoding='utf8')
