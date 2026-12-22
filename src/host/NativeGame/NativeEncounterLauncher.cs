using LibRecomp.ARM9;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.NativeGame;

internal static class NativeEncounterLauncher
{
    private const uint Formation = 0x021A5E58u;
    internal const int MaxVisibleEnemies = 6;
    private const uint FieldBackgroundReturn = 0x02066AA3u;
    private const uint FirstBattleMusicReturn = 0x02088897u;
    private const uint LastBattleMusicReturn = 0x020888DFu;
    private sealed record Request(EncounterParty Party, byte Layout, byte Background, byte? Bgm);
    private static Request? s_pending;
    private static byte s_preparedBackground;
    private static byte? s_preparedBgm;
    private static bool s_supported;

    /// <summary>是否有一个尚未被原版遇敌流程取走的调度请求（UI 线程读取）。</summary>
    internal static bool HasPending => Volatile.Read(ref s_pending) != null;

    internal static void Reset()
    {
        Interlocked.Exchange(ref s_pending, null);
        s_preparedBackground = 0;
        s_preparedBgm = null;
        s_supported = false;
        NTRModern.NativeEncounterHooks.PrepareRequestedParty = null;
    }

    /// <summary>取消尚未被原版遇敌流程取走的请求，不影响已安装的钩子与其它战斗。</summary>
    internal static void CancelPending()
    {
        Interlocked.Exchange(ref s_pending, null);
        NTRModern.NativeEncounterHooks.PrepareRequestedParty = null;
    }

    internal static void Install()
    {
        s_supported = true;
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

        var playMusic = F.Patches.FUN_020CCD6C;
        F.Patches.FUN_020CCD6C = ctx =>
        {
            // FUN_0208883C 启动战斗曲，保留原版转场音效和退场恢复音乐。
            if (s_preparedBgm is { } bgm && ctx.R14 is >= FirstBattleMusicReturn and <= LastBattleMusicReturn &&
                (ctx.R14 - FirstBattleMusicReturn) % 12 == 0 && !Recomp.HasPendingResume && !Recomp.IsUnwinding)
            {
                ctx.R0 = bgm;
                s_preparedBgm = null;
            }
            playMusic(ctx);
        };

        var enterBattle = F.Patches.FUN_02092A80;
        F.Patches.FUN_02092A80 = ctx =>
        {
            // 进场曲在这个入口之前播放。未消费的请求不能留给下一战。
            if (!Recomp.HasPendingResume && !Recomp.IsUnwinding)
                s_preparedBgm = null;
            enterBattle(ctx);
        };
    }

    internal static bool TryRequest(EncounterParty party, byte layout = 0, byte background = 0, byte? bgm = null)
    {
        ArgumentNullException.ThrowIfNull(party);
        if (!s_supported)
            return false;
        if (background != 0 && NativeEncounterCatalog.GetBackground(background) is null)
            throw new ArgumentOutOfRangeException(nameof(background));
        if (bgm is { } track && NativeEncounterCatalog.GetBgm(track) is null)
            throw new ArgumentOutOfRangeException(nameof(bgm));
        if (Interlocked.CompareExchange(ref s_pending, new Request(party, layout, background, bgm), null) is not null)
            return false;
        NTRModern.NativeEncounterHooks.PrepareRequestedParty = PrepareParty;
        return true;
    }

    internal static bool TryRequest(ReadOnlySpan<EncounterEnemy> enemies, int maxEnemies = MaxVisibleEnemies,
        byte background = 0, byte? bgm = null)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxEnemies, MaxVisibleEnemies);
        EncounterParty party = EncounterParty.Create(enemies, maxEnemies);
        return TryRequest(party, (byte)(party.TotalEnemies > 4 ? 1 : 0), background, bgm);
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
        s_preparedBgm = request.Bgm;
        return true;
    }
}
