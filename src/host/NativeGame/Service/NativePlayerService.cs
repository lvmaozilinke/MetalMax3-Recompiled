using LibRecomp;
using F = RecompiledFuncs.ARM9.Funcs;
using M = NTRModern.ARM9.Memory;

namespace MetalMax3.NativeGame.Service;

internal static class NativePlayerService
{
    /// <summary>元素顺序按装备界面的六个图标。数值为 0 到 100 的显示抗性。</summary>
    internal enum Element { Fire, Ice, Electric, Sonic, Gas, Laser }
    internal enum Stat { BattleLevel, DrivingLevel, Scars, BaseManliness, BaseAttack, BaseDefense, BaseSpeed }

    /// <summary>人物常驻记录快照。Status 为原始状态字节，bit 0 为死亡。</summary>
    internal sealed record Player(byte Id, byte Job, byte Status, ushort Level, uint Experience,
        ushort Hp, ushort MaxHp, ushort BaseAttack, ushort BaseDefense, ushort BaseSpeed,
        ushort Defense, ushort Speed, ushort[] Equipment, ushort[] Attack, ushort BattleLevel, ushort DrivingLevel,
        ushort Scars, short BaseManliness, short Manliness, short[] ElementRates)
    {
        internal bool Dead => (Status & 1) != 0;
        // 原版 0207B69C 用 100 减有符号倍率并钳位。负倍率不能从显示值反推。
        internal int Resistance(Element element) => Math.Clamp(100 - ElementRates[(int)element],0,100);
    }

    /// <summary>按队伍位置查常驻角色，不能用于战斗临时对象。</summary>
    internal static uint Address(int position)
    {
        if ((uint)position >= 4) return 0;
        byte id = M.Peek<byte>(0x0219F7F4u + (uint)position);
        return id <= 8 ? 0x021A0BCCu + 0x70u * id : 0;
    }

    /// <summary>仅模拟线程读取。队伍位置为 0 到 3，空位返回 null。</summary>
    internal static Player? Read(int position)
    {
        uint p = Address(position);
        if (p == 0) return null;
        ushort Word(uint offset) => M.Peek<ushort>(p + offset);
        ushort[] Words(uint offset, int count) => Enumerable.Range(0,count).Select(i => Word(offset + 2u*(uint)i)).ToArray();
        return new(M.Peek<byte>(0x0219F7F4u + (uint)position), M.Peek<byte>(p+12), M.Peek<byte>(p+14),
            Word(0x10), M.Peek<uint>(p+0x14), Word(0x18), Word(0x1a), Word(0x1c), Word(0x1e), Word(0x20),
            Word(0x5c), Word(0x5e),
            Words(0x2a,8), Words(0x54,3), Word(0x22), Word(0x24), Word(0x26),
            (short)Word(0x28), (short)Word(0x60), Words(0x64,6).Select(x => (short)x).ToArray());
    }

    /// <summary>自由行动回调内修改基础属性，再调用 02077170 重算装备加成。重算会覆盖临时抗性。</summary>
    internal static bool Set(RecompContext ctx,int position,Stat stat,int value)
    {
        uint p = Address(position);
        if (p == 0 || !NativeFieldService.InFieldCallback || NativeMapService.TransitionRequested) return false;
        (int offset,int min,int max) = stat switch
        {
            Stat.BattleLevel => (0x22,1,999), Stat.DrivingLevel => (0x24,1,999),
            Stat.Scars => (0x26,0,999), Stat.BaseManliness => (0x28,-999,999),
            Stat.BaseAttack => (0x1C,0,9999), Stat.BaseDefense => (0x1E,0,9999),
            Stat.BaseSpeed => (0x20,0,9999), _ => (0,1,0)
        };
        if (value < min || value > max) return false;
        uint address = p+(uint)offset;
        M.Poke<short>(address)=(short)value;
        if (stat is Stat.BaseManliness or Stat.BaseAttack or Stat.BaseDefense or Stat.BaseSpeed)
            NativeGameActions.Call(ctx,F.FUN_02077170,(int)p);
        return NativeGameActions.Ready && M.Peek<short>(address)==value;
    }

    /// <summary>临时覆盖单项抗性。用 0 到 100 的显示值，换装重算后会失效。</summary>
    internal static bool SetResistance(int position,Element element,int percent)
    {
        uint p = Address(position);
        if (!NativeFieldService.InFieldCallback || NativeMapService.TransitionRequested || p==0 ||
            (uint)element>=6 || (uint)percent>100) return false;
        uint address=p+0x64+2u*(uint)element;
        M.Poke<short>(address)=(short)(100-percent);
        return M.Peek<short>(address)==100-percent;
    }

    /// <summary>按原版住宿恢复的常驻状态掩码清除异常，保留死亡位，不碰战斗副本。</summary>
    internal static bool ClearAilments(int position)
    {
        uint p = Address(position);
        if (p==0 || !NativeFieldService.InFieldCallback || NativeMapService.TransitionRequested) return false;
        M.Poke<byte>(p+14) &= 1;
        return M.Peek<byte>(p+14)<=1;
    }
}
