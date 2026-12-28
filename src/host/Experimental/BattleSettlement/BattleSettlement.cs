using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.Ui;
using MetalMax3.NativeGame.Service;
using MetalMax3.NativeGame.Entity.Item;
using Player = MetalMax3.NativeGame.Service.NativePlayerService;
using M = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Experimental;

internal static class BattleSettlement
{
    internal static volatile bool Enabled;
    private static readonly bool Trace = Environment.GetEnvironmentVariable("MM3_SETTLEMENT_TRACE") == "1";
    private static RecompFunc? previousMessage;
    private static bool installed;
    private const uint Battle = 0x021A5C98;
    [ThreadStatic] private static Summary? current;

    internal sealed record Growth(string Name, Player.Player Before, Player.Player After);
    private const uint BioLevel = 0x0219F7B6, BioExp = 0x0219F7E0;
    internal sealed record Tank(uint Address, string Name, int Defense, int Ammo, int Chassis)
    {
        internal static Tank Read(uint address)
        {
            Span<ushort> glyphs = stackalloc ushort[8];
            for (int i = 0; i < glyphs.Length; i++)
                glyphs[i] = M.Peek<ushort>(address + (uint)i * 2);
            string name = NativeGlyphMap.Decode(glyphs);
            if (name.Contains('?')) name = "";
            return new(address, name, M.Peek<ushort>(address + 0x1E),
                M.Peek<ushort>(address + 0x22), M.Peek<ushort>(address + 0x14));
        }
    }

    internal sealed record Subjob(string Name, string Job, int Before, int After, uint Gain, string[] Learned);

    internal static bool AddSubjob(Subjob message)
    {
        if (current is not { Awarding: true } result) return false;
        result.Subjobs.Add(message);
        return true;
    }

    internal sealed class Summary
    {
        internal readonly List<Subjob> Subjobs = [];
        internal uint Experience, Gold;
        internal readonly List<Growth> Growth = [];
        internal readonly List<string> Drops = [];
        internal bool Awarding;
        internal uint? InitialTankExp;
        internal uint TankExpGain;
        internal int InitialLevel, FinalLevel;
        internal Tank? TankBefore, TankAfter;

        internal void FinishTank()
        {
            if (InitialTankExp is not uint initial) return;
            uint total = M.Peek<uint>(BioExp);
            if (total > initial) TankExpGain = total - initial;
            FinalLevel = M.Peek<byte>(BioLevel);
            if (TankBefore != null) TankAfter = Tank.Read(TankBefore.Address);
        }
    }

    private static string Name(int slot)
    {
        uint address = Player.Address(slot);
        Span<ushort> glyphs = stackalloc ushort[6];
        for (int i = 0; i < glyphs.Length; i++)
            glyphs[i] = M.Peek<ushort>(address + (uint)i * 2);
        string name = NativeGlyphMap.Decode(glyphs);
        return string.IsNullOrWhiteSpace(name) || name.Contains('?') ? $"队员{slot + 1}" : name;
    }

    internal static void Install()
    {
        // 乘降模块在每次读档重新设置此入口，始终保留它的警告处理。
        if (F.Patches.FUN_02079510 != Message)
        {
            previousMessage = F.Patches.FUN_02079510;
            F.Patches.FUN_02079510 = Message;
        }
        if (installed) return;
        installed = true;
        var action = F.Patches.FUN_02091420;
        F.Patches.FUN_02091420 = ctx =>
        {
            if (!Enabled || inAction || Recomp.HasPendingResume || Recomp.IsUnwinding)
            {
                action(ctx);
                return;
            }
            // 只在本次原版行动调用内收集。读档恢复到结算中途不接管残缺数据。
            current = null;
            try
            {
                inAction = true;
                action(ctx);
                if (current is not { } result || Recomp.IsUnwinding || Recomp.HasPendingResume) return;
                current = null;
                result.FinishTank();
                result.Gold = M.Peek<uint>(Battle + 0x50);
                if (Trace) Console.Error.WriteLine($"[SETTLE] phase={M.Peek<uint>(Battle+0x28)} exp={result.Experience} gold={result.Gold} tank={result.InitialLevel}->{result.FinalLevel} tankExp={result.TankExpGain} growth={result.Growth.Count} drops={string.Join(",",result.Drops)}");
                if (result.Experience == 0 && result.Gold == 0 && result.Drops.Count == 0 && result.Growth.Count == 0 && result.Subjobs.Count == 0) return;
                var answer = NativeDialogPresentation.RunOverlay(ctx, "战斗结算", [new(0, "继续")], new SettlementPanel(result));
                if (Trace || answer.Code == DialogCode.Aborted)
                    Console.Error.WriteLine($"[SETTLE] panel result={answer.Code}");
            }
            finally { current = null; inAction = false; }
        };

        var level = F.Patches.FUN_0209112C;
        F.Patches.FUN_0209112C = ctx =>
        {
            if (current is not { } result || ctx.R14 != 0x02091B17 || ctx.R3 >= 4 || Recomp.HasPendingResume)
            {
                level(ctx);
                return;
            }
            int slot = (int)ctx.R3;
            var before = Player.Read(slot);
            if (before == null || before.Id != ctx.R0) { level(ctx); return; }
            result.Experience = ctx.R1;
            result.Awarding = true;
            try { level(ctx); }
            finally { result.Awarding = false; }
            if (Recomp.IsUnwinding || Recomp.HasPendingResume) return;
            if (Player.Read(slot) is { } after && after.Id == before.Id && after.Level > before.Level)
                result.Growth.Add(new(Name(slot), before, after));
        };

        // 原版仍负责掉落、背包满时的选择及特殊物品事件。-1 表示未入包。
        var give = F.Patches.FUN_020856F8;
        F.Patches.FUN_020856F8 = ctx =>
        {
            if (current is not { } result || ctx.R14 != 0x02091EDF || Recomp.HasPendingResume)
            {
                give(ctx);
                return;
            }
            int id = (int)ctx.R0;
            giving = true;
            try { give(ctx); }
            finally { giving = false; }
            if (Recomp.IsUnwinding || Recomp.HasPendingResume) return;
            string name = NativeItemCatalog.GetName(id);
            if (string.IsNullOrWhiteSpace(name)) name = $"道具 #{id}";
            result.Drops.Add(ctx.R0 == uint.MaxValue ? $"{name}（未入包）" : name);
        };
        var script = F.Patches.FUN_0205CEA8;
        F.Patches.FUN_0205CEA8 = ctx =>
        {
            if (giving && ctx.R14 == 0x02085D43 && ctx.R0 == 0 && ctx.R1 is >= 0x97 and <= 0x9A && !Recomp.HasPendingResume)
                return;
            script(ctx);
        };
    }

    [ThreadStatic] private static bool inAction, giving;

    private static void Message(RecompContext ctx)
    {
        if (inAction && !Recomp.HasPendingResume && !Recomp.IsUnwinding)
        {
            uint pc = ctx.R14 & ~1u;
            uint id = ctx.R0;
            if (Trace) Console.Error.WriteLine($"[SETTLE] lr={pc:X8} msg={id:X}");
            if ((pc, id) is (0x02091AEE, 0x71) or (0x02091D0E, 0x72) or (0x02091ED0, 0x73))
            {
                if (current == null && !GameDialogs.CanOpenOverlay)
                {
                    // 当前结算整体回退，避免窗口稍后就绪时只汇总后半段。
                    inAction = false;
                    if (Trace) Console.Error.WriteLine($"[SETTLE] native fallback {GameDialogs.Diagnose()}");
                    previousMessage!(ctx);
                    return;
                }
                current ??= new();
                if (id == 0x73)
                {
                    // 02091ED0 从同一栈槽取出即将发放的物品。仅类别 1～9 直接入包。
                    int itemId = M.Peek<ushort>(ctx.R13 + 0xC);
                    int? category = NativeItemCatalog.Get(itemId)?.Category;
                    bool showName = category is not (>= 1 and <= 9);
                    if (Trace) Console.Error.WriteLine($"[SETTLE] drop={itemId} category={category} showName={showName}");
                    if (showName) previousMessage!(ctx);
                    return;
                }
                if (id == 0x71)
                {
                    current.Experience = M.Peek<uint>(ctx.R5 + 8);
                    current.InitialTankExp = M.Peek<uint>(BioExp);
                    current.InitialLevel = M.Peek<byte>(BioLevel);
                }
                return;
            }
            // 生物战车在队员经验结算之后独立升级。首次提示时 R4 指向升级前的车辆。
            if (current is { InitialTankExp: not null, InitialLevel: > 0 and < 99 } result)
            {
                if ((pc, id) == (0x02091BCAu, 0x80u) && result.TankBefore == null)
                {
                    const uint first = 0x021A1B8C, stride = 0x256;
                    if (ctx.R4 >= first && ctx.R4 < first + 12 * stride && (ctx.R4 - first) % stride == 0)
                        result.TankBefore = Tank.Read(ctx.R4);
                }
                if (result.TankBefore?.Address == ctx.R4 && (pc, id) is
                    (0x02091BCA, 0x80) or (0x02091C36, 0x89) or (0x02091C98, 0x8A) or (0x02091CCE, 0x62))
                    return;
            }
            if (current is { Awarding: true } && (pc, id) is
                (0x020911C4, 0x80) or (0x0209121A, 0x81) or (0x02091240, 0x82) or
                (0x02091266, 0x83) or (0x0209128C, 0x84) or (0x020912B2, 0x85) or (0x020912D8, 0x86) or
                (0x02091316, 0x11C or 0x11D))
                return;
        }
        previousMessage!(ctx);
    }
}
