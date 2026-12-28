using LibRecomp;
using F = RecompiledFuncs.ARM9.Funcs;
using M = NTRModern.ARM9.Memory;

namespace MetalMax3.NativeGame.Service;

internal static class NativeEquipmentService
{
    // 0207B914 逐槽筛选装备。前 3 格共用武器类别，后 5 格的顺序取自 ROM。
    private static int Count(int id)
    {
        int total = 0;
        for (uint i = 0; i < 297; i++)
        {
            uint packed = M.Peek<uint>(0x0219FF6Cu + i*4);
            if ((ushort)packed == id) total += (int)(packed >> 16);
        }
        return total;
    }

    private static bool Compatible(RecompContext c,uint actor,int slot,int id)
    {
        uint stack = c.R13;
        if (stack is not (>= 0x02000040 and <= 0x02400000) and not (>= 0x027E0040 and <= 0x027E4000)) return false;
        uint temp = c.R13 = stack - 64;
        try
        {
            NativeGameActions.Call(c,F.FUN_0203C8C0,(int)temp,id);
            if (!NativeGameActions.Ready) return false;
            byte category = M.Peek<byte>(temp+2);
            if (category != M.Peek<uint>(0x020EFCC4u+4u*(uint)slot)) return false;
            NativeGameActions.Call(c,category == 1 ? F.FUN_02075D84 : F.FUN_02075DE4,(int)temp+16,(int)temp);
            if (!NativeGameActions.Ready) return false;
            byte job = M.Peek<byte>(actor+12);
            return job < 16 && (M.Peek<ushort>(temp+16) & M.Peek<ushort>(0x02106094u+2u*job)) != 0;
        }
        finally { if (NativeGameActions.Ready) c.R13 = stack; }
    }

    /// <summary>在自由行动回调内卸装，原物品入袋后重算。返回原 ID 和现 ID。</summary>
    internal static NativeGameActions.Result Unequip(RecompContext c,int position,int slot) => Change(c,position,slot,0);
    /// <summary>按队伍位置及 0 至 7 的装备槽交换一件背包装备，职业不符或容量不足时拒绝。</summary>
    internal static NativeGameActions.Result Equip(RecompContext c,int position,int slot,int item) =>
        item <= 0 ? new(0,0,"请指定装备。") : Change(c,position,slot,item);

    private static NativeGameActions.Result Change(RecompContext c,int position,int slot,int item)
    {
        uint p = NativePlayerService.Address(position);
        if (!NativeFieldService.InFieldCallback || NativeMapService.TransitionRequested || p == 0 || (uint)slot >= 8 || (uint)item > ushort.MaxValue)
            return new(0,0,"无效队员、装备或槽位。");
        uint address = p + 0x2A + 2u*(uint)slot;
        ushort old = M.Peek<ushort>(address);
        if (old == item) return new(old,old);
        int stock = item == 0 ? 0 : Count(item);
        if (item != 0 && (stock == 0 || !Compatible(c,p,slot,item))) return new(old,old,"缺少装备或无法装备。");
        if (slot < 3 && M.Peek<byte>(p+0x4e+(uint)slot)!=0) return new(old,old,"特殊武器状态，交由原版处理。");
        int previous = old == 0 ? 0 : Count(old);
        if (old != 0 && (NativeGameActions.Call(c,F.FUN_02075C14,old,1,true)<0 || !NativeGameActions.Ready))
            return new(old,old,"旧装备无法入袋。");
        // 两次背包操作共用原版压缩逻辑。正常同步返回但读回不符时恢复整段装备栏。
        var backup = new uint[297];
        for (uint i=0;i<backup.Length;i++) backup[i]=M.Peek<uint>(0x0219FF6C+i*4);
        if (old != 0) NativeGameActions.Call(c,F.FUN_02075C14,old,1);
        if (NativeGameActions.Ready && item != 0) NativeGameActions.Call(c,F.FUN_02075C50,item,1);
        if (!NativeGameActions.Ready) return new(old,old,"读档中断。");
        if ((old != 0 && Count(old)!=previous+1) || (item != 0 && Count(item)!=stock-1))
        {
            for (uint i=0;i<backup.Length;i++) M.Poke<uint>(0x0219FF6C+i*4)=backup[i];
            return new(old,old,"装备袋变化异常，已还原装备袋。");
        }
        M.Poke<ushort>(address)=(ushort)item;
        NativeGameActions.Call(c,F.FUN_02077170,(int)p);
        int after = M.Peek<ushort>(address);
        return new(old,after,NativeGameActions.Ready && after==item ? null : "装备重算未核实。");
    }
}