using NTRModern.ARM9;
using RecompiledFuncs.ARM9;
using Slots = MetalMax3.Experimental.BattleDebug.BattleSlots;
using Recomp = LibRecomp.ARM9.Recomp;

namespace MetalMax3.Experimental;

internal static partial class BattleCommandBar
{
    private const uint State = Slots.BattleState;
    private const byte Waiting = 0xFE;
    private static int protectActor = -1;
    private readonly record struct Order(int Unit, int Target, int Reduction, int Level);
    private static readonly Order?[] orders = new Order?[4];
    private static bool acting;
    private static uint Unit(int i) => Slots.Entry((uint)i);
    private static uint Id(int i) => Memory.Peek<ushort>(Unit(i)+2);
    private static uint Character(int i) => 0x021A0BCCu + Id(i)*0x70;
    private static int Level(int i) => Id(i) <= 8 ? Memory.Peek<ushort>(Character(i)+0x22) : 1;
    private static int Vehicle(int i) => i == 3 ? VehiclePassengerCombat.DogVehicle() : BattleAttackMemory.GetVehicle((uint)i) ?? -1;
    private static int Body(int i)
    {
        int vehicle = Vehicle(i);
        return vehicle >= 0 ? 4 + vehicle : i;
    }
    private static bool Alive(int i) => Memory.Peek<byte>(Unit(i)+6)!=0 && Memory.Peek<ushort>(Unit(i)+0x48)>0;
    private static bool CanProtect(int source, int target) =>
        source != target && Alive(target) && Body(source) != Body(target);

    private static void OpenTargets()
    {
        for (int i = 0; i < 4; i++)
        {
            if (!CanProtect(Actor, i)) continue;
            protectActor = Actor;
            other = -1;
            return;
        }
    }

    // Same single-ally picker as a recovery item. Run on the guest menu thread,
    // outside the key polling hook, so the game drives cursor movement and cancel.
    private static void SelectProtectedAlly(LibRecomp.RecompContext ctx)
    {
        uint widgets = Memory.Peek<uint>(0x0219E200);
        ctx.R0 = widgets;
        ctx.R1 = 1;
        ctx.R2 = 0x135;
        Funcs.Patches.FUN_0206BF14(ctx);
        Memory.Poke<uint>(widgets + 0x10) = 1; // Hide the unused item description.
        int source = protectActor;
        int slot = Vehicle(source) >= 0 ? source + 4 : source;

        // The selector takes an extra stack argument and an in/out cursor word.
        ctx.R13 -= 8;
        Memory.Poke<uint>(ctx.R13) = Memory.Peek<byte>(Menu + 2);
        ctx.R2 = ctx.R13 + 4;
        Memory.Poke<uint>(ctx.R2) = Memory.Peek<byte>(Unit(slot));
        ctx.R0 = 0x19;
        ctx.R1 = widgets;
        ctx.R3 = Memory.Peek<byte>(State + 8);
        Funcs.Patches.FUN_020971F4(ctx);
        if (Recomp.IsUnwinding) return;
        ctx.R13 += 8;

        int selected = (int)ctx.R0;
        ctx.R0 = 0;
        if (source != protectActor || source != Actor || !Active || selected < 0)
        {
            protectActor = -1;
            other = 2;
            return;
        }

        // Mounted targets return the vehicle battle slot. Invalid allies stay in selection.
        int target = selected >= 4 ? selected - 4 : selected;
        if (selected < 7 && CanProtect(source, target)) CommitGuard(target);
    }

    private static int Chance(int level) => 30 + Math.Clamp(level-1,0,98)*45/98;
    private static int Share(int source,int target) => 40 + Math.Clamp(source-target,0,30)*2;

    private static void CommitGuard(int target)
    {
        int i = Actor;
        orders[i] = new Order(Body(i),target,target < 0 ? Random.Shared.Next(10,26) : 0,Level(i));
        UpdateDefense(i);
        Consume();
        protectActor = -1;
        other = -1;
        Memory.Poke<byte>(Unit(i)+0x2B) = Waiting;
        Memory.Poke<uint>(Menu+0x50) = 0xBE;
    }

    private static void ResetGuards()
    {
        acting = false;
        Array.Clear(orders);
        Array.Clear(defenders);
        protectActor = -1;
    }


    private static void InstallGuards()
    {
        InstallDefenseArt();
        var command = Funcs.Patches.FUN_02088AD0;
        Funcs.Patches.FUN_02088AD0 = ctx =>
        {
            if (!Recomp.HasPendingResume && acting) ResetGuards();
            command(ctx);
            if (Recomp.IsUnwinding) return;
            // The menu finalizer copies the fifth row (escape) over Waiting.
            // Convert only confirmed guard orders to idle before the initiative scan.
            if (Memory.Peek<uint>(State+0x28) == 4 && !acting)
            {
                defenseStartFrame = Program.GameFrame;
                for (int i=0;i<4;i++)
                {
                    if (orders[i] == null) continue;
                    if (Memory.Peek<byte>(Unit(i)+0x2B) is not (Waiting or 4)) { orders[i] = null; UpdateDefense(i); continue; }
                    Memory.Poke<byte>(Unit(i)+0x2B) = 0xFF;
                    acting = true;
                }
            }
        };
        var damage = Funcs.Patches.FUN_0208A268;
        Funcs.Patches.FUN_0208A268 = ctx =>
        {
            int victim = Memory.Peek<int>(State + Slots.VictimSlotOffset);
            if (!acting || !Active || !Slots.IsPartySlot((uint)victim) ||
                !Slots.IsEnemySlot(Memory.Peek<uint>(State + Slots.AttackerSlotOffset)))
            {
                damage(ctx);
                return;
            }

            uint result = ctx.R0;
            int before = Hp(victim);
            int kind = Memory.Peek<int>(State + 0x2C);
            damage(ctx);
            if (Recomp.IsUnwinding || before <= Hp(victim)) return;

            // Use native loss after armor and absorption, including zero-raw attacks.
            int loss = before - Hp(victim);
            int amount = Math.Max(loss, Memory.Peek<int>(State + Slots.DamageOffset));
            int remaining = ResolveHit(victim, kind, amount);
            if (remaining == amount) return;
            Memory.Write16(Unit(victim) + 0x48, (ushort)Math.Max(0, before - remaining));
            Memory.Poke<int>(State + Slots.DamageOffset) = remaining;
            if (result != 0)
                Memory.Poke<ushort>(result + 0x10) = (ushort)Math.Min(remaining, ushort.MaxValue);
        };
    }

    private static int Hp(int slot) => Memory.Read16(Unit(slot) + 0x48);

    private static int ResolveHit(int victim, int kind, int amount)
    {
        int body = victim < 4 ? victim : 4 + (int)Id(victim);
        int reduction = 0;
        int transferred = 0;
        for (int i = 0; i < orders.Length; i++)
        {
            if (orders[i] is not Order order || Body(i) != order.Unit) continue;
            if (order.Target < 0)
            {
                if (order.Unit == body) reduction += order.Reduction;
                continue;
            }
            // One interceptor per physical, fire, ice or laser hit.
            if (transferred > 0 || kind is not (0 or 1 or 2 or 6) ||
                Body(order.Target) != body || order.Unit == body || !Alive(i) ||
                Random.Shared.Next(100) >= Chance(order.Level)) continue;
            int slot = order.Unit >= 4 ? i + 4 : i;
            int available = Hp(slot);
            // Only the original victim has a native death / forced dismount event.
            int share = Share(order.Level, Level(order.Target));
            transferred = (int)Math.Min(Math.Max(0, available - 1), (amount * (long)share + 50) / 100);
            if (transferred > 0)
                Memory.Write16(Unit(slot) + 0x48, (ushort)(available - transferred));
        }
        return (int)(((amount - transferred) * (100L - Math.Min(35, reduction)) + 50) / 100);
    }
}
