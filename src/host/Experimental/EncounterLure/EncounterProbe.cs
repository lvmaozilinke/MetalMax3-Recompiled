using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.NativeGame;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Experimental.EncounterLure;

/// <summary>临时诊断：记录图鉴/战斗相关候选函数调用，定位选中项解析与战斗入口。</summary>
internal static class EncounterProbe
{
    private const string Prefix = "[ENCPROBE]";
    private const uint GuideInputResume = 0x01F00772u;
    private static int s_93878, s_95150, s_94558, s_94104, s_9eb0c, s_95720, s_92a80, s_955b4, s_bbe2c;

    internal static void Install(bool guideEncounter = false)
    {
        var startMusic = F.Patches.FUN_020CC800;
        F.Patches.FUN_020CC800 = ctx =>
        {
            if (!Recomp.IsUnwinding && !Recomp.HasPendingResume)
                Console.Error.WriteLine($"{Prefix} music sequence={ctx.R0} LR=0x{ctx.R14:X8}");
            startMusic(ctx);
        };
        var f93878 = F.Patches.FUN_02093878;
        F.Patches.FUN_02093878 = ctx =>
        {
            if (!Recomp.IsUnwinding && s_93878++ < 200)
                Console.Error.WriteLine($"{Prefix} FUN_02093878 #{s_93878} R0=0x{ctx.R0:X8} [R0]=0x{Memory.Peek<ushort>(ctx.R0):X4} R1=0x{ctx.R1:X8} R2=0x{ctx.R2:X8} R3=0x{ctx.R3:X8} LR=0x{ctx.R14:X8}");
            f93878(ctx);
        };
        var f95150 = F.Patches.FUN_02095150;
        F.Patches.FUN_02095150 = ctx =>
        {
            if (!Recomp.IsUnwinding && s_95150++ < 100)
                Console.Error.WriteLine($"{Prefix} FUN_02095150 #{s_95150} R0=0x{ctx.R0:X8} R1=0x{ctx.R1:X8} LR=0x{ctx.R14:X8}");
            f95150(ctx);
        };
        var f94558 = F.Patches.FUN_02094558;
        F.Patches.FUN_02094558 = ctx =>
        {
            if (!Recomp.IsUnwinding && s_94558++ < 100)
                Console.Error.WriteLine($"{Prefix} FUN_02094558 #{s_94558} R0=0x{ctx.R0:X8} R1=0x{ctx.R1:X8} LR=0x{ctx.R14:X8}");
            f94558(ctx);
        };
        var f94104 = F.Patches.FUN_02094104;
        F.Patches.FUN_02094104 = ctx =>
        {
            if (!Recomp.IsUnwinding && s_94104++ < 100)
                Console.Error.WriteLine($"{Prefix} FUN_02094104 #{s_94104} R0=0x{ctx.R0:X8} LR=0x{ctx.R14:X8}");
            f94104(ctx);
        };
        var f9eb0c = F.Patches.FUN_0209EB0C;
        F.Patches.FUN_0209EB0C = ctx =>
        {
            if (!Recomp.IsUnwinding && s_9eb0c++ < 100)
                Console.Error.WriteLine($"{Prefix} FUN_0209EB0C #{s_9eb0c} R0=0x{ctx.R0:X8} LR=0x{ctx.R14:X8}");
            f9eb0c(ctx);
        };
        var f95720 = F.Patches.FUN_02095720;
        F.Patches.FUN_02095720 = ctx =>
        {
            if (!Recomp.IsUnwinding && s_95720++ < 50)
                Console.Error.WriteLine($"{Prefix} FUN_02095720 #{s_95720} LR=0x{ctx.R14:X8} party={ReadParty()}");
            f95720(ctx);
        };
        var f92a80 = F.Patches.FUN_02092A80;
        F.Patches.FUN_02092A80 = ctx =>
        {
            if (!Recomp.IsUnwinding && s_92a80++ < 50)
                Console.Error.WriteLine($"{Prefix} FUN_02092A80 #{s_92a80} LR=0x{ctx.R14:X8}");
            f92a80(ctx);
        };
        var f955b4 = F.Patches.FUN_020955B4;
        F.Patches.FUN_020955B4 = ctx =>
        {
            if (!Recomp.IsUnwinding && s_955b4++ < 50)
                Console.Error.WriteLine($"{Prefix} FUN_020955B4 #{s_955b4} LR=0x{ctx.R14:X8}");
            f955b4(ctx);
        };
        var fbbe2c = F.Patches.FUN_020BBE2C;
        F.Patches.FUN_020BBE2C = ctx =>
        {
            if (!Recomp.IsUnwinding && s_bbe2c++ < 50)
                Console.Error.WriteLine($"{Prefix} FUN_020BBE2C #{s_bbe2c} R0=0x{ctx.R0:X8} R1=0x{ctx.R1:X8} LR=0x{ctx.R14:X8}");
            fbbe2c(ctx);
            if (!Recomp.IsUnwinding && s_bbe2c <= 50)
                Console.Error.WriteLine($"{Prefix}   -> party={ReadParty()}");
        };
        Console.Error.WriteLine($"{Prefix} installed");
        PatchMod154("MOD154_FUN_01F00400");
        PatchMod154("MOD154_FUN_01F037A0");
        PatchMod154("MOD154_FUN_01F053C0");
        PatchMod154("MOD154_FUN_01F02020");
        PatchMod154Row("MOD154_FUN_01F01200");
        PatchMod154Row("MOD154_FUN_01F01300");
        PatchMod154Row("MOD154_FUN_01F03200");
    }

    private static uint s_lastRowSig;

    private static void PatchMod154Row(string name)
    {
        var field = typeof(F.Patches).GetField(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        if (field?.GetValue(null) is not RecompFunc original)
        {
            Console.Error.WriteLine($"{Prefix} missing {name}");
            return;
        }
        RecompFunc wrapper = ctx =>
        {
            if (!Recomp.IsUnwinding)
                DumpRow(name, ctx.R4, ctx.R5);
            original(ctx);
        };
        field.SetValue(null, wrapper);
    }

    private static void DumpRow(string name, uint r4, uint r5)
    {
        if (r4 < 0x02000000u || r4 >= 0x02400000u) return;
        uint resource = Memory.Peek<uint>(r4 + 0x30);
        if (resource < 0x01F00000u || resource >= 0x02000000u) return;
        uint table = Memory.Peek<uint>(resource + 8);
        if (table < 0x02000000u || table >= 0x02400000u) return;
        uint state = Memory.Peek<uint>(r4 + 0x20);
        uint page = Memory.Peek<uint>(r4 + 0x24);
        uint row = Memory.Peek<uint>(r4 + 0x78);
        uint pageDesc = table + page * 0x18;
        uint list = Memory.Peek<uint>(pageDesc + 0x14);
        uint count = list >= 0x02000000u && list < 0x02400000u ? Memory.Peek<uint>(list) : 0;
        uint baseAddr = list >= 0x02000000u && list < 0x02400000u ? Memory.Peek<uint>(list + 4) : 0;
        uint rec = baseAddr >= 0x02000000u && baseAddr < 0x02400000u && row < count ? baseAddr + row * 0x18 : 0;
        uint cur = Memory.Peek<uint>(r4 + 0x64);
        uint page68 = Memory.Peek<uint>(r4 + 0x68);
        uint curW8 = cur >= 0x02000000u && cur < 0x02400000u ? Memory.Peek<uint>(cur + 8) : 0;
        uint r68w16 = page68 >= 0x02000000u && page68 < 0x02400000u ? Memory.Peek<uint>(page68 + 0x10) : 0;
        uint sig = state ^ (page << 8) ^ (row << 16) ^ (curW8 * 2654435761u) ^ (r68w16 << 3);
        if (sig == s_lastRowSig) return;
        s_lastRowSig = sig;
        string curDump = cur >= 0x02000000u && cur < 0x02400000u ? string.Join(",", Enumerable.Range(0, 8).Select(i => $"{Memory.Peek<uint>(cur + (uint)i * 4):X8}")) : "-";
        string recDump = rec == 0 ? "-" : string.Join(",", Enumerable.Range(0, 6).Select(i => $"{Memory.Peek<uint>(rec + (uint)i * 4):X8}"));
        string pageDump = string.Join(",", Enumerable.Range(0, 8).Select(i => $"{Memory.Peek<uint>(pageDesc + (uint)i * 4):X8}"));
        Console.Error.WriteLine($"{Prefix} ROW {name} R4={r4:X8} res={resource:X8} state={state} page={page} row={row} table={table:X8} pageDesc={pageDesc:X8}[{pageDump}] list={list:X8} count={count} base={baseAddr:X8} rec={rec:X8}[{recDump}] cur={cur:X8}[{curDump}] p68={page68:X8} r68w16={r68w16:X8} resCb=[{Memory.Peek<uint>(resource + 0x10):X8},{Memory.Peek<uint>(resource + 0x14):X8},{Memory.Peek<uint>(resource + 0x18):X8}]");
    }

    private static void PatchMod154(string name)
    {
        var field = typeof(F.Patches).GetField(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        if (field?.GetValue(null) is not RecompFunc original)
        {
            Console.Error.WriteLine($"{Prefix} missing {name}");
            return;
        }
        int count = 0;
        string last = "";
        RecompFunc wrapper = ctx =>
        {
            if (!Recomp.IsUnwinding)
            {
                uint r0 = ctx.R0;
                string state = $"r0={r0:X8} LR={ctx.R14:X8} r1={ctx.R1:X8} r2={ctx.R2:X8} r3={ctx.R3:X8}";
                if (r0 >= 0x02000000u && r0 < 0x02400000u)
                {
                    uint w0 = Memory.Peek<uint>(r0);
                    uint w1 = Memory.Peek<uint>(r0 + 4);
                    uint w2 = Memory.Peek<uint>(r0 + 8);
                    uint w3 = Memory.Peek<uint>(r0 + 12);
                    state += $" [{w0:X8},{w1:X8},{w2:X8},{w3:X8}]";
                }
                if (state != last && count++ < 200)
                {
                    last = state;
                    Console.Error.WriteLine($"{Prefix} {name} #{count} {state}");
                }
            }
            original(ctx);
        };
        field.SetValue(null, wrapper);
    }

    private static string ReadParty()
    {
        var parts = new List<string>();
        for (uint i = 0; i < 10; i++)
        {
            uint entry = 0x021A5E58u + i * 6;
            ushort id = Memory.Peek<ushort>(entry);
            if (id == 0) break;
            parts.Add($"{id}:{Memory.Peek<byte>(entry + 2)}:{Memory.Peek<byte>(entry + 3)}:{Memory.Peek<byte>(entry + 4)}");
        }
        return string.Join(",", parts);
    }
}
