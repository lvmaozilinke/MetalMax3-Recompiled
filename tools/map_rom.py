"""导出 MM3 合并中文版地图表和 COP 对象。无第三方依赖，在仓库根目录运行。"""
from pathlib import Path as P
import struct, json, sys
R = P('src/host/NativeGame/Resources')
if len(sys.argv) != 2:
    raise SystemExit('python tools/<导出脚本> <合并中文版.nds>')
rom = P(sys.argv[1]).read_bytes()
f, _, a, size = struct.unpack_from('<4I', rom, 64)
files = {}

def visit(i, path):
    """按 NitroFS 目录编号建立文件名到 FAT 范围的映射。"""
    o, k, _ = struct.unpack_from('<IHH', rom, f + i * 8)
    o += f
    while rom[o]:
        n = rom[o]
        o += 1
        name = path + rom[o:o + (n & 127)].decode('ascii')
        o += n & 127
        if n & 128:
            visit(struct.unpack_from('<H', rom, o)[0] & 0xfff, name + '/')
            o += 2
        else:
            files[name] = struct.unpack_from('<II', rom, a + k * 8)
            k += 1
visit(0, '')

def pak(n):
    l, r = files[n + '/pack_data.pak']
    d = rom[l:r]
    num, off, _, names = struct.unpack_from('<4H', d)
    return (d, num, off, names)

def members(n):
    """展开 PAK 名称树，保留资源全名以关联地图代码。"""
    d, k, o, s = pak(n)
    res = {}

    def tree(p, path):
        # 名称池偏移 + 子节点或成员号，低位 1 表示叶子。
        for j in range(struct.unpack_from('<H', d, p)[0]):
            l, t = struct.unpack_from('<HH', d, p + 2 + 4 * j)
            name = path + d[l:d.index(0, l)].decode('ascii')
            if t & 1:
                sz, x = struct.unpack_from('<II', d, o + 8 * (t >> 1))
                res[name] = d[x:x + sz]
            else:
                tree(t >> 1, name)
    tree(s, '')
    return res
d = members('SubMap')
xls = members('xls/data')
table = xls['MAP_INFO.ARR']

def npc_group(map_id):
    """MAP_INFO +0 为逻辑场景名，+4 的资源名在商人营地等地图会复用。"""
    if not map_id:
        return 'FIELD'
    offset = struct.unpack_from('<H', table, map_id * 20)[0]
    return xls['MAP_INFOA.NAM'][offset:].split(b'\0')[0].decode('ascii').upper()[:3]


def records(b):
    """读取变长 COP 对象，逐个验证末尾的 7 型终止记录。"""
    off = 0
    while off < len(b):
        id, typ, x, y, z, flags = struct.unpack_from('<HHiiiI', b, off)
        mode = flags >> 28 & 7
        if mode == 7:
            break
        yield (id, typ, x, y, z, flags)
        # FUN_020631F0 按类型跳过每条记录的附加数据。
        off += 20 + [0, 0, 0, 20 * (flags & 0xfffff), 12 * (flags & 0xfffff), 12, 32][mode]
    if off != len(b) - 20:
        raise ValueError((off, len(b)))
