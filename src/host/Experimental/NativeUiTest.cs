using LibRecomp;
using LibRecomp.ARM9;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Experimental;

/// <summary>
/// 原生 UI 自定义数据注入 + 实时调用链叠加层提示（调研见 docs/原生UI提取与自定义调用_调研.md）。
///
/// 已定位并验证的原生 UI + 自定义数据注入点：
/// 1. 城镇商店可售卖/买卖列表 UI: <c>FUN_0203FC2C(mode=0, category=4, extra=0)</c>
///    - 面板: <c>group=1, type=0xF7</c>（主滚动列表）+ <c>group=1, type=0x7B</c>（详情/价格）
///    - 回调表: <c>0x020FD800</c> (init[0]=FUN_0203E774), <c>0x020FD838</c> (draw[0]=FUN_0203F644), <c>0x020FD870</c> (tbl3[0]=FUN_0203FB78)
///    - 运行期 Model (<c>0x021324D0</c>): <c>+0x24</c> 条目数，<c>+0x48</c> 指向 24B/项 数组：
///        * <c>+0x00 (uint)</c>: itemId
///        * <c>+0x04 (uint)</c>: price（精确任意整数价格）
///        * <c>+0x08 (uint)</c>: extra
///        * <c>+0x10 (sbyte)</c>: 0=可见可选，-1=空/隐藏
///    - 返回值 <c>r0</c>: 选中行号（取消为 -1）
///
/// 2. 自动售货机 UI: <c>FUN_02043E50(id)</c>
///    - 面板: <c>group=1, type=0xB5</c>；表 <c>0x020FE8C8 + id*0x14</c>（4×4B）
///
/// 小键盘：
/// - 8: 【城镇商店列表 + 自定义数据 A】8 项物品 + 精确自定义价格（可滚动、可选中、返回选中项）
/// - 9: 【城镇商店列表 + 自定义数据 B】12 项物品 + 精确自定义价格（测试多页滚动）
/// - 5/6/7: 自动售货机（自定义 A / 自定义 B / 原版 0 号）
/// - 2/3/4: 候选设施入口 FUN_020467F4 / 478D4 / 48E78
/// - 1: 主菜单 X-Menu
/// - 0: 切换叠加层 UI 调用提示开关 + 诊断日志
/// </summary>
internal static class NativeUiTest
{
    private const int Kp1 = 89, Kp0 = 98;
    private const uint VendingTableBase = 0x020FE8C8; // stride 0x14, 4 × VendingItem(4B)
    private const uint VendingEntrySize = 0x14;
    private const uint ShopListState = 0x021324D0;    // +0x24 count, +0x48 ShopListRow*
    private const uint ShopListRowSize = 0x18;
    private const uint MenuStruct = 0x021A47F0;

    private readonly record struct VendingItem(ushort ItemId, sbyte PriceMul, sbyte Flag);
    private readonly record struct ShopRow(uint ItemId, uint Price, sbyte Enabled = 0, sbyte Flag = 0);

    private static readonly VendingItem[] CustomVendingA =
    [
        new(1, 1, 1), new(2, 2, 1), new(3, 5, 0), new(4, 1, 1),
    ];

    private static readonly VendingItem[] CustomVendingB =
    [
        new(10, 1, 1), new(11, 3, 0), new(12, 1, 1), new(13, 2, 1),
    ];

    private static readonly ShopRow[] CustomShopListA =
    [
        new(1, 100), new(2, 250), new(3, 500), new(4, 999),
        new(5, 1234), new(6, 5678), new(7, 8888), new(8, 99999),
    ];

    private static readonly ShopRow[] CustomShopListB =
    [
        new(10, 10), new(11, 20), new(12, 30), new(13, 40),
        new(14, 50), new(15, 60), new(20, 70), new(21, 80),
        new(22, 90), new(29, 100), new(30, 110), new(31, 120),
    ];

    private static bool s_installed, s_running;
    private static bool s_overlayEnabled = true;
    private static ShopRow[]? s_pendingCustomShopList;
    private static long s_frames;
    private static int s_prevKey = -1;
    private static string s_lastToastText = "";
    private static long s_lastToastMs;
    private static uint s_lastScreen = uint.MaxValue;
    private static readonly ThreadLocal<List<string>> s_callStack = new(() => []);
    private static (long frame, int key)? s_auto;

    public static void Install()
    {
        if (s_installed || Environment.GetEnvironmentVariable("MM3_NATIVE_UI_TEST") != "1") return;
        s_installed = true;

        var auto = Environment.GetEnvironmentVariable("MM3_NATIVE_UI_AUTOTEST")?.Split(':');
        if (auto is { Length: 2 } && long.TryParse(auto[0], out long af) && int.TryParse(auto[1], out int ak))
            s_auto = (af, ak);

        // 核心注入点：城镇商店列表 init[0] = FUN_0203E774
        // 先让原版完成缓冲区分配与基础初始化，再用我们的自定义数据覆写 0x021324D0 的 rows 与 count。
        var shopInit0 = F.Patches.FUN_0203E774;
        F.Patches.FUN_0203E774 = ctx =>
        {
            shopInit0(ctx);
            if (s_pendingCustomShopList is not { } rows) return;
            uint buf = Memory.Peek<uint>(ShopListState + 0x48);
            if (buf == 0)
            {
                GameLogger.Warn("NATIVEUI", "[CUSTOM SHOP LIST] buffer at [0x021324D0+0x48] is NULL");
                return;
            }
            int maxWrite = Math.Min(rows.Length, 27);
            for (int i = 0; i < 27; i++)
            {
                uint addr = buf + (uint)(i * ShopListRowSize);
                if (i < maxWrite)
                {
                    var r = rows[i];
                    Memory.Poke<uint>(addr + 0x00) = r.ItemId;
                    Memory.Poke<uint>(addr + 0x04) = r.Price;
                    Memory.Poke<uint>(addr + 0x08) = 0;
                    Memory.Poke<uint>(addr + 0x0C) = 0;
                    Memory.Poke<sbyte>(addr + 0x10) = r.Enabled;
                    Memory.Poke<sbyte>(addr + 0x11) = r.Flag;
                }
                else
                {
                    Memory.Poke<sbyte>(addr + 0x10) = -1;
                    Memory.Poke<sbyte>(addr + 0x11) = -1;
                }
            }
            Memory.Poke<uint>(ShopListState + 0x24) = (uint)maxWrite;
            GameLogger.Info("NATIVEUI", $"[CUSTOM SHOP LIST] injected {maxWrite} rows into 0x{buf:X8}: [{string.Join(", ", rows.Take(maxWrite).Select(r => $"{r.ItemId}@{r.Price}G"))}]");
        };

        // 全局面板创建监控
        var createPanel = F.Patches.FUN_0206BF14;
        F.Patches.FUN_0206BF14 = ctx =>
        {
            uint slot = ctx.R0, group = ctx.R1, type = ctx.R2, lr = ctx.R14;
            string chain = FormatStack();
            string msg = chain.Length > 0
                ? $"{chain} -> BF14(g={group},t=0x{type:X})"
                : $"FUN_0206BF14(g={group},t=0x{type:X}) lr=0x{lr:X8}";
            GameLogger.Info("NATIVEUI", $"[PANEL] {msg} slot=0x{slot:X8} lr=0x{lr:X8}");
            ShowOverlay("UI面板", msg, $"BF14:{chain}:{group}:{type:X}");
            createPanel(ctx);
        };

        Trace("FUN_02080DE0", () => F.Patches.FUN_02080DE0, v => F.Patches.FUN_02080DE0 = v, showToast: true);
        Trace("FUN_0207D454", () => F.Patches.FUN_0207D454, v => F.Patches.FUN_0207D454 = v, showToast: true);
        Trace("FUN_0207E408", () => F.Patches.FUN_0207E408, v => F.Patches.FUN_0207E408 = v, showToast: false);
        Trace("FUN_0203FC2C", () => F.Patches.FUN_0203FC2C, v => F.Patches.FUN_0203FC2C = v, showToast: true);
        Trace("FUN_02040244", () => F.Patches.FUN_02040244, v => F.Patches.FUN_02040244 = v, showToast: true);
        Trace("FUN_020434C0", () => F.Patches.FUN_020434C0, v => F.Patches.FUN_020434C0 = v, showToast: true);
        Trace("FUN_02043E50", () => F.Patches.FUN_02043E50, v => F.Patches.FUN_02043E50 = v, showToast: true);
        Trace("FUN_020467F4", () => F.Patches.FUN_020467F4, v => F.Patches.FUN_020467F4 = v, showToast: true);
        Trace("FUN_020478D4", () => F.Patches.FUN_020478D4, v => F.Patches.FUN_020478D4 = v, showToast: true);
        Trace("FUN_02048E78", () => F.Patches.FUN_02048E78, v => F.Patches.FUN_02048E78 = v, showToast: true);

        var frame = F.Patches.FUN_020249A8;
        F.Patches.FUN_020249A8 = ctx =>
        {
            frame(ctx);
            s_frames++;

            uint scr = Memory.Peek<uint>(MenuStruct + 0x50);
            if (scr != s_lastScreen)
            {
                s_lastScreen = scr;
                if (scr != 0xC8)
                {
                    string chain = FormatStack();
                    string info = chain.Length > 0 ? $"screen=0x{scr:X} ({chain})" : $"screen=0x{scr:X}";
                    GameLogger.Info("NATIVEUI", $"[SCREEN] {info}");
                    ShowOverlay("UI切换", info, $"SCR:{scr:X}");
                }
            }

            if (s_running || Recomp.IsUnwinding) return;
            int key = PollKey();
            if (key < 0) return;
            try { Run(ctx, key); }
            catch (Exception ex) when (ex.GetType().Name != "Stopping")
            {
                GameLogger.Error("NATIVEUI", "native ui test failed", ex);
                s_running = false;
            }
        };

        GameLogger.Info("NATIVEUI", "installed (town shop custom-data): 8=CustomShopListA(8 items), 9=CustomShopListB(12 items) | 5/6/7=Vending | 1=X-Menu | 0=overlay+diag");
    }

    private static string FormatStack()
    {
        var stack = s_callStack.Value!;
        if (stack.Count == 0) return "";
        int start = Math.Max(0, stack.Count - 3);
        return string.Join(">", stack.GetRange(start, stack.Count - start));
    }

    private static void ShowOverlay(string title, string text, string dedupeKey)
    {
        if (!s_overlayEnabled) return;
        long now = Environment.TickCount64;
        if (dedupeKey == s_lastToastText && now - s_lastToastMs < 600) return;
        s_lastToastText = dedupeKey;
        s_lastToastMs = now;
        try { UiBridge.mm3_ui_show_toast("info", title, text, 3000); }
        catch { }
    }

    private static void Trace(string name, Func<RecompFunc> get, Action<RecompFunc> set, bool showToast)
    {
        var orig = get();
        string shortName = name.StartsWith("FUN_") ? name[4..] : name;
        set(ctx =>
        {
            uint r0 = ctx.R0, r1 = ctx.R1, r2 = ctx.R2, r3 = ctx.R3, lr = ctx.R14;
            var stack = s_callStack.Value!;
            stack.Add(shortName);
            string chain = FormatStack();
            GameLogger.Info("NATIVEUI", $"[TRACE] {name}(r0=0x{r0:X}, r1=0x{r1:X}, r2=0x{r2:X}, r3=0x{r3:X}) lr=0x{lr:X8} stack={chain}");
            if (showToast)
                ShowOverlay("UI函数", $"{name}(0x{r0:X}) lr=0x{lr:X8}", $"{name}:{r0:X}");
            try { orig(ctx); }
            finally
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
            }
        });
    }

    private static unsafe int PollKey()
    {
        if (s_auto is { } a && s_frames == a.frame) return a.key;
        byte* keys = Sdl3Native.SDL_GetKeyboardState(out int n);
        if (keys == null) return -1;
        int hit = -1;
        for (int i = 0; i <= 9; i++)
        {
            int sc = i == 0 ? Kp0 : Kp1 + i - 1;
            if (sc < n && keys[sc] != 0) { hit = i; break; }
        }
        bool fresh = hit >= 0 && hit != s_prevKey;
        s_prevKey = hit;
        return fresh && !UiBridge.mm3_ui_is_menu_open() ? hit : -1;
    }

    private static void Run(RecompContext ctx, int key)
    {
        uint[] saved = [ctx.R4, ctx.R5, ctx.R6, ctx.R7, ctx.R8, ctx.R9, ctx.R10, ctx.R11, ctx.R12, ctx.R13, ctx.R14];
        uint cpsr = ctx.CPSR;
        s_running = true;
        GameLogger.Info("NATIVEUI", $"key {key} at frame {s_frames}");
        try
        {
            uint Call(RecompFunc f, uint r0 = 0, uint r1 = 0, uint r2 = 0, uint r3 = 0)
            {
                ctx.R0 = r0; ctx.R1 = r1; ctx.R2 = r2; ctx.R3 = r3;
                ctx.R14 = saved[10];
                f(ctx);
                return ctx.R0;
            }

            uint Launch(string label, RecompFunc fn, uint r0 = 0, uint r1 = 0, uint r2 = 0)
            {
                GameLogger.Info("NATIVEUI", $"[UI] enter {label}(0x{r0:X}, 0x{r1:X}, 0x{r2:X})");
                Call(F.FUN_0205D7AC);
                uint ret = Call(fn, r0, r1, r2);
                Call(F.FUN_020617E4);
                GameLogger.Info("NATIVEUI", $"[UI] exit {label} -> ret=0x{ret:X8} ({(int)ret})");
                return ret;
            }

            void LaunchCustomShopList(string label, ShopRow[] items)
            {
                s_pendingCustomShopList = items;
                try
                {
                    int picked = (int)Launch(label, F.FUN_0203FC2C, 0, 4, 0);
                    string msg = picked >= 0 && picked < items.Length
                        ? $"选中第 {picked + 1} 项: id={items[picked].ItemId}, 价格={items[picked].Price}G"
                        : $"已取消 (ret={picked})";
                    GameLogger.Info("NATIVEUI", $"[CUSTOM SHOP LIST] {label} result: {msg}");
                    try { UiBridge.mm3_ui_show_toast("success", label, msg, 3500); } catch { }
                }
                finally
                {
                    s_pendingCustomShopList = null;
                }
            }

            void LaunchVending(string label, VendingItem[]? customItems)
            {
                byte[] backup = new byte[VendingEntrySize];
                if (customItems != null)
                {
                    for (uint i = 0; i < VendingEntrySize; i++)
                        backup[i] = Memory.Peek<byte>(VendingTableBase + i);
                    for (int i = 0; i < 4; i++)
                    {
                        var it = i < customItems.Length ? customItems[i] : default;
                        uint addr = VendingTableBase + (uint)(i * 4);
                        Memory.Poke<ushort>(addr + 0) = it.ItemId;
                        Memory.Poke<sbyte>(addr + 2) = it.PriceMul;
                        Memory.Poke<sbyte>(addr + 3) = it.Flag;
                    }
                }
                try { Launch(label, F.FUN_02043E50, 0); }
                finally
                {
                    if (customItems != null)
                        for (uint i = 0; i < VendingEntrySize; i++)
                            Memory.Poke<byte>(VendingTableBase + i) = backup[i];
                }
            }

            switch (key)
            {
                case 0:
                    s_overlayEnabled = !s_overlayEnabled;
                    GameLogger.Info("NATIVEUI", $"overlay={(s_overlayEnabled ? "ON" : "OFF")} shopCount={Memory.Peek<uint>(ShopListState + 0x24)} shopBuf=0x{Memory.Peek<uint>(ShopListState + 0x48):X8} menu[+50]=0x{Memory.Peek<uint>(MenuStruct + 0x50):X}");
                    try { UiBridge.mm3_ui_show_toast("info", "UI监控", $"叠加层提示: {(s_overlayEnabled ? "开启" : "关闭")}", 2000); } catch { }
                    break;
                case 1: Launch("X-Menu", F.FUN_02080DE0, 0); break;
                case 2: Launch("FUN_020467F4", F.FUN_020467F4, 0); break;
                case 3: Launch("FUN_020478D4", F.FUN_020478D4, 0); break;
                case 4: Launch("FUN_02048E78", F.FUN_02048E78, 0); break;
                case 5: LaunchVending("CustomVendingA", CustomVendingA); break;
                case 6: LaunchVending("CustomVendingB", CustomVendingB); break;
                case 7: LaunchVending("OriginalVending0", null); break;
                case 8: LaunchCustomShopList("CustomShopListA", CustomShopListA); break;
                case 9: LaunchCustomShopList("CustomShopListB", CustomShopListB); break;
            }
        }
        finally
        {
            (ctx.R4, ctx.R5, ctx.R6, ctx.R7, ctx.R8, ctx.R9, ctx.R10, ctx.R11, ctx.R12, ctx.R13, ctx.R14) =
                (saved[0], saved[1], saved[2], saved[3], saved[4], saved[5], saved[6], saved[7], saved[8], saved[9], saved[10]);
            ctx.WriteCPSR(cpsr, 0xFF);
            s_running = false;
        }
    }
}
