using NDSRenderer;
using MetalMax3.Ui;
using NTRModern.ARM9;
using RecompiledFuncs.ARM9;

namespace MetalMax3.Experimental;

internal static partial class BattleCommandBar
{
    private const uint Menu = 0x021A47F0;
    private const uint Keys = 0x0212919A;
    public static volatile bool DocumentReady, Enabled;
    private static int installed;
    private static bool settingsRequested;
    private static uint[]? commandMenu;
    private static bool NativePickerActive => settingsRequested || commandMenu != null || protectActor >= 0;
    private static int cursor, other = -1;
    private static bool Active => Enabled && DocumentReady && BattleActorHighlight.Supported && !WanMultiplayer.IsActive;
    private static uint Get(uint offset) => Memory.Peek<uint>(Menu + offset);

    public static void Reset()
    {
        ResetGuards();
        dogMenu = null;
        focus = Panel.None;
        cachedRows = null;
        cursor = 0;
        other = -1;
        settingsRequested = false;
        commandMenu = null;
    }

    public static void Install()
    {
        if (Interlocked.Exchange(ref installed, 1) != 0) return;
        InstallGuards();
        var poll = Funcs.Patches.FUN_02024C38;
        Funcs.Patches.FUN_02024C38 = ctx =>
        {
            bool tick = ctx.R14 == 0x02024B83;
            poll(ctx);
            if (tick && !LibRecomp.ARM9.Recomp.IsUnwinding) HandleInput(ctx);
        };

        var dispatch = Funcs.Patches.FUN_02085FFC;
        Funcs.Patches.FUN_02085FFC = ctx =>
        {
            if (settingsRequested && ctx.R14 == 0x02083F09 && !LibRecomp.ARM9.Recomp.HasPendingResume)
            {
                settingsRequested = false;
                if (CurrentPanel() == Panel.Bar) OpenGameSettings(ctx);
                return;
            }
            // 只接管从战斗进入的设定页。大地图同一入口仍由原版决定返回位置。
            if (commandMenu != null && ctx.R14 == 0x0208132F && !LibRecomp.ARM9.Recomp.HasPendingResume)
            {
                bool close = (Memory.Peek<ushort>(Keys) & 3) != 0;
                dispatch(ctx);
                if (close && !LibRecomp.ARM9.Recomp.IsUnwinding) CloseGameSettings();
                return;
            }
            if (protectActor >= 0 && ctx.R14 == 0x02083F09 && !LibRecomp.ARM9.Recomp.HasPendingResume)
            {
                SelectProtectedAlly(ctx);
                return;
            }
            if (ctx.R14 is not (0x02083F09 or 0x020843C3 or 0x020843CB or 0x02084679 or 0x02084929) ||
                CurrentPanel() == Panel.None || LibRecomp.ARM9.Recomp.HasPendingResume)
            {
                dispatch(ctx);
                return;
            }
            Enter(CurrentPanel());
            BindSelection();
            if ((Memory.Peek<ushort>(Keys) & 3) == 0)
            {
                Memory.Poke<ushort>(Menu + 6) = 0;
                ctx.R0 = 0;
                return;
            }
            // Execute only the original confirm/cancel branch with our chosen row.
            ushort pressed = Memory.Peek<ushort>(Keys);
            ushort held = Memory.Peek<ushort>(Keys + 2);
            Memory.Poke<ushort>(Keys) = (ushort)(pressed & 3);
            Memory.Poke<ushort>(Keys + 2) = (ushort)(held & ~0xF0);
            try { dispatch(ctx); }
            finally
            {
                Memory.Poke<ushort>(Keys + 2) = held;
                Memory.Poke<ushort>(Keys) |= (ushort)(pressed & ~3);
            }
        };
        var flip = Funcs.Patches.FUN_02079138;
        Funcs.Patches.FUN_02079138 = ctx =>
        {
            if ((ctx.R14 is 0x020843D7 or 0x020846BB or 0x02084933) && (CurrentPanel() is Panel.Weapons or Panel.Items or Panel.Shells))
                ctx.R0 = (uint)page;
            else flip(ctx);
        };
    }

    // 战斗主栏与原版游戏设定共用菜单工作区。只保存菜单头至 +0x80，
    // 不回滚位于 0x0219F7C2 的战斗模式和信息速度，也不改动队友已提交的指令。
    private static void OpenGameSettings(LibRecomp.RecompContext ctx)
    {
        commandMenu = new uint[0x84 / sizeof(uint)];
        for (int i = 0; i < commandMenu.Length; i++) commandMenu[i] = Get((uint)i * 4);
        ctx.R0 = 0; // 原版系统菜单第 0 项，初始化窗口 3 并进入状态 0x65。
        Funcs.FUN_0207DE64(ctx);
        if (!LibRecomp.ARM9.Recomp.IsUnwinding) ctx.R0 = 0;
    }

    private static void CloseGameSettings()
    {
        if (commandMenu is not { } saved) return;
        // 原版 A/B 会回到大地图的系统菜单。隐藏设定窗口，改回进入时的战斗主栏。
        uint widgets = Memory.Peek<uint>(0x0219E200);
        if (widgets != 0) Memory.Poke<uint>(widgets + 3 * 0x30 + 0x10) = 1;
        for (int i = 0; i < saved.Length; i++) Memory.Poke<uint>(Menu + (uint)i * 4) = saved[i];
        commandMenu = null;
        other = 4;
        Consume();
    }

    private static void HandleInput(LibRecomp.RecompContext ctx)
    {
        if (NativePickerActive) return;
        if (!Active) { focus = Panel.None; other = -1; dogMenu = null; return; }
        Enter(CurrentPanel());
        if (focus == Panel.None) return;
        if (VehiclePassengerCombat.DogMoving)
        {
            VehiclePassengerCombat.AdvanceDogRide();
            Consume();
            return;
        }
        int pressed = Memory.Peek<ushort>(Keys);
        int directions = pressed | Memory.Peek<ushort>(Keys + 4);
        if (dogMenu != null || other == 3 && !VehiclePassengerCombat.CanCommandDog)
        {
            bool empty = dogMenu?.Vehicles is { Length: 0 };
            HandleDogMenu(pressed, directions);
            Consume();
            if ((pressed & 3) != 0)
                NativeSe.Play(ctx, ctx.R14, (pressed & 2) != 0 ? NativeSe.Cancel :
                    empty || dogMenu?.Vehicles is { Length: 0 } ? NativeSe.Deny : NativeSe.Click);
            return;
        }
        if (other < 0 && (pressed & 3) == 0)
        {
            Navigate(directions);
            BindSelection();
        }
        if (focus != Panel.Bar || cursor != 4) return;
        if (other < 0)
        {
            if ((pressed & 1) == 0) return;
            other = 0;
        }
        else if ((pressed & 2) != 0) other = -1;
        else if ((pressed & 1) != 0)
        {
            if (other == 0)
            {
                // Only a second, distinct confirm on Escape reaches the original fifth command.
                other = -1;
                return;
            }
            if (other == 1)
            {
                CommitGuard(-1);
                NativeSe.Play(ctx, ctx.R14, NativeSe.Click);
                return;
            }
            if (other == 2) OpenTargets();
            if (other == 3) dogMenu = new DogMenu();
            if (other == 4)
            {
                other = -1;
                settingsRequested = true;
            }
        }
        else if ((directions & 0xC0) != 0)
        {
            int delta = Direction(directions, 64, 128);
            do { other = (other + delta + 5) % 5; } while (other == 3 && !VehiclePassengerCombat.CanCommandDog);
        }
        Consume();
        // 逃走确认已交还原版。仅给被扩展菜单消费的 A/B 播放一次音效。
        if ((pressed & 3) != 0)
            NativeSe.Play(ctx, ctx.R14, (pressed & 2) != 0 ? NativeSe.Cancel :
                other == 2 && protectActor < 0 ? NativeSe.Deny : NativeSe.Click);
    }

    private static void Consume()
    {
        // Leave the held state intact: the original poll uses it to detect fresh presses.
        Memory.Poke<ushort>(Keys) = 0;
        Memory.Poke<ushort>(Keys + 4) = 0;
    }

    public static FrameRenderer.BattleBar Snapshot()
    {
        if (NativePickerActive) return new(true, -1, -1, false, false);
        if (!Active)
        {
            dogMenu = null;
            focus = Panel.None;
            other = -1;
            return default;
        }
        Enter(CurrentPanel());
        if (dogMenu is { } picker)
            return new(true, cursor, -1, true, true, picker.Text(), picker.Index);
        bool list = focus is Panel.Weapons or Panel.Items or Panel.Skills or Panel.Shells;
        string? rows = list ? ListText() : focus == Panel.Bar && cursor == 0 ? Preview() : null;
        return new(true, cursor, other, focus == Panel.Bar && VehiclePassengerCombat.CanCommandDog, focus != Panel.None, rows, list ? row : -1);
    }
}
