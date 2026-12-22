namespace MetalMax3.NativeGame.Entity.Vehicle;

/// <summary>战车 9 个装备槽的固定语义（枚举值即槽号 0..8）。</summary>
internal enum VehicleEquipmentSlot
{
    /// <summary>槽 0：底盘（<c>record + 0x14</c>）。</summary>
    Chassis = 0,

    /// <summary>槽 1：C 装置（<c>record + 0x28</c>）。</summary>
    ControlDevice = 1,

    /// <summary>槽 2：引擎 1。</summary>
    Engine1 = 2,

    /// <summary>槽 3：引擎 2（双重引擎时使用）。</summary>
    Engine2 = 3,

    /// <summary>槽 4：装备 1（武器类，具体标签待 ROM 字库确认）。</summary>
    Equipment1 = 4,

    /// <summary>槽 5：装备 2。</summary>
    Equipment2 = 5,

    /// <summary>槽 6：装备 3。</summary>
    Equipment3 = 6,

    /// <summary>槽 7：装备 4。</summary>
    Equipment4 = 7,

    /// <summary>槽 8：装备 5。</summary>
    Equipment5 = 8,
}
