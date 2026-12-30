using NTRModern.ARM9;

namespace MetalMax3.Experimental;

// ChineseMerged character record +0x0D is the portrait/BPC number, not the job ID.
internal static class BattleActorAppearance
{
    private static readonly string[] Jobs = ["hunter", "mechanic", "soldier", "nurse", "wrestler", "artist"];

    internal static string? Read(uint id)
    {
        if (id > 8) return null;
        byte look = Memory.Peek<byte>(0x021A0BCCu + 0x70u * id + 0x0D);
        return look switch
        {
            0 => "hero-00",
            7 => "hero-01",
            >= 1 and <= 6 => Jobs[look - 1] + "-00",
            >= 9 and <= 14 => Jobs[look - 9] + "-01",
            _ => null
        };
    }
}
