namespace NTRModern;

/// <summary>Entry points used by the generated ARM9 battle and menu code.</summary>
public static class BattleTransformHooks
{
    public const uint ManualReleaseReturn = 0x0208D0C1u;
    public static Func<uint, bool>? IsControlledSlot;
    public static Func<uint, bool>? WantsManualRelease;
    public static Func<int>? ManualReleaseHpPercent;
    public static Func<bool>? AllowAutomaticRelease;
    public static Func<uint, uint, bool>? KeepTransformAttackBonus;
    public static Func<bool>? BlocksBoardingSubmit;
    public static Func<uint, uint, bool>? ResistsActionLock;
    public static uint BoardingWarningId = 0x8Eu;
    public static Action<byte[]>? RestoreSnapshotLoadout;
    public static Action? ResetLoadout;
    public static Func<uint?>? CaptureBonusCommand;
    public static Action<uint?>? RestoreBonusCommand;

    public static bool Controls(uint slot) => IsControlledSlot?.Invoke(slot) == true;

    public static ushort HpAfterManualRelease(ushort current, ushort maximum, int percent)
    {
        if (current == 0) return 0;
        int cost = maximum * Math.Clamp(percent, 0, 99) / 100;
        return (ushort)Math.Max(1, current - cost);
    }
}
