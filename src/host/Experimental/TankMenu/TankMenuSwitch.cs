using LibRecomp;
using LibRecomp.ARM9;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Experimental;

/// <summary>仅包装战车菜单的指定调用点，不改写 ROM 或全局按键映射。</summary>
internal sealed class TankMenuSwitch(TankMenuLayout layout, TankMenuPrompts prompts)
{
    private uint Menu => layout.Menu;
    private uint Keys => layout.Keys;
    private uint Vehicles => Menu + 0x98;
    private uint Types => Menu + 0xC8;
    // 与 modkit 共用预留的 8 字节，随即时存档一起恢复。0 表示无待处理切换。
    private uint Cursor => layout.Cursor;
    private uint PendingVehicle => Cursor + 4;
    private uint WaitFrames => Cursor + 5;
    private const ushort Y = 0x800, Select = 4;
    private const int MainMenuCommandCount = 12;
    private const byte StrengthCommand = 5;
    private static bool installed;

    public static void Install(string? romHash)
    {
        if (installed) return;
        if (TankMenuLayout.ForRom(romHash) is not { } layout)
        {
            GameLogger.Info("TANK", $"Unsupported ROM {romHash}, Y switch disabled");
            return;
        }
        if (TankMenuPrompts.Load(layout) is not { } prompts)
        {
            GameLogger.Info("TANK", $"Invalid resource {layout.Resource}, Y switch disabled");
            return;
        }
        new TankMenuSwitch(layout, prompts).Attach();
        installed = true;
    }

    private void Attach()
    {
        // Thumb BL 的返回地址带最低位。先记录调用点，原函数内部可能改变 LR。
        var update = F.Patches.FUN_02024C38;
        F.Patches.FUN_02024C38 = ctx =>
        {
            bool menuTick = ctx.R14 == layout.TickReturn;
            update(ctx);
            if (!menuTick || Recomp.IsUnwinding) return;
            HandleInput();
            prompts.Draw(Field(0x50), Field(0x2C), Vehicle(Field(0x20)));
        };
        var checkKey = F.Patches.FUN_02079128;
        F.Patches.FUN_02079128 = ctx =>
        {
            if (ctx.R14 == layout.SortReturn && ctx.R0 == Y) ctx.R0 = Select;
            checkKey(ctx);
        };
        var equipment = F.Patches.FUN_02078AD8;
        F.Patches.FUN_02078AD8 = ctx =>
        {
            bool restore = ctx.R14 == layout.EquipmentReturn;
            equipment(ctx);
            if (restore && !Recomp.IsUnwinding) RestoreCursor(ctx);
        };
        var items = F.Patches.FUN_02078BA8;
        F.Patches.FUN_02078BA8 = ctx =>
        {
            bool restore = ctx.R14 == layout.ItemsReturn;
            items(ctx);
            if (restore && !Recomp.IsUnwinding) RestoreCursor(ctx);
        };
        GameLogger.Info("TANK", $"Y switch enabled ({layout.Resource}), SELECT sorts items");
    }

    private ref uint Field(uint offset) => ref Memory.Poke<uint>(Menu + offset);
    private bool Vehicle(uint row) => row < 12 && Memory.Peek<uint>(Types + 4 * row) == 2;

    private void HandleInput()
    {
        ref byte mode = ref Memory.Poke<byte>(Menu);
        ref uint screen = ref Field(0x50);
        uint view = Field(0x48);
        ref uint cell = ref Field(0x30);
        byte pending = Memory.Peek<byte>(PendingVehicle);
        if (pending != 0)
        {
            // 从背包进入强度页时队伍会重排，必须按战车 ID 重新找行。
            if (++Memory.Poke<byte>(WaitFrames) > 90)
            {
                Cancel();
                return;
            }
            if (screen == 0xFA && view == 0x1A)
            {
                for (uint row = 1; row < 12; row += 2)
                {
                    if (Memory.Peek<uint>(Vehicles + row * 4) != pending - 1) continue;
                    cell = row;
                    screen = 0x118;
                    return;
                }
                Cancel();
            }
            else if (screen == 0x119 && mode == 1)
            {
                Memory.Poke<uint>(PendingVehicle) = 0;
                cell = 0;
                screen = 0x11A;
            }
            return;
        }
        if ((Memory.Peek<ushort>(Keys) & Y) == 0 || mode > 1) return;
        if (mode == 1 && view == 0x28)
        {
            uint category = Field(0x2C);
            ConsumeY(category switch { 0 => 128, 1 => 64, _ => 0 });
            return;
        }
        bool toItems = view == 0x1C && screen == 0xF9;
        if (!toItems && !(view == 0x19 && screen == 0xF2)) return;
        uint index = Field(0x20);
        if (!Vehicle(index) || cell >= 9) return;
        uint id = Memory.Peek<uint>(Vehicles + index * 4);
        if (id >= 20) return;
        bool fromBag = mode == 0 && !toItems;
        int strengthCell = fromBag ? FindStrengthMenuCell() : 0;
        if (strengthCell < 0) return;

        Memory.Poke<uint>(Cursor) = cell + 1;
        byte tab = (byte)(toItems ? 1 : 0);
        Memory.Poke<byte>(layout.LastTab) = tab;
        if (fromBag)
        {
            Memory.Poke<uint>(PendingVehicle) = id + 1;
            cell = (uint)strengthCell;
            screen = 100;
        }
        else
        {
            mode = 1;
            cell = tab;
            screen = 0x11A;
        }
        ConsumeY(0);
    }

    private int FindStrengthMenuCell()
    {
        // 菜单状态 100 按当前布局读取命令表；同一个格子在不同布局下可能是「特技」。
        uint commands = layout.MenuCommands + (uint)Memory.Peek<byte>(layout.MenuProfile) * MainMenuCommandCount;
        for (int i = 0; i < MainMenuCommandCount; i++)
            if (Memory.Peek<byte>(commands + (uint)i) == StrengthCommand) return i;
        return -1;
    }

    private void Cancel()
    {
        Memory.Poke<uint>(Cursor) = 0;
        Memory.Poke<uint>(PendingVehicle) = 0;
    }

    private void ConsumeY(ushort direction)
    {
        // 按下、持续、重复三个掩码。保留持续状态，避免长按反复切换。
        for (uint i = 0; i <= 4; i += 2)
        {
            ref ushort keys = ref Memory.Poke<ushort>(Keys + i);
            if (i != 2) keys &= unchecked((ushort)~Y);
            keys |= direction;
        }
    }

    private void RestoreCursor(RecompContext ctx)
    {
        uint cursor = Memory.Peek<uint>(Cursor);
        if (cursor == 0 || ctx.R4 != Menu) return;
        uint row = Field(0x20);
        Cancel();
        if (cursor > 9 || !Vehicle(row)) return;
        Field(0x30) = cursor - 1;
        ctx.R0 = Memory.Peek<uint>(Vehicles + 4 * row);
        if (Field(0x78) == 0x36)
        {
            ctx.R1 = Memory.Peek<uint>(Types + 4 * row);
            F.FUN_0207B5E0(ctx);
        }
        else
        {
            ctx.R1 = Field(0x28);
            F.FUN_0207A6E0(ctx);
        }
    }
}
