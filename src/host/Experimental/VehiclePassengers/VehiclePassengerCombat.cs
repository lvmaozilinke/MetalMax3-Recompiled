using LibRecomp.ARM9;
using NTRModern;
using NTRModern.ARM9;
using RecompiledFuncs.ARM9;

namespace MetalMax3.Experimental;

internal static class VehiclePassengerCombat
{
    private const uint Combatants = 0x021A5EE8;
    private const uint Stride = 0xB0;
    private const int FirstVehicle = 4;
    private const int VehicleSlots = 3;
    private const int Dog = 3;
    private const uint TargetBuffer = 0x021A756C;
    private const int TargetLimit = 19;
    private const uint FirstArmor = Combatants + FirstVehicle * Stride + 0x48;

    public static void Install(Func<bool> isInBattle)
    {
        bool Active() => VehiclePassengerHooks.Enabled && isInBattle();

        VehiclePassengerHooks.ResolveArmorAddress = address =>
        {
            if (!isInBattle()) return address;
            Span<short> vehicles = stackalloc short[VehicleSlots];
            for (int i = 0; i < vehicles.Length; i++)
                vehicles[i] = AllocatedVehicle(i);
            int slot = (int)((address - FirstArmor) / Stride);
            return FirstArmor + (uint)VehicleBattleTargets.ResolveVehicleBackingSlot(vehicles, slot) * Stride;
        };

        var queue = Funcs.Original.FUN_020989B8;
        Funcs.Patches.FUN_020989B8 = ctx =>
        {
            if (Active() && IsHostileAttack(ctx.R0) && UsesDirectTarget(ctx.R0))
            {
                ref byte target = ref Memory.Poke<byte>(ctx.R0 + 7);
                target = ResolveTargetTag(target);
            }
            queue(ctx);
        };

        var targets = Funcs.Original.FUN_02098F24;
        Funcs.Patches.FUN_02098F24 = ctx =>
        {
            bool hostile = Active() && IsHostileAttack(ctx.R0);
            targets(ctx);
            if (!hostile || Recomp.IsUnwinding) return;

            Span<byte> distinct = stackalloc byte[TargetLimit];
            int count = 0;
            for (uint i = 0; i < TargetLimit; i++)
            {
                byte tag = Memory.Peek<byte>(TargetBuffer + i);
                if (tag == 0) break;
                tag = ResolveTargetTag(tag);
                if (!distinct[..count].Contains(tag)) distinct[count++] = tag;
            }
            for (int i = 0; i < count; i++)
                Memory.Poke<byte>(TargetBuffer + (uint)i) = distinct[i];
            Memory.Poke<byte>(TargetBuffer + (uint)count) = 0;
        };

        var findModel = Funcs.Original.FUN_02098988;
        Funcs.Patches.FUN_02098988 = ctx =>
        {
            if (Active())
            {
                byte tag = (byte)ctx.R0;
                uint caller = ctx.R14;
                byte visualTag = ResolveVisualTag(tag);
                if (caller == 0x02098AF5)
                {
                    // Forward/back animation when the command changes actors.
                    ctx.R0 = visualTag;
                }
                else if (IsVisualEffectCaller(caller) && visualTag != tag)
                {
                    // The effect pass adds smoke for each object it finds here.
                    ctx.R0 = 0;
                    return;
                }
            }
            findModel(ctx);
        };

        var drawTank = Funcs.Original.FUN_0206E260;
        Funcs.Patches.FUN_0206E260 = ctx =>
        {
            if (Active() && ctx.R14 == 0x02028897 && ctx.R0 != 0)
            {
                Span<VehicleBattleTargets.Rider> party = stackalloc VehicleBattleTargets.Rider[4];
                ReadParty(party);
                for (int actor = 0; actor < VehicleSlots; actor++)
                {
                    if (party[actor].VehicleNumber >= 0 && ctx.R0 == ReadModel(actor + FirstVehicle) &&
                        !VehicleBattleTargets.DrawVehicleForRider(party, actor))
                        return;
                }
            }
            drawTank(ctx);
        };

        var drawDog = Funcs.Original.FUN_0206ED18;
        Funcs.Patches.FUN_0206ED18 = ctx =>
        {
            if (!Active() || ctx.R14 != 0x02028897 || ctx.R0 == 0 ||
                ctx.R0 != ReadModel(Dog) || DogVehicle() < 0)
                drawDog(ctx);
        };
    }

    private static uint Entry(int slot) => Combatants + (uint)slot * Stride;
    private static bool Exists(int slot) => Memory.Peek<byte>(Entry(slot) + 6) != 0;
    private static byte Tag(int slot) => Memory.Peek<byte>(Entry(slot));
    private static short AllocatedVehicle(int actor) => Exists(actor + FirstVehicle)
        ? Memory.Peek<short>(Entry(actor + FirstVehicle) + 2)
        : (short)-1;
    private static int HumanVehicle(int actor) => Memory.Peek<byte>(Entry(actor) + 0xC) == 0
        ? -1
        : AllocatedVehicle(actor);

    private static int DogVehicle()
    {
        int vehicle = VehicleDogSeat.Vehicle;
        if (vehicle < 0 || !Exists(Dog)) return -1;
        for (int i = 0; i < VehicleSlots; i++)
            if (Exists(i) && HumanVehicle(i) == vehicle) return vehicle;
        return -1;
    }

    private static void ReadParty(Span<VehicleBattleTargets.Rider> party)
    {
        for (int i = 0; i < VehicleSlots; i++)
            party[i] = new(Exists(i), HumanVehicle(i));
        party[Dog] = new(Exists(Dog), DogVehicle());
    }

    private static byte ResolveTargetTag(byte tag)
    {
        if (tag == 0) return tag;
        Span<VehicleBattleTargets.Rider> party = stackalloc VehicleBattleTargets.Rider[4];
        ReadParty(party);
        for (int actor = 0; actor < party.Length; actor++)
        {
            if (!party[actor].Active || party[actor].VehicleNumber < 0) continue;
            int slot = actor == Dog ? Dog : actor + FirstVehicle;
            if (Tag(slot) == tag)
                return Tag(FirstVehicle + VehicleBattleTargets.Resolve(party, actor).Representative);
        }
        return tag;
    }

    // Visual model lookups use two tags for a mounted rider: the character's
    // own slot and the vehicle slot.  Both must resolve to the vehicle's
    // visible representative, otherwise status/buff icons and effect sprites
    // keep drawing at the hidden rider's position.
    private static byte ResolveVisualTag(byte tag)
    {
        if (tag == 0) return tag;
        Span<VehicleBattleTargets.Rider> party = stackalloc VehicleBattleTargets.Rider[4];
        ReadParty(party);
        for (int actor = 0; actor < party.Length; actor++)
        {
            if (!party[actor].Active || party[actor].VehicleNumber < 0) continue;
            var target = VehicleBattleTargets.Resolve(party, actor);
            if (target.Representative == actor) continue;

            int visualSlot = actor == Dog ? Dog : actor;
            int representativeSlot = target.Representative == Dog ? Dog : target.Representative;
            if (Tag(visualSlot) == tag)
                return Tag(representativeSlot);

            if (actor == Dog || target.Representative == Dog) continue;
            int vehicleSlot = actor + FirstVehicle;
            int representativeVehicleSlot = target.Representative + FirstVehicle;
            if (Tag(vehicleSlot) == tag)
                return Tag(representativeVehicleSlot);
        }
        return tag;
    }

    // The battle effect/status-icon pass obtains unit models through the
    // shared lookup helper.  Other callers (target resolution, action logic and
    // the tag-to-slot helper) must keep their original lookup semantics.
    private static bool IsVisualEffectCaller(uint caller) => caller == 0x0209A8C1;

    // These targeting modes return just the explicit target. For area attacks,
    // retain the original center and merge the actual collision results instead.
    private static bool UsesDirectTarget(uint packet) => Memory.Peek<byte>(packet + 8) is
        >= 1 and <= 4 or >= 16 and <= 18 or >= 25 and <= 27 or
        29 or >= 32 and <= 35 or 37 or 41;

    private static bool IsHostileAttack(uint packet)
    {
        if (packet is < 0x02000000 or > 0x023FFFE0 || Memory.Peek<byte>(packet) is < 1 or > 3)
            return false;
        byte source = Memory.Peek<byte>(packet + 6);
        for (int i = 7; i < 17; i++)
            if (Exists(i) && Tag(i) == source) return true;
        return false;
    }

    private static uint ReadModel(int slot)
    {
        uint pool = Memory.Peek<uint>(0x021A7540);
        if (pool is < 0x02000000 or > 0x023FF000) return 0;
        uint battleObject = pool + (uint)(slot + 1) * 0x120;
        return Memory.Peek<byte>(battleObject + 0x6D) == slot
            ? Memory.Peek<uint>(battleObject + 0x38)
            : 0;
    }
}
