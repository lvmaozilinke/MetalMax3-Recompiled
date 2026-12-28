"""导出合并中文版 ARM9 特技表和中文名称。运行 python tools/export_skill_catalog.py <ROM>。"""
import hashlib
import json
from pathlib import Path
import struct
import sys

root = Path(__file__).resolve().parents[1] / 'src/host/NativeGame/Resources'
rom = Path(sys.argv[1]).read_bytes()
if hashlib.sha256(rom).hexdigest() != '8933d177a6f439433ea64dcac004b2d6d09fa80b33465e06943ad6bf1d1a7ff7':
    raise SystemExit('仅支持已核验的合并中文版')
arm, _, address = struct.unpack_from('<III', rom, 32)
glyphs = json.loads((root / 'NativeGlyphMap.json').read_text('utf-8-sig'))
rows = []
# 0 是ダミー，77 起为其他表。所有未定字段保留在 Raw 中。
for i in range(1, 77):
    start = arm + 0x020E6D48 - address + 14 * i
    raw = rom[start:start + 14]
    text, action, level, flag, base, step = struct.unpack_from('<HH4B', raw)
    chars = []
    for off in range(0x3e28cd4 + text, 0x3e29052, 2):
        code = struct.unpack_from('<H', rom, off)[0]
        if not code:
            break
        chars.append(glyphs[str(code)])
    if not chars:
        raise ValueError(i)
    rows.append(dict(Id=i, Name=''.join(chars), Text=text, Action=action, Level=level,
                     Flag=flag, Base=base, Step=step, Raw=raw.hex()))
assert rows[67]['Name']=='裂钢爪' and rows[-1]['Name']=='吐出'
(root / 'NativeSkillCatalog.json').write_text(json.dumps(rows, ensure_ascii=False, indent=2)+'\n', encoding='utf8')
print(len(rows))
