from lz11 import unpack
import struct
import io
import base64
from PIL import Image
from export_battle_3d_tex import walk_chunks

def texfiles(folder):
    data = (folder/'index.pak').read_bytes()
    def walk(offset, prefix):
        count = struct.unpack_from('<H', data, offset)[0]
        for i in range(count):
            key, child = struct.unpack_from('<HH', data, offset+2+4*i)
            name = prefix + data[key:data.index(0,key)].decode()
            if child & 1:
                yield name, folder / f'{child//2:03}.bin'
            else:
                yield from walk(child//2, name)
    return dict(walk(struct.unpack_from('<H',data,6)[0], ''))

def decode(data, size):
    if not size or len(data)==size and data[0]!=48: return data
    if data[0]==17: return unpack(bytes(16)+data)
    if data[0]!=48: return data
    out=bytearray()
    it=iter(data[4:])
    while len(out)<size:
        tag=next(it)
        if tag&128: out.extend([next(it)]*((tag&127)+3))
        else: out.extend(next(it) for _ in range(tag+1))
    return out

def frames(path):
    b=path.read_bytes()
    w,h=struct.unpack_from('<HH',b,32)
    images=[]
    for code,offset,n,size in walk_chunks(b,0,len(b)):
        if code==b'TXIM': images.append(decode(b[offset:offset+n],size))
        if code==b'TXPL': pal=decode(b[offset:offset+n],size)
    count=struct.unpack_from('<H',b,36)[0]
    if len(images)==1 and count>1:
        data=images[0]
        length=len(data)//count
        images=[data[i*length:(i+1)*length] for i in range(count)]
    colors=[tuple(((v>>k)&31)*255//31 for k in (0,5,10))+(255,) for v, in struct.iter_unpack('<H',pal)]
    colors[0]=(0,0,0,0)
    result=[]
    for raw in images:
        stride=len(raw)//h
        ids=[raw[y*stride+x] if stride>=w else (raw[y*stride+x//2]>>(4*(x%2)))&15 for y in range(h) for x in range(w)]
        im=Image.new('RGBA',(w,h))
        im.putdata([colors[i] if i<len(colors) else colors[0] for i in ids])
        result.append(im)
    return result

def actor(pc, index):
    num=index if index<8 else index+1
    folder=pc/f'BPC{num:02}'
    files=texfiles(folder)
    d=unpack((pc/f'{index:03}.bin').read_bytes())
    count,pics=struct.unpack_from('<HH',d,4)
    start=12+132*count
    names=['']+[v[1:].decode().split('/')[-1] for v in d[start+96*pics:].split(b'\0')[:-1]]
    textures={n:frames(f) for n,f in files.items()}
    result={}
    for i in range(pics):
        offset=start+i*96
        for part in range(offset+16,offset+96,16):
            name=names[d[part]]
            if name in textures and d[part+9]<len(textures[name]):
                result[i]=textures[name][d[part+9]]
                break
    clips={}
    for k in range(12,start,132):
        ids=[struct.unpack_from('<H',d,k+4+j*4)[0] for j in range(d[k+1]+1)]
        if all(i in result for i in ids): clips[d[k]]=ids
    sheet=Image.new('RGBA',(16*64,64*((pics+15)//16)))
    for i,img in result.items():
        sheet.alpha_composite(img,((i%16)*64+(64-img.width)//2,(i//16)*64+54-img.height))
    buf=io.BytesIO()
    sheet.save(buf,format='PNG')
    return dict(sheet='data:image/png;base64,'+base64.b64encode(buf.getvalue()).decode(), clips=clips)
