using LibRecomp;
using LibRecomp.ARM9;
using NTRModern;
using NTRModern.ARM9;
using RecompiledFuncs.ARM9;

namespace MetalMax3.Experimental;

internal static partial class VehiclePassengerCombat
{
    private const uint Combatants = 0x021A5EE8;
    private const uint Stride = 0xB0;
    private const uint PvpFlagAddr = 0x021A5C9A;
    private const uint OpponentSeatsAddr = 0x0219F808;
    private const int LocalFirstHuman = 0;
    private const int FirstVehicle = 4;
    private const int LocalFirstVehicle = FirstVehicle;
    private const int OpponentFirstHuman = 7;
    private const int OpponentFirstVehicle = 11;
    private const int VehicleSlots = 3;
    private const int Dog = 3;
    private const int OpponentVehicleBaseIndex = 15;
    private const int MaxBattleVehicleIndices = 18;
    private const uint TargetBuffer = 0x021A756C;
    private const int TargetLimit = 19;
    private const uint FirstArmor = Combatants + FirstVehicle * Stride + 0x48;
    private const uint OpponentFirstArmor = Combatants + OpponentFirstVehicle * Stride + 0x48;

    private const uint BattleModel = 0x38;
    private const uint MotionFrames = 0xF0;
    private const uint ManualRideCommand = 0x02088E13;
    private const uint VehicleWeaponAnnouncement = 0x0208F9ED;
    private const uint SiteRecvOpponentVehicleHost = 0x020542AFu;
    private const uint SiteRecvOpponentVehicleGuest = 0x02054367u;
    private const uint SiteEffectModelLookup = 0x020A22B1u;
    private static readonly Transfer?[] Transfers = new Transfer?[MaxBattleVehicleIndices];
    private static readonly sbyte[] s_pvpOpponentOrigSeats = [-1, -1, -1];

    internal static void CaptureOpponentSeats(RecompContext ctx)
    {
        if (Recomp.HasPendingResume ||
            ctx.R14 is not (SiteRecvOpponentVehicleHost or SiteRecvOpponentVehicleGuest) ||
            ctx.R0 is < 0x02000000u or > 0x023FF000u) return;
        for (int i = 0; i < VehicleSlots; i++)
            s_pvpOpponentOrigSeats[i] = Memory.Peek<sbyte>(ctx.R0 + 0x10Eu + (uint)i);
    }
    private static bool s_installed;

    /// <summary>
    /// 本场战斗开始时狗乘坐的车辆槽位（-1 为步行/未乘车）。
    /// 战斗初始化时锁存。人类主动下车时狗留在车里，车辆被摧毁时狗回到步行。
    /// </summary>
    private static int s_dogBattleVehicle = VehicleBattleTargets.OnFoot;
    private static int s_dogHideDepth;
    private const int RideHalf = 14;
    private sealed record DogRide(bool Boarding, uint Car, uint Pet, int Tick);
    private static DogRide? dogRide;
    internal static bool DogMoving => dogRide != null;

    private readonly record struct Transfer(int Leaving, int Boarding, byte BoardingTag);

    public static void ResetTransfers()
    {
        Array.Clear(Transfers);
        dogRide = null;
        s_dogBattleVehicle = VehicleBattleTargets.OnFoot;
        VehiclePassengerHooks.PvpSharedActive = false;
    }

    public static void ResetPvpOpponentSeats()
    {
        Array.Fill(s_pvpOpponentOrigSeats, (sbyte)-1);
        VehiclePassengerHooks.PvpSharedActive = false;
    }

    private static bool IsPvpBattle() => Memory.Peek<sbyte>(PvpFlagAddr) == 1;

    private static bool IsShareableBattleVehicle(int vehicle)
    {
        if (vehicle is >= 0 and < VehiclePassengerHooks.MaxVehicleSlots)
        {
            return VehiclePassengerHooks.Enabled
                ? VehiclePassengerHooks.CanShareNumberedVehicle(vehicle)
                : IsPvpBattle() && VehiclePassengerHooks.IsShareableVehicleSlot(vehicle);
        }
        if (IsPvpBattle() && vehicle is >= OpponentVehicleBaseIndex and < MaxBattleVehicleIndices)
        {
            sbyte orig = s_pvpOpponentOrigSeats[vehicle - OpponentVehicleBaseIndex];
            return VehiclePassengerHooks.IsShareableVehicleSlot(orig);
        }
        return false;
    }

    internal static void DeduplicatePvpOpponentSeats(ReadOnlySpan<sbyte> origSeats, Span<sbyte> assignedSeats)
    {
        int len = Math.Min(VehicleSlots, Math.Min(origSeats.Length, assignedSeats.Length));
        for (int i = 1; i < len; i++)
        {
            if (assignedSeats[i] < OpponentVehicleBaseIndex ||
                !VehiclePassengerHooks.IsShareableVehicleSlot(origSeats[i]))
                continue;
            for (int j = 0; j < i; j++)
            {
                if (assignedSeats[j] >= OpponentVehicleBaseIndex && origSeats[j] == origSeats[i])
                {
                    assignedSeats[i] = assignedSeats[j];
                    break;
                }
            }
        }
    }

    public static void Install(Func<bool> isInBattle)
    {
        if (s_installed) return;
        s_installed = true;

        bool Active() => (VehiclePassengerHooks.Enabled || VehiclePassengerHooks.PvpSharedActive) && isInBattle();

        VehiclePassengerHooks.ResolveArmorAddress = address =>
        {
            if (!isInBattle()) return address;
            if (address is FirstArmor or FirstArmor + Stride or FirstArmor + 2 * Stride)
            {
                Span<short> vehicles = stackalloc short[VehicleSlots];
                for (int i = 0; i < vehicles.Length; i++)
                    vehicles[i] = AllocatedVehicle(LocalFirstVehicle, i);
                int slot = (int)((address - FirstArmor) / Stride);
                return FirstArmor + (uint)VehicleBattleTargets.ResolveVehicleBackingSlot(vehicles, slot) * Stride;
            }
            if (IsPvpBattle() && address is OpponentFirstArmor or OpponentFirstArmor + Stride or OpponentFirstArmor + 2 * Stride)
            {
                Span<short> vehicles = stackalloc short[VehicleSlots];
                for (int i = 0; i < vehicles.Length; i++)
                    vehicles[i] = AllocatedVehicle(OpponentFirstVehicle, i);
                int slot = (int)((address - OpponentFirstArmor) / Stride);
                return OpponentFirstArmor + (uint)VehicleBattleTargets.ResolveVehicleBackingSlot(vehicles, slot) * Stride;
            }
            return address;
        };

        var recvVehicle = Funcs.Original.FUN_02052ABC;
        Funcs.Patches.FUN_02052ABC = ctx =>
        {
            CaptureOpponentSeats(ctx);
            recvVehicle(ctx);
        };

        // 战斗指令轮询（FUN_02088AD0）与行动阶段（FUN_02091420）都会扫描各槽的 +6 活跃位：
        // 前者按活跃槽依次选行动者，后者据此建立本回合行动顺序表（0x021A5D80/0x021A5DC8）
        // 并驱动各行动者。两次调用期间临时把狗的活跃位清零，狗就不会获得指令、不进入
        // 行动顺序、也不会被选为行动者；返回后立刻恢复，状态面板照常显示狗。
        var actionPhase = Funcs.Original.FUN_02091420;
        Funcs.Patches.FUN_02091420 = ctx =>
        {
            bool hidden = HideDogForPhase();
            actionPhase(ctx);
            RestoreDogAfterPhase(hidden);
            if (Active()) TraceActionPhase();
        };

        var commandPhase = Funcs.Original.FUN_02088AD0;
        Funcs.Patches.FUN_02088AD0 = ctx =>
        {
            bool hidden = HideDogForPhase();
            commandPhase(ctx);
            RestoreDogAfterPhase(hidden);
            TraceStage("FUN_02088AD0");
        };

        var battleMessage = Funcs.Original.FUN_02087204;
        Funcs.Patches.FUN_02087204 = ctx =>
        {
            if (Active() && !Recomp.HasPendingResume && ctx.R14 == VehicleWeaponAnnouncement &&
                IsSharedWeaponOutOfAmmo(ctx))
                return;

            battleMessage(ctx);
        };

        var queue = Funcs.Original.FUN_020989B8;
        Funcs.Patches.FUN_020989B8 = ctx =>
        {
            if (Active() && UsesDirectTarget(ctx.R0))
            {
                int targetSide = GetTargetSideForAttack(ctx.R0);
                if (targetSide >= 0)
                {
                    ref byte target = ref Memory.Poke<byte>(ctx.R0 + 7);
                    target = targetSide == 0
                        ? ResolveTargetTag(target, LocalFirstHuman, LocalFirstVehicle, includeDog: !IsPvpBattle())
                        : ResolveTargetTag(target, OpponentFirstHuman, OpponentFirstVehicle, includeDog: false);
                }
            }
            queue(ctx);
        };

        var targets = Funcs.Original.FUN_02098F24;
        Funcs.Patches.FUN_02098F24 = ctx =>
        {
            int targetSide = Active() ? GetTargetSideForAttack(ctx.R0) : -1;
            targets(ctx);
            if (targetSide < 0 || Recomp.IsUnwinding) return;

            Span<byte> distinct = stackalloc byte[TargetLimit];
            int count = 0;
            for (uint i = 0; i < TargetLimit; i++)
            {
                byte tag = Memory.Peek<byte>(TargetBuffer + i);
                if (tag == 0) break;
                tag = targetSide == 0
                    ? ResolveTargetTag(tag, LocalFirstHuman, LocalFirstVehicle, includeDog: !IsPvpBattle())
                    : ResolveTargetTag(tag, OpponentFirstHuman, OpponentFirstVehicle, includeDog: false);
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
                DrawSharedEffects(ctx, drawEffects);
                return;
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
            int humanBase = -1;
            int vehicleBase = -1;
            if (Active() && !Recomp.HasPendingResume && caller is (0x0208753D or 0x02089D7D))
            {
                if (slot >= LocalFirstVehicle && slot < LocalFirstVehicle + VehicleSlots)
                {
                    humanBase = LocalFirstHuman;
                    vehicleBase = LocalFirstVehicle;
                }
                else if (IsPvpBattle() && slot >= OpponentFirstVehicle && slot < OpponentFirstVehicle + VehicleSlots)
                {
                    humanBase = OpponentFirstHuman;
                    vehicleBase = OpponentFirstVehicle;
                }
            }
            int vehicle = humanBase >= 0
                ? HumanVehicle(humanBase, vehicleBase, (int)slot - vehicleBase)
                : VehicleBattleTargets.OnFoot;
            if (vehicle >= 0 && humanBase == LocalFirstHuman && !IsPvpBattle() && vehicle == DogVehicle())
            {
                // 原版强制退车只处理人类。狗已有地面战斗模型，解除隐藏并清掉地图座位。
                s_dogBattleVehicle = VehicleBattleTargets.OnFoot;
                dogRide = null;
                VehicleDogSeat.Reset();
                VehicleDogRowHooks.Trace($"battleEjectDog vehicle={vehicle}");
            }
            forceDismount(ctx);
            if (vehicle < 0 || Recomp.IsUnwinding) return;

            var registers = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
            uint flags = ctx.CPSR;
            for (int actor = 0; actor < VehicleSlots; actor++)
            {
                if ((uint)(actor + vehicleBase) == slot || HumanVehicle(humanBase, vehicleBase, actor) != vehicle)
                    continue;
                ctx.R0 = (uint)(actor + vehicleBase);
                ctx.R1 = message;
                ctx.R14 = caller;
                forceDismount(ctx);
                if (Recomp.IsUnwinding) return;
            }
            (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14) = registers;
            ctx.WriteCPSR(flags, 8);
        };

        // 攻击特效通过战斗对象虚表 +0x0C 取矩阵，发生在烟雾绘制循环之外。
        // 只替换特效读取的矩阵地址，动作、队列及武器归属仍使用原对象。
        var getMatrix = Funcs.Patches.FUN_020A2BE8;
        Funcs.Patches.FUN_020A2BE8 = ctx =>
        {
            uint obj = ctx.R0, caller = ctx.R14;
            getMatrix(ctx);
            if (!Recomp.IsUnwinding && Active())
                ctx.R0 = SharedEffectMatrix(obj, caller, ctx.R0);
        };

        // 0209D83C 先复制基础矩阵，随后两次查询模型虚表 +0x5C。
        // 有炮口矩阵时原版会优先使用它，判空和取值必须指向同一车体。
        var muzzle = Funcs.Patches.FUN_0206E4D0;
        Funcs.Patches.FUN_0206E4D0 = ctx =>
        {
            if (ctx.R14 is 0x0209D859 or 0x0209D865 && Active() && !Recomp.HasPendingResume)
                ctx.R0 = SharedMuzzleModel(ctx.R4, ctx.R0);
            muzzle(ctx);
        };

        var findModel = Funcs.Original.FUN_02098988;
        Funcs.Patches.FUN_02098988 = ctx =>
        {
            byte tag = (byte)ctx.R0;
            uint caller = ctx.R14;
            if (Active() && IsVisualEffectCaller(caller) && ResolveVisualTag(tag) != tag)
            {
                // The effect pass adds smoke for each object it finds here.
                ctx.R0 = 0;
                return;
            }
            findModel(ctx);
            // 防崩溃守卫：FUN_020A229C 在 0x020A22B1 调用 FUN_02098988(FUN_02098910(tag)) 后
            // 从不判空，返回 0 会在 0x020A23D0 解引用 0x00000000 读取 0xE3A02A0C 崩溃。
            if (!Recomp.IsUnwinding && caller == SiteEffectModelLookup && ctx.R0 == 0 && ctx.R4 != 0)
            {
                ctx.R0 = ctx.R4;
                GameLogger.Warn("BATTLE", $"[PvP-Guard] FUN_02098988 returned 0 at 0x020A22B1 (tag={tag}), fallback to r4=0x{ctx.R4:X8}");
            }
        };

        var drawTank = Funcs.Original.FUN_0206E260;
        Funcs.Patches.FUN_0206E260 = ctx =>
        {
            if (Active() && ctx.R14 == 0x02028897 && ctx.R0 != 0)
            {
                if (ShouldSuppressTankDraw(ctx.R0, LocalFirstHuman, LocalFirstVehicle))
                    return;
                if (IsPvpBattle() && ShouldSuppressTankDraw(ctx.R0, OpponentFirstHuman, OpponentFirstVehicle))
                    return;
                if (dogRide is { } move && move.Car == ctx.R0)
                {
                    DrawRideModel(ctx, drawTank);
                    return;
                }
            }
            drawTank(ctx);
        };

        var drawDog = Funcs.Original.FUN_0206ED18;
        Funcs.Patches.FUN_0206ED18 = ctx =>
        {
            if (Active() && ctx.R14 == 0x02028897 && ctx.R0 != 0 && ctx.R0 == ReadModel(Dog))
            {
                if (HideDogModel())
                {
                    if (!IsPvpBattle()) DrawDogOnlyTank(ctx, drawTank);
                    return;
                }
                if (dogRide is { } move && move.Pet == ctx.R0)
                {
                    DrawRideModel(ctx, drawDog);
                    return;
                }
            }
            drawDog(ctx);
        };

        // 战斗初始化（FUN_020888E4 调用 FUN_020882B4 的己方阶段，参数 0,0,0）：
        // 狗在车上时把第 4 个战斗槽保持为「空位」，与未招募狗时的原版状态一致。
        // 战斗指令选择循环（FUN_02088AD0）只扫描 +6 活跃的 0..3 号单位，
        // 所以狗不会获得指令/回合，也不会被敌方选中。
        WrapBattleStage(Active, nameof(Funcs.Original.FUN_02092930), ref Funcs.Patches.FUN_02092930, Funcs.Original.FUN_02092930);
        WrapBattleStage(Active, nameof(Funcs.Original.FUN_020926E4), ref Funcs.Patches.FUN_020926E4, Funcs.Original.FUN_020926E4);

        var setupParty = Funcs.Original.FUN_020882B4;
        Funcs.Patches.FUN_020882B4 = ctx =>
        {
            bool partySetup = ctx.R0 == 0 && ctx.R1 == 0 && ctx.R2 == 0;
            bool oppSetup = IsPvpBattle() && ctx.R0 == 7 && ctx.R1 == 4 && ctx.R2 == 1;
            if (oppSetup && !Recomp.HasPendingResume)
            {
                Span<sbyte> assigned = stackalloc sbyte[VehicleSlots];
                Span<sbyte> before = stackalloc sbyte[VehicleSlots];
                for (int i = 0; i < VehicleSlots; i++)
                    assigned[i] = before[i] = Memory.Peek<sbyte>(OpponentSeatsAddr + (uint)i);
                DeduplicatePvpOpponentSeats(s_pvpOpponentOrigSeats, assigned);
                bool changed = false;
                for (int i = 0; i < VehicleSlots; i++)
                {
                    if (assigned[i] != before[i])
                    {
                        changed = true;
                        Memory.Poke<sbyte>(OpponentSeatsAddr + (uint)i) = assigned[i];
                    }
                }
                if (changed)
                {
                    GameLogger.Info("BATTLE",
                        $"[PvP-MultiRide] deduplicated opponent seats [{before[0]},{before[1]},{before[2]}] -> [{assigned[0]},{assigned[1]},{assigned[2]}] (orig=[{s_pvpOpponentOrigSeats[0]},{s_pvpOpponentOrigSeats[1]},{s_pvpOpponentOrigSeats[2]}])");
                }
            }
            int dogVehicle = partySetup ? DogVehicleAtBattleStart() : VehicleBattleTargets.OnFoot;
            setupParty(ctx);
            if (Recomp.IsUnwinding) return;
            if (partySetup)
            {
                s_dogBattleVehicle = dogVehicle;
                dogRide = null;
                NTRModern.VehicleDogRowHooks.Trace(
                    $"battleSetup dogVehicle={dogVehicle} dogSlotActiveAfterSetup={Memory.Peek<byte>(Entry(Dog) + 6)}");
                RefreshPvpSharedActive();
            }
            else if (oppSetup)
            {
                RefreshPvpSharedActive();
            }
        };
    }

    private static readonly System.Collections.Generic.Dictionary<string, long> s_lastStage = new();

    /// <summary>指令/行动阶段调用期间临时隐藏狗槽活跃位；嵌套调用只在最外层恢复。</summary>
    internal static bool HideDogForPhase()
    {
        if (DogVehicle() < 0 || Memory.Peek<byte>(Entry(Dog) + 6) == 0) return false;
        Memory.Poke<byte>(Entry(Dog) + 6) = 0;
        s_dogHideDepth++;
        return true;
    }

    internal static void RestoreDogAfterPhase(bool hidden)
    {
        if (!hidden || s_dogHideDepth <= 0) return;
        s_dogHideDepth--;
        if (s_dogHideDepth == 0)
            Memory.Poke<byte>(Entry(Dog) + 6) = 1;
    }

    private static string s_lastActionKey = string.Empty;

    private static void TraceActionPhase()
    {
        if (!NTRModern.VehicleDogRowHooks.TraceEnabled) return;
        string order = DumpOrder();
        uint actor = Memory.Peek<uint>(0x021A5CB0u);
        string key = $"{actor}|{order}";
        if (key == s_lastActionKey) return;
        s_lastActionKey = key;
        NTRModern.VehicleDogRowHooks.Trace(
            $"actionPhaseDone dogActive={Memory.Peek<byte>(Entry(Dog) + 6)} order={order} actor={actor} phase={Memory.Peek<byte>(0x021A5C98u + 0x28u)}");
    }

    private static void TraceStage(string name)
    {
        if (!NTRModern.VehicleDogRowHooks.TraceEnabled) return;
        uint phase = Memory.Peek<byte>(0x021A5C98u + 0x28u);
        uint actor = Memory.Peek<uint>(0x021A5CB0u);
        long key = ((long)phase << 32) | actor;
        if (s_lastStage.TryGetValue(name, out long last) && last == key) return;
        s_lastStage[name] = key;
        NTRModern.VehicleDogRowHooks.Trace($"stage{name.Replace("FUN_", "")} phase={phase} actor={actor} order={DumpOrder()}");
    }

    private static void WrapBattleStage(Func<bool> active, string name, ref RecompFunc patch, RecompFunc original)
    {
        var inner = original;
        patch = ctx =>
        {
            inner(ctx);
            if (active()) TraceStage(name);
        };
    }

    private static string DumpOrder()
    {
        var sb = new System.Text.StringBuilder();
        for (uint i = 0; i < 6; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(Memory.Peek<uint>(0x021A5D80u + i * 4));
            sb.Append('/');
            sb.Append(Memory.Peek<uint>(0x021A5DC8u + i * 4));
        }
        return sb.ToString();
    }

    /// <summary>战斗开始时按已提交的人类座位复核狗的座位（PvP 强制返回步行）。</summary>
    private static int DogVehicleAtBattleStart()
    {
        if (IsPvpBattle()) return VehicleBattleTargets.OnFoot;
        if (!NTRModern.VehicleDogRowHooks.PartyHasDog()) return VehicleBattleTargets.OnFoot;
        Span<sbyte> humans = stackalloc sbyte[VehicleSlots];
        for (uint i = 0; i < humans.Length; i++)
            humans[(int)i] = Memory.Peek<sbyte>(NTRModern.VehicleDogRowHooks.CommittedSeats + i);
        return VehicleDogSeat.Validate(VehicleDogSeat.Vehicle, humans);
    }

    private static bool SideHasDuplicateShareableVehicles(int vehicleBase)
    {
        Span<short> v = stackalloc short[VehicleSlots];
        for (int i = 0; i < VehicleSlots; i++)
            v[i] = AllocatedVehicle(vehicleBase, i);
        for (int i = 1; i < VehicleSlots; i++)
        {
            if (!IsShareableBattleVehicle(v[i])) continue;
            for (int j = 0; j < i; j++)
                if (v[j] == v[i]) return true;
        }
        return false;
    }

    private static void RefreshPvpSharedActive()
    {
        bool prev = VehiclePassengerHooks.PvpSharedActive;
        bool active = IsPvpBattle() &&
            (SideHasDuplicateShareableVehicles(LocalFirstVehicle) ||
             SideHasDuplicateShareableVehicles(OpponentFirstVehicle));
        VehiclePassengerHooks.PvpSharedActive = active;
        if (active && !prev)
        {
            GameLogger.Info("BATTLE",
                $"[PvP-MultiRide] active=True local=[{AllocatedVehicle(LocalFirstVehicle, 0)},{AllocatedVehicle(LocalFirstVehicle, 1)},{AllocatedVehicle(LocalFirstVehicle, 2)}] opp=[{AllocatedVehicle(OpponentFirstVehicle, 0)},{AllocatedVehicle(OpponentFirstVehicle, 1)},{AllocatedVehicle(OpponentFirstVehicle, 2)}] oppTags=[{Tag(11)},{Tag(12)},{Tag(13)}]");
        }
    }

    private static uint Entry(int slot) => Combatants + (uint)slot * Stride;
    private static bool Exists(int slot) => Memory.Peek<byte>(Entry(slot) + 6) != 0;
    private static byte Tag(int slot) => Memory.Peek<byte>(Entry(slot));
    private static short AllocatedVehicle(int vehicleBase, int actor) => Exists(actor + vehicleBase)
        ? Memory.Peek<short>(Entry(actor + vehicleBase) + 2)
        : (short)-1;
    private static short AllocatedVehicle(int actor) => AllocatedVehicle(LocalFirstVehicle, actor);
    private static int HumanVehicle(int humanBase, int vehicleBase, int actor) => Memory.Peek<byte>(Entry(humanBase + actor) + 0xC) == 0
        ? -1
        : AllocatedVehicle(vehicleBase, actor);
    private static int HumanVehicle(int actor) => HumanVehicle(LocalFirstHuman, LocalFirstVehicle, actor);

    internal static int DogVehicle() => s_dogBattleVehicle;

    // 第二人进入指令阶段时狗可能在车上。即使随后下车，+6 仍要等轮询结束才恢复。
    // 菜单只认本模块主动隐藏的槽，不能提前改写行动队列使用的活跃位。
    internal static bool CanCommandDog => VehiclePassengerHooks.Enabled && !IsPvpBattle() &&
        !WanMultiplayer.IsActive && !WanNativeBattleDriver.IsInNativeVersusMode &&
        VehicleDogRowHooks.PartyHasDog() && (DogVehicle() >= 0 ||
            (VehicleDogRowHooks.AllowDogVehicle && (Exists(Dog) || s_dogHideDepth > 0) &&
             Memory.Peek<ushort>(Entry(Dog) + 0x48) > 0));

    internal static VehicleBattleTargets.Seat[] BoardingOptions()
    {
        Span<int> driven = stackalloc int[VehicleSlots];
        for (int i = 0; i < VehicleSlots; i++)
            driven[i] = Exists(i) ? HumanVehicle(i) : -1;
        return VehicleBattleTargets.FreeSeats(driven, DogVehicle());
    }

    internal static bool TrySetDogVehicle(int vehicle)
    {
        if (DogMoving || !CanCommandDog) return false;
        if (vehicle == VehicleBattleTargets.OnFoot)
        {
            if (DogVehicle() < 0) return false;
        }
        else if (DogVehicle() >= 0 || !BoardingOptions().Any(v => v.Id == vehicle)) return false;

        int carId = vehicle >= 0 ? vehicle : DogVehicle();
        int rider = FindRider(carId);
        uint pet = ReadModel(Dog);
        uint car = rider < 0 ? 0 : ReadModel(rider + FirstVehicle);
        if (pet != 0)
            dogRide = new(vehicle >= 0, car, pet, car == 0 && vehicle < 0 ? RideHalf : 0);
        s_dogBattleVehicle = vehicle;
        Memory.Poke<sbyte>(VehicleDogSeat.DogSeat) = (sbyte)vehicle;
        VehicleDogRowHooks.Trace($"battleDogRide vehicle={vehicle}");
        return true;
    }

    // 座位立即生效，模型在退场结束后才切换。狗独自留车时没有可驶回的车体。
    internal static bool HideDogModel() => dogRide is { Tick: < RideHalf } move
        ? !move.Boarding : DogVehicle() >= 0;

    // 只按菜单输入轮询推进视觉过渡，绝不等待或写入原版的行动/闪烁状态。
    internal static void AdvanceDogRide()
    {
        if (dogRide is not { } move) return;
        int tick = move.Tick + 1;
        dogRide = tick >= 2 * RideHalf ? null : move with { Tick = tick };
    }

    // 战车和徒步模型都从 +0x30 的 4x3 矩阵取位置。仅在本次绘制期间
    // 平移 X (20.12)，不调用会设置动作回调、音效句柄和计数器的原版乘降函数。
    internal static void DrawRideModel(RecompContext ctx, Action<RecompContext> draw)
    {
        if (dogRide is not { } move) { draw(ctx); return; }
        int distance = Math.Min(move.Tick, 2 * RideHalf - move.Tick);
        int offset = (160 << 12) * distance * distance / (RideHalf * RideHalf);
        uint x = ctx.R0 + 0x54;
        int original = Memory.Peek<int>(x);
        Memory.Poke<int>(x) = original + offset;
        try { draw(ctx); }
        finally { Memory.Poke<int>(x) = original; }
    }

    private static void ReadSide(Span<VehicleBattleTargets.Rider> party, int humanBase, int vehicleBase, bool includeDog)
    {
        for (int i = 0; i < VehicleSlots; i++)
            party[i] = new(Exists(humanBase + i), HumanVehicle(humanBase, vehicleBase, i));
        party[Dog] = includeDog ? new(Exists(Dog), DogVehicle()) : new(false, VehicleBattleTargets.OnFoot);
    }

    internal static bool ShouldSuppressTankDraw(uint model, int humanBase, int vehicleBase)
    {
        for (int actor = 0; actor < VehicleSlots; actor++)
        {
            int vehicle = AllocatedVehicle(vehicleBase, actor);
            if (vehicle < 0 || model != ReadModel(actor + vehicleBase))
                continue;

            bool shared = IsShareableBattleVehicle(vehicle);
            int visible = shared && vehicle < Transfers.Length && Transfers[vehicle] is Transfer transfer
                ? transfer.Leaving
                : FindRider(humanBase, vehicleBase, vehicle);
            // 共乘去重：同一辆车的 3 个战斗槽会各画一份车体。
            // 有代表乘员时只让代表那一份绘制；全员下车且驶出动画结束后
            // 一份都不画，避免超宽布局下屏幕右侧残留 3 辆一样的车。
            // 只对可共乘编号车生效，摩托等单座车保留原版行为。
            if (shared && (visible < 0 || visible != actor))
                return true;
            if (!shared && visible >= 0 && visible != actor)
                return true;
            break;
        }
        return false;
    }

    private static byte ResolveTargetTag(byte tag, int humanBase, int vehicleBase, bool includeDog)
    {
        if (tag == 0) return tag;
        Span<VehicleBattleTargets.Rider> party = stackalloc VehicleBattleTargets.Rider[4];
        ReadSide(party, humanBase, vehicleBase, includeDog);
        for (int actor = 0; actor < party.Length; actor++)
        {
            if (!party[actor].Active || party[actor].VehicleNumber < 0) continue;
            int slot = actor == Dog ? Dog : actor + vehicleBase;
            if (Tag(slot) == tag)
            {
                int owner = VehicleBattleTargets.Resolve(party, actor).Representative;
                // 狗没有对应的第 4 个车槽。7 号槽属于敌方。
                if (owner == Dog)
                {
                    int backing = VehicleSlot(party[actor].VehicleNumber);
                    return backing >= 0 ? Tag(backing) : tag;
                }
                return Tag(vehicleBase + owner);
            }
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
        byte resolved = ResolveVisualTagForSide(tag, LocalFirstHuman, LocalFirstVehicle, includeDog: !IsPvpBattle());
        if (resolved != tag) return resolved;
        return IsPvpBattle()
            ? ResolveVisualTagForSide(tag, OpponentFirstHuman, OpponentFirstVehicle, includeDog: false)
            : tag;
    }

    private static byte ResolveVisualTagForSide(byte tag, int humanBase, int vehicleBase, bool includeDog)
    {
        Span<VehicleBattleTargets.Rider> party = stackalloc VehicleBattleTargets.Rider[4];
        ReadSide(party, humanBase, vehicleBase, includeDog);
        for (int actor = 0; actor < party.Length; actor++)
        {
            if (!party[actor].Active || party[actor].VehicleNumber < 0) continue;
            var target = VehicleBattleTargets.Resolve(party, actor);
            if (target.Representative == actor) continue;

            int visualSlot = actor == Dog ? Dog : humanBase + actor;
            int representativeSlot = target.Representative == Dog ? Dog : humanBase + target.Representative;
            if (Tag(visualSlot) == tag)
                return Tag(representativeSlot);

            if (actor == Dog || target.Representative == Dog) continue;
            int vehicleSlot = actor + vehicleBase;
            int representativeVehicleSlot = target.Representative + vehicleBase;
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

    /// <summary>返回攻击包的目标阵营：0=己方，1=敌方/对手（仅 PvP），-1=不处理。</summary>
    private static int GetTargetSideForAttack(uint packet)
    {
        if (packet is < 0x02000000 or > 0x023FFFE0 || Memory.Peek<byte>(packet) is < 1 or > 3)
            return -1;
        byte source = Memory.Peek<byte>(packet + 6);
        for (int i = 7; i < 17; i++)
            if (Exists(i) && Tag(i) == source) return 0;
        if (IsPvpBattle())
        {
            for (int i = 0; i < 7; i++)
                if (Exists(i) && Tag(i) == source) return 1;
        }
        return -1;
    }

    private static int FindRider(int humanBase, int vehicleBase, int vehicle, int except = -1)
    {
        for (int actor = 0; actor < VehicleSlots; actor++)
            if (actor != except && Exists(humanBase + actor) && HumanVehicle(humanBase, vehicleBase, actor) == vehicle)
                return actor;
        return -1;
    }

    private static int FindRider(int vehicle, int except = -1) => FindRider(LocalFirstHuman, LocalFirstVehicle, vehicle, except);

    /// <summary>战斗中某辆车当前的乘员数：三名人类（排除即将上车者）+ 狗占一席。</summary>
    private static int BattleVehicleOccupants(int vehicle, int boardingActor)
    {
        int count = 0;
        for (int actor = 0; actor < VehicleSlots; actor++)
            if (actor != boardingActor && Exists(actor) && HumanVehicle(actor) == vehicle)
                count++;
        if (VehicleDogRowHooks.AllowDogVehicle && DogVehicle() == vehicle) count++;
        return count;
    }

    private static bool IsSharedWeaponOutOfAmmo(RecompContext ctx)
    {
        // FUN_0208F244 此时已解析战车和装备槽，但还未提示「发射」。
        // 只抑制提示，随后原版仍会检查弹药并处理缺弹、武器损坏和行动结束。
        if (ctx.R6 >= VehicleSlots || !VehiclePassengerHooks.CanShareNumberedVehicle((int)ctx.R7) ||
            FindRider((int)ctx.R7, (int)ctx.R6) < 0)
            return false;

        uint vehicleOffset = ctx.R7 * 0x256u;
        uint weaponSlot = Memory.Peek<uint>(ctx.R13 + 0x44);
        uint weapon = 0x021A1BA0u + vehicleOffset + weaponSlot * 0x14u;
        if (Memory.Peek<byte>(weapon + 6) >= 100)
            return false;

        ushort shell = Memory.Peek<ushort>(Combatants + ctx.R4 + 0x30);
        if (shell == 0)
            return Memory.Peek<byte>(weapon + 8) == 0 && Memory.Peek<ushort>(weapon + 0xE) != 0;

        // 特殊炮弹表有 13 组「弹种、数量」，用完最后一发时原版会清除弹种。
        uint shells = 0x021A1DBCu + vehicleOffset;
        for (uint i = 0; i < 13; i++)
        {
            uint entry = shells + i * 2;
            if (Memory.Peek<byte>(entry) == shell)
                return Memory.Peek<byte>(entry + 1) == 0;
        }
        return true;
    }

    private static bool TryTransferVehicle(RecompContext ctx)
    {
        bool boarding = ctx.R0 == 2;
        if (!boarding && ctx.R0 != 4) return false;

        byte tag = (byte)ctx.R1;
        if (TryTransferVehicleForSide(ctx, boarding, tag, LocalFirstHuman, LocalFirstVehicle))
            return true;
        if (IsPvpBattle() && TryTransferVehicleForSide(ctx, boarding, tag, OpponentFirstHuman, OpponentFirstVehicle))
            return true;
        return false;
    }

    private static bool TryTransferVehicleForSide(RecompContext ctx, bool boarding, byte tag, int humanBase, int vehicleBase)
    {
        for (int actor = 0; actor < VehicleSlots; actor++)
        {
            if (tag != Tag(boarding ? humanBase + actor : actor + vehicleBase)) continue;
            int vehicle = AllocatedVehicle(vehicleBase, actor);
            if (!IsShareableBattleVehicle(vehicle) || vehicle >= Transfers.Length) return false;

            // 战斗换乘入口：仅本地启用共乘时检查座位上限（PvP 不弹窗不拦截对手同步）。
            if (boarding && humanBase == LocalFirstHuman && !IsPvpBattle() &&
                !VehiclePassengerHooks.CanAddPassenger(vehicle, BattleVehicleOccupants(vehicle, actor)))
            {
                try
                {
                    UiBridge.mm3_ui_show_toast("warning", "战车换乘", "该车座位已满，无法再上人！", 3000);
                }
                catch
                {
                    // 无界面模式静默忽略，仍然阻止换乘。
                }
                return true;
            }

            if (Transfers[vehicle] is Transfer pending)
            {
                // A queued boarding can change while the old model is already leaving.
                if (!boarding || FindRider(humanBase, vehicleBase, vehicle) != actor) return false;
                Transfers[vehicle] = pending with { Boarding = actor, BoardingTag = tag };
                return true;
            }

            int other = FindRider(humanBase, vehicleBase, vehicle, actor);
            if (other < 0 || actor > other) return false;
            uint otherVehicle = ReadBattleObject(other + vehicleBase);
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
            bool isOpponent = vehicle >= OpponentVehicleBaseIndex;
            if (isOpponent && !IsPvpBattle()) { Transfers[vehicle] = null; continue; }
            int humanBase = isOpponent ? OpponentFirstHuman : LocalFirstHuman;
            int vehicleBase = isOpponent ? OpponentFirstVehicle : LocalFirstVehicle;

            uint leaving = ReadBattleObject(transfer.Leaving + vehicleBase);
            if (leaving != 0 && Memory.Peek<uint>(leaving + MotionFrames) != 0)
                continue;

            Transfers[vehicle] = null;
            int rider = FindRider(humanBase, vehicleBase, vehicle);
            if (rider < 0) continue;
            uint arriving = ReadBattleObject(rider + vehicleBase);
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

    internal static uint SharedMuzzleModel(uint obj, uint model)
    {
        uint visible = SharedEffectModel(obj);
        return visible != 0 && Memory.Peek<uint>(obj + BattleModel) == model ? visible : model;
    }

    internal static uint SharedEffectMatrix(uint obj, uint caller, uint matrix)
    {
        // 中文版：招式起点及弹道构造、命中特效、武器特效读取区。
        if (caller is not (>= 0x0209CD23 and <= 0x020A0A27 or
                           >= 0x020A1639 and <= 0x020A2745 or
                           >= 0x020C4D59 and <= 0x020C9135)) return matrix;
        uint visible = SharedEffectModel(obj);
        // FUN_020C4174 的常规模型返回 +0x30。保留特殊骨骼和空模型的原版结果。
        if (visible == 0 || matrix != Memory.Peek<uint>(obj + BattleModel) + 0x30) return matrix;
        return visible + 0x30;
    }

    private static uint SharedEffectModel(uint obj)
    {
        uint pool = Memory.Peek<uint>(0x021A7540);
        if (pool is < 0x02000000 or > 0x023FE000 || obj < pool ||
            obj - pool >= 19 * 0x120 || (obj - pool) % 0x120 != 0 || Memory.Peek<uint>(obj + BattleModel) == 0) return 0;
        int slot = Memory.Peek<byte>(obj + 0x6D);
        bool opponent = slot >= OpponentFirstHuman;
        if (opponent && !IsPvpBattle()) return 0;
        int humans = opponent ? OpponentFirstHuman : LocalFirstHuman;
        int tanks = opponent ? OpponentFirstVehicle : LocalFirstVehicle;
        int actor = slot >= tanks ? slot - tanks : slot - humans;
        if ((uint)actor >= VehicleSlots || !Exists(humans + actor)) return 0;
        int vehicle = HumanVehicle(humans, tanks, actor);
        if (!IsShareableBattleVehicle(vehicle) || vehicle >= Transfers.Length || Transfers[vehicle].HasValue)
            return 0;
        int owner = FindRider(humans, tanks, vehicle);
        return owner < 0 || owner == actor ? 0 : ReadModel(tanks + owner);
    }

    private readonly record struct SavedPosition(uint Model, int X, int Y, int Z);

    internal static void DrawSharedEffects(RecompContext ctx, Action<RecompContext> draw)
    {
        Span<SavedPosition> saved = stackalloc SavedPosition[VehicleSlots * 2];
        int count = 0;
        try
        {
            ShareVehiclePoseForSide(LocalFirstHuman, LocalFirstVehicle, saved, ref count);
            if (IsPvpBattle())
                ShareVehiclePoseForSide(OpponentFirstHuman, OpponentFirstVehicle, saved, ref count);
            draw(ctx);
        }
        finally
        {
            while (count > 0)
            {
                var p = saved[--count];
                Memory.Poke<int>(p.Model + 0x54) = p.X;
                Memory.Poke<int>(p.Model + 0x58) = p.Y;
                Memory.Poke<int>(p.Model + 0x5C) = p.Z;
            }
        }
    }

    private static void ShareVehiclePoseForSide(int humanBase, int vehicleBase, Span<SavedPosition> saved, ref int count)
    {
        for (int actor = 1; actor < VehicleSlots; actor++)
        {
            int vehicle = HumanVehicle(humanBase, vehicleBase, actor);
            if (!IsShareableBattleVehicle(vehicle) || vehicle >= Transfers.Length || Transfers[vehicle].HasValue)
                continue;
            int owner = FindRider(humanBase, vehicleBase, vehicle);
            if (owner < 0 || owner == actor) continue;

            uint sourceModel = ReadModel(owner + vehicleBase);
            uint destination = ReadBattleObject(actor + vehicleBase);
            if (sourceModel == 0 || destination == 0 || Memory.Peek<uint>(destination + MotionFrames) != 0)
                continue;
            uint destinationModel = Memory.Peek<uint>(destination + BattleModel);
            if (destinationModel == 0 || destinationModel == sourceModel) continue;
            saved[count++] = new(destinationModel, Memory.Peek<int>(destinationModel + 0x54),
                Memory.Peek<int>(destinationModel + 0x58), Memory.Peek<int>(destinationModel + 0x5C));

            // Effects use the shared current pose. Leave the native rest and
            // entry points intact so the vehicle can change lanes on boarding.
            for (uint axis = 0x54; axis <= 0x5C; axis += 4)
                Memory.Poke<uint>(destinationModel + axis) = Memory.Peek<uint>(sourceModel + axis);
        }
    }

    internal static uint ReadModel(int slot)
    {
        uint battleObject = ReadBattleObject(slot);
        return battleObject == 0 ? 0 : Memory.Peek<uint>(battleObject + BattleModel);
    }

    private static uint ReadBattleObject(int slot)
    {
        uint pool = Memory.Peek<uint>(0x021A7540);
        if (pool is < 0x02000000 or > 0x023FF000) return 0;
        byte tag = Tag(slot);
        if (tag < 19)
        {
            uint byTag = pool + (uint)tag * 0x120u;
            if (Memory.Peek<byte>(byTag + 0x6D) == slot)
                return byTag;
        }
        if (slot + 1 < 19)
        {
            uint bySlot = pool + (uint)(slot + 1) * 0x120u;
            if (Memory.Peek<byte>(bySlot + 0x6D) == slot)
                return bySlot;
        }
        for (uint i = 0; i < 19; i++)
        {
            uint candidate = pool + i * 0x120u;
            if ((Memory.Peek<uint>(candidate + 0x68) & 1u) != 0 &&
                Memory.Peek<byte>(candidate + 0x6D) == slot)
                return candidate;
        }
        return 0;
    }
}
