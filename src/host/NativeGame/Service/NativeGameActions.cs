using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.NativeGame.Entity.Item;
using F = RecompiledFuncs.ARM9.Funcs;
using Memory = NTRModern.ARM9.Memory;

namespace MetalMax3.NativeGame.Service;

// 在中文版模拟线程、可同步返回的对话回调中使用。
internal static class NativeGameActions
{
    internal readonly record struct Result(int Before,int After,string? Error = null);
    internal static bool Ready => !Recomp.IsUnwinding && !Recomp.HasPendingResume;
    internal static bool Supported(int id) => id is > 0 and <= 255 && NativeItemCatalog.Get(id) is { Category: 8 };
    internal static int Count(int id) => Supported(id) ? NativeInventoryService.FromLiveRam().Recovery
        .Where(i => i.ItemId == id).Sum(i => i.Quantity) : throw new ArgumentOutOfRangeException(nameof(id));
    internal static bool Has(int id,int amount) => amount > 0 && Count(id) >= amount;
    internal static int Money => Memory.Peek<int>(0x0219F768);

    /// <summary>模拟线程同步调用，保存易失寄存器。展开读档时不能覆盖恢复现场。</summary>
    internal static int Call(RecompContext c,Action<RecompContext> function,int arg,int count=0,bool check=false)
    {
        var saved = (c.R0,c.R1,c.R2,c.R3,c.R12,c.R14);
        try
        {
            c.R0 = unchecked((uint)arg);
            c.R1 = (uint)count;
            c.R2 = check ? 1u : 0u;
            function(c);
            return unchecked((int)c.R0);
        }
        finally { if (Ready) (c.R0,c.R1,c.R2,c.R3,c.R12,c.R14) = saved; }
    }

    /// <summary>原版余额有符号增减，扣款不足时不提交。</summary>
    internal static Result ChangeMoney(RecompContext c,int delta)
    {
        int before = Money;
        if (!Ready || before < 0 || (long)before+delta is < 0 or > int.MaxValue)
            return new(before,before,"余额不足或超出上限。");
        Call(c,F.FUN_02075840,delta);
        int after = Money;
        return new(before,after,Ready && after == before+delta ? null : "金额变更未核实。");
    }

    /// <summary>仅限恢复道具。正值入袋，负值扣除，读取前后库存判断结果。</summary>
    internal static Result ChangeItem(RecompContext c,int id,int delta)
    {
        int before = Count(id);
        if (!Ready || delta is < -99 or > 99 || before+delta is < 0 or > 99)
            return new(before,before,"道具不足或数量超出上限。");
        if (delta > 0)
        {
            if (Call(c,F.FUN_02075C14,id,delta,true) < 0 || !Ready) return new(before,before,"道具袋已满或操作中断。");
            Call(c,F.FUN_02075C14,id,delta);
        }
        else if (delta < 0) Call(c,F.FUN_02075C50,id,-delta);
        // 清空最后一个时返回值可以为负，以重读背包为准。
        int after = Count(id);
        return new(before,after,Ready && after == before+delta ? null : "道具变更未核实。");
    }
    // 合并中文版 02075C14 自行按目录类别分袋。先模拟入袋，再提交并回读。
    internal static Result AddToBag(RecompContext ctx,int id,int quantity)
    {
        if(!Ready || NativeItemCatalog.Get(id) is not {Category: >=1 and <=9} entry || quantity is <1 or >99)
            return new(0,0,"物品或数量无效。");
        int ReadCount()
        {
            var b=NativeInventoryService.FromLiveRam();
            var items=entry.Category switch {8=>b.Recovery,9=>b.Battle,7=>b.Special,_=>b.Equipment};
            return items.Where(i=>i.ItemId==id).Sum(i=>i.Quantity);
        }
        int before=ReadCount();
        if(before+quantity>99 || Call(ctx,F.FUN_02075C14,id,quantity,true)<0 || !Ready)
            return new(before,before,"没有足够空间或总数超出 99。");
        Call(ctx,F.FUN_02075C14,id,quantity);
        int after=ReadCount();
        return new(before,after,Ready && after==before+quantity ? null : "未能核实变更，请查看背包，勿重复添加。");
    }

    // 原版旅店 02076AF8 按四个队伍位置遍历，FF 为空，状态 bit0 表示死亡。
    internal static Result Heal(int position,int amount)
    {
        uint p = NativePlayerService.Address(position);
        if (!Ready || p == 0 || amount <= 0 || (Memory.Peek<byte>(p+14)&1) != 0)
            return new(0,0,"队员缺席或无法恢复。");
        int before = Memory.Peek<ushort>(p+24), max = Memory.Peek<ushort>(p+26);
        if (before == 0 || before > max) return new(before,before,"生命值异常或队员已倒下。");
        int expected = before + Math.Min(amount,max-before);
        Memory.Poke<ushort>(p+24) = (ushort)expected;
        int after = Memory.Peek<ushort>(p+24);
        return new(before,after,after == expected ? null : "生命值变更未核实。");
    }

    internal static Result Rest(RecompContext c,int price)
    {
        if (price < 0 || NativePlayerService.Address(0) == 0) return new(Money,Money,"住宿条件不满足。");
        var paid = ChangeMoney(c,-price);
        if (paid.Error != null) return paid;
        Call(c,F.FUN_02076AF8,0);
        for (int i=0;i<4;i++)
        {
            uint p = NativePlayerService.Address(i);
            if (p != 0 && (Memory.Peek<byte>(p+14)&1)==0 && Memory.Peek<ushort>(p+24)!=Memory.Peek<ushort>(p+26))
                return new(paid.Before,paid.After,"已付款，恢复未核实。");
        }
        return paid;
    }
}
