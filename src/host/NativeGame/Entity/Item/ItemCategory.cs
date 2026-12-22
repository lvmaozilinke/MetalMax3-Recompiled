namespace MetalMax3.NativeGame.Entity.Item;

/// <summary>背包物品分类，对应游戏全局道具数组的四段。</summary>
internal enum ItemCategory
{
    /// <summary>恢复道具（0x0219F918，37 格，u16 = 数量&lt;&lt;8 | 编号）。</summary>
    Recovery,

    /// <summary>战斗道具（0x0219F960，44 格，格式同上）。</summary>
    Battle,

    /// <summary>特殊/任务道具（0x0219FC78 起，u32 = 数量&lt;&lt;16 | 编号）。</summary>
    Special,

    /// <summary>装备（0x0219FF6C 起 185 格 + 0x021A0250 起 112 格）。</summary>
    Equipment,
}
