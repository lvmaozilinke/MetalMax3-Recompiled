using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.Ui;

namespace MetalMax3.Experimental.DialogueEvents;

internal static class CommonEvents
{
    // 只在自定义正文会话期间隐藏原画，原版提问仍保留在游戏内存中。
    private static volatile bool replacesPrompt;
    internal static bool ReplacesPrompt => replacesPrompt;

    internal static bool Choose(RecompContext c, Npc npc, string? text, GameDialogs.Option[] options,
        out int selected, int focus = 0)
    {
        bool previous = replacesPrompt;
        replacesPrompt = text != null;
        try
        {
            return NativeDialogPresentation.TryChoose(c, text == null ? "" : npc.Name, text ?? "", options,
                out selected, initialOption:focus, preserveNativeBody:true);
        }
        finally { replacesPrompt = previous; }
    }

    internal static bool Run(RecompContext c, Npc npc, Choice choice, IReadOnlyDictionary<int,CommonEvent> events)
    {
        // 一个确认结果推进一次，不递归，也不从逐帧渲染中分派。
        while (choice.EventId != 0 && !Recomp.IsUnwinding && !Recomp.HasPendingResume)
        {
            var ev = events[choice.EventId];
            GameLogger.Info("NPC-EVENT", $"npc={npc.Id} option={choice.Id} event={ev.Id}");
            if (ev.Action != null) return ItemGift.Confirm(c,npc,ev);
            GameDialogs.Option[] buttons = ev.Options.Length == 0 ? [new(0,"返回")] :
                ev.Options.Select((o,i) => new GameDialogs.Option(i,o.Text)).ToArray();
            if (!Choose(c,npc,ev.Text,buttons,out int index)) return false;
            if (index < 0 || index >= ev.Options.Length) break;
            choice = ev.Options[index];
        }
        return true;
    }
}
