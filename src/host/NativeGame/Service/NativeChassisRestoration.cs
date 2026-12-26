using System.Buffers.Binary;
using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.NativeGame.Entity.Item;
using MetalMax3.NativeGame.Entity.Vehicle;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.NativeGame.Service;

internal static class NativeChassisRestoration
{
    private const uint VehicleBase = 0x021A1B8C;
    private const int VehicleSize = 0x256;
    private const uint Money = 0x0219F768;
    private const int Equipment = 0x14;
    private const int CargoRackLevel = Equipment + 3;
    private const int CargoCapacity = 0x20;
    private const int Cargo = 0xC8;
    private const int PartSize = 0x14;
    private const int HoleCount = 5;
    private const int FirstWeapon = 4;
    private const int FixedHole = 4;
    private const uint ChassisPriceMultiplier = 10;
    private const uint PricePerChangedHole = 1000;

    internal enum Status { Ready, Unsupported, AlreadyOriginal, CargoFull }

    internal sealed record Plan(uint Address, byte[] Before, byte[] After, uint Price,
        int ChangedHoles, int WeightSaved, string[] Holes)
    {
        internal bool CanAfford => NativeGameMemory.ReadU32(NativeGameMemory.ReadLiveRam(), Money) >= Price;

        internal bool TryApply()
        {
            byte[] ram = NativeGameMemory.ReadLiveRam();
            uint balance = NativeGameMemory.ReadU32(ram, Money);
            Span<byte> record = Record(ram, Address);
            if (balance < Price || !record.SequenceEqual(Before)) return false;
            After.AsSpan().CopyTo(record);
            NativeGameMemory.WriteU32(ram, Money, balance - Price);
            return true;
        }
    }

    private static bool IsVehicle(uint address) => address >= VehicleBase &&
        (address - VehicleBase) % VehicleSize == 0 && (address - VehicleBase) / VehicleSize < 20;

    private static Span<byte> Record(byte[] ram, uint address) =>
        ram.AsSpan((int)(address - NativeGameMemory.MainMemoryBase), VehicleSize);

    private static ushort U16(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);

    internal static string ReadName(uint address)
    {
        if (!IsVehicle(address)) return "这辆战车";
        var record = Record(NativeGameMemory.ReadLiveRam(), address);
        Span<ushort> glyphs = stackalloc ushort[8];
        for (int i = 0; i < glyphs.Length; i++) glyphs[i] = U16(record, i * 2);
        string name = NativeGlyphMap.Decode(glyphs);
        return string.IsNullOrWhiteSpace(name) ? "这辆战车" : name;
    }

    internal static Status Prepare(RecompContext ctx, uint address, out Plan? plan)
    {
        plan = null;
        if (!IsVehicle(address)) return Status.Unsupported;
        byte[] ram = NativeGameMemory.ReadLiveRam();
        byte[] before = Record(ram, address).ToArray();
        int current = U16(before, Equipment);
        var chassis = VehicleEquipmentCatalog.ChassisRecords;
        if (!chassis.TryGetValue(current, out var currentData) || U16(before, CargoCapacity) > 18)
            return Status.Unsupported;

        // 每条改造路线由底盘记录 +0x22 的四个后继 ID 描述。
        var ancestors = new HashSet<int> { current };
        var roots = new HashSet<int>();
        var pending = new Queue<int>();
        pending.Enqueue(current);
        while (pending.TryDequeue(out int child))
        {
            bool hasParent = false;
            foreach (var (id, data) in chassis)
            {
                if (data[0x32] != currentData[0x32] || !Enumerable.Range(0, 4).Any(i => U16(data, 0x22 + i * 2) == child))
                    continue;
                hasParent = true;
                if (ancestors.Add(id)) pending.Enqueue(id);
            }
            if (!hasParent) roots.Add(child);
        }
        if (roots.Count != 1) return Status.Unsupported;
        int original = roots.Single();
        if (original == current) return Status.AlreadyOriginal;
        var originalData = chassis[original];
        if (NativeItemCatalog.Get(current) is not { } item || item.Price < 0) return Status.Unsupported;

        // 原版改造函数在主存中的临时车辆副本上运行。
        var saved = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14, ctx.N, ctx.Z, ctx.C, ctx.V, ctx.Q);
        uint scratch = 0;
        try
        {
            scratch = Call(F.FUN_02026C94, VehicleSize, 0);
            if (Recomp.IsUnwinding || scratch < 0x02000000u || scratch > 0x02400000u - VehicleSize)
                return Status.Unsupported;
            before.AsSpan().CopyTo(Record(ram, scratch));
            int weightBefore = (int)Call(F.FUN_02076A18, scratch, 4);
            if (Recomp.IsUnwinding) return Status.Unsupported;
            for (int hole = 0; hole < HoleCount; hole++)
            {
                if (ReadHole(currentData, hole).Type == FixedHole) continue;
                uint failed = Call(F.FUN_020809F0, scratch, (uint)(FirstWeapon + hole));
                if (Recomp.IsUnwinding) return Status.Unsupported;
                if (failed != 0) return Status.CargoFull;
            }
            uint overflow = Call(F.FUN_02086C98, scratch, (uint)original);
            if (Recomp.IsUnwinding) return Status.Unsupported;
            if (overflow != 0) return Status.CargoFull;

            // 底盘转换会重算货舱容量。还原穴时沿用当前货架等级和实际格数。
            var restored = Record(ram, scratch);
            restored[CargoRackLevel] = before[CargoRackLevel];
            before.AsSpan(CargoCapacity, sizeof(ushort)).CopyTo(restored[CargoCapacity..]);
            int weightAfter = (int)Call(F.FUN_02076A18, scratch, 4);
            if (Recomp.IsUnwinding) return Status.Unsupported;

            string[] holes = Enumerable.Range(0, HoleCount).Select(hole =>
                $"穴{hole + 1}：{HoleLabel(originalData, hole)}").ToArray();
            int changedHoles = Enumerable.Range(0, HoleCount).Count(hole =>
                ReadHole(currentData, hole) != ReadHole(originalData, hole));
            uint price = (uint)item.Price * ChassisPriceMultiplier + (uint)changedHoles * PricePerChangedHole;
            plan = new Plan(address, before, Record(ram, scratch).ToArray(), price, changedHoles,
                weightBefore - weightAfter, holes);
            return Status.Ready;
        }
        finally
        {
            if (!Recomp.IsUnwinding)
            {
                if (scratch != 0) Call(F.FUN_02026CE8, scratch, 0);
                if (!Recomp.IsUnwinding)
                    (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14, ctx.N, ctx.Z, ctx.C, ctx.V, ctx.Q) = saved;
            }
        }

        uint Call(RecompFunc function, uint r0, uint r1)
        {
            ctx.R0 = r0;
            ctx.R1 = r1;
            ctx.R14 = saved.R14;
            function(ctx);
            return ctx.R0;
        }
    }

    private static (ushort Type, ushort FixedWeapon) ReadHole(byte[] data, int hole)
    {
        int offset = 6 + hole * 6;
        ushort type = U16(data, offset);
        return (type, type == FixedHole ? U16(data, offset + 2) : (ushort)0);
    }

    internal static string HoleLabel(byte[] data, int hole)
    {
        var (type, fixedWeapon) = ReadHole(data, hole);
        return type switch
        {
            0 => "无",
            1 => "大炮",
            2 => "机枪",
            3 => "S-E",
            FixedHole => NativeItemCatalog.Get(fixedWeapon)?.Category switch
            {
                17 => "固定大炮",
                18 => "固定机枪",
                19 => "固定 S-E",
                _ => "固定武器",
            },
            _ => "未知",
        };
    }
}
