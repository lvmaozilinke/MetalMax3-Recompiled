using LibRecomp;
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

    private const uint BattleModel = 0x38;
    private const uint MotionFrames = 0xF0;
    private const uint ManualRideCommand = 0x02088E13;
    private static readonly Transfer?[] Transfers = new Transfer?[NTRModern.VehiclePassengerHooks.MaxVehicleSlots];

    private readonly record struct Transfer(int Leaving, int Boarding, byte BoardingTag);

    public static void ResetTransfers() => Array.Clear(Transfers);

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

        var ride = Funcs.Original.FUN_020987A4;
        Funcs.Patches.FUN_020987A4 = ctx =>
        {
            if (Active() && !Recomp.HasPendingResume && ctx.R14 == ManualRideCommand &&
                TryTransferVehicle(ctx))
                return;

            ride(ctx);
        };

        var drawEffects = Funcs.Original.FUN_0209A8B0;
        Funcs.Patches.FUN_0209A8B0 = ctx =>
        {
            if (Active() && !Recomp.HasPendingResume)
            {
                AdvanceTransfers(ctx);
                if (Recomp.IsUnwinding) return;
                ShareVehiclePose();
            }
            drawEffects(ctx);
        };

        var forceDismount = Funcs.Original.FUN_0208736C;
        Funcs.Patches.FUN_0208736C = ctx =>
        {
            // These two callers eject a destroyed vehicle's occupant.
            // The regular dismount command must still affect only its own actor.
            uint slot = ctx.R0;
            uint message = ctx.R1;
            uint caller = ctx.R14;
            int vehicle = Active() && !Recomp.HasPendingResume &&
                caller is (0x0208753D or 0x02089D7D) &&
                slot >= FirstVehicle && slot < FirstVehicle + VehicleSlots
                ? HumanVehicle((int)slot - FirstVehicle)
                : VehicleBattleTargets.OnFoot;
            forceDismount(ctx);
            if (vehicle < 0 || Recomp.IsUnwinding) return;

            var registers = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
            uint flags = ctx.CPSR;
            for (int actor = 0; actor < VehicleSlots; actor++)
            {
                if ((uint)(actor + FirstVehicle) == slot || HumanVehicle(actor) != vehicle)
                    continue;
                ctx.R0 = (uint)(actor + FirstVehicle);
                ctx.R1 = message;
                ctx.R14 = caller;
                forceDismount(ctx);
                if (Recomp.IsUnwinding) return;
            }
            (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14) = registers;
            ctx.WriteCPSR(flags, 8);
        };

        var findModel = Funcs.Original.FUN_02098988;
        Funcs.Patches.FUN_02098988 = ctx =>
        {
            if (Active())
            {
                byte tag = (byte)ctx.R0;
                uint caller = ctx.R14;
                byte visualTag = ResolveVisualTag(tag);
                // 注意：这里不能处理 R14 = 0x02098AF5 的调用点。
                // 该调用点位于 FUN_02098AD4 内，原版逻辑是「取该角色单位的模型，
                // 然后让 FUN_0209B574 在这个模型上启动前进/归位动作」，属于带状态的动作触发，
                // 不是纯视觉查找。共乘时若把隐藏乘员重定向到同车代表，2 号和 3 号的前进/归位
                // 动作会落到同一个对象上互相覆盖，战斗状态机等不到自己那个对象的动作结束，
                // 于是确认攻击目标后整个回合卡死（已用「禁用该分支后回合恢复推进」验证）。
                // 因此这里保持原版查找；隐藏乘员自己的车体对象不绘制，播放动作不可见即可。
                if (IsVisualEffectCaller(caller) && visualTag != tag)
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
                for (int actor = 0; actor < VehicleSlots; actor++)
                {
                    int vehicle = AllocatedVehicle(actor);
                    if (vehicle < 0 || ctx.R0 != ReadModel(actor + FirstVehicle))
                        continue;

                    bool shared = VehiclePassengerHooks.CanShareNumberedVehicle(vehicle);
                    int visible = shared && Transfers[vehicle] is Transfer transfer
                        ? transfer.Leaving : FindRider(vehicle);
                    // 共乘去重：同一辆车的 3 个战斗槽会各画一份车体。
                    // 有代表乘员时只让代表那一份绘制；全员下车且驶出动画结束后
                    // 一份都不画，避免超宽布局下屏幕右侧残留 3 辆一样的车。
                    // 只对可共乘编号车生效，摩托等单座车保留原版行为。
                    if (shared && (visible < 0 || visible != actor))
                        return;
                    if (!shared && visible >= 0 && visible != actor)
                        return;
                    break;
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
    // FUN_0209A8B0 的效果循环对同一单位连续调用 FUN_02098988 两次
    // （返回地址 0x0209A8C1 和 0x0209A8CD），随后比较两次结果决定是否绘制效果。
    // 两次必须一致地跳过重复乘员的模型，否则第二次会用原 tag 找到被隐藏的车体，
    // 造成同车多人时车体/高亮重复显示。
    private static bool IsVisualEffectCaller(uint caller) => caller is 0x0209A8C1 or 0x0209A8CD;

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

    private static int FindRider(int vehicle, int except = -1)
    {
        for (int actor = 0; actor < VehicleSlots; actor++)
            if (actor != except && Exists(actor) && HumanVehicle(actor) == vehicle)
                return actor;
        return -1;
    }

    private static bool TryTransferVehicle(RecompContext ctx)
    {
        bool boarding = ctx.R0 == 2;
        if (!boarding && ctx.R0 != 4) return false;

        byte tag = (byte)ctx.R1;
        for (int actor = 0; actor < VehicleSlots; actor++)
        {
            if (tag != Tag(boarding ? actor : actor + FirstVehicle)) continue;
            int vehicle = AllocatedVehicle(actor);
            if (!VehiclePassengerHooks.CanShareNumberedVehicle(vehicle)) return false;

            if (Transfers[vehicle] is Transfer pending)
            {
                // A queued boarding can change while the old model is already leaving.
                if (!boarding || FindRider(vehicle) != actor) return false;
                Transfers[vehicle] = pending with { Boarding = actor, BoardingTag = tag };
                return true;
            }

            int other = FindRider(vehicle, actor);
            if (other < 0 || actor > other) return false;
            uint otherVehicle = ReadBattleObject(other + FirstVehicle);
            if (otherVehicle == 0) return false;

            if (!boarding)
            {
                // The original dismount queues the departing car and the walking actor.
                Transfers[vehicle] = new(actor, other, 0);
                return false;
            }

            // Let the old representative drive out before playing the original
            // boarding command for the new one.
            Transfers[vehicle] = new(other, actor, tag);
            PlayMotion(ctx, Funcs.Original.FUN_020A3040, otherVehicle, 0);
            return true;
        }
        return false;
    }

    private static void AdvanceTransfers(RecompContext ctx)
    {
        for (int vehicle = 0; vehicle < Transfers.Length; vehicle++)
        {
            if (Transfers[vehicle] is not Transfer transfer) continue;
            uint leaving = ReadBattleObject(transfer.Leaving + FirstVehicle);
            if (leaving != 0 && Memory.Peek<uint>(leaving + MotionFrames) != 0)
                continue;

            Transfers[vehicle] = null;
            int rider = FindRider(vehicle);
            if (rider < 0) continue;
            uint arriving = ReadBattleObject(rider + FirstVehicle);
            if (arriving == 0) continue;

            if (rider == transfer.Boarding && transfer.BoardingTag != 0)
                PlayMotion(ctx, Funcs.Original.FUN_020987A4, 2, transfer.BoardingTag);
            else
                PlayMotion(ctx, Funcs.Original.FUN_020A2D68, arriving, 0x1E);
            if (Recomp.IsUnwinding) return;
        }
    }

    private static void PlayMotion(RecompContext ctx, RecompFunc func, uint first, uint second)
    {
        if (first == 0) return;
        var registers = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
        uint flags = ctx.CPSR;
        (ctx.R0, ctx.R1, ctx.R2, ctx.R3) = (first, second, 0u, 0u);
        func(ctx);
        if (Recomp.IsUnwinding) return;
        (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14) = registers;
        ctx.WriteCPSR(flags, 8);
    }

    private static void ShareVehiclePose()
    {
        for (int actor = 1; actor < VehicleSlots; actor++)
        {
            int vehicle = HumanVehicle(actor);
            if (!VehiclePassengerHooks.CanShareNumberedVehicle(vehicle) || Transfers[vehicle].HasValue)
                continue;
            int owner = FindRider(vehicle);
            if (owner < 0 || owner == actor) continue;

            uint sourceModel = ReadModel(owner + FirstVehicle);
            uint destination = ReadBattleObject(actor + FirstVehicle);
            if (sourceModel == 0 || destination == 0 || Memory.Peek<uint>(destination + MotionFrames) != 0)
                continue;
            uint destinationModel = Memory.Peek<uint>(destination + BattleModel);
            if (destinationModel == 0) continue;

            // Effects use the shared current pose. Leave the native rest and
            // entry points intact so the vehicle can change lanes on boarding.
            for (uint axis = 0x54; axis <= 0x5C; axis += 4)
                Memory.Poke<uint>(destinationModel + axis) = Memory.Peek<uint>(sourceModel + axis);
        }
    }

    private static uint ReadModel(int slot)
    {
        uint battleObject = ReadBattleObject(slot);
        return battleObject == 0 ? 0 : Memory.Peek<uint>(battleObject + BattleModel);
    }

    private static uint ReadBattleObject(int slot)
    {
        uint pool = Memory.Peek<uint>(0x021A7540);
        if (pool is < 0x02000000 or > 0x023FF000) return 0;
        uint battleObject = pool + (uint)(slot + 1) * 0x120;
        return Memory.Peek<byte>(battleObject + 0x6D) == slot ? battleObject : 0;
    }
}
