"""从 jp_merged.nds 提取运行时补丁 patch154.bin。

patch154.bin 格式：
  magic "JP154P01" (8)
  hook_count (u32)
  itcm_size (u32)
  mod154_size (u32)
  mod8dir_size (u32)
  reserved (u32)
  hooks: [offset_in_static(u32), length(u32), bytes...] * hook_count
  itcm_data
  mod154_data
  mod8dir_data
"""
import struct
from pathlib import Path

BASE = Path(__file__).resolve().parents[2]

def blz_decompress(data):
    header, decoded_len = struct.unpack_from("<Ii", data, len(data) - 8)
    comp_len = header & 0xFFFFFF
    extra = (header >> 24) & 0xFF
    prefix = len(data) - comp_len
    res = bytearray(prefix + comp_len + decoded_len)
    res[:prefix] = data[:prefix]
    read = len(data) - extra
    write = len(res)
    while read > prefix:
        read -= 1
        flags = data[read]
        for _ in range(8):
            if flags & 0x80:
                read -= 1; a = data[read]
                read -= 1; b = data[read]
                dist = (((a << 8) | b) & 0xFFF) + 3
                length = (a >> 4) + 3
                for _ in range(length):
                    write -= 1; res[write] = res[write + dist]
            else:
                read -= 1; write -= 1; res[write] = data[read]
            flags = (flags << 1) & 0xFF
            if read <= prefix: break
    return bytes(res)

def load_arm9(path):
    rom = Path(path).read_bytes()
    off, entry, ram, sz = struct.unpack_from("<IIII", rom, 0x20)
    raw = rom[off:off+sz]
    idx = raw.find(b"\x21\x06\xc0\xde")
    if idx >= 0:
        comp_end = struct.unpack_from("<I", raw, idx-8)[0]
        if comp_end:
            return blz_decompress(raw)
    return raw

orig = load_arm9(BASE / "rom/Metal Max 3 (Japan) [T-En by Metal Dreamers v1.0].nds")
merged = load_arm9(BASE / "build/en_merged.nds")

STATIC_LEN = 0x1139C0
ITCM_OFF = 0x1139C0
ITCM_SIZE = 0x4A34
DTCM_OFF = ITCM_OFF + ITCM_SIZE
DTCM_SIZE = 0x60
MOD154_OFF = DTCM_OFF + DTCM_SIZE
MOD154_SIZE = 0x127C0
MOD8DIR_OFF = MOD154_OFF + MOD154_SIZE
MOD8DIR_SIZE = 0x420

def excluded(va):
    return ((0x02000B88 <= va < 0x02000BA0)
            or (0x02003E6C <= va < 0x02003E70)
            or (0x0200ABE0 <= va < 0x0200B000))

hooks = []
i = 0
while i < STATIC_LEN:
    va = 0x02000000 + i
    if excluded(va):
        i += 1; continue
    if orig[i] != merged[i]:
        st = i
        while i < STATIC_LEN and orig[i] != merged[i]:
            if excluded(0x02000000 + i): break
            i += 1
        hooks.append((st, bytes(merged[st:i])))
    else:
        i += 1

itcm = merged[ITCM_OFF:ITCM_OFF+ITCM_SIZE]
mod154 = merged[MOD154_OFF:MOD154_OFF+MOD154_SIZE]
mod8dir = merged[MOD8DIR_OFF:MOD8DIR_OFF+MOD8DIR_SIZE]

out = bytearray()
out += b"JP154P01"
out += struct.pack("<IIII I", len(hooks), ITCM_SIZE, MOD154_SIZE, MOD8DIR_SIZE, 0)
for off, data in hooks:
    out += struct.pack("<II", off, len(data))
    out += data
out += itcm
out += mod154
out += mod8dir

target = BASE / "dist/data/patch154.bin"
target.write_bytes(out)
print(f"patch154.bin: {len(out)} bytes, hooks={len(hooks)}, hook_bytes={sum(len(d) for _,d in hooks)}")
print(f"  itcm={ITCM_SIZE} mod154={MOD154_SIZE} mod8dir={MOD8DIR_SIZE}")
