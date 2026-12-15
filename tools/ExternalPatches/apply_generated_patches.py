import sys
from pathlib import Path

root = Path(sys.argv[1])
target = root / "build/recompiled/ARM9/funcs_101.cs"
text = target.read_text(encoding="utf-8")

old = """            // 020BBE9E: adds r4, r0, #0x0
            {
                uint rn = ctx.R0;
                uint operand = 0x0u;
                uint result = rn + operand;
                ctx.C = result < rn;
                ctx.V = (int)((rn ^ result) & (operand ^ result)) < 0;
                ctx.R4 = result;
            }
"""
new = """            // 020BBE9E: low encounter curve (external post-generation patch)
            {
                uint steps = ctx.R0;
                ctx.R4 = steps <= 4u ? steps : (((steps - 4u) >> 2) + 4u);
            }
"""
if old in text:
    text = text.replace(old, new, 1)
elif new in text or "// 020BBE9E: bl 0x0200afe0" in text:
    pass
else:
    raise SystemExit("low encounter patch anchor not found")
target.write_text(text, encoding="utf-8")

func55 = root / "build/recompiled/ARM9/funcs_55.cs"
if func55.exists():
    f55 = func55.read_text(encoding="utf-8")
    trace = "            Console.Error.WriteLine($\"[TRACE] FUN_0205D78C lr=0x{ctx.R14:X8} caller=0x{Recomp.LastPC:X8}\");\n"
    if trace in f55:
        f55 = f55.replace(trace, "", 1)
        func55.write_text(f55, encoding="utf-8")

table = root / "build/recompiled/ARM9/func_table.cs"
table_text = table.read_text(encoding="utf-8")
for name in (
    "FUN_020C2DFC",
    "static_0_0200AC54",
    "static_0_0200AFF4",
    "static_0_02080E0C",
    "static_0_02102B7C",
):
    old_field = f"public static RecompFunc {name} = Original.{name};"
    new_field = f"public static RecompFunc {name} = {name}_Impl;"
    if old_field in table_text:
        table_text = table_text.replace(old_field, new_field, 1)
    elif new_field not in table_text:
        print(f"skip missing patch table field: {name}")
table.write_text(table_text, encoding="utf-8")
print("applied generated-code patches")
