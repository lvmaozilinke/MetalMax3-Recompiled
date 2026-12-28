using LibRecomp.ARM9;
using MetalMax3.Ui;
using MetalMax3.NativeGame.Service;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Experimental;

/// <summary>记录中文版公共对白入口，仅观察调用及寄存器。</summary>
internal static class NativeDialogTrace
{
    private static bool s_installed;
    private static bool s_glyphsInstalled;
    [ThreadStatic] private static string? s_nativeBodySource;

    internal static void InstallGlyphs()
    {
        if (s_glyphsInstalled) return;
        s_glyphsInstalled = true;
        var render = F.Patches.FUN_0206FC38;
        F.Patches.FUN_0206FC38 = ctx =>
        {
            string? previous = s_nativeBodySource;
            s_nativeBodySource = $"原版正文 PTR 0x{ctx.R0:X8} · LR 0x{ctx.R14:X8}";
            try { render(ctx); }
            finally { s_nativeBodySource = previous; }
        };

        var format = F.Patches.FUN_020258D4;
        F.Patches.FUN_020258D4 = ctx =>
        {
            bool trace = ctx.R14 == 0x0206FD07 && !Recomp.IsUnwinding && !Recomp.HasPendingResume;
            uint buffer = ctx.R1;
            format(ctx);
            if (!trace || Recomp.IsUnwinding || Recomp.HasPendingResume ||
                buffer < 0x02000000 || buffer > 0x02FFFF86 || (buffer & 1) != 0) return;

            Span<ushort> glyphs = stackalloc ushort[0x3D];
            int length = 0;
            while (length < glyphs.Length)
            {
                ushort glyph = Memory.Peek<ushort>(buffer + (uint)length * 2);
                if (glyph == 0) break;
                glyphs[length++] = glyph;
            }
            if (length == 0) return;
            string codes = string.Join(" ", glyphs[..length].ToArray());
            Trace($"{s_nativeBodySource ?? "原版正文"} · 字形码 {codes}");
        };
    }

    internal static void Install(string? romHash, bool windowed, bool choicesEnabled, bool storyEnabled)
    {
        if (s_installed || romHash is not (RomVersions.ChineseMerged or RomVersions.ChineseBase)) return;
        s_installed = true;
        string choiceState = !windowed ? "RMI 窗口化关闭" : choicesEnabled ? "通用接管可用" : "类别关闭";
        string storyState = !windowed ? "RMI 窗口化关闭" : storyEnabled ? "剧情接管可用" : "类别关闭";

        var advanceText = F.Patches.FUN_0203C0D8;
        F.Patches.FUN_0203C0D8 = ctx =>
        {
            Trace($"对白 ID 0x{ctx.R0:X8} · LR 0x{ctx.R14:X8}{(windowed ? "" : " · RMI 窗口化关闭")}");
            advanceText(ctx);
        };

        var promptText = F.Patches.FUN_0203C160;
        F.Patches.FUN_0203C160 = ctx =>
        {
            Trace($"提问 ID 0x{ctx.R0:X8} · LR 0x{ctx.R14:X8} · {choiceState}");
            promptText(ctx);
        };

        var choices = F.Patches.FUN_02045898;
        F.Patches.FUN_02045898 = ctx =>
        {
            bool trace = !Recomp.HasPendingResume && !Recomp.IsUnwinding;
            uint caller = ctx.R14;
            if (trace)
            {
                // 02045898 将 R0-R3 与栈上的三个参数复制到局部数组，再调用 020457E0。
                uint stack = ctx.R13;
                string stackArguments = $" SP=0x{stack:X8}";
                try
                {
                    if ((stack & 3) == 0 && stack <= uint.MaxValue - 8)
                        stackArguments += $" stack=[0x{Memory.Peek<uint>(stack):X8},0x{Memory.Peek<uint>(stack + 4):X8},0x{Memory.Peek<uint>(stack + 8):X8}]";
                }
                catch (ArgumentOutOfRangeException)
                {
                    stackArguments += " stack=不可读";
                }
                Trace($"选择框 0x02045898 · LR 0x{caller:X8} · {choiceState}");
                GameLogger.Info("NATIVE-DIALOG", $"选项参数 LR=0x{caller:X8} R0=0x{ctx.R0:X8} R1=0x{ctx.R1:X8} R2=0x{ctx.R2:X8} R3=0x{ctx.R3:X8}{stackArguments}");
                foreach (var option in NativeChoiceCatalog.Read(ctx))
                    GameLogger.Info("NATIVE-DIALOG", $"选项 LR=0x{caller:X8} index={option.NativeResult} ID=0x{option.MessageId:X8} text={option.Text?.Replace("\n", " ") ?? "待解析"}");
            }
            choices(ctx);
            if (trace && !Recomp.IsUnwinding && !Recomp.HasPendingResume)
                GameLogger.Info("NATIVE-DIALOG", $"选项返回 LR=0x{caller:X8} result={unchecked((int)ctx.R0)}");
        };

        var scriptMessage = F.Patches.FUN_0205CEA8;
        F.Patches.FUN_0205CEA8 = ctx =>
        {
            bool trace = !Recomp.HasPendingResume && !Recomp.IsUnwinding;
            uint id = ctx.R1;
            uint caller = ctx.R14;
            Trace($"脚本消息 ID 0x{id:X8} · 模式 0x{ctx.R0:X8} · LR 0x{caller:X8} · {storyState}");
            scriptMessage(ctx);
            if (trace && !Recomp.HasPendingResume && !Recomp.IsUnwinding)
                GameLogger.Info("NATIVE-DIALOG", $"脚本消息返回 ID=0x{id:X8} LR=0x{caller:X8} R0=0x{ctx.R0:X8}");
        };

        var renderText = F.Patches.FUN_0206FC38;
        F.Patches.FUN_0206FC38 = ctx =>
        {
            if (!Recomp.HasPendingResume && !Recomp.IsUnwinding)
            {
                if (ctx.R14 is 0x02035077 or 0x02035127)
                    Trace($"地图对白 PTR 0x{ctx.R0:X8} · LR 0x{ctx.R14:X8}");
                else
                    Trace($"原版正文 PTR 0x{ctx.R0:X8} · LR 0x{ctx.R14:X8}");
            }
            renderText(ctx);
        };

        var renderChoices = F.Patches.FUN_0205CC94;
        F.Patches.FUN_0205CC94 = ctx =>
        {
            if (!Recomp.HasPendingResume && !Recomp.IsUnwinding)
                GameLogger.Info("NATIVE-DIALOG", $"原版选项入口 0x0205CC94 LR=0x{ctx.R14:X8} R0=0x{ctx.R0:X8} R1=0x{ctx.R1:X8} R2=0x{ctx.R2:X8} R3=0x{ctx.R3:X8}");
            renderChoices(ctx);
        };

        var yesNo = F.Patches.FUN_0203C2F8;
        F.Patches.FUN_0203C2F8 = ctx =>
        {
            if (!Recomp.HasPendingResume && !Recomp.IsUnwinding)
                GameLogger.Info("NATIVE-DIALOG", $"是非入口 0x0203C2F8 LR=0x{ctx.R14:X8} 状态={choiceState}");
            yesNo(ctx);
        };

        var requiredChoice = F.Patches.FUN_020458DC;
        F.Patches.FUN_020458DC = ctx =>
        {
            if (CanTrace()) GameLogger.Info("NATIVE-DIALOG", $"选项入口 020458DC LR=0x{ctx.R14:X8} 允许取消=false 状态={choiceState}");
            requiredChoice(ctx);
        };

        var directDraw = F.Patches.FUN_0205CC20;
        F.Patches.FUN_0205CC20 = ctx =>
        {
            if (!Recomp.HasPendingResume && !Recomp.IsUnwinding &&
                ctx.R14 is not (0x0205CFAB or 0x0205CFC1 or 0x0205D0A9 or 0x0205D299 or 0x0205CB23 or 0x0205CD85))
                GameLogger.Info("NATIVE-DIALOG", $"正文直绘入口 0x0205CC20 LR=0x{ctx.R14:X8} 文本对象=0x{ctx.R0:X8} PTR=0x{ctx.R1:X8} 状态=直绘调用点未接入");
            directDraw(ctx);
        };

        var lookupByName = F.Patches.FUN_02062454;
        F.Patches.FUN_02062454 = ctx =>
        {
            uint lr = ctx.R14, name = ctx.R0;
            bool trace = lr is 0x02035053 or 0x02035217 or 0x020352F3 or 0x020353AB && CanTrace();
            lookupByName(ctx);
            if (trace && CanTrace())
                GameLogger.Info("NATIVE-DIALOG", $"地图正文查找 入口=02062454 LR=0x{lr:X8} 标签={ReadAscii(name, 64)} PTR=0x{ctx.R0:X8}{(ctx.R0 == 0 ? " 原因=找不到消息" : "")}");
        };

        var lookupById = F.Patches.FUN_020624A8;
        F.Patches.FUN_020624A8 = ctx =>
        {
            uint lr = ctx.R14, id = ctx.R0;
            bool trace = lr == 0x020350F9 && CanTrace();
            lookupById(ctx);
            if (trace && CanTrace())
                GameLogger.Info("NATIVE-DIALOG", $"地图正文查找 入口=020624A8 LR=0x{lr:X8} ID=0x{id:X8} PTR=0x{ctx.R0:X8}{(ctx.R0 == 0 ? " 原因=找不到消息" : "")}");
        };

        var npcRecord = F.Patches.FUN_0206F570;
        F.Patches.FUN_0206F570 = ctx =>
        {
            uint index = ctx.R1;
            bool trace = ctx.R14 == 0x02064B0B && CanTrace();
            npcRecord(ctx);
            if (!trace || !CanTrace() || ctx.R0 is < 0x02000000 or > 0x023FFFE0) return;
            uint record = ctx.R0;
            GameLogger.Info("NATIVE-DIALOG", $"NPC 交互绑定 入口=02064AD4 NPCT={index} 回调={ReadAscii(record + 8, 16)} flags=0x{Memory.Peek<uint>(record + 4):X8} 正文偏移=0x{Memory.Peek<uint>(record + 0x18):X8}");
        };

        var sma = F.Patches.FUN_020BF4B8;
        F.Patches.FUN_020BF4B8 = ctx =>
        {
            if (CanTrace())
                GameLogger.Info("NATIVE-DIALOG", $"SMA 加载 入口=020BF4B8 LR=0x{ctx.R14:X8} 路径={ReadAscii(ctx.R1, 128)}");
            sma(ctx);
        };

        var indexedChoices = F.Patches.FUN_020457E0;
        F.Patches.FUN_020457E0 = ctx =>
        {
            bool trace = !Recomp.HasPendingResume && !Recomp.IsUnwinding;
            uint caller = ctx.R14;
            if (trace)
                GameLogger.Info("NATIVE-DIALOG", $"编号选项入口 0x020457E0 LR=0x{caller:X8} R0=0x{ctx.R0:X8} R1=0x{ctx.R1:X8} R2=0x{ctx.R2:X8} R3=0x{ctx.R3:X8}");
            indexedChoices(ctx);
            if (trace && !Recomp.HasPendingResume && !Recomp.IsUnwinding)
                GameLogger.Info("NATIVE-DIALOG", $"原版编号选项返回 LR=0x{caller:X8} result={unchecked((int)ctx.R0)}");
        };
    }

    private static bool CanTrace() => !Recomp.HasPendingResume && !Recomp.IsUnwinding;

    private static string ReadAscii(uint address, int capacity)
    {
        if (address < 0x02000000 || address > 0x02400000 - (uint)capacity) return "?";
        Span<char> chars = stackalloc char[capacity];
        int length = 0;
        while (length < chars.Length)
        {
            byte value = Memory.Peek<byte>(address + (uint)length);
            if (value == 0) break;
            chars[length++] = value is >= 32 and <= 126 ? (char)value : '?';
        }
        return new string(chars[..length]);
    }

    private static void Trace(string message)
    {
        if (Recomp.HasPendingResume || Recomp.IsUnwinding) return;
        GameLogger.Info("NATIVE-DIALOG", message);
        GameDialogs.ShowDebugToast(message);
    }
}
