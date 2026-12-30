"""Build a local, offline MMFX editor from the user's exported textures."""
import argparse
import base64
import csv
import json
import sys
import tempfile
from pathlib import Path

here = Path(__file__).resolve().parent
root = here.parents[1]
sys.path.insert(0, str(here.parent))
from export_battle_3d_tex import parse_tex_file, decode_rgba, write_png
from adb import actor

def library(folder):
    with tempfile.TemporaryDirectory() as temp:
        png = Path(temp) / 'texture.png'
        for path in sorted(folder.rglob('*.bin')):
            data = path.read_bytes()
            if data[8:12] != b'TXIF':
                continue
            rec = parse_tex_file(data, 0, len(data))
            if not rec:
                continue
            rgba, _ = decode_rgba(rec)
            if not rgba or not any(rgba[3::4]):
                continue
            write_png(png, rec.width, rec.height, rgba)
            yield [path.relative_to(folder).with_suffix('').as_posix(),
                   'data:image/png;base64,' + base64.b64encode(png.read_bytes()).decode()]

skills = {}
with (root/'src/host/Experimental/SoldierTrial/Skills.csv').open(encoding='utf-8-sig') as f:
    for row in csv.reader(f):
        if row[6].isdigit():
            skills[int(row[2])] = [row[3], int(row[6]), [int(n) for n in row[7].split('/') if n.strip()]]
base = root/'build/battle-effects-v2/Battle'
assets = list(library(base/'effect'))
# Append transformed hero without shifting existing MMFX look indices.
actors = [actor(base/'PC', i) for i in [0, *range(1, 7), *range(8, 14), 7]]
page = (here/'editor.html').read_text(encoding='utf-8-sig')
page = page.replace('/*EASY*/', (here/'easy.js').read_text(encoding='utf-8-sig') + '\n' + (here/'png.js').read_text(encoding='utf-8-sig'))
page = page.replace('/*ACTORS*/[]', json.dumps(actors))
page = page.replace('/*LIB*/[]', json.dumps(assets)).replace('/*SKILLS*/{}', json.dumps(skills))
parser = argparse.ArgumentParser()
parser.add_argument('--output', type=Path, default=root/'dist'/'MMFX.html')
target = parser.parse_args().output
target.parent.mkdir(exist_ok=True)
target.write_text(page, encoding='utf-8')
print(target, len(assets), 'textures', len(skills), 'skills')
