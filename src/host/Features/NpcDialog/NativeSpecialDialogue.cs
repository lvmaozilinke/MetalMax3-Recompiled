using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.NativeGame.Service;
using MetalMax3.Ui;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Features.NpcDialog;

/// <summary>替换专用正文的字形绘制，保留原版分页、计时和收尾。</summary>
internal static class NativeSpecialDialogue
{
    private sealed record Display(bool Centered, bool Takeover, bool Append, bool Keep, uint Style, string Parameters)
    {
        internal GameDialogs.Session? Session;
        internal uint Buffer;
        internal int Length;
        internal int Revealed;
        internal int Pages;
        internal string? Prefix;
        internal string? Body;
        internal int Scrolled;
    }

    [ThreadStatic] private static Display? s_current;
    [ThreadStatic] private static GameDialogs.Session? s_multilineTail;
    [ThreadStatic] private static GameDialogs.Session? s_centeredTail;
    [ThreadStatic] private static string? s_centeredBody;
    [ThreadStatic] private static uint s_centeredSurface;
    private const uint CenteredSurface = 0x02121D20;

    internal static void Install(bool debug, bool multiline, bool centered)
    {
        InstallRenderer(ref F.Patches.FUN_0206F5F0, false, multiline, debug);
        InstallRenderer(ref F.Patches.FUN_0206F8E8, true, centered, debug);

        var setFrame = F.Patches.FUN_0205C15C;
        F.Patches.FUN_0205C15C = ctx => { ClearCentered(); setFrame(ctx); };

        var command = F.Patches.FUN_02032DFC;
        F.Patches.FUN_02032DFC = ctx =>
        {
            uint caller = ctx.R14;
            command(ctx);
            if (CanRun() && caller is (0x0203528F or 0x02035347) && ctx.R0 == 0x01000001)
                ClearCentered();
        };

        var scroll = F.Patches.FUN_02025414;
        F.Patches.FUN_02025414 = ctx =>
        {
            if (s_current is { Centered: true } display && CanRun() && ctx.R14 == 0x0206FB33) display.Scrolled++;
            scroll(ctx);
        };

        var close = F.Patches.FUN_02058240;
        F.Patches.FUN_02058240 = ctx =>
        {
            if (ctx.R14 == 0x0203525B && s_multilineTail is { } tail)
            {
                s_multilineTail = null;
                GameDialogs.Close(tail);
            }
            close(ctx);
        };

        var clearText = F.Patches.FUN_0203C118;
        F.Patches.FUN_0203C118 = ctx =>
        {
            uint surface = s_centeredSurface;
            if (CanRun() && surface is >= 0x02000000 and <= 0x023FFFEC && ctx.R0 == Memory.Peek<uint>(surface + 0x14))
                ClearCentered();
            clearText(ctx);
        };

        var format = F.Patches.FUN_020258D4;
        F.Patches.FUN_020258D4 = ctx =>
        {
            var display = s_current;
            uint buffer = ctx.R1;
            bool observe = display is not null && ctx.R14 == (display.Centered ? 0x0206F9C5u : 0x0206F68Fu) && CanRun();
            format(ctx);
            if (!observe || !CanRun()) return;

            // 两个原版渲染器都会在索引 0x3D 处截断格式化结果。
            Span<ushort> glyphs = stackalloc ushort[0x3E];
            int length = 0;
            while (length < 0x3D && (glyphs[length] = Memory.Peek<ushort>(buffer + (uint)length * 2)) != 0) length++;
            string? text = DecodeBody(glyphs[..length]);
            if (display!.Buffer != 0) display.Prefix = display.Append ? display.Body : null;
            display.Scrolled = 0;
            display.Buffer = buffer;
            display.Length = length;
            display.Revealed = 0;
            display.Body = text is null || display.Append && display.Prefix is null ? null : Combine(display.Prefix, text, 0);
            if (string.IsNullOrWhiteSpace(text))
            {
                Close(display);
                if (display.Takeover) LogFallback(debug, display.Parameters, "文本或控制码无法解析");
                return;
            }
            if (!display.Takeover || display.Body is null) return;
            string initial = display.Prefix ?? "";
            if (display.Session is { } existing && GameDialogs.SetPassiveBody(existing, initial))
            {
                display.Pages++;
                return;
            }
            Close(display);
            display.Session = GameDialogs.Open(NativeSpeaker.Read(), initial, [], passive: true, retainedBody: true,
                centered: true, centeredLeftAligned: display.Centered && display.Style != 0);
            if (display.Session is not { } session || !WaitForPresentation(ctx, session))
            {
                Close(display);
                if (CanRun()) LogFallback(debug, display.Parameters, "窗口创建或会话失败");
            }
            else display.Pages++;
        };

        var frame = F.Patches.FUN_020249A8;
        F.Patches.FUN_020249A8 = ctx =>
        {
            if (s_current is { Body: not null } display && CanRun() &&
                ctx.R14 == (display.Centered ? 0x0206FB7Fu : 0x0206F86Du))
            {
                uint byteCount = ctx.R4 - display.Buffer;
                if ((byteCount & 1) == 0 && byteCount <= (uint)display.Length * 2 && byteCount / 2 != display.Revealed)
                {
                    int length = (int)(byteCount / 2);
                    Span<ushort> glyphs = stackalloc ushort[length];
                    for (int index = 0; index < length; index++)
                        glyphs[index] = Memory.Peek<ushort>(display.Buffer + (uint)index * 2);
                    if (DecodeBody(glyphs) is { } prefix)
                    {
                        display.Body = Combine(display.Prefix, prefix, display.Scrolled);
                        display.Revealed = length;
                    }
                    if (display.Session is { } session && !GameDialogs.SetPassiveBody(session, display.Body))
                    {
                        Close(display);
                        LogFallback(debug, display.Parameters, "窗口更新失败");
                    }
                }
            }
            frame(ctx);
        };

        var draw = F.Patches.FUN_0205BAA8;
        F.Patches.FUN_0205BAA8 = ctx =>
        {
            if (s_current is { Session: { } session, Keep: false, Append: false } display && CanRun() && GameDialogs.IsPresented(session) &&
                ctx.R14 == (display.Centered ? 0x0206FB57u : 0x0206F845u))
            {
                if (TryMeasureGlyph(ctx)) return;
                Close(display);
                LogFallback(debug, display.Parameters, "字体度量不可用");
            }
            draw(ctx);
        };
    }

    private static void InstallRenderer(ref RecompFunc patch, bool centered, bool enabled, bool debug)
    {
        var native = patch;
        patch = ctx =>
        {
            if (!CanRun()) { native(ctx); return; }

            uint entry = centered ? 0x0206F8E8u : 0x0206F5F0u;
            uint style = Memory.Peek<uint>(ctx.R13);
            uint append = Memory.Peek<uint>(ctx.R13 + 4);
            uint wait = centered ? Memory.Peek<uint>(ctx.R13 + 8) : 1u;
            int duration = centered ? Memory.Peek<int>(ctx.R13 + 12) : 0;
            string parameters = $"入口={entry:X8} LR=0x{ctx.R14:X8} PTR=0x{ctx.R0:X8} R1={ctx.R1} R2={ctx.R2} R3={ctx.R3} 栈=[{style},{append}{(centered ? $",{wait},{duration}" : "")}]";
            bool supported = centered
                ? ctx.R14 is (0x02035319 or 0x020353D7)
                : ctx.R14 == 0x02035231;
            if (!supported || !centered && !enabled)
            {
                if (centered) ClearCentered();
                LogFallback(debug, parameters, !enabled ? "类别关闭" : "调用点未覆盖");
                native(ctx);
                return;
            }

            uint surface = centered ? Memory.Peek<uint>(CenteredSurface) : 0;
            bool appending = centered && append != 0;
            bool keep = centered && ctx.R2 == 0 && ctx.R3 == 0;
            string? prefix = appending && surface != 0 && surface == s_centeredSurface ? s_centeredBody : null;
            bool takeover = enabled && (!appending || prefix is not null);
            if (centered)
            {
                ClearCentered();
                if (!takeover) LogFallback(debug, parameters, !enabled ? "类别关闭" : "追加前文不可用或文字表面已变更");
            }
            var previous = s_current;
            var display = new Display(centered, takeover, appending, keep, style, parameters) { Prefix = prefix, Body = prefix };
            s_current = display;
            try { native(ctx); }
            finally
            {
                s_current = previous;
                if (debug && CanRun() && display.Pages != 0)
                    GameLogger.Info("NPC-DIALOG", $"专用正文返回 {parameters} 自绘页数={display.Pages}");
                if (!centered && CanRun())
                {
                    if (s_multilineTail is { } tail) GameDialogs.Close(tail);
                    s_multilineTail = display.Session;
                }
                else if (keep && CanRun() && display.Body is not null)
                {
                    s_centeredSurface = surface;
                    s_centeredBody = display.Body;
                    s_centeredTail = display.Session;
                }
                else Close(display);
            }
        };
    }

    private static string Combine(string? prefix, string text, int scrolled)
    {
        string body = string.IsNullOrEmpty(prefix) ? text : string.IsNullOrEmpty(text) ? prefix : prefix + "\n" + text;
        int start = 0;
        for (int line = 0; line < scrolled; line++)
        {
            int next = body.IndexOf('\n', start);
            if (next < 0) break;
            start = next + 1;
        }
        return body[start..];
    }

    private static void ClearCentered()
    {
        if (s_centeredTail is { } session) GameDialogs.Close(session);
        s_centeredTail = null;
        s_centeredSurface = 0;
        s_centeredBody = null;
    }

    private static bool WaitForPresentation(RecompContext ctx, GameDialogs.Session session)
    {
        var saved = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
        while (!GameDialogs.IsPresented(session))
        {
            if (GameDialogs.TryTakeResult(session, out _)) return false;
            ctx.R14 = saved.R14;
            F.FUN_020249A8(ctx);
            if (!CanRun()) return false;
            (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14) = saved;
        }
        return true;
    }

    private static string? DecodeBody(ReadOnlySpan<ushort> glyphs)
    {
        Span<ushort> visible = stackalloc ushort[glyphs.Length + 1];
        int output = 0;
        for (int index = 0; index < glyphs.Length; index++)
        {
            if (glyphs[index] != '@')
            {
                visible[output++] = glyphs[index];
                continue;
            }
            if (++index == glyphs.Length || glyphs[index] != 'w') return null;
            // 原版循环消费 @w、连续十进制数字以及紧随数字的一个分隔字形。
            while (index + 1 < glyphs.Length && glyphs[index + 1] is >= '0' and <= '9') index++;
            index++;
        }
        visible[output] = 0;
        return NativeGlyphMap.DecodeResolved(visible[..(output + 1)]);
    }

    private static bool TryMeasureGlyph(RecompContext ctx)
    {
        // FUN_0205BAA8 的返回值来自字体虚表 +0xC 输出的度量记录 +2。
        // 原版继续用同一宽度计算字距和行位置，像素由自绘窗口呈现。
        var saved = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R13, ctx.R14);
        uint font = ctx.R1;
        uint scratch = ctx.R13 - 0x130;
        uint lookup = Memory.Peek<uint>(Memory.Peek<uint>(font) + 0xC);
        ctx.R13 = scratch;
        Memory.Poke<uint>(scratch) = 0x100;
        Memory.Poke<uint>(scratch + 8) = 0;
        ctx.R0 = font;
        ctx.R1 = scratch + 8;
        ctx.R3 = scratch + 0x10;
        Recomp.LookupFunc(lookup)(ctx);
        if (!CanRun()) return true;
        uint metrics = Memory.Peek<uint>(scratch + 8);
        (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R13, ctx.R14) = saved;
        if (metrics == 0) return false;
        ctx.R0 = unchecked((uint)(sbyte)Memory.Peek<byte>(metrics + 2));
        return true;
    }

    private static bool CanRun() => !Recomp.IsUnwinding && !Recomp.HasPendingResume;

    private static void Close(Display display)
    {
        if (display.Session is { } session) GameDialogs.Close(session);
        display.Session = null;
    }

    private static void LogFallback(bool debug, string parameters, string reason)
    {
        if (debug) GameLogger.Info("NPC-DIALOG", $"原版回退 {parameters} 原因={reason}");
    }
}
