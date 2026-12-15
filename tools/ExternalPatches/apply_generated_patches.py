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
print("applied generated-code patches")
