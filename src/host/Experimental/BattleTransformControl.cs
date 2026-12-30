using LibRecomp.ARM9;
using RecompiledFuncs.ARM9;
using Memory = NTRModern.ARM9.Memory;

namespace MetalMax3.Experimental;

internal static class BattleTransformControl
{
    private const uint Combatants = 0x021A5EE8u;
    private const uint Stride = 0xB0u;
    private const uint Characters = 0x021A0BCCu;
    private const uint Party = 0x0219F7F4u;
    private const uint Seats = 0x0219F7FCu;
    private const uint PendingSeats = 0x021A4830u;
    private const uint QueuedAnimationOffset = 0x30u;
    private const uint QueuedActionOffset = 0x34u;
    private const uint NativeReleaseAction = 0x020ED468u;
    private const uint NativeTransformAttackPercent = 0x020ECDC4u;
    private const uint TransformAttackPercent = Combatants + 0x22u;
    private const uint TransformTurnsRemaining = Combatants + 0x28u;
    private const ushort TransformActionId = 501;
    private const ushort AutomaticReleaseActionId = 502;
    private const uint RoundCounter = 0x021A5CF8u;
    private const uint CommandActor = 0x021A5CB0u;
    private const uint SkillCursor = 0x021A4820u;
    private const uint Status = Combatants + 8;
    private const uint LostControl = 0x40000000u;
    private const uint Weapons = Characters + 0x2Au;
    private const byte FormSkillUses = 99;
    private const byte ManualReleaseSkill = 1;
    private static readonly byte[] ReleaseName = [0xE3, 0x89, 0x64, 0x96, 0x1C, 0x4F, 0xCE, 0x53, 0, 0];
    private static readonly BattleSkill[] FormSkills =
    [
        new(0x44, FormSkillUses), // 裂钢爪
        new(0x45, FormSkillUses), // AT斩击
        new(0x46, FormSkillUses), // 猎人杀手
        new(0x47, FormSkillUses), // 咆哮
        new(ManualReleaseSkill, 1), // 解除变身
    ];
    // new(0x48, FormSkillUses), // 忍耐

    private static byte[]? s_weapons;
    private static byte[]? s_skills;
    private static uint s_nameAddress;
    private static byte[]? s_originalName;
    private static bool s_installed;
    private static uint? s_lastFormSkill;
    private static uint? s_bonusCheckedRound;
    private static uint? s_bonusGrantedRound;
    private static uint? s_bonusInitiativeIndex;
    private static string s_lastRoarDiagnostic = "";
    private static string s_lastBonusEntryDiagnostic = "";

    private const uint Battle = BattleDebug.BattleSlots.BattleState;
    private const uint BattlePhase = Battle + 0x28;
    private const uint BattleStep = 0x021A5D18u;
    private const uint MenuActor = BattleStep + 0x14;
    private const uint ActionStage = BattleStep + 0x18;
    private const uint Initiative = 0x021A5D80u;
    private const uint InitiativeTiming = 0x021A5DC8u;
    private const uint InitiativeIndex = Battle + 0x44;
    private const uint ActionDelay = Battle + 0x40;
    private const uint ActionClock = Battle + 0x6C;
    private const uint CommandSelection = Combatants + 0x2B;
    private const uint ActionLockMask = 0x500001FBu;

    public static bool Enabled { get; set; }
    public static bool AutoRelease { get; set; }
    public static int ReleaseHpPercent { get; set; }
    public static int RoarArmorPercent { get; set; }
    public static int RoarExtraActionPercent { get; set; }
    public static int SteelClawDamagePercent { get; set; } = 100;
    public static int AtSlashDamagePercent { get; set; } = 100;
    public static int HunterKillerDamagePercent { get; set; } = 100;

    public static void Install()
    {
        if (s_installed) return;
        s_installed = true;

        NTRModern.BattleTransformHooks.IsControlledSlot = IsControlledSlot;
        NTRModern.BattleTransformHooks.AllowAutomaticRelease = () => AutoRelease;
        NTRModern.BattleTransformHooks.KeepTransformAttackBonus = (actor, modifier) =>
            actor == Combatants && modifier == 0 && !AutoRelease && IsControlledSlot(0) &&
            Memory.Peek<ushort>(TransformAttackPercent) == Memory.Peek<ushort>(NativeTransformAttackPercent);
        NTRModern.BattleTransformHooks.BlocksBoardingSubmit = BlocksBoardingSubmit;
        NTRModern.BattleTransformHooks.BoardingWarningId = NTRModern.NativeMessage.Register(1,
        [
            // 变身中 / 没有可以搭乘的战车！
            0x4F1C, 0x53CE, 0x5121, 0x000A,
            0x5766, 0x4F4D, 0x5055, 0x5028, 0x6636, 0x4E62, 0x4F38, 0x4E43, 0x4E95, 0x4FD0,
            0x0024, 0x0057, 0x0057, // $WW: wait for input.
        ]);
        NTRModern.BattleTransformHooks.RestoreSnapshotLoadout = RestoreSnapshotLoadout;
        NTRModern.BattleTransformHooks.ResetLoadout = ResetLoadout;
        NTRModern.BattleTransformHooks.CaptureBonusCommand = () => s_bonusInitiativeIndex;
        NTRModern.BattleTransformHooks.RestoreBonusCommand = RestoreBonusCommand;

        NTRModern.BattleTransformHooks.ManualReleaseHpPercent = () => ReleaseHpPercent;
        NTRModern.BattleTransformHooks.WantsManualRelease = IsManualReleaseSlot;

        NTRModern.BattleTransformHooks.ResistsActionLock = ResistsActionLock;
        var dispatch = Funcs.Patches.FUN_0208BCA8;
        Funcs.Patches.FUN_0208BCA8 = ctx =>
        {
            bool refreshesRoar = !Recomp.IsUnwinding && !Recomp.HasPendingResume &&
                IsControlledSlot(0) && Memory.Peek<ushort>(ctx.R0 + 12) == 540 &&
                Memory.Peek<byte>(ctx.R0 + 6) == Memory.Peek<byte>(Combatants + 6) &&
                Memory.Peek<byte>(ctx.R0 + 7) == Memory.Peek<byte>(Combatants + 6) &&
                s_bonusGrantedRound != Memory.Peek<uint>(RoundCounter);
            if (refreshesRoar)
            {
                GameLogger.Info("TRANSFORM",
                    $"roar effect before: round={Memory.Peek<uint>(RoundCounter)} counter={Memory.Peek<byte>(Combatants + 0x1E)} " +
                    $"checked={s_bonusCheckedRound?.ToString() ?? "none"} granted={s_bonusGrantedRound?.ToString() ?? "none"}");
                s_bonusCheckedRound = null;
            }
            dispatch(ctx);
            if (refreshesRoar)
            {
                GameLogger.Info("TRANSFORM",
                    $"roar effect after: round={Memory.Peek<uint>(RoundCounter)} counter={Memory.Peek<byte>(Combatants + 0x1E)} " +
                    $"checked={s_bonusCheckedRound?.ToString() ?? "none"} granted={s_bonusGrantedRound?.ToString() ?? "none"}");
            }
        };

        var applyDamage = Funcs.Patches.FUN_0208A268;
        Funcs.Patches.FUN_0208A268 = ctx =>
        {
            if (!Recomp.IsUnwinding && !Recomp.HasPendingResume &&
                IsControlledSlot(Memory.Peek<uint>(BattleDebug.BattleSlots.BattleState + BattleDebug.BattleSlots.AttackerSlotOffset)))
            {
                int percent = Memory.Peek<ushort>(ctx.R0 + 12) switch
                {
                    537 => SteelClawDamagePercent,
                    538 => AtSlashDamagePercent,
                    539 => HunterKillerDamagePercent,
                    _ => 100,
                };
                ref int raw = ref Memory.Poke<int>(BattleDebug.BattleSlots.BattleState + BattleDebug.BattleSlots.DamageOffset);
                if (raw > 0 && percent != 100)
                    raw = (int)Math.Clamp((long)raw * percent / 100, 1, int.MaxValue);
            }
            applyDamage(ctx);
        };

        var actionPhase = Funcs.Patches.FUN_02091420;
        Funcs.Patches.FUN_02091420 = ctx =>
        {
            if (!Recomp.IsUnwinding && !Recomp.HasPendingResume && BeginBonusCommand())
                return;
            actionPhase(ctx);
        };

        var commandPhase = Funcs.Patches.FUN_02088AD0;
        Funcs.Patches.FUN_02088AD0 = ctx =>
        {
            if (!Recomp.IsUnwinding && !Recomp.HasPendingResume &&
                s_bonusInitiativeIndex.HasValue && !IsControlledSlot(0))
            {
                s_bonusInitiativeIndex = null;
                Memory.Poke<uint>(BattlePhase) = 4;
                Memory.Poke<uint>(BattleStep) = 1;
                return;
            }
            commandPhase(ctx);
            if (!Recomp.IsUnwinding && !Recomp.HasPendingResume && s_bonusInitiativeIndex is uint index)
                FinishBonusCommand(index);
        };

        var queueAction = Funcs.Patches.FUN_02089334;
        Funcs.Patches.FUN_02089334 = ctx =>
        {
            uint slot = ctx.R0;
            if (!Recomp.IsUnwinding && !Recomp.HasPendingResume && IsManualReleaseSlot(slot))
            {
                uint actor = Combatants + slot * Stride;
                if (Memory.Peek<ushort>(actor + QueuedActionOffset) == TransformActionId &&
                    Memory.Peek<ushort>(NativeReleaseAction) == AutomaticReleaseActionId)
                {
                    // Use the same visual script the game queues for automatic reversion.
                    Memory.Poke<ushort>(actor + QueuedAnimationOffset) =
                        Memory.Peek<ushort>(NativeReleaseAction + 4u);
                }
            }
            queueAction(ctx);
        };

        var consumeSkill = Funcs.Patches.FUN_0208F028;
        Funcs.Patches.FUN_0208F028 = ctx =>
        {
            if (!Recomp.IsUnwinding && !Recomp.HasPendingResume && ctx.R1 == 0 && IsControlledSlot(0))
            {
                for (int i = 0; i < FormSkills.Length - 1; i++)
                {
                    if (ctx.R0 != FormSkills[i].Id) continue;
                    s_lastFormSkill = (uint)i;
                    break;
                }
            }
            consumeSkill(ctx);
        };

        var skillName = Funcs.Patches.FUN_020805F4;
        Funcs.Patches.FUN_020805F4 = ctx =>
        {
            bool isTransform = ctx.R0 == 0x020E6D56u;
            skillName(ctx);
            if (isTransform && !Recomp.IsUnwinding && !Recomp.HasPendingResume)
                RenameReleaseSkill(ctx.R0);
        };

        var text = Funcs.Patches.FUN_0206DA3C;
        Funcs.Patches.FUN_0206DA3C = ctx =>
        {
            bool isTransform = ctx.R0 == 0x0219EE34u && ctx.R1 == 0xAu;
            text(ctx);
            if (isTransform && !Recomp.IsUnwinding && !Recomp.HasPendingResume)
                RenameReleaseSkill(ctx.R0);
        };

        var clearForm = Funcs.Patches.FUN_02087654;
        Funcs.Patches.FUN_02087654 = ctx =>
        {
            bool restore = IsControlledSlot(Memory.Peek<uint>(0x021A5CFCu));
            clearForm(ctx);
            if (restore && !IsTransformed()) RestoreLoadout();
        };

        var drawSkillMenu = Funcs.Patches.FUN_0206A638;
        Funcs.Patches.FUN_0206A638 = ctx =>
        {
            if (ctx.R14 == 0x02084E93u && !Recomp.HasPendingResume &&
                IsControlledSlot(Memory.Peek<uint>(CommandActor)))
                Memory.Poke<uint>(SkillCursor) = s_lastFormSkill ?? 0;
            drawSkillMenu(ctx);
        };

        var getSkillUses = Funcs.Patches.FUN_02076AA4;
        Funcs.Patches.FUN_02076AA4 = ctx =>
        {
            bool formSkill = ctx.R0 == 0 && ctx.R1 < FormSkills.Length && IsControlledSlot(0) &&
                BattleSkillSlots.Get(0, (int)ctx.R1).Id == FormSkills[ctx.R1].Id;
            uint skillSlot = ctx.R1;
            getSkillUses(ctx);
            if (formSkill && !Recomp.IsUnwinding && !Recomp.HasPendingResume)
                ctx.R0 = FormSkills[skillSlot].Uses;
        };
    }

    public static void Update()
    {
        if (s_bonusInitiativeIndex.HasValue && Memory.Peek<uint>(BattlePhase) != 3)
            s_bonusInitiativeIndex = null;

        if (!Enabled || !IsTransformed())
        {
            if (!Enabled && s_weapons != null && IsTransformed())
                Memory.Poke<uint>(Status) |= LostControl;
            RestoreLoadout();
            return;
        }

        s_weapons ??= ReadBytes(Weapons, 6);
        if (s_skills == null)
        {
            s_skills = BattleSkillSlots.Capture(0);
            BattleSkillSlots.Replace(0, FormSkills);
        }

        // Older snapshots can retain Blade Tooth form after the native timer cleared its attack bonus.
        if (!AutoRelease && Memory.Peek<byte>(TransformTurnsRemaining) == 0 &&
            Memory.Peek<ushort>(TransformAttackPercent) == 0)
            Memory.Poke<ushort>(TransformAttackPercent) = Memory.Peek<ushort>(NativeTransformAttackPercent);

        Memory.Poke<uint>(Status) &= ~LostControl;
        for (uint i = 0; i < 6; i++) Memory.Poke<byte>(Weapons + i) = 0;

        if (ArmorActive())
        {
            uint round = Memory.Peek<uint>(RoundCounter);
            uint index = Memory.Peek<uint>(InitiativeIndex);
            string diagnostic =
                $"round={round} counter={Memory.Peek<byte>(Combatants + 0x1E)} pct={RoarExtraActionPercent} " +
                $"controlled={IsControlledSlot(0)} step={Memory.Peek<uint>(BattleStep)} " +
                $"stage={Memory.Peek<uint>(ActionStage)} phase={Memory.Peek<uint>(BattlePhase)} " +
                $"index={index} checked={s_bonusCheckedRound?.ToString() ?? "none"} " +
                $"granted={s_bonusGrantedRound?.ToString() ?? "none"} " +
                $"initiative={(index < 17 ? Memory.Peek<uint>(Initiative + index * 4).ToString("X8") : "oob")}";
            if (diagnostic != s_lastRoarDiagnostic)
            {
                s_lastRoarDiagnostic = diagnostic;
                GameLogger.Info("TRANSFORM", $"roar state: {diagnostic}");
            }
        }
        else
        {
            s_lastRoarDiagnostic = "";
        }
    }

    private static bool IsTransformed() =>
        Memory.Peek<byte>(Combatants + 6) != 0 &&
        Memory.Peek<short>(Combatants + 2) == 0 &&
        Memory.Peek<byte>(Combatants + 0xAE) != 0 &&
        Memory.Peek<byte>(Characters + 0x0D) == 7;

    private static bool IsControlledSlot(uint slot) =>
        Enabled && slot == 0 && IsTransformed();

    private static bool ArmorActive() =>
        Memory.Peek<byte>(Combatants + 0x1E) is >= 1 and <= 5;

    private static bool BeginBonusCommand()
    {
        if (ArmorActive())
        {
            uint diagnosticRound = Memory.Peek<uint>(RoundCounter);
            uint diagnosticIndex = Memory.Peek<uint>(InitiativeIndex);
            string diagnostic =
                $"bonus entry: round={diagnosticRound} pct={RoarExtraActionPercent} step={Memory.Peek<uint>(BattleStep)} " +
                $"stage={Memory.Peek<uint>(ActionStage)} controlled={IsControlledSlot(0)} index={diagnosticIndex} " +
                $"checked={s_bonusCheckedRound?.ToString() ?? "none"} granted={s_bonusGrantedRound?.ToString() ?? "none"} " +
                $"initiative={(diagnosticIndex < 17 ? Memory.Peek<uint>(Initiative + diagnosticIndex * 4).ToString("X8") : "oob")}";
            if (diagnostic != s_lastBonusEntryDiagnostic)
            {
                s_lastBonusEntryDiagnostic = diagnostic;
                GameLogger.Info("TRANSFORM", diagnostic);
            }
        }
        if (RoarExtraActionPercent <= 0 || Memory.Peek<uint>(BattleStep) != 1 ||
            Memory.Peek<uint>(ActionStage) != 0 || !IsControlledSlot(0))
            return false;

        uint round = Memory.Peek<uint>(RoundCounter);
        uint index = Memory.Peek<uint>(InitiativeIndex);
        if (ArmorActive() && s_bonusCheckedRound != round && index < 17)
        {
            GameLogger.Info("TRANSFORM",
                $"bonus check: round={round} pct={RoarExtraActionPercent} index={index} " +
                $"checked={s_bonusCheckedRound?.ToString() ?? "none"} granted={s_bonusGrantedRound?.ToString() ?? "none"} " +
                $"initiative=0x{Memory.Peek<uint>(Initiative + index * 4):X8}");
        }
        if (!ArmorActive() || s_bonusCheckedRound == round || index is 0 or >= 17 ||
            Memory.Peek<uint>(Initiative + index * 4) != uint.MaxValue)
            return false;

        s_bonusCheckedRound = round;
        if (Memory.Peek<ushort>(Combatants + 0x48) == 0 ||
            (Memory.Peek<uint>(Status) & ActionLockMask) != 0 || !HasLivingEnemy() ||
            (RoarExtraActionPercent < 100 && Random.Shared.Next(100) >= RoarExtraActionPercent))
            return false;

        s_bonusInitiativeIndex = index;
        s_bonusGrantedRound = round;
        // Let the normal command dispatcher open just the hero’s menu in the current round.
        Memory.Poke<uint>(CommandActor) = uint.MaxValue;
        Memory.Poke<uint>(MenuActor) = uint.MaxValue;
        Memory.Poke<sbyte>(CommandSelection) = -1;
        Memory.Poke<uint>(BattlePhase) = 3;
        return true;
    }

    private static bool HasLivingEnemy()
    {
        for (uint slot = BattleDebug.BattleSlots.FirstEnemySlot; slot <= BattleDebug.BattleSlots.LastEnemySlot; slot++)
        {
            uint enemy = BattleDebug.BattleSlots.Entry(slot);
            if (Memory.Peek<byte>(enemy + BattleDebug.BattleSlots.ActiveFlagOffset) != 0 &&
                Memory.Peek<ushort>(enemy + BattleDebug.BattleSlots.CurrentHpOffset) != 0)
                return true;
        }
        return false;
    }

    private static void RestoreBonusCommand(uint? index)
    {
        s_bonusInitiativeIndex = index is < 17 && Memory.Peek<uint>(BattlePhase) == 3
            ? index : null;
        if (s_bonusInitiativeIndex.HasValue)
        {
            s_bonusCheckedRound = Memory.Peek<uint>(RoundCounter);
            s_bonusGrantedRound = s_bonusCheckedRound;
        }
    }

    private static void FinishBonusCommand(uint index)
    {
        uint phase = Memory.Peek<uint>(BattlePhase);
        if (phase != 3)
        {
            s_bonusInitiativeIndex = null;
            return;
        }
        uint actor = Memory.Peek<uint>(CommandActor);
        bool selected = Memory.Peek<uint>(BattleStep) == 2;
        bool cancelled = actor == 0 && Memory.Peek<uint>(MenuActor) == 0 &&
            Memory.Peek<sbyte>(CommandSelection) == -1;
        if (!selected && !cancelled && actor is 0 or uint.MaxValue)
            return;

        s_bonusInitiativeIndex = null;
        Memory.Poke<uint>(BattlePhase) = 4;
        Memory.Poke<uint>(BattleStep) = 1;
        if (!selected || actor != 0 || !IsControlledSlot(0))
            return;

        Memory.Poke<uint>(Initiative + index * 4) = 0;
        // Move the terminator past the hero so the native iterator executes one more entry.
        Memory.Poke<uint>(Initiative + (index + 1) * 4) = uint.MaxValue;
        Memory.Poke<uint>(InitiativeTiming + index * 4) = 0;
        Memory.Poke<uint>(ActionDelay) = 0;
        Memory.Poke<uint>(ActionClock) = 0;
    }

    private static bool ResistsActionLock(uint target, uint kind)
    {
        // 防御与变身共用原版异常附加判定，防御免疫不受变身开关或行动限制类型影响。
#if !ANDROID
        if (BattleCommandBar.BlocksEnemyStatus(target)) return true;
#endif
        // Paralysis, sleep, coma, temporary restraint, charm, and confusion.
        if (kind is not (2 or 3 or 4 or 5 or 6 or 9) || !IsControlledSlot(target) ||
            !ArmorActive())
            return false;
        return RoarArmorPercent >= 100 ||
            (RoarArmorPercent > 0 && Random.Shared.Next(100) < RoarArmorPercent);
    }

    private static bool IsManualReleaseSlot(uint slot) =>
        IsControlledSlot(slot) && BattleSkillSlots.Get(0, FormSkills.Length - 1).Id == ManualReleaseSkill;

    private static bool BlocksBoardingSubmit()
    {
        if (!IsControlledSlot(0)) return false;
        for (uint i = 0; i < 4; i++)
        {
            if (Memory.Peek<byte>(Party + i) != 0) continue;
            sbyte pending = Memory.Peek<sbyte>(PendingSeats + i);
            return pending >= 0 && pending != Memory.Peek<sbyte>(Seats + i);
        }
        return false;
    }

    private static void RenameReleaseSkill(uint address)
    {
        if (!IsControlledSlot(0) || address < 0x02000000u || address > 0x023FFFF6u) return;
        // These two code units render as 变身 in the Chinese ROM font.
        if (Memory.Peek<uint>(address) != 0x53CE4F1Cu || Memory.Peek<ushort>(address + 4) != 0) return;
        if (s_originalName != null && address != s_nameAddress) WriteBytes(s_nameAddress, s_originalName);
        s_nameAddress = address;
        s_originalName = ReadBytes(address, ReleaseName.Length);
        WriteBytes(address, ReleaseName);
    }

    private static void RestoreLoadout()
    {
        if (s_weapons != null) WriteBytes(Weapons, s_weapons);
        if (s_skills != null) BattleSkillSlots.Restore(0, s_skills);
        if (s_originalName != null) WriteBytes(s_nameAddress, s_originalName);
        ResetLoadout();
    }

    private static void RestoreSnapshotLoadout(byte[] ram)
    {
        const uint mainMemory = 0x02000000u;
        s_weapons?.CopyTo(ram, Weapons - mainMemory);
        s_skills?.CopyTo(ram, BattleSkillSlots.Address(0) - mainMemory);
        if (s_originalName != null) s_originalName.CopyTo(ram, s_nameAddress - mainMemory);
        if (s_weapons != null && IsTransformed())
            ram[Status - mainMemory + 3] |= (byte)(LostControl >> 24);
    }

    private static void ResetLoadout()
    {
        s_bonusCheckedRound = null;
        s_bonusGrantedRound = null;
        s_weapons = null;
        s_skills = null;
        s_originalName = null;
        s_nameAddress = 0;
    }

    private static byte[] ReadBytes(uint address, int count)
    {
        var bytes = new byte[count];
        for (int i = 0; i < count; i++) bytes[i] = Memory.Peek<byte>(address + (uint)i);
        return bytes;
    }

    private static void WriteBytes(uint address, byte[] bytes)
    {
        for (int i = 0; i < bytes.Length; i++) Memory.Poke<byte>(address + (uint)i) = bytes[i];
    }
}
