using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.NativeGame.Service;
using MetalMax3.Ui;
using F = RecompiledFuncs.ARM9.Funcs;
using Memory = NTRModern.ARM9.Memory;

namespace MetalMax3.Experimental.DialogueEvents;

internal static class HunterOffice
{
    private static bool installed;
    [ThreadStatic] private static bool target;
    [ThreadStatic] private static bool prompted;
    private static bool Ready => !Recomp.IsUnwinding && !Recomp.HasPendingResume;
    private static readonly uint[] Messages = [0xF87E235D,0x617772E7,0x16704271,0x8814D7D2,0x1CDC036B];
    internal static void Install()
    {
        if (installed) return;
        var data = DialogueCatalog.Load(Path.Combine(AppContext.BaseDirectory,"data","dialogue-events","dialogue.json"));
        if (data == null) return;
        if (data.Npcs.SingleOrDefault(n => n.Binding == "H17_N1") is not { } npc) return;
        installed = true;
        var events = data.Events.ToDictionary(e => e.Id);
        GameLogger.Info("NPC-EVENT", $"已启用 {npc.Id}");
        var interaction = F.Patches.FUN_02064AD4;
        F.Patches.FUN_02064AD4 = c =>
        {
            var previous = (target,prompted);
            target = prompted = false;
            try { interaction(c); }
            finally { (target,prompted) = previous; }
        };
        var lookup = F.Patches.FUN_0206F570;
        F.Patches.FUN_0206F570 = c =>
        {
            bool record = Ready && c.R14 == 0x02064B0B;
            uint index = c.R1;
            lookup(c);
            if (!record) return;
            prompted = false;
            target = Ready && index == 1 && c.R0 is >= 0x02000000 and <= 0x023FFFE0 &&
                Memory.Peek<uint>(c.R0+4) == 0x40000017 && Match(c.R0+8);
            if (target) GameLogger.Info("NPC-EVENT", "命中 H17_N1");
        };
        var prompt = F.Patches.FUN_0203C160;
        F.Patches.FUN_0203C160 = c =>
        {
            bool match = target && Ready && c.R0 == 0x815B16DE && c.R14 == 0x0204A3CD;
            prompt(c);
            prompted = match && Ready;
        };
        var menu = F.Patches.FUN_02045898;
        F.Patches.FUN_02045898 = c =>
        {
            bool active = target && prompted && Ready && c.R14 == 0x0204A3E1;
            prompted = false;
            if (active)
            {
                var entries = NativeChoiceCatalog.Read(c);
                if (entries.Select(e => e.MessageId).SequenceEqual(Messages) && entries.All(e => !string.IsNullOrWhiteSpace(e.Text)) &&
                    Run(c,npc,entries,events)) return;
                GameLogger.Info("NPC-EVENT", "回退原版菜单");
            }
            menu(c);
        };
    }

    private static bool Match(uint ptr)
    {
        ReadOnlySpan<byte> expected = "H17_N1\0"u8;
        for (int i=0;i<expected.Length;i++) if (Memory.Peek<byte>(ptr+(uint)i)!=expected[i]) return false;
        return true;
    }

    private static bool Run(RecompContext c,Npc npc,NativeChoiceCatalog.Entry[] entries,Dictionary<int,CommonEvent> events)
    {
        const int custom = 100;
        var options = entries.Select(e => new GameDialogs.Option(e.NativeResult,e.Text!)).ToList();
        options.InsertRange(options.Count-1,npc.Options.Select((o,i) => new GameDialogs.Option(custom+i,o.Text)));
        int focus = 0;
        while (Ready)
        {
            GameLogger.Info("NPC-EVENT", $"菜单 {npc.Id} count={options.Count}");
            if (!CommonEvents.Choose(c,npc,npc.Greeting,options.ToArray(),out int selected,focus)) return false;
            if (!Ready) return true;
            if (selected == -1 || entries.Any(e => e.NativeResult == selected))
            {
                GameLogger.Info("NPC-EVENT", $"原版返回 {selected}");
                c.R0 = unchecked((uint)selected);
                return true;
            }
            if (selected < custom || selected >= custom+npc.Options.Length) return false;
            focus = options.FindIndex(o => o.Id == selected);
            if (!CommonEvents.Run(c,npc,npc.Options[selected-custom],events)) return false;
        }
        return true;
    }
}
