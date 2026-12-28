namespace NTRModern;

/// <summary>Optional callbacks at the native battle skill window, merged ROM only.</summary>
public static class SoldierTrialHooks
{
    public static Func<uint, uint, bool>? HasPassive;
    public static Func<uint, bool>? SwitchPage;
    public static Func<uint, uint>? BuildList;
    public static Func<uint, uint, int>? Maximum;
    public static Action<uint, uint>? Selected;
}
