using System.Buffers.Binary;
using NTRModern;
using ARM9Memory = NTRModern.ARM9.Memory;

namespace MetalMax3;

/// <summary>
/// 金手指 64 位位标志(实际只用到 bit0..bit54,共 55 位)。
/// <para>
/// 位序固定且与 <c>src/ui/src/settings_window.cpp</c> 的 <c>kCheatCombat / kCheatExplore / kCheatTank / kCheatShop</c>
/// 以及 <c>src/ui/src/mm3_ui_api.h</c> 的 <c>cheat_flags</c>(低 32 位)+ <c>cheat_flags_hi</c>(bit32..bit54)严格一致;
/// 新增功能只能追加到 bit54 之后,禁止插位。
/// </para>
/// <para>
/// 分类:RAM 数据类金手指由 <see cref="Cheats.ApplyFrame"/> 直接写主存;ARM9 代码补丁类只把位掩码同步到
/// <c>NTRModern.WanHooks.ActiveCheatFlags</c>,由重编译的 ARM9 代码在自身分支里读取生效。
/// </para>
/// </summary>
[Flags]
internal enum CheatFlags : ulong
{
    /// <summary>全关。</summary>
    None = 0UL,

    // ---------------------------------------------------------------- ① 战斗辅助(bit 0..9)

    /// <summary>bit0 · RAM · 战斗中 HP/SP 不减:7 个槽位,base=0x021A5F30+i*0xB0,把 u16(base+2) 镜像到 u16(base)。</summary>
    BattleInfiniteHpSp = 1UL << 0,

    /// <summary>bit1 · RAM · 战斗中全员无异常状态:4 个 u32 清 0。</summary>
    BattleNoStatusAilments = 1UL << 1,

    /// <summary>bit2 · ARM9 补丁 · 常会心一击。</summary>
    AlwaysCriticalHit = 1UL << 2,

    /// <summary>bit3 · ARM9 补丁 · 特技无限 / 战车弹药不减。</summary>
    InfiniteSkillsAndAmmo = 1UL << 3,

    /// <summary>bit4 · ARM9 补丁 · 无限制使用特殊炮弹(发射选第 1 武器)。</summary>
    UnlimitedSpecialShells = 1UL << 4,

    /// <summary>bit5 · ARM9 补丁 · 乘坐战车也可用人的武器。</summary>
    HumanWeaponsOnTank = 1UL << 5,

    /// <summary>bit6 · RAM · 敌人 HP 为 1:10 个槽位,base=0x021A6400+i*0xAE,仅在 u16(base)&gt;1 时压到 1。</summary>
    EnemyHp1 = 1UL << 6,

    /// <summary>bit7 · ARM9 补丁 · 敌人道具必掉(战车装备必 3 星)。</summary>
    EnemyAlwaysDropItems = 1UL << 7,

    /// <summary>bit8 · RAM · 战斗金钱获得 100 倍:0x021A5CA8=0x2710(u16)。</summary>
    Money100x = 1UL << 8,

    /// <summary>bit9 · ARM9 补丁 · 闪光敌人必出。</summary>
    ShinyEnemyAlwaysEncounter = 1UL << 9,

    // ---------------------------------------------------------------- ② 探索与遇敌(bit 10..18)

    /// <summary>bit10 · ARM9 补丁 · 移动速度 2 倍。</summary>
    MoveSpeed2x = 1UL << 10,

    /// <summary>bit11 · ARM9 补丁 · 无视障碍物(按住 R 键穿墙)。</summary>
    WalkThroughWallsHoldR = 1UL << 11,

    /// <summary>bit12 · RAM · 迷彩盾 / 驱敌常开:0x021A9B03 起 2 字节 0xFF,0x01(奇地址按字节写)。</summary>
    CamoShieldAlwaysOn = 1UL << 12,

    /// <summary>bit13 · ARM9 补丁 · 完全不遇敌。</summary>
    NoEncounter = 1UL << 13,

    /// <summary>bit14 · ARM9 补丁 · 必定遇敌。</summary>
    AlwaysEncounter = 1UL << 14,

    /// <summary>bit15 · ARM9 补丁 · 低遇敌(判定间隔 64 步)。</summary>
    LowEncounter64Steps = 1UL << 15,

    /// <summary>bit16 · RAM · 转送装置至除错地图(按住 R+B):u32(0x0227E180)==0x169 时写 u16=0xFFFF;按住 R+B 时写 u16=0x0169。</summary>
    TeleportDebugMap = 1UL << 16,

    /// <summary>bit17 · ARM9 补丁 · 再挑战通缉犯。</summary>
    WantedBossRechallenge = 1UL << 17,

    /// <summary>bit18 · RAM · 通缉 BOSS 全开/逃走中:0x021AB503=1、0x021AB520=1,另有 7 个 u32=0x01010101。</summary>
    WantedBossRespawn = 1UL << 18,

    // ---------------------------------------------------------------- ③ 战车与改造(bit 19..26)

    /// <summary>bit19 · ARM9 补丁 · 战车装甲以外重量为 0。</summary>
    TankWeightZeroExceptArmor = 1UL << 19,

    /// <summary>bit20 · RAM · 全战车可载 18 个道具:12 辆战车,base=0x021A1BAC+i*0x256,u8=0x12。</summary>
    Tank18Items = 1UL << 20,

    /// <summary>bit21 · RAM · 全战车双重引擎:12 辆战车,base=0x021A1BA5+i*0x256,u8=0x01。</summary>
    TankDoubleEngine = 1UL << 21,

    /// <summary>bit22 · ARM9 补丁 · 战车超重也可改造。</summary>
    TankOverweightCanModify = 1UL << 22,

    /// <summary>bit23 · ARM9 补丁 · 守备力 / 特殊弹仓 0~127 自由改。</summary>
    DefenseAndShellBay0To127 = 1UL << 23,

    /// <summary>bit24 · ARM9 补丁 · 解除人 / 车全装备限制。</summary>
    RemoveEquipLimits = 1UL << 24,

    /// <summary>bit25 · ARM9 补丁 · 制造无需素材 / 改造无需稀有金属。</summary>
    CraftNoMaterials = 1UL << 25,

    /// <summary>bit26 · ARM9 补丁 · 改造可改到最大(满级后循环重来)。</summary>
    ModifyToMax = 1UL << 26,

    // ---------------------------------------------------------------- ④ 商店、道具与角色(bit 27..40)

    /// <summary>bit27 · RAM · 金钱/印章最大:0x0219F768=0x05F5E100(u32),0x0219F7BE=0x2710(u16)。</summary>
    MaxMoneyAndStamps = 1UL << 27,

    /// <summary>bit28 · ARM9 补丁 · 道具使用后不减。</summary>
    ItemUseNotDecrease = 1UL << 28,

    /// <summary>bit29 · RAM · 仓库道具全 3 星:99 格,base=0x021A0419+i*0x14,u8=0x03。</summary>
    StorageAll3Star = 1UL << 29,

    /// <summary>bit30 · ARM9 补丁 · 店内购入车用品必 3 星。</summary>
    ShopTankPartsAlways3Star = 1UL << 30,

    /// <summary>bit31 · ARM9 补丁 · 贩卖机必中奖。</summary>
    VendingAlwaysWin = 1UL << 31,

    /// <summary>bit32 · ARM9 补丁 · 可购入非卖车用品。</summary>
    BuyNonSellTankParts = 1UL << 32,

    /// <summary>bit33 · ARM9 补丁 · 店内商品无款式限制。</summary>
    ShopNoStyleLimit = 1UL << 33,

    /// <summary>bit34 · ARM9 补丁 · 商店卖全物品(START+↑人/←车/→弹)。</summary>
    ShopSellsAllItems = 1UL << 34,

    /// <summary>bit35 · RAM · 特斯拉铁桶(缸)120%:0x021AB53D=0x05,0x021AB53E=0x0B。</summary>
    TeslaBarrel120 = 1UL << 35,

    /// <summary>bit36 · RAM · 全员经验值 99999999:10 人,base=0x021A0BE0+i*0x70,u32=0x05F5E0FF。</summary>
    AllExpMax = 1UL << 36,

    /// <summary>bit37 · RAM · 全员能力 9999:10 人,base=0x021A0BE6+i*0x70,8 个连续 u16=0x270F。</summary>
    AllStats9999 = 1UL << 37,

    /// <summary>bit38 · RAM · 背包全物品 x95(全物品v2x95)。</summary>
    AllItems95 = 1UL << 38,

    /// <summary>bit39 · RAM · 背包全装备 x95(全装备v2x95)。</summary>
    AllEquip95 = 1UL << 39,

    /// <summary>bit40 · RAM · 背包全道具 x95(含特殊/任务道具)。</summary>
    AllSpecialItems95 = 1UL << 40,

    // ---------------------------------------------------------------- ⑤ 结算倍率与移动(bit 41..49)

    /// <summary>bit41 · ARM9 补丁 · 按住 B 键行走立刻遇敌(funcs_101 0x020BBE68)。</summary>
    HoldBAlwaysEncounter = 1UL << 41,

    /// <summary>
    /// bit42..44 · ARM9 补丁 · 战斗结算经验倍率(3 位,值 0..7):
    /// 0=1x(关闭), 1=2x, 2=4x, 3=8x, 4=16x, 5=32x, 6=64x, 7=128x。
    /// </summary>
    ExpMultMask = 0x7UL << 42,

    /// <summary>
    /// bit45..47 · RAM · 战斗结算金钱倍率(3 位,值 0..5):
    /// 0=1x(关闭), 1=2x(0x00C8), 2=3x(0x012C), 3=5x(0x01F4), 4=10x(0x03E8), 5=100x(0x2710)。
    /// 值为 0 但旧 <see cref="Money100x"/>(bit8)为 1 时按 5(100x)处理,保持向后兼容。
    /// </summary>
    MoneyMultMask = 0x7UL << 45,

    /// <summary>
    /// bit48..49 · ARM9 补丁 · 移动速度倍率(2 位,值 0..3):
    /// 0=1x(0x14CD), 1=1.5x(0x1F34), 2=2x(0x2994), 3=2.5x(0x3400)。
    /// 值为 0 但旧 <see cref="MoveSpeed2x"/>(bit10)为 1 时按 2(2x)处理,保持向后兼容。
    /// </summary>
    MoveSpeedMask = 0x3UL << 48,

    /// <summary>bit50 · ARM9 补丁 · 战后敌人全物品掉落(每个敌人掉落其掉落表里的全部物品)。</summary>
    AllEnemyDrops = 1UL << 50,

    // ---------------------------------------------------------------- ⑥ 首格物品数量锁定(bit 51..54)

    /// <summary>bit51 · RAM · 恢复道具页第一个槽位有物品时，其数量固定为 99。</summary>
    RecoveryFirstItem99 = 1UL << 51,

    /// <summary>bit52 · RAM · 战斗道具页第一个槽位有物品时，其数量固定为 99。</summary>
    BattleFirstItem99 = 1UL << 52,

    /// <summary>bit53 · RAM · 特殊道具页第一个槽位有物品时，其数量固定为 99。</summary>
    SpecialFirstItem99 = 1UL << 53,

    /// <summary>bit54 · RAM · 装备页第一个槽位有物品时，其数量固定为 99。</summary>
    EquipFirstItem99 = 1UL << 54,
}

/// <summary>
/// 单人专用金手指引擎:RAM 数据类只改写 NDS 主存(0x02xxxxxx,偏移 = addr &amp; 0x3FFFFF)里的即时数据,
/// 不写 IO/VRAM/ROM,因此不需要 hook,也不会打断指令流;ARM9 代码补丁类只同步位掩码。
/// <para>
/// <b>联机安全铁律</b>:<see cref="ApplyFrame"/> 第一件事就是把 <c>NTRModern.WanHooks.ActiveCheatFlags</c> 写成
/// 「联机 ? 0 : flags」,随后立即返回 —— 联机(局域网/广域网)时位掩码恒为 0,ARM9 补丁分支全部失效,
/// 并且 RAM 数据类金手指一条都不执行。
/// </para>
/// <para>
/// 主存数组直接使用 <c>NTRModern.WanHooks.MainRam</c>(<c>MainMemory.Data</c> 的公开转发,零反射开销);
/// 写入走 <see cref="Span{T}"/>,零分配、不计总线周期。
/// </para>
/// </summary>
internal static class Cheats
{
    /// <summary>NDS 主存大小（0x02000000..0x023FFFFF）。</summary>
    private const int RamSize = 0x400000;

    /// <summary>主存地址掩码，等价于 <c>addr &amp; 0x3FFFFF</c>。</summary>
    private const uint RamMask = RamSize - 1;

    private const ushort U16Max = 0x270F;   // 9999
    private const uint U32ExpMax = 0x05F5E0FF;

    /// <summary>战斗结算金钱倍率的 u16 写入地址(原版 1 倍值 = 0x0064)。</summary>
    private const uint MoneyMultAddr = 0x021A5CA8u;

    /// <summary>战斗结算金钱倍率的原版 1 倍值(100)。</summary>
    private const ushort MoneyMultBase = 0x0064;

    /// <summary>经验倍率 3 位字段(bit42..44)的位移。</summary>
    public const int ExpMultShift = 42;

    /// <summary>经验倍率 3 位字段的取值掩码。</summary>
    public const ulong ExpMultFieldMask = 0x7UL;

    /// <summary>金钱倍率 3 位字段(bit45..47)的位移。</summary>
    public const int MoneyMultShift = 45;

    /// <summary>金钱倍率 3 位字段的取值掩码。</summary>
    public const ulong MoneyMultFieldMask = 0x7UL;

    /// <summary>移动速度倍率 2 位字段(bit48..49)的位移。</summary>
    public const int MoveSpeedShift = 48;

    /// <summary>移动速度倍率 2 位字段的取值掩码。</summary>
    public const ulong MoveSpeedFieldMask = 0x3UL;

    /// <summary>金钱倍率档位对应的 u16 写入值(索引 0 不用,1..5 = 2x/3x/5x/10x/100x)。</summary>
    private static readonly ushort[] s_moneyMultValues = [0x0064, 0x00C8, 0x012C, 0x01F4, 0x03E8, 0x2710];

    /// <summary>上一帧是否处于「金钱倍率生效」状态,用于关闭/联机时恢复原版 1 倍值。</summary>
    private static bool s_moneyMultApplied;

    /// <summary>转送装置至除错地图的触发地址(金手指「转送装置至除错地图」,按住 R+B)。</summary>
    private const uint DebugMapFlagAddr = 0x0227E180u;

    private static byte[]? s_ram;

    /// <summary>
    /// 每帧调用一次:同步 ARM9 补丁位掩码,并把已勾选的 RAM 数据金手指写入主存。
    /// </summary>
    /// <param name="flags">55 位位掩码;<see cref="CheatFlags.None"/> 表示不做任何事。</param>
    /// <param name="isMultiplayerActive">联机中(含局域网/广域网会话)必须为 true:此时位掩码清零、整体跳过。</param>
    public static void ApplyFrame(CheatFlags flags, bool isMultiplayerActive)
    {
        // 联机时把 ARM9 补丁位掩码硬清零:重编译的 ARM9 代码读到的永远是 0,补丁零执行。
        WanHooks.ActiveCheatFlags = isMultiplayerActive ? 0UL : (ulong)flags;

        // 金钱倍率:bit45..47 优先,值为 0 时回落到旧 bit8(Money100x) => 100x,保持向后兼容。
        int moneyMode = (int)(((ulong)flags >> MoneyMultShift) & MoneyMultFieldMask);
        if (moneyMode == 0 && (flags & CheatFlags.Money100x) != 0UL)
        {
            moneyMode = 5;
        }

        if (isMultiplayerActive || moneyMode <= 0)
        {
            // 关闭倍率或进入联机:若上一帧写过倍率,立即恢复原版 1 倍金钱。
            if (s_moneyMultApplied)
            {
                WriteU16(MoneyMultAddr, MoneyMultBase);
                s_moneyMultApplied = false;
            }

            if (isMultiplayerActive || flags == CheatFlags.None)
            {
                return;
            }
        }

        if (!EnsureRam())
        {
            return;
        }

        if (moneyMode > 0)
        {
            WriteU16(MoneyMultAddr, s_moneyMultValues[moneyMode]);
            s_moneyMultApplied = true;
        }

        if ((flags & CheatFlags.BattleInfiniteHpSp) != 0)
        {
            ApplyBattleInfiniteHpSp();
        }

        if ((flags & CheatFlags.BattleNoStatusAilments) != 0)
        {
            ApplyBattleNoStatusAilments();
        }

        if ((flags & CheatFlags.EnemyHp1) != 0)
        {
            ApplyEnemyHp1();
        }

        if ((flags & CheatFlags.CamoShieldAlwaysOn) != 0)
        {
            ApplyCamoShieldAlwaysOn();
        }

        if ((flags & CheatFlags.TeleportDebugMap) != 0)
        {
            ApplyTeleportDebugMap();
        }

        if ((flags & CheatFlags.WantedBossRespawn) != 0)
        {
            ApplyWantedBossRespawn();
        }

        if ((flags & CheatFlags.Tank18Items) != 0)
        {
            ApplyTankCapacity(width: 0x12, stride: 0x256, count: 12, first: 0x021A1BACu);
        }

        if ((flags & CheatFlags.TankDoubleEngine) != 0)
        {
            ApplyTankCapacity(width: 0x01, stride: 0x256, count: 12, first: 0x021A1BA5u);
        }

        if ((flags & CheatFlags.MaxMoneyAndStamps) != 0)
        {
            ApplyMaxMoneyAndStamps();
        }

        if ((flags & CheatFlags.StorageAll3Star) != 0)
        {
            ApplyStorageAll3Star();
        }

        if ((flags & CheatFlags.TeslaBarrel120) != 0)
        {
            ApplyTeslaBarrel120();
        }

        if ((flags & CheatFlags.AllExpMax) != 0)
        {
            ApplyAllExpMax();
        }

        if ((flags & CheatFlags.AllStats9999) != 0)
        {
            ApplyAllStats9999();
        }

        if ((flags & CheatFlags.AllItems95) != 0)
        {
            ApplyAllItems95();
        }

        if ((flags & CheatFlags.AllEquip95) != 0)
        {
            ApplyAllEquip95();
        }

        if ((flags & CheatFlags.AllSpecialItems95) != 0)
        {
            ApplyAllSpecialItems95();
        }

        if ((flags & CheatFlags.RecoveryFirstItem99) != 0)
        {
            ApplyFirstSlot99(0x0219F918u, compactByteEntry: true);
        }

        if ((flags & CheatFlags.BattleFirstItem99) != 0)
        {
            ApplyFirstSlot99(0x0219F960u, compactByteEntry: true);
        }

        if ((flags & CheatFlags.SpecialFirstItem99) != 0)
        {
            ApplyFirstSlot99(0x0219FC78u, compactByteEntry: false);
        }

        if ((flags & CheatFlags.EquipFirstItem99) != 0)
        {
            ApplyFirstSlot99(0x0219FF6Cu, compactByteEntry: false);
        }
    }

    /// <summary>
    /// 页签内第一个槽位的物品数量锁定为 99。只在物品 ID 非 0 时写入数量，空槽不处理，
    /// 避免凭空创建物品。恢复/战斗道具每项 2 字节(u8 ID + u8 数量)，特殊道具/装备每项
    /// 4 字节(u16 ID + u16 数量)。
    /// </summary>
    private static void ApplyFirstSlot99(uint slotAddress, bool compactByteEntry)
    {
        if (compactByteEntry)
        {
            if ((ReadU16(slotAddress) & 0x00FFu) == 0u)
            {
                return;
            }

            WriteU8(slotAddress + 1u, 99);
        }
        else
        {
            if (ReadU16(slotAddress) == 0u)
            {
                return;
            }

            WriteU16(slotAddress + 2u, 99);
        }
    }

    /// <summary>金钱/印章最大。</summary>
    private static void ApplyMaxMoneyAndStamps()
    {
        WriteU32(0x0219F768u, 0x05F5E100u);
        WriteU16(0x0219F7BEu, 0x2710);
    }

    /// <summary>
    /// 战斗中 HP/SP 不减：把「当前值」镜像回「显示/结算值」。
    /// 金手指是 <c>DA000000 源</c> + <c>D7000000 目标</c>，独占源为 base+2；这里加 0..9999 的护栏，避免把未初始化数据抄成巨额。
    /// </summary>
    private static void ApplyBattleInfiniteHpSp()
    {
        const uint First = 0x021A5F30u;
        const uint Stride = 0xB0u;

        for (int i = 0; i < 7; i++)
        {
            uint slot = First + ((uint)i * Stride);
            ushort current = ReadU16(slot + 2u);
            if (current > 0 && current <= U16Max)
            {
                WriteU16(slot, current);
            }
        }
    }

    /// <summary>战斗中全员无异常状态。</summary>
    private static void ApplyBattleNoStatusAilments()
    {
        WriteU32(0x021A5EF0u, 0u);
        WriteU32(0x021A5FA0u, 0u);
        WriteU32(0x021A6050u, 0u);
        WriteU32(0x021A6100u, 0u);
    }

    /// <summary>迷彩盾常开：原码 <c>121A9B03 000001FF</c> 是奇地址半字写，拆成两个字节。</summary>
    private static void ApplyCamoShieldAlwaysOn()
    {
        WriteU8(0x021A9B03u, 0xFF);
        WriteU8(0x021A9B04u, 0x01);
    }

    /// <summary>
    /// 转送装置至除错地图(金手指.txt lines 275-281):
    /// 默认把 <c>u32(0x0227E180)==0x169</c> 的标志压成 <c>u16=0xFFFF</c>(还原普通地图);
    /// 当玩家同时按住 R(KeyInput 0x100)与 B(KeyInput 0x002)时,改写 <c>u16=0x0169</c> 直接进除错地图。
    /// <para>KeyInput 为低电平有效,所以「两个位都为 0」等价于 R 与 B 同时按下。</para>
    /// </summary>
    private static void ApplyTeleportDebugMap()
    {
        Buttons held = Keypad.Pressed;
        if ((held & (Buttons.R | Buttons.B)) == (Buttons.R | Buttons.B))
        {
            WriteU16(DebugMapFlagAddr, 0x0169);
            return;
        }

        if (ReadU32(DebugMapFlagAddr) == 0x169u)
        {
            WriteU16(DebugMapFlagAddr, 0xFFFF);
        }
    }

    /// <summary>战车属性批量写：12 辆战车同构字段。</summary>
    private static void ApplyTankCapacity(byte width, uint stride, int count, uint first)
    {
        for (int i = 0; i < count; i++)
        {
            WriteU8(first + ((uint)i * stride), width);
        }
    }

    /// <summary>仓库里的道具全 3 星：99 格，每格 0x14 字节。</summary>
    private static void ApplyStorageAll3Star()
    {
        const uint First = 0x021A0419u;
        const uint Stride = 0x14u;

        for (int i = 0; i < 99; i++)
        {
            WriteU8(First + ((uint)i * Stride), 0x03);
        }
    }

    /// <summary>特斯拉铁桶（缸）120%。</summary>
    private static void ApplyTeslaBarrel120()
    {
        WriteU8(0x021AB53Du, 0x05);
        WriteU8(0x021AB53Eu, 0x0B);
    }

    /// <summary>全员经验值 99999999：10 人，步长 0x70。</summary>
    private static void ApplyAllExpMax()
    {
        const uint First = 0x021A0BE0u;
        const uint Stride = 0x70u;

        for (int i = 0; i < 10; i++)
        {
            WriteU32(First + ((uint)i * Stride), U32ExpMax);
        }
    }

    /// <summary>全员能力 9999：每人 base 起 8 个连续 u16。</summary>
    private static void ApplyAllStats9999()
    {
        const uint First = 0x021A0BE6u;
        const uint Stride = 0x70u;

        for (int i = 0; i < 10; i++)
        {
            uint b = First + ((uint)i * Stride);
            for (int k = 0; k < 8; k++)
            {
                WriteU16(b + ((uint)k * 2u), U16Max);
            }
        }
    }

    /// <summary>敌人 HP 为 1：只压不抬，避免把已死亡（0）槽位写成 1。</summary>
    private static void ApplyEnemyHp1()
    {
        const uint First = 0x021A6400u;
        const uint Stride = 0xAEu;

        for (int i = 0; i < 10; i++)
        {
            uint slot = First + ((uint)i * Stride);
            if (ReadU16(slot) > 1)
            {
                WriteU16(slot, 0x0001);
            }
        }
    }

    /// <summary>通缉 BOSS 全开/逃走中（可能影响故事情节，仅单人开关暴露）。</summary>
    private static void ApplyWantedBossRespawn()
    {
        WriteU8(0x021AB503u, 0x01);
        WriteU8(0x021AB520u, 0x01);

        // 金手指 C0000000 00000006 -> 7 次，覆盖 0x021AB504..0x021AB51F。
        for (int i = 0; i < 7; i++)
        {
            WriteU32(0x021AB504u + ((uint)i * 4u), 0x01010101u);
        }
    }

    /// <summary>
    /// 背包全物品 x95（「全物品v2x95」）：
    /// C0000000 00000011 -> 18 次（0x0219F918 起，初值 0x5F135F12，步进 0x00020002）；
    /// 0x0219F9B8 = 0x5F62；
    /// C0000000 00000015 -> 22 次（0x0219F960 起，初值 0x5F375F36，步进 0x00020002）。
    /// </summary>
    private static void ApplyAllItems95()
    {
        uint value = 0x5F135F12u;
        for (int i = 0; i < 18; i++)
        {
            WriteU32(0x0219F918u + ((uint)i * 4u), value);
            value += 0x00020002u;
        }

        WriteU16(0x0219F9B8u, 0x5F62);

        value = 0x5F375F36u;
        for (int i = 0; i < 22; i++)
        {
            WriteU32(0x0219F960u + ((uint)i * 4u), value);
            value += 0x00020002u;
        }
    }

    /// <summary>
    /// 背包全装备 x95（「全装备v2x95」）：
    /// C0000000 000000B8 -> 185 次（0x0219FF6C 起，初值 0x005F0165，步进 +1）；
    /// C0000000 0000006F -> 112 次（0x021A0250 起，初值 0x005F021F，步进 +1）。
    /// </summary>
    private static void ApplyAllEquip95()
    {
        uint value = 0x005F0165u;
        for (int i = 0; i < 185; i++)
        {
            WriteU32(0x0219FF6Cu + ((uint)i * 4u), value);
            value++;
        }

        value = 0x005F021Fu;
        for (int i = 0; i < 112; i++)
        {
            WriteU32(0x021A0250u + ((uint)i * 4u), value);
            value++;
        }
    }

    /// <summary>
    /// 背包全道具 x95(含特殊/任务道具,金手指.txt lines 416-426):
    /// <c>0x0219FC78..0x0219FC8B</c> 依次写 0x005F000F / 0x005F0010 / 0x005F0011 / 0x005F0063 / 0x005F0064；
    /// <c>C0000000 000000B0</c> -> 177 次（0x0219FC8C 起，初值 0x005F00B4，步进 +1）。
    /// </summary>
    private static void ApplyAllSpecialItems95()
    {
        WriteU32(0x0219FC78u, 0x005F000Fu);
        WriteU32(0x0219FC7Cu, 0x005F0010u);
        WriteU32(0x0219FC80u, 0x005F0011u);
        WriteU32(0x0219FC84u, 0x005F0063u);
        WriteU32(0x0219FC88u, 0x005F0064u);

        uint value = 0x005F00B4u;
        for (int i = 0; i <= 0xB0; i++)
        {
            WriteU32(0x0219FC8Cu + ((uint)i * 4u), value);
            value++;
        }
    }

    /// <summary>
    /// 解析主存数组:直接用 <c>NTRModern.WanHooks.MainRam</c>(<c>MainMemory.Data</c> 的公开转发,
    /// 零反射开销)。取不到时返回 false,写函数回退 <see cref="ARM9Memory.Poke{T}"/>。
    /// </summary>
    private static bool EnsureRam()
    {
        byte[]? ram = s_ram ??= WanHooks.MainRam;
        return ram is null || ram.Length >= RamSize;
    }

    private static void WriteU8(uint address, byte value)
    {
        byte[]? ram = s_ram;
        if (ram is not null)
        {
            int offset = (int)(address & RamMask);
            if ((uint)offset < (uint)ram.Length)
            {
                ram[offset] = value;
                return;
            }
        }

        ARM9Memory.Poke<byte>(address) = value;
    }

    private static void WriteU16(uint address, ushort value)
    {
        byte[]? ram = s_ram;
        if (ram is not null)
        {
            int offset = (int)(address & RamMask);
            if ((uint)offset + 2u <= (uint)ram.Length)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(offset, 2), value);
                return;
            }
        }

        ARM9Memory.Poke<ushort>(address) = value;
    }

    private static void WriteU32(uint address, uint value)
    {
        byte[]? ram = s_ram;
        if (ram is not null)
        {
            int offset = (int)(address & RamMask);
            if ((uint)offset + 4u <= (uint)ram.Length)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(ram.AsSpan(offset, 4), value);
                return;
            }
        }

        ARM9Memory.Poke<uint>(address) = value;
    }

    private static ushort ReadU16(uint address)
    {
        byte[]? ram = s_ram;
        if (ram is not null)
        {
            int offset = (int)(address & RamMask);
            if ((uint)offset + 2u <= (uint)ram.Length)
            {
                return BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(offset, 2));
            }
        }

        return ARM9Memory.Peek<ushort>(address);
    }

    private static uint ReadU32(uint address)
    {
        byte[]? ram = s_ram;
        if (ram is not null)
        {
            int offset = (int)(address & RamMask);
            if ((uint)offset + 4u <= (uint)ram.Length)
            {
                return BinaryPrimitives.ReadUInt32LittleEndian(ram.AsSpan(offset, 4));
            }
        }

        return ARM9Memory.Peek<uint>(address);
    }
}
