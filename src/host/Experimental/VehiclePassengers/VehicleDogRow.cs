using NTRModern;
using NTRModern.ARM9;
using LibRecomp;
using RecompiledFuncs.ARM9;

namespace MetalMax3.Experimental;

/// <summary>
/// 乘降菜单「狗行」的面板扩容。
///
/// 原版乘降面板（元素类型 <c>0x19</c>）的子元素个数由 <c>FUN_02073724</c> 给出，
/// 固定 11 个：5 个行元素（全员搭乘 + 3 个人类行 + 牵引行）加 6 个非行元素
/// （背景、光标、滚动条等绘制项）。面板类型表 <c>0x020EFAFC</c> 只有 4 项，
/// 没有「6 行」的面板类型，所以要在宿主侧把 <c>0x19</c> 扩成 12 个子元素：
/// 在第 4 位插入一个新的行元素（复制人类行模板），把原牵引行及后面的绘制项整体后移一格。
///
/// 扩容只发生在乘降菜单的构建过程中（<see cref="FUN_0207A2DC"/> 调用期间），
/// 其他同样使用类型 <c>0x19</c> 的界面不受影响。
///
/// 行 Y 坐标按原模板的首尾两个值重新等分，保证 6 行仍然落在原来的面板高度内。
/// </summary>
internal static class VehicleDogRow
{
    private const uint DescSize = 0x30;
    private const uint PanelType = 0x19;
    private const uint PanelGroup = 1;
    /// <summary>元素数组基址指针与乘降面板所在的元素槽（构建函数用 <c>+0x60</c>）。</summary>
    private const uint ElementArray = 0x0219E200;
    private const uint PanelElementOffset = 0x60;

    private const uint OriginalChildCount = 11;
    private const uint ExpandedChildCount = 12;

    /// <summary>启用狗行后的行数（全员搭乘 + 3 个人类行 + 狗行 + 牵引行）。</summary>
    private const uint RowCountWithDog = 6;

    /// <summary>行元素在面板子描述符里的 Y 坐标偏移。</summary>
    private const uint DescOffsetY = 0x1C;

    /// <summary>原版人类行在面板里的第一个槽位（模板里的第 2 个子元素）。</summary>
    private const uint HumanRowTemplateIndex = 1;

    /// <summary>原版牵引行在面板里的槽位，狗行要插在它前面。</summary>
    private const uint TowRowTemplateIndex = 4;

    /// <summary>面板几何表：<c>mode * 0x22</c>，<c>+1</c> 是每页行数。</summary>
    private const uint GeoTable = 0x02106548;
    private const uint GeoStride = 0x22;
    private const uint BoardingMode = 0x26;

    /// <summary>光标按键掩码表：<c>0x02106318 + 0x1C * desc[3]</c>，按光标行索引。</summary>
    private const uint CursorMaskTable = 0x02106318;
    private const uint CursorMaskStride = 0x1C;

    /// <summary>光标 Y 表：<c>0x02106556 + mode*0x22</c>。光标绘制与触摸命中共用，缺项会让光标飞到屏幕顶端。</summary>
    private const uint CursorYTable = 0x02106556;

    private const uint OriginalRowsPerPage = 5;
    private const uint ExpandedRowsPerPage = 6;

    private static bool s_buildingBoardingMenu;
    private static bool s_geometryCaptured;
    private static byte s_originalRowsPerPage;
    private static ushort s_originalHumanMask;
    private static ushort s_originalTowMask;
    private static ushort s_originalExtraMask;
    private static ushort s_originalCursorY;

    public static void Install()
    {
        var buildMenu = Funcs.Original.FUN_0207A2DC;
        Funcs.Patches.FUN_0207A2DC = ctx =>
        {
            EnsureExpandedPanel();
            bool outer = s_buildingBoardingMenu;
            s_buildingBoardingMenu = true;
            try
            {
                buildMenu(ctx);
            }
            finally
            {
                s_buildingBoardingMenu = outer;
            }
            VehicleDogRowHooks.TraceMenuState("menuBuilt");
            VehicleDogRowHooks.TraceMemberStatus("menuBuilt");
            ApplyGeometry();
        };

        Funcs.Patches.FUN_02073724 = ctx =>
        {
            uint group = ctx.R0, type = ctx.R1;
            Funcs.Original.FUN_02073724(ctx);
            if (IsBoardingPanel(group, type)) ctx.R0 = ExpandedChildCount;
        };

        Funcs.Patches.FUN_02073744 = ctx =>
        {
            uint group = ctx.R0, type = ctx.R1, dst = ctx.R2;
            bool panel = IsBoardingPanel(group, type);
            // 原版按子元素个数从模板拷贝；先按原个数拷贝，再由我们插入第 6 行。
            if (panel) ctx.R3 = OriginalChildCount;
            Funcs.Original.FUN_02073744(ctx);
            if (panel) InsertDogRow(dst);
        };

        // 提交校验拦截：狗被单独留在车上时，宿主提示框显示原生警告并阻止提交。
        var showMenuMessage = Funcs.Original.FUN_02079510;
        Funcs.Patches.FUN_02079510 = ctx =>
        {
            if (ctx.R0 == VehicleDogRowHooks.DogAloneWarningId)
            {
                Console.Error.WriteLine("[DOGROW] 已阻止提交：只有狗狗是无法驾驶的啊！");
                try
                {
                    UiBridge.mm3_ui_show_toast("warning", "乘降", "只有狗狗是无法驾驶的啊！", 3500);
                }
                catch
                {
                    // 无界面/无人守模式没有原生 UI 模块时静默忽略，仍然阻止提交。
                }
                return;
            }
            if (ctx.R0 == VehicleDogRowHooks.SeatLimitWarningId)
            {
                Console.Error.WriteLine("[DOGROW] 已阻止提交：该车座位已满！");
                try
                {
                    UiBridge.mm3_ui_show_toast("warning", "乘降", "该车座位已满，无法再上人！", 3500);
                }
                catch
                {
                    // 无界面/无人守模式没有原生 UI 模块时静默忽略，仍然阻止提交。
                }
                return;
            }
            showMenuMessage(ctx);
        };
    }

    /// <summary>
    /// 面板对象在整局里只创建一次（<c>FUN_0206BF14</c> 会复用已有对象），
    /// 扩容钩子只在创建时生效。如果面板还是原版的 11 个子元素，而狗行已经生效，
    /// 直接重建会把狗行写到牵引行的槽位上、牵引行写到绘制项上，所以这里把面板元素清掉，
    /// 让 <c>FUN_0206BF14</c> 重新创建一次并走扩容钩子。整个会话最多触发一次。
    /// </summary>
    private static void EnsureExpandedPanel()
    {
        if (!VehicleDogRowHooks.DogRowActive) return;
        uint elemBase = Memory.Peek<uint>(ElementArray);
        if (elemBase == 0) return;
        uint panelObj = Memory.Peek<uint>(elemBase + PanelElementOffset);
        if (panelObj == 0) return;
        if (Memory.Peek<uint>(panelObj + 0x44) == ExpandedChildCount) return;
        Memory.Poke<uint>(elemBase + PanelElementOffset) = 0;
    }

    /// <summary>
    /// 面板几何与光标掩码同步到 6 行：原版每页 5 行，光标到第 5 行就会回卷，
    /// 牵引行（现在在第 6 行）选不到。改完后再按原值还原，关掉狗行时布局回到原版。
    /// </summary>
    private static void ApplyGeometry()
    {
        uint geo = GeoTable + BoardingMode * GeoStride;
        uint maskTable = (uint)(CursorMaskTable + CursorMaskStride * Memory.Peek<byte>(geo + 3));

        uint yTable = CursorYTable + BoardingMode * GeoStride;

        if (!s_geometryCaptured)
        {
            s_originalRowsPerPage = Memory.Peek<byte>(geo + 1);
            s_originalHumanMask = Memory.Peek<ushort>(maskTable + HumanRowTemplateIndex * 2);
            s_originalTowMask = Memory.Peek<ushort>(maskTable + TowRowTemplateIndex * 2);
            s_originalExtraMask = Memory.Peek<ushort>(maskTable + (TowRowTemplateIndex + 1) * 2);
            s_originalCursorY = Memory.Peek<ushort>(yTable + (TowRowTemplateIndex + 1) * 2);
            s_geometryCaptured = true;
        }

        if (VehicleDogRowHooks.DogRowActive)
        {
            Memory.Poke<byte>(geo + 1) = (byte)ExpandedRowsPerPage;
            // 狗行沿用人类行的按键掩码，牵引行整体后移一位。
            Memory.Poke<ushort>(maskTable + TowRowTemplateIndex * 2) = s_originalHumanMask;
            Memory.Poke<ushort>(maskTable + (TowRowTemplateIndex + 1) * 2) = s_originalTowMask;

            // 光标 Y 表只有 5 项，第 6 项是 0：光标会画到屏幕顶端、牵引行也点不到。
            // 按原表最后两行的间距外推出第 6 项。
            ushort lastY = Memory.Peek<ushort>(yTable + TowRowTemplateIndex * 2);
            ushort prevY = Memory.Peek<ushort>(yTable + (TowRowTemplateIndex - 1) * 2);
            Memory.Poke<ushort>(yTable + (TowRowTemplateIndex + 1) * 2) = (ushort)(lastY + (lastY - prevY));
        }
        else
        {
            Memory.Poke<byte>(geo + 1) = s_originalRowsPerPage;
            Memory.Poke<ushort>(maskTable + TowRowTemplateIndex * 2) = s_originalTowMask;
            Memory.Poke<ushort>(maskTable + (TowRowTemplateIndex + 1) * 2) = s_originalExtraMask;
            Memory.Poke<ushort>(yTable + (TowRowTemplateIndex + 1) * 2) = s_originalCursorY;
        }
    }

    private static bool IsBoardingPanel(uint group, uint type) =>
        s_buildingBoardingMenu && group == PanelGroup && type == PanelType &&
        VehicleDogRowHooks.DogRowActive;

    /// <summary>
    /// 在面板子描述符数组的第 4 位插入一个新的行元素，并把 6 行的 Y 坐标重新等分。
    /// 调用时机是模板刚拷完、对象还没创建，所以描述符里的对象指针都还是 0，可以自由搬动。
    /// </summary>
    private static void InsertDogRow(uint array)
    {
        // 原版 5 行的 Y 坐标（面板内相对坐标）。行高必须保持原样，不能压缩：
        // 压缩会让行变窄，而光标绘制和触摸命中读的是另一张 Y 表，行高一变就错位。
        uint lastY = Memory.Peek<uint>(array + TowRowTemplateIndex * DescSize + DescOffsetY);
        uint prevY = Memory.Peek<uint>(array + (TowRowTemplateIndex - 1) * DescSize + DescOffsetY);
        uint rowStep = lastY - prevY;

        // 牵引行及其后的绘制项整体后移一格，腾出第 4 位。
        for (int i = (int)OriginalChildCount - 1; i >= (int)TowRowTemplateIndex; i--)
            CopyDesc(array + (uint)i * DescSize, array + (uint)(i + 1) * DescSize);

        // 新行直接复用人类行模板：类型 0x15、对象指针 0（随后由 FUN_0206B68C 创建对象）。
        CopyDesc(array + HumanRowTemplateIndex * DescSize, array + TowRowTemplateIndex * DescSize);

        // 狗行接管原牵引行的 Y，牵引行按原行距顺延到下一格。
        Memory.Poke<uint>(array + TowRowTemplateIndex * DescSize + DescOffsetY) = lastY;
        Memory.Poke<uint>(array + (TowRowTemplateIndex + 1) * DescSize + DescOffsetY) = lastY + rowStep;
    }

    private static void CopyDesc(uint src, uint dst)
    {
        for (uint i = 0; i < DescSize; i += 4)
            Memory.Poke<uint>(dst + i) = Memory.Peek<uint>(src + i);
    }
}
