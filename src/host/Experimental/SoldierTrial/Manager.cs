using MetalMax3.NativeGame.Service;
using NTRModern;
using RecompiledFuncs.ARM9;
using M = NTRModern.ARM9.Memory;

namespace MetalMax3.Experimental;

internal static partial class SoldierTrial
{
    private const uint Keys = 0x0212919A;
    private static bool managing;
    private static int choice = -1, click;
    private static Buttons memberClick;
    private static ManagerView? view;
    private sealed record Entry(string Name, int Required, int Left, int Max);
    private sealed record ManagerView(uint Owner, int Job, int Choice, int Level, uint Exp, uint Start,
        uint Next, Entry[] Skills);

    private static void CloseManager()
    {
        managing = false;
        choice = -1;
        memberClick = Buttons.None;
        Interlocked.Exchange(ref click, 0);
        Volatile.Write(ref view, null);
    }

    private static void Publish()
    {
        int cursor = managing ? choice : -2;
        int shown = cursor >= 0 ? cursor : job;
        var progress = Jobs[shown];
        uint exp = Growth ? progress.Exp : Thresholds[60];
        if (view is { } old && old.Owner == owner && old.Job == shown && old.Choice == cursor && old.Exp == exp) return;
        int level = Growth ? LevelAt(exp) : 60;
        var rows = new Entry[9];
        for (uint i = 0; i < 9; ++i)
        {
            byte id = M.Peek<byte>(0x020E67F0u + RowFor(shown) * 38 + 28 + i);
            uint record = 0x020E6D48u + id * 14u;
            int max = MaximumAt(record, level);
            rows[i] = new(NativeSkillService.Find(id)?.Name ?? "—", M.Peek<byte>(record + 4),
                progress.Initialized ? progress.Remaining[i] : max, max);
        }
        Volatile.Write(ref view, new ManagerView(owner, shown, cursor, level, exp, Thresholds[level],
            Thresholds[Math.Min(99, level + 1)], rows));
    }
    private static void SelectJob(int index)
    {
        job = index;
        fieldUse = null;
        fieldPage = battleSubPage = false;
        choice = -1;
        if (!Current.Initialized) Refill();
        // Rebuild the normal skill view underneath on leaving management.
        M.Poke<uint>(Menu + 0x2C) = uint.MaxValue;
    }

    private static uint detailMenu = uint.MaxValue;
    private static NDSRenderer.SkillMenu ReadSkillMenu()
    {
        if (Multiplayer || !Fresh) return default;
        uint menu = M.Peek<uint>(Menu + 0x50);
        bool strength = menu == 281 && view != null && StrengthId(M.Peek<uint>(Menu + 0x20)) == owner;
        if (menu == 130)
        {
            uint actor = M.Peek<uint>(0x021A5CB0);
            if (!Eligible(actor) || ActorId(actor) != owner) return default;
            return new(false, false, true, battleSubPage ? 2 : 1, battleSubPage || CanOpen(2) ? 2 : 1);
        }
        if (menu != detailMenu) detailMenu = uint.MaxValue;
        bool detail = menu == detailMenu && MenuId(M.Peek<uint>(Menu + 0x20)) == owner && Human(owner);
        bool skills = detail || (strength && !managing && M.Peek<uint>(Menu + 0x30) == 1);
        bool single = Suppressed(owner) || detail && M.Peek<byte>(Menu) == 0 && !fieldPage && !CanOpen(1);
        return new(strength, strength && managing, false, skills ? (fieldPage ? 2 : 1) : 0, single ? 1 : 2);
    }

    private static void InstallManager()
    {
        NDSRenderer.FrameRenderer.ReadSkillMenu = ReadSkillMenu;
        Video.FrameFinished += _ =>
        {
            if (view != null && (Multiplayer || M.Peek<uint>(Menu + 0x50) != 281 ||
                StrengthId(M.Peek<uint>(Menu + 0x20)) != owner || !Human(owner))) CloseManager();
        };
        var input = Funcs.Patches.FUN_02085FFC;
        Funcs.Patches.FUN_02085FFC = ctx =>
        {
            if (!Fresh || Multiplayer || ctx.R14 != 0x02082F5B ||
                !Focus(StrengthId(M.Peek<uint>(Menu + 0x20))) || !HandleManager())
            {
                input(ctx);
                return;
            }
            // Suppress repeat inside the native cursor routine only. The next
            // frame compares against the held mask to derive new key edges.
            ushort heldMask = M.Peek<ushort>(Keys + 2);
            M.Poke<ushort>(Keys) = 0;
            M.Poke<ushort>(Keys + 2) = 0;
            try { input(ctx); }
            finally { if (Fresh) M.Poke<ushort>(Keys + 2) = heldMask; }
        };
    }

    private static bool HandleManager()
    {
        var keys = (Buttons)M.Peek<ushort>(Keys);
        uint row = M.Peek<uint>(Menu + 0x30);
        int hit = Interlocked.Exchange(ref click, 0);
        bool consume = false;
        if (managing && hit is -1 or -2)
        {
            memberClick = hit == -1 ? Buttons.L : Buttons.R;
            return true;
        }
        if (managing && (keys & (Buttons.L | Buttons.R)) != 0) return false;
        if (choice >= 0)
        {
            consume = true;
            if (hit >= 2) SelectJob(hit - 2);
            else if ((keys & Buttons.B) != 0) choice = -1;
            else if ((keys & Buttons.A) != 0) SelectJob(choice);
            else if ((keys & Buttons.Up) != 0) choice = (choice + 5) % 6;
            else if ((keys & Buttons.Down) != 0) choice = (choice + 1) % 6;
        }
        else if (hit == 1)
        {
            managing = consume = true;
            fieldPage = false;
            M.Poke<uint>(Menu + 0x2C) = uint.MaxValue;
            M.Poke<uint>(Menu + 0x30) = 1;
            choice = job;
        }
        else if (managing)
        {
            consume = true;
            if ((keys & Buttons.A) != 0) choice = job;
            else if ((keys & (Buttons.Up | Buttons.B | Buttons.Down)) != 0)
            {
                managing = false;
                M.Poke<uint>(Menu + 0x2C) = uint.MaxValue;
                // The virtual row sits between native skills (1) and title (2).
                if ((keys & (Buttons.Up | Buttons.Down)) != 0)
                    consume = row == ((keys & Buttons.Up) != 0 ? 1u : 2u);
            }
        }
        else if ((row == 1 && (keys & Buttons.Down) != 0) || (row == 2 && (keys & Buttons.Up) != 0))
        {
            managing = true;
            fieldPage = false;
            M.Poke<uint>(Menu + 0x2C) = uint.MaxValue;
            consume = row == 1;
        }
        Publish();
        return consume;
    }

    // SDL hit tests use DS pixels. Only the emulation thread commits a choice.
    internal static bool Click(int x, int y)
    {
        if (Volatile.Read(ref view) is not { } page) return false;
        if (page.Choice != -2 && y is >= 192 and < 216 && (x < 25 || x >= 231))
        {
            Interlocked.Exchange(ref click, x < 25 ? -1 : -2);
            return true;
        }
        if (page.Choice >= 0)
        {
            if (x is >= 46 and < 133 && y is >= 28 and < 160)
                Interlocked.Exchange(ref click, 2 + (y - 28) / 22);
            return true;
        }
        if ((x is >= 10 and < 42 && y is >= 64 and < 86) ||
            (page.Choice == -1 && y is >= 192 and <= 221))
        {
            Interlocked.Exchange(ref click, 1);
            return true;
        }
        return page.Choice == -1 && y >= 192;
    }
}
