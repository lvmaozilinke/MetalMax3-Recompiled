using System.Buffers.Binary;
using System.Security.Cryptography;
using LibRecomp;
using LibRecomp.ARM9;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3;

/// <summary>中文 ROM 的战车菜单。仅包装指定调用点，不改写 ROM 或全局按键映射。</summary>
internal static class TankMenuSwitch
{
    private const uint Menu = 0x021A47F0, Keys = 0x0212919A, LastTab = 0x0219F879;
    private const uint Vehicles = Menu + 0x98, Types = Menu + 0xC8;
    // 沿用 modkit 在中文 ROM 中预留的 8 字节，随即时存档一起恢复。0 表示无待处理切换。
    private const uint Cursor = 0x020F0D68, PendingVehicle = Cursor + 4, WaitFrames = Cursor + 5;
    private const ushort Y = 0x800, Select = 4;
    private static readonly byte[] Tiles = new byte[50 * 32];
    private static bool installed;

    public static void Install(string path)
    {
        if (installed) return;
        using var rom = File.OpenRead(path);
        // 版本按游戏数据识别，与设置界面所选语言无关。其他版本需单独核对地址、调用点和图块。
        string hash = Convert.ToHexString(SHA1.HashData(rom));
        if (hash is not ("BAC7455BFDB8F350E3F36E6CC7DAAB0E035847E0" or "7D3208918257332B6B3C20E0CEB5FC94644DADC6"))
        {
            GameLogger.Info("TANK", $"Unsupported ROM {hash}, Y switch disabled");
            return;
        }
        using var resource = typeof(TankMenuSwitch).Assembly.GetManifestResourceStream("TankMenu.zh.4bpp");
        if (resource?.Length != Tiles.Length)
        {
            GameLogger.Info("TANK", "Invalid prompt tiles, Y switch disabled");
            return;
        }
        resource.ReadExactly(Tiles);

        // Thumb BL 的返回地址带最低位。先记录调用点，原函数内部可能改变 LR。
        var update = F.Patches.FUN_02024C38;
        F.Patches.FUN_02024C38 = ctx =>
        {
            bool menuTick = ctx.R14 == 0x02024B83;
            update(ctx);
            if (!menuTick || Recomp.IsUnwinding) return;
            HandleInput();
            DrawPrompts();
        };
        var checkKey = F.Patches.FUN_02079128;
        F.Patches.FUN_02079128 = ctx =>
        {
            if (ctx.R14 == 0x02081C4D && ctx.R0 == Y) ctx.R0 = Select;
            checkKey(ctx);
        };
        var equipment = F.Patches.FUN_02078AD8;
        F.Patches.FUN_02078AD8 = ctx =>
        {
            bool restore = ctx.R14 == 0x02083107;
            equipment(ctx);
            if (restore && !Recomp.IsUnwinding) RestoreCursor(ctx);
        };
        var items = F.Patches.FUN_02078BA8;
        F.Patches.FUN_02078BA8 = ctx =>
        {
            bool restore = ctx.R14 == 0x02083125;
            items(ctx);
            if (restore && !Recomp.IsUnwinding) RestoreCursor(ctx);
        };
        installed = true;
        GameLogger.Info("TANK", "Y switch enabled (zh), SELECT sorts items");
    }

    private static ref uint Field(uint offset) => ref Memory.Poke<uint>(Menu + offset);
    private static bool Vehicle(uint row) => row < 12 && Memory.Peek<uint>(Types + 4 * row) == 2;

    private static void HandleInput()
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
        Memory.Poke<uint>(Cursor) = cell + 1;
        byte tab = (byte)(toItems ? 1 : 0);
        Memory.Poke<byte>(LastTab) = tab;
        if (mode == 0 && !toItems)
        {
            Memory.Poke<uint>(PendingVehicle) = id + 1;
            cell = 4;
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

    private static void Cancel()
    {
        Memory.Poke<uint>(Cursor) = 0;
        Memory.Poke<uint>(PendingVehicle) = 0;
    }

    private static void ConsumeY(ushort direction)
    {
        // 按下、持续、重复三个掩码。保留持续状态，避免长按反复切换。
        for (uint i = 0; i <= 4; i += 2)
        {
            ref ushort keys = ref Memory.Poke<ushort>(Keys + i);
            if (i != 2) keys &= unchecked((ushort)~Y);
            keys |= direction;
        }
    }

    private static void RestoreCursor(RecompContext ctx)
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

    // 来自 modkit/tools/tank_prompts.py 的 50 个 4bpp 图块，按上下两行各 25 个排列。
    private const uint Map = 0x06201D8E, TileData = 0x0620F9C0;
    private const ushort First = 0x93CE;

    private static void DrawPrompts()
    {
        ushort icon = Memory.Read16(0x062005AC);
        bool visible = icon is 0x9099 or 0x91F4;
        uint screen = Field(0x50);
        bool vehicle = Vehicle(Field(0x20));
        bool equipment = screen == 0xF9 || (screen == 0x119 && (Field(0x2C) & 1) != 0);
        bool sort = !equipment && Memory.Read16(0x062005A0) == 0x9093;
        bool toggle = vehicle && (equipment || (sort && screen is 0x65 or 0xF2));
        // 没有菜单时避免写 VRAM。只复原属于该提示的格子，保留游戏绘制的其他内容。
        for (uint row = 0; row < 2; row++)
        {
            for (uint col = 0; col < 25; col++)
            {
                uint address = Map + row * 64 + col * 2;
                ushort old = Memory.Read16(address);
                uint tile = (address & 0x7FF) >> 1;
                if (visible && col >= 15) tile = First + row * 25 + col; // X 说明
                else if (visible && toggle && col >= 9) tile = First + row * 25 + col;
                else if (visible && sort && col >= (toggle ? 0u : 6u) && col < (toggle ? 9u : 15u))
                    tile = First + row * 25 + col - (toggle ? 0u : 6u);
                else if (old < First || old >= First + 50) continue;
                if (old != tile) Memory.Write16(address, (ushort)tile);
            }
        }
        if (!visible) return;
        for (int i = 0; i < Tiles.Length; i += 4)
        {
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(Tiles.AsSpan(i));
            uint address = TileData + (uint)i;
            if (Memory.Read32(address) != word) Memory.Write32(address, word);
        }
    }
}
