using MetalMax3.NativeGame.Entity.Item;
using MetalMax3.NativeGame.Entity.Vehicle;
using MetalMax3.NativeGame.Service;
using NDSRenderer;
using NTRModern.ARM9;

namespace MetalMax3.Experimental;

internal static partial class BattleCommandBar
{
    private enum Panel { None, Bar, Weapons, Skills, Items, Shells }
    private const uint Rows = 0x021A4A08;
    private static Panel focus;
    private static int actor = -1, page, row, skillPage;
    private static string? cachedRows;
    private static readonly uint[] cachedData = new uint[9 * 4];
    private static int cachedPage, cachedCount, cachedTotal, cachedCategory, cachedPress;
    private static int pressDirection;
    private static long pressUntil;
    private static (int Id, int Icon, int Current, int Max) previewKey;
    private static string? cachedPreview;
    private static int Actor => (int)Memory.Peek<uint>(0x021A5CB0);
    private static Panel CurrentPanel()
    {
        if (!Active || Memory.Peek<uint>(0x021A5CC0) != 3 || (uint)Actor >= 4) return Panel.None;
        return (Get(0x48), Get(0x50), Get(0x78)) switch
        {
            (1, 1, 4) => Panel.Bar,
            (2, 0x6E, _) => Panel.Weapons,
            (0x35, 0x70, _) => Panel.Shells,
            (4, 0x82, _) => Panel.Skills,
            (3, 0x78, _) => Panel.Items,
            _ => Panel.None
        };
    }

    private static int Pages => focus switch
    {
        Panel.Skills => 1,
        Panel.Shells => Get(0x80) > 9 ? 2 : 1,
        _ => 1 + (int)Math.Min(Get(0x70), 15u)
    };
    private static uint Entry(int index) => Rows + (uint)(page * 9 + index) * 16;
    private static int Count()
    {
        if (focus == Panel.Bar) return 5;
        int limit = focus == Panel.Shells ? Math.Clamp((int)Get(0x80) - page * 9, 0, 9) : 9;
        if (focus == Panel.Skills)
        {
            // 02084DBA: the game stores layout[count] in Menu+78 and leaves unused
            // entries of the shared item/skill buffer untouched. Both jobs use this table.
            const uint layouts = 0x020EFD78;
            uint layout = Get(0x78);
            limit = 0;
            for (int n = 1; n <= BattleSkillSlots.Count; n++)
                if (Memory.Peek<uint>(layouts + (uint)n * 4) == layout) { limit = n; break; }
        }
        int count = 0;
        while (count < limit && Memory.Peek<uint>(Entry(count)) != 0) count++;
        return count;
    }

    private static void Enter(Panel panel)
    {
        int sub = panel == Panel.Skills ? FrameRenderer.ReadSkillMenu?.Invoke().Page ?? 0 : 0;
        if (focus == panel && actor == Actor && sub == skillPage) return;
        cachedRows = null;
        previewKey = default;
        focus = panel;
        dogMenu = null;
        actor = Actor;
        if (panel == Panel.Bar && orders[actor] != null) { orders[actor] = null; UpdateDefense(actor); }
        skillPage = sub;
        other = -1;
        if (panel == Panel.None) return;
        page = panel == Panel.Bar ? 0 : Math.Clamp((int)Get(0x28), 0, Pages - 1);
        row = Math.Clamp((int)Get(0x30), 0, Math.Max(0, Count()-1));
        cursor = panel switch { Panel.Weapons or Panel.Shells => 0, Panel.Skills => 2, Panel.Items => 3, _ => row };
    }

    private static int Direction(int keys, int prev, int next) =>
        ((keys & next) != 0 ? 1 : 0) - ((keys & prev) != 0 ? 1 : 0);

    private static void Navigate(int keys)
    {
        int horizontal = Direction(keys, 0x20, 0x10);
        if (focus == Panel.Bar)
        {
            cursor = row = (row + horizontal + 5) % 5;
            return;
        }
        if (focus == Panel.Skills && horizontal == 0) horizontal = Direction(keys, 0x200, 0x100);
        if (horizontal != 0)
        {
            pressDirection = horizontal;
            pressUntil = Environment.TickCount64 + 155;
        }
        if (Pages > 1 && horizontal != 0)
            page = (page + horizontal + Pages) % Pages;
        int count = Count();
        row = count == 0 ? 0 : (Math.Min(row, count-1) + Direction(keys, 0x40, 0x80) + count) % count;
    }

    // Mirror the selection to the dispatcher's argument slots. No synthetic direction presses.
    private static void BindSelection()
    {
        if (focus != Panel.Bar) Memory.Poke<uint>(Menu + 0x28) = (uint)page;
        Memory.Poke<uint>(Menu + 0x30) = (uint)row;
    }

    private static string Name(int id, bool skill)
    {
        string? name = skill ? NativeSkillService.Find(id)?.Name : NativeItemCatalog.GetName(id);
        if (string.IsNullOrWhiteSpace(name) && !skill) name = VehicleEquipmentCatalog.GetName(id);
        return string.IsNullOrWhiteSpace(name) ? $"#{id}" : name;
    }

    private static string Ammo(int id, int slot)
    {
        if (slot is < 4 or > 8 || BattleAttackMemory.GetVehicle((uint)Actor) is not int vehicle) return "";
        uint eq = 0x021A1B8Cu + (uint)vehicle * 0x256 + 0x14 + (uint)slot * 20;
        if (Memory.Peek<ushort>(eq) != id) return "";
        int capacity = Memory.Peek<ushort>(eq + 14);
        return capacity is 0 or > 255 ? "∞" : $"{Memory.Peek<byte>(eq+8)}/{capacity}";
    }

    // 攻击预览与武器列表共用。先区分指令和装备，避免把特殊炮弹入口当成武器。
    private static string WeaponArt(int id, bool command)
    {
        // 只有特殊炮弹入口使用专用图标，速攻等战车特技沿用技能库的配置。
        if (command) return id == 63 ? BattleArt.Weapon("shell", "w_moto_3") : BattleArt.Skill(id);
        var category = NativeItemCatalog.Get(id)?.Category;
        var icon = category switch
        {
            14 or 17 => BattleArt.Weapon("main", "w_tank_1"),
            15 or 18 => BattleArt.Weapon("sub", "w_moto_1"),
            16 or 19 => BattleArt.Weapon("se", "w_moto_2"),
            _ => BattleArt.Weapon("human", "w_human_1")
        };
        // 固定大炮、固定机枪、固定 S-E 共用固定武器图标。旧版 UI 没有该图时沿用炮种图标。
        return category is 17 or 18 or 19 ? BattleArt.Weapon("fixed", icon) : icon;
    }

    private static string? Preview()
    {
        uint widgets = Memory.Peek<uint>(0x0219E200);
        if (widgets is < 0x02000000 or > 0x023FFD00) return null;
        uint entry = widgets + 11 * 0x30;
        int id = Memory.Peek<int>(entry + 0x24);
        if (id <= 0 || Memory.Peek<int>(entry + 0x14) != 9) return null;
        int max = Memory.Peek<int>(entry + 0x2C);
        int current = Memory.Peek<int>(entry + 0x28);
        int icon = Memory.Peek<int>(entry + 0x20);
        if (previewKey == (id, icon, current, max)) return cachedPreview;
        previewKey = (id, icon, current, max);
        string value = max < 0 ? "" : max == 0 ? "∞" : $"{current}/{max}";
        bool skill = icon == 0 && id is >= 63 and <= 67;
        return cachedPreview = $"{Name(id,skill)}\t{value}\t{WeaponArt(id, skill)}";
    }

    private static string VehicleTitle()
    {
        if (BattleAttackMemory.GetVehicle((uint)Actor) is not int id) return "战车武器";
        return $"No.{id+1}  {ReadName(0x021A1B8Cu + (uint)id * 0x256, 8)}";
    }

    private static string ReadName(uint address, int length)
    {
        Span<ushort> glyphs = stackalloc ushort[length];
        for (int i = 0; i < length; i++) glyphs[i] = Memory.Peek<ushort>(address + (uint)i * 2);
        return NativeGlyphMap.Decode(glyphs);
    }

    private static string ItemArt(int category, bool header = false)
    {
        string key = category switch { 8 => "item_heal", 9 => "item_battle", _ => "item_normal" };
        return header ? SharedIcons.ItemHeader(key) : key;
    }

    private static string SkillAmount(int id, int remaining, bool subjob)
    {
        if (remaining == 255) return "∞";
        int level = subjob ? SoldierTrial.Level : Memory.Peek<ushort>(Character(Actor) + 0x10);
        int maximum = SoldierTrial.BattleUseLimit(id, level);
        return maximum > 0 ? $"{remaining}/{maximum}" : "∞";
    }

    private static string? ListText()
    {
        int count = Count();
        if (count == 0) return null;
        var skill = focus == Panel.Skills ? FrameRenderer.ReadSkillMenu?.Invoke() ?? default : default;
        int category = focus == Panel.Items ? NativeItemCatalog.Get(Memory.Peek<int>(Entry(Math.Clamp(row,0,count-1))))?.Category ?? 0 : 0;
        int press = Environment.TickCount64 < pressUntil ? pressDirection : 0;
        int current = focus == Panel.Skills ? Math.Max(1,skill.Page) : page + 1;
        int total = focus == Panel.Skills ? Math.Max(1,skill.Total) : Pages;
        // Compare the nine source rows before allocating display strings.
        bool changed = cachedCategory != category || cachedPress != press || cachedPage != current || cachedTotal != total || cachedCount != count;
        for (int i = 0; i < count * 4; i++)
        {
            uint word = Memory.Peek<uint>(Entry(0) + (uint)i * 4);
            changed |= cachedData[i] != word;
            cachedData[i] = word;
        }
        if (!changed && cachedRows != null) return cachedRows;
        (cachedPage, cachedTotal, cachedCount) = (current, total, count);
        string title = focus switch
        {
            Panel.Weapons => Memory.Peek<uint>(Entry(0)+8) == 0 ? "人用武器" : VehicleTitle(),
            Panel.Shells => VehicleTitle(),
            Panel.Skills => ReadName(Character(Actor), 6),
            _ => category switch { 8 => "恢复道具", 9 => "战斗道具", _ => "普通道具" }
        };
        cachedCategory = category;
        cachedPress = press;
        string headerArt = focus switch
        {
            Panel.Skills => BattleArt.Face(Memory.Peek<byte>(Character(Actor) + 0x0D)),
            Panel.Items => ItemArt(category, header: true),
            _ => ""
        };
        // The motorcycle menu alternates between two loadouts, not numbered pages.
        bool mountedSwitch = focus == Panel.Weapons && total == 2 &&
            Memory.Peek<uint>(Rows + 8) == 1 && Memory.Peek<uint>(Rows + 9*16 + 8) == 0;
        string pager = mountedSwitch ? (page == 0 ? "motorcycle" : "human") : $"{current}/{total}";
        var text = new System.Text.StringBuilder(title).Append('\t').Append(pager)
            .Append('\t').Append(headerArt).Append('\t').Append(press);
        for (int i = 0; i < count; i++)
        {
            uint a = Entry(i);
            int id = Memory.Peek<int>(a), slot = Memory.Peek<int>(a+4), value = Memory.Peek<int>(a+8);
            bool command = focus == Panel.Skills || focus == Panel.Weapons && value is 2 or 3;
            string amount = focus switch
            {
                Panel.Weapons when value == 1 => Ammo(id,slot),
                Panel.Weapons => "",
                Panel.Items or Panel.Shells => $"×{value}",
                _ => SkillAmount(id, value, skill.Page == 2)
            };
            string art = focus switch
            {
                Panel.Weapons => WeaponArt(id, command),
                Panel.Shells => id switch { 14 => "ammo_2", 12 => "ammo_3", _ => "ammo_1" },
                Panel.Items => ItemArt(NativeItemCatalog.Get(id)?.Category ?? 0),
                _ => BattleArt.Skill(id)
            };
            text.Append('\n').Append(Name(id,command)).Append('\t').Append(amount).Append('\t').Append(art);
        }
        return cachedRows = text.ToString();
    }
}
