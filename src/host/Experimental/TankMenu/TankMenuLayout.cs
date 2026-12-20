namespace MetalMax3.Experimental;

/// <summary>按 ROM 内容匹配地址和提示资源。界面语言不改变游戏内存布局。</summary>
internal sealed record TankMenuLayout(
    uint Menu, uint Keys, uint LastTab, uint Cursor, uint MenuProfile, uint MenuCommands,
    uint TickReturn, uint SortReturn, uint EquipmentReturn, uint ItemsReturn,
    uint Map, uint TileData, uint Hint, ushort FirstTile, string Resource)
{
    // Thumb BL 返回地址含最低位。新版本还需核对挂载函数及菜单状态编号。
    private static readonly TankMenuLayout Chinese = new(
        Menu: 0x021A47F0, Keys: 0x0212919A, LastTab: 0x0219F879, Cursor: 0x020F0D68,
        MenuProfile: 0x0219F7B4, MenuCommands: 0x0219F8C0,
        TickReturn: 0x02024B83, SortReturn: 0x02081C4D, EquipmentReturn: 0x02083107, ItemsReturn: 0x02083125,
        Map: 0x06201D8E, TileData: 0x0620F9C0, Hint: 0x062005A0, FirstTile: 0x93CE, Resource: "TankMenu.zh.4bpp");

    public static TankMenuLayout? ForRom(string? sha1) => sha1 switch
    {
        RomVersions.ChineseMerged or RomVersions.ChineseBase => Chinese,
        _ => null,
    };
}
