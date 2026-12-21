using Memory = NTRModern.ARM9.Memory;

namespace MetalMax3.NativeGame;

internal static class NativeEncounterLauncher
{
    private const uint Formation = 0x021A5E58u;
    private sealed record Request(EncounterParty Party, byte Layout);
    private static Request? s_pending;

    internal static void Reset()
    {
        Interlocked.Exchange(ref s_pending, null);
        NTRModern.NativeEncounterHooks.PrepareRequestedParty = null;
    }

    internal static bool TryRequest(EncounterParty party, byte layout = 0)
    {
        ArgumentNullException.ThrowIfNull(party);
        if (Interlocked.CompareExchange(ref s_pending, new Request(party, layout), null) is not null)
            return false;
        NTRModern.NativeEncounterHooks.PrepareRequestedParty = PrepareParty;
        return true;
    }

    private static bool PrepareParty()
    {
        if (Interlocked.Exchange(ref s_pending, null) is not { } request)
            return false;

        // FUN_020BB8DC clears twelve formation records before a new encounter is populated.
        for (uint entry = Formation; entry < Formation + 12 * 6; entry += 6)
        {
            Memory.Poke<ushort>(entry) = 0;
            Memory.Poke<byte>(entry + 2) = 0;
            Memory.Poke<byte>(entry + 3) = 0;
            Memory.Poke<byte>(entry + 4) = 0;
        }

        Memory.Poke<byte>(0x021A5D7Cu) = request.Layout;
        Memory.Poke<byte>(0x021A5C9Au) = 0;
        Memory.Poke<byte>(0x021A5CA1u) = 0;
        Memory.Poke<byte>(0x021A9B01u) = 0;
        Memory.Poke<byte>(0x021A9B02u) = 0;
        Memory.Poke<byte>(0x021A9B05u) = 0;
        Memory.Poke<byte>(0x021A9B06u) = 0;

        uint address = Formation;
        foreach (EncounterEnemy group in request.Party.Groups)
        {
            Memory.Poke<ushort>(address) = (ushort)group.MonsterId;
            Memory.Poke<byte>(address + 2) = (byte)group.Count;
            Memory.Poke<byte>(address + 3) = 1;
            address += 6;
        }

        return true;
    }
}
