using LibRecomp;
using MetalMax3.NativeGame.Service;
using LibRecomp.ARM9;
using MetalMax3.NativeGame.Entity.Item;

namespace MetalMax3.Experimental.DialogueEvents;

internal static class ItemGift
{
    internal static bool Valid(CommonEvent ev) => ev.Action switch
    {
        "giveItem" or "takeItem" or "hasItem" => ev.ItemId is int id && NativeGameActions.Supported(id) && ev.Amount is >= 1 and <= 99,
        "changeMoney" => ev.ItemId == null && ev.Amount != 0,
        "heal" => ev.ItemId == null && ev.Position is >= 0 and <= 3 && ev.Amount > 0,
        "rest" => ev.ItemId == null && ev.Amount > 0,
        _ => false
    };

    internal static bool Confirm(RecompContext c,Npc npc,CommonEvent ev)
    {
        int id = ev.ItemId ?? 0;
        int delta = ev.Action is "takeItem" or "rest" ? -ev.Amount : ev.Amount;
        string name = ev.Action == "heal" ? $"队员{ev.Position+1} HP" : id == 0 ? "金钱" : NativeItemCatalog.GetName(id);
        if (ev.Action == "hasItem")
            return CommonEvents.Choose(c,npc,$"{ev.Text}\n{name} × {NativeGameActions.Count(id)}　{(NativeGameActions.Has(id,ev.Amount) ? "足够" : "不足")}",[new(0,"返回")],out _);
        if (!CommonEvents.Choose(c,npc,$"{ev.Text}\n{name} {delta:+0;-0;0}",[new(1,"确认"),new(0,"取消")],out int result)) return false;
        if (!NativeGameActions.Ready || result != 1) return true;
        var change = ev.Action switch
        {
            "heal" => NativeGameActions.Heal(ev.Position,delta),
            "rest" => NativeGameActions.Rest(c,ev.Amount),
            "changeMoney" => NativeGameActions.ChangeMoney(c,delta),
            _ => NativeGameActions.ChangeItem(c,id,delta)
        };
        GameLogger.Info("NPC-EVENT",$"{ev.Action} event={ev.Id} item={id} before={change.Before} after={change.After} error={change.Error}");
        if (!NativeGameActions.Ready) return true;
        return CommonEvents.Choose(c,npc,change.Error ?? $"{name}　{change.Before} → {change.After}",[new(0,"返回")],out _);
    }
}
