"""合并版(2R)重编译代码后处理：
- 合并版 ROM 已内置低遇敌/2R hook，不需要旧的外置补丁
- 只需恢复日文版特有的 func_table 映射（读档崩溃修复 FUN_020C2DFC）
"""
import sys
from pathlib import Path

root = Path(sys.argv[1]) if len(sys.argv) > 1 else Path(".")
table = root / "build/recompiled/ARM9/func_table.cs"
text = table.read_text(encoding="utf-8")

changed = []
# 读档崩溃修复：FUN_020C2DFC 用移植的 _Impl 实现
# FUN_020C2DFC 保持原生重编译实现（含 EXT_FUN_01F20338 场景切换优化）
# 旧的 _Impl 映射会覆盖掉优化，导致进出场景音频卡顿
if "public static RecompFunc FUN_020C2DFC = FUN_020C2DFC_Impl;" in text:
    text = text.replace("public static RecompFunc FUN_020C2DFC = FUN_020C2DFC_Impl;", "public static RecompFunc FUN_020C2DFC = Original.FUN_020C2DFC;")
    changed.append("FUN_020C2DFC-restored-native")

table.write_text(text, encoding="utf-8")
print("applied 2R generated patches:", ", ".join(changed) if changed else "(none)")
