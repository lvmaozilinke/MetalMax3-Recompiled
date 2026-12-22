namespace NTRModern;

public static class NativeEncounterHooks
{
    // Called by the field state machine immediately before its normal encounter check.
    public static Func<bool>? PrepareRequestedParty;
}
