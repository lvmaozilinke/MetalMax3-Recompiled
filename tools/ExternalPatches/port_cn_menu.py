import sys
from pathlib import Path

jp_root = Path(sys.argv[1]) if len(sys.argv) > 1 else Path("C:/Games/MM3/MM3-StaticRecomp-jp-en/MM3-StaticRecomp-jp")
cn_root = Path(sys.argv[2]) if len(sys.argv) > 2 else Path("C:/Games/MM3/MM3-StaticRecomp")
arm9 = cn_root / "build/recompiled/ARM9"


def extract(fname: str, name: str) -> str:
    text = (arm9 / fname).read_text(encoding="utf-8")
    marker = f"        public static void {name}(RecompContext ctx)\n        {{"
    start = text.index(marker)
    depth = 0
    for i in range(start, len(text)):
        if text[i] == "{":
            depth += 1
        elif text[i] == "}":
            depth -= 1
            if depth == 0:
                return text[start:i + 1]
    raise ValueError(name)


def rename(body: str, name: str) -> str:
    return body.replace(
        f"public static void {name}(RecompContext ctx)",
        f"public static void {name}_Impl(RecompContext ctx)",
        1,
    )


deps = [
    ("funcs_123.cs", "static_0_020F0C18"),
    ("funcs_123.cs", "FUN_020F91C0"),
    ("funcs_123.cs", "static_0_020F0C68"),
    ("funcs_125.cs", "FUN_01FFC804"),
]
names = [name for _, name in deps]

parts = []
for fname, name in deps:
    part = rename(extract(fname, name), name)
    for dep in names:
        part = part.replace(f"Funcs.{dep}(ctx)", f"Funcs.{dep}_Impl(ctx)")
    parts.append(part)

menu = rename(extract("funcs_76.cs", "FUN_02080DE0"), "FUN_02080DE0")
for dep in names:
    menu = menu.replace(f"Funcs.{dep}(ctx)", f"Funcs.{dep}_Impl(ctx)")
parts.append(menu)

patch = jp_root / "src/recompiled_lib/Patches.cs"
text = patch.read_text(encoding="utf-8")
for name in ["FUN_02080DE0_Impl", "static_0_020F0C18_Impl", "FUN_020F91C0_Impl", "static_0_020F0C68_Impl", "FUN_01FFC804_Impl"]:
    marker = f"        public static void {name}(RecompContext ctx)"
    while True:
        idx = text.find(marker)
        if idx < 0:
            break
        depth = 0
        for i in range(idx, len(text)):
            if text[i] == "{":
                depth += 1
            elif text[i] == "}":
                depth -= 1
                if depth == 0:
                    text = text[:idx] + text[i + 1:]
                    break

import re
text = re.sub(r"\n{4,}", "\n\n\n", text)
pos = text.rstrip().rfind("\n}")
text = text[:pos] + "\n\n" + "\n\n".join(parts) + "\n" + text[pos:]
patch.write_text(text, encoding="utf-8")

table = jp_root / "build/recompiled/ARM9/func_table.cs"
t = table.read_text(encoding="utf-8")
old = "public static RecompFunc FUN_02080DE0 = Original.FUN_02080DE0;"
new = "public static RecompFunc FUN_02080DE0 = FUN_02080DE0_Impl;"
if old in t:
    t = t.replace(old, new, 1)
    table.write_text(t, encoding="utf-8")
print("ported Chinese menu implementation")
