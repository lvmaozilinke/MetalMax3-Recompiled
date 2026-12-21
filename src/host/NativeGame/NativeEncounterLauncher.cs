using LibRecomp.ARM9;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.NativeGame;

internal static class NativeEncounterLauncher
{
    private const uint Formation = 0x021A5E58u;
    private const uint FieldBackgroundReturn = 0x02066AA3u;
    private sealed record Request(EncounterParty Party, byte Layout, byte Background);
    private static Request? s_pending;
    private static byte s_preparedBackground;

    internal static void Reset()
    {
        Interlocked.Exchange(ref s_pending, null);
        s_preparedBackground = 0;
        NTRModern.NativeEncounterHooks.PrepareRequestedParty = null;
    }

    internal static void Install()
    {
        var setBackground = F.Patches.FUN_02093708;
        F.Patches.FUN_02093708 = ctx =>
        {
            // 只在野外入口接收本次已准备好的诱敌背景。
            if (ctx.R14 == FieldBackgroundReturn && !Recomp.HasPendingResume &&
                !Recomp.IsUnwinding && s_preparedBackground != 0)
            {
                ctx.R0 = s_preparedBackground;
                s_preparedBackground = 0;
            }
            setBackground(ctx);
        };
    }

    internal static bool TryRequest(EncounterParty party, byte layout = 0, byte background = 0)
    {
        ArgumentNullException.ThrowIfNull(party);
        if (Interlocked.CompareExchange(ref s_pending, new Request(party, layout, background), null) is not null)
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

        s_preparedBackground = request.Background;
        return true;
    }
}
