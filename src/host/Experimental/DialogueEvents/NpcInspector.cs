using LibRecomp.ARM9;
using LibRecomp;
using MetalMax3.NativeGame.Service;
using F = RecompiledFuncs.ARM9.Funcs;
using Memory = NTRModern.ARM9.Memory;

namespace MetalMax3.Experimental.DialogueEvents;

internal static class NpcInspector
{
    [ThreadStatic] private static string? report;
    private static bool Ready => !Recomp.IsUnwinding && !Recomp.HasPendingResume;
    internal static volatile string? Latest;
    private static readonly bool WriteFile = Environment.GetCommandLineArgs().Contains("--inspect-npc");
    private static void Write(string line)
    {
        report += line + Environment.NewLine;
        GameLogger.Info("NPC-ID", line);
        Latest = report;
        if (!WriteFile) return;
        try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"最近交谈NPC.txt"),report,System.Text.Encoding.UTF8); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { GameLogger.Info("NPC-ID",ex.Message); }
    }

    private static bool installed;
    internal static void Install()
    {
        if (installed) return;
        installed = true;
        var interaction = F.Patches.FUN_02064AD4;
        F.Patches.FUN_02064AD4 = c =>
        {
            var previous = report;
            report = null;
            try { interaction(c); } finally { report = previous; }
        };
        var lookup = F.Patches.FUN_0206F570;
        F.Patches.FUN_0206F570 = c =>
        {
            bool record = Ready && c.R14 == 0x02064B0B;
            uint index = c.R1;
            lookup(c);
            if (!record || !Ready) return;
            report = null;
            if (c.R0 is < 0x02000000 or > 0x023FFFE0) return;
            string name = "";
            for (uint i=0;i<16;i++)
            {
                byte b = Memory.Peek<byte>(c.R0+8+i);
                if (b is < 32 or > 126) break;
                name += (char)b;
            }
            Write($"{DateTime.Now:G}  回调 binding = {(name.Length==0 ? "（无回调）" : name)}  NPCT 局部索引 = {index}  flags = {Memory.Peek<uint>(c.R0+4):X8}  TEXT = {Memory.Peek<uint>(c.R0+24):X8}");
        };
        // 选项只能在 ARM 参数尚有效时读取。调试面板消费文本副本。
        if (DeveloperTools.Enabled)
        {
            var choices = F.Patches.FUN_02045898;
            F.Patches.FUN_02045898 = c =>
            {
                if (Ready && report != null)
                    foreach (var entry in NativeChoiceCatalog.Read(c))
                        Write($"选项 {entry.NativeResult}　{entry.MessageId:X8}　{entry.Text}");
                choices(c);
            };
        }
        var text = F.Patches.FUN_0203C0D8;
        F.Patches.FUN_0203C0D8 = c => { if (Ready && report != null) Write($"对白 {c.R0:X8} LR={c.R14:X8}"); text(c); };
        var prompt = F.Patches.FUN_0203C160;
        F.Patches.FUN_0203C160 = c => { if (Ready && report != null) Write($"提问 {c.R0:X8} LR={c.R14:X8}"); prompt(c); };
    }
}
