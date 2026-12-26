"""离线核对 MM3 画布写入与引擎 A 的 4bpp 文字 BG。仅接受实测的 F/G 布局。"""
import argparse
from collections import Counter
from pathlib import Path
from struct import unpack_from

SIZE = 0x6000
BANKS = bytes.fromhex('83 8B 84 93 83 81 89 82 82')


def inspect(path, export=False):
    data = path.read_bytes()
    magic, words, kb, layouts, dst, diff = unpack_from('<5Ii', data)
    if (magic, words, kb) != (0x33474244, 70, 660):
        raise ValueError('unexpected snapshot')
    if dst != 0x06001600 or diff != -1:
        print(path.name, 'skip DMA', diff)
        return
    source, mask, prior = [data[p:p+SIZE] for p in range(24, 24+SIZE*3, SIZE)]
    start = 24+SIZE*3
    indices = start + 192*words*4
    table = indices + 192
    copies = table + 2*kb*layouts
    # F/G 的物理偏移连续。按 VideoFrame.OnLine 选择各 1 KiB 的历史版本。
    banks = []
    for layout in range(layouts):
        ids = unpack_from('<32H', data, table+2*(kb*layout+0x90000//1024))
        vram = b''.join(data[copies+i*1024:copies+(i+1)*1024] for i in ids)
        if len(vram) != 0x8000:
            raise ValueError('truncated VRAM')
        banks.append(vram)
    layers = [bytearray(256*192) for _ in range(4)]
    hidden = [bytearray(256*192) for _ in range(4)]
    counts = Counter()
    configs = set()
    touched = set()
    for y in range(192):
        p = start+y*words*4
        dc, = unpack_from('<I', data, p)
        if data[p+264:p+273] != BANKS or dc & 7 or (dc >> 16) & 3 != 1:
            raise ValueError('unsupported bank layout or display mode')
        v = banks[data[indices+y]]
        if dc & 0xC080:
            raise ValueError('unsupported WIN1, OBJ window or forced blank')
        horizontal, = unpack_from('<H', data, p+64)
        inside, outside = unpack_from('<HH', data, p+72)
        left, right = horizontal >> 8, horizontal & 255
        if not right or left > right:
            right = 256
        active = data[p+128] & 1 and horizontal != 0
        for bg in range(4):
            if not dc & (256 << bg) or (bg == 0 and dc & 8):
                continue
            cnt, = unpack_from('<H', data, p+8+2*bg)
            if cnt & 0xC0C0:
                raise ValueError('unsupported size, mosaic or color depth')
            char = ((dc >> 24) & 7)*65536 + ((cnt >> 2) & 15)*16384
            screen = ((dc >> 27) & 7)*65536 + ((cnt >> 8) & 31)*2048
            sx, sy = unpack_from('<HH', data, p+16+4*bg)
            configs.add((bg, cnt, sx, sy))
            if screen+2048 > len(v) or char+32768 > len(v):
                raise ValueError('outside F/G')
            my = (y+sy) & 255
            for x in range(256):
                mx = (x+sx) & 255
                entry, = unpack_from('<H', v, screen+2*((my//8)*32+mx//8))
                tx = (mx & 7) ^ (7 if entry & 1024 else 0)
                ty = (my & 7) ^ (7 if entry & 2048 else 0)
                addr = char+(entry & 1023)*32+ty*4+tx//2
                shift = 4*(tx & 1)
                value = (v[addr] >> shift) & 15
                if not value:
                    continue
                window = inside if active and left <= x < right else outside
                if dc & 0x2000 and not window & (1 << bg):
                    counts[bg, 'clipped'] += 1
                    continue
                pos = y*256+x
                layers[bg][pos] = value
                counts[bg, 'all'] += 1
                off = addr-0x1600
                if not 0 <= off < SIZE:
                    continue
                counts[bg, 'in'] += 1
                # 只接受实测两个连续图块区的规范映射，排除其他位置的瓦片复用。
                if (bg != (1 if my < 144 else 2) or
                        (entry & 4095) != 0xB0 + (my//8)*32 + mx//8):
                    counts[bg, 'alias'] += 1
                    continue
                if not ((mask[off] >> shift) & 15):
                    continue
                if (source[off] >> shift) & 15 != value:
                    counts[bg, 'stale'] += 1
                    continue
                if (prior[off] >> shift) & 15:
                    counts[bg, 'under'] += 1
                    continue
                touched.add((off, shift))
                hidden[bg][pos] = 1
                counts[bg, 'text'] += 1
    print(path.name, 'layouts', layouts, 'configs', sorted(configs), 'unique', len(touched))
    for bg in sorted({i for i, _ in counts}):
        positions = [i for i, a in enumerate(hidden[bg]) if a]
        coords = [(i % 256, i // 256) for i in positions]
        bounds = [(min(a), max(a)) for a in zip(*coords)]
        print(' BG', bg, *(f'{k}={counts[bg,k]}' for k in ('all','in','text','under','stale','alias','clipped')), bounds)
        if export:
            # 只导出诊断数据，索引灰度未还原调色板或最终画面混合。
            before = layers[bg]
            after = bytes(0 if h else a for a,h in zip(before, hidden[bg]))
            with path.with_suffix(f'.bg{bg}.pgm').open('wb') as f:
                f.write(b'P5\n768 192\n255\n')
                for y in range(192):
                    row = slice(y*256,(y+1)*256)
                    for values in (before, hidden[bg], after):
                        f.write(bytes(255 if a else 0 for a in values[row]))
    return counts


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('files', type=Path, nargs='+')
    parser.add_argument('--export', action='store_true')
    args = parser.parse_args()
    for item in args.files:
        for path in sorted(item.glob('*.bin')) if item.is_dir() else [item]:
            inspect(path, args.export)
