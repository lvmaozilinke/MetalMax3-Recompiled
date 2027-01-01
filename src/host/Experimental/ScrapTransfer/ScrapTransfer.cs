using MetalMax3.NativeGame.Service;
using MetalMax3.Ui;
using F = RecompiledFuncs.ARM9.Funcs;
using M = NTRModern.ARM9.Memory;
using static MetalMax3.Experimental.ScrapService;

namespace MetalMax3.Experimental;

internal static class ScrapTransfer
{
    private const uint Menu = 0x021A47F0, Keys = 0x0212919A;
    private static uint Get(uint offset) => M.Peek<uint>(Menu + offset);
    private static int source, total, amount, cursor, click;
    private static bool choosing;
    private static string? pickupHint;
    private static byte[]? original;
    private static volatile string? markup;
    internal static volatile bool Multiplayer;

    internal static void Install()
    {
        var tick = F.Patches.FUN_02024C38;
        F.Patches.FUN_02024C38 = ctx =>
        {
            bool menuTick = ctx.R14 == 0x02024B83;
            tick(ctx);
            if (menuTick && !LibRecomp.ARM9.Recomp.IsUnwinding) Update();
        };
        InstallPickup();
        InstallStorageWeight();
        var move = F.Patches.FUN_02085FFC;
        F.Patches.FUN_02085FFC = ctx =>
        {
            // The native list reads held directions separately from press/repeat.
            bool editing = ctx.R14 == 0x02081B39 && original != null && !choosing && !Multiplayer;
            if (!editing) { move(ctx); return; }
            ushort held = M.Peek<ushort>(Keys + 2);
            M.Poke<ushort>(Keys + 2) = (ushort)(held & ~0xF0);
            try { move(ctx); }
            finally { M.Poke<ushort>(Keys + 2) = held; }
        };
        var refresh = F.Patches.FUN_02080D30;
        F.Patches.FUN_02080D30 = ctx =>
        {
            if (ctx.R14 == 0x0208209D && choosing && !Multiplayer) Finish();
            refresh(ctx);
        };
    }

    private static void InstallStorageWeight()
    {
        var recalculate = F.Patches.FUN_020772E4;
        F.Patches.FUN_020772E4 = ctx =>
        {
            // The first two callers refresh list copies. The others rebuild the
            // withdrawal buffer and the receiving cargo slot, respectively.
            uint record = ctx.R0;
            bool preserve = !Multiplayer && ctx.R1 == 1 &&
                ctx.R14 is 0x0203FF17 or 0x020400FD or 0x0204C97F or 0x0204CA83;
            ushort id = preserve ? M.Peek<ushort>(record) : (ushort)0;
            ushort weight = Ordinary(id) ? M.Peek<ushort>(record + 0x12) : (ushort)0;
            recalculate(ctx);
            if (weight > 0 && !LibRecomp.ARM9.Recomp.IsUnwinding && M.Peek<ushort>(record) == id)
                M.Poke<ushort>(record + 0x12) = weight;
        };
    }

    private static void InstallPickup()
    {
        // Reject an overfull pile before the event consumes the pickup. The list
        // stores its physical cargo index in the second word of each row.
        var select = F.Patches.FUN_02079248;
        F.Patches.FUN_02079248 = ctx =>
        {
            bool pickup = ctx.R14 == 0x02085BE3 && !Multiplayer;
            select(ctx);
            if (!pickup || !Ordinary((int)ctx.R4)) return;
            uint row = Get(0x28)*9 + Get(0x30);
            if (row >= 18) return;
            int offset = Address(Get(0x20), M.Peek<uint>(0x021A4A08 + row*16 + 4));
            if (offset == 0) return;
            var target = NativeGameMemory.ReadLiveRam().AsSpan(offset, 20);
            if (!Ordinary(Id(target))) return;
            int added = PickupWeight(ctx.R4);
            int sum = Weight(target) + added;
            if (added <= 0 || sum > 9999)
            {
                pickupHint = "重量超限，请换格";
                if (ctx.R7 == 1) ctx.R7 = 0;
            }
            else if (ctx.R7 == 0) pickupHint = $"合并后 {Format(sum)}";
        };

        var put = F.Patches.static_0_02100F50;
        F.Patches.static_0_02100F50 = ctx =>
        {
            if (ctx.R14 == 0x02085CBB && !Multiplayer && Ordinary((int)ctx.R4))
            {
                int offset = Address(Get(0x20), ctx.R2);
                if (offset != 0 && ctx.R0 + 0xC8 + ctx.R2*20 == 0x02000000 + offset)
                {
                    var target = NativeGameMemory.ReadLiveRam().AsSpan(offset, 20);
                    if (Ordinary(Id(target)))
                    {
                        // Preserve the existing record. R7=0 skips the discard message.
                        int added = PickupWeight(ctx.R4);
                        if (added > 0 && Weight(target) + added <= 9999)
                            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(target[18..], (ushort)(Weight(target)+added));
                        ctx.R7 = 0;
                        ctx.R0 = ctx.R2;
                        return;
                    }
                }
            }
            put(ctx);
        };
    }

    private static int PickupWeight(uint id) =>
        MetalMax3.NativeGame.Entity.Item.NativeItemInfoService.Get((int)id).WeightHundredths;

    private static int Address(uint row, uint slot)
    {
        if (row >= 12 || Get(0xC8 + 4 * row) != 2) return 0;
        uint vehicle = Get(0x98 + 4 * row);
        if (vehicle >= 20) return 0;
        uint record = 0x021A1B8C + vehicle * 0x256;
        if (slot >= 18 || slot >= M.Peek<byte>(record + 0x20)) return 0;
        return (int)(record - 0x02000000 + 0xC8 + 20 * slot);
    }

    private static void Reset()
    {
        original = null;
        markup = null;
        choosing = false;
        Interlocked.Exchange(ref click, 0);
    }

    private static void Finish()
    {
        // Native exchange has just swapped the two records. Verify before replacing either.
        int target = Address(Get(0x20), Get(0x18));
        if (original == null || target == 0 || target == source ||
            Address(Get(0x4C), Get(0x60)) != source) return;
        var ram = NativeGameMemory.ReadLiveRam();
        var from = ram.AsSpan(source, 20);
        var to = ram.AsSpan(target, 20);
        if (!to.SequenceEqual(original)) return;
        Span<byte> destination = stackalloc byte[20];
        from.CopyTo(destination);
        if (TryTransfer(original, destination, amount))
        {
            original.CopyTo(from);
            destination.CopyTo(to);
        }
        Reset();
    }

    private static void Update()
    {
        // F7 is the commit frame between target confirmation and the native refresh.
        if (!Multiplayer && choosing && Get(0x48) == 0x23 && Get(0x50) == 0xF7)
        {
            markup = null;
            return;
        }
        if (Multiplayer || Get(0x48) != 0x23 || Get(0x50) != 0xF2 || Get(0x78) != 0x3E)
        {
            if (original != null) Reset();
            markup = Multiplayer ? null : pickupHint;
            pickupHint = null;
            return;
        }
        pickupHint = null;
        int address = Address(Get(0x4C), Get(0x60));
        if (address == 0) { Reset(); return; }
        var slot = NativeGameMemory.ReadLiveRam().AsSpan(address, 20);
        if (!Ordinary(Id(slot)) || Id(slot) != Get(0x5C) || Weight(slot) is < 1 or > 9999) { Reset(); return; }
        if (original == null || address != source || !slot.SequenceEqual(original))
        {
            source = address;
            original = slot.ToArray();
            amount = total = Weight(slot);
            cursor = 2;
            choosing = false;
        }
        int keys = M.Peek<ushort>(Keys);
        int mouse = Interlocked.Exchange(ref click, 0);
        if (choosing)
        {
            if ((keys & 2) != 0) { choosing = false; Consume(); return; }
            int target = Address(Get(0x20), Get(0x28) * 9 + Get(0x30));
            string? error = null;
            string hint = amount == total ? "移动" : "拆分";
            if (target == 0 || target == source) error = "请选择其他格";
            else
            {
                var other = NativeGameMemory.ReadLiveRam().AsSpan(target, 20);
                if (Ordinary(Id(other)))
                {
                    hint = $"合并后 {Format(Weight(other) + amount)}";
                    if (Weight(other) + amount > 9999 || Weight(other) == 0) error = "目标重量超限";
                }
                else if (Id(other) != 0)
                {
                    if (amount != total) error = "请选择废铁或空格";
                    else hint = "交换";
                }
            }
            if (error != null && ((keys | M.Peek<ushort>(Keys + 4)) & 1) != 0) Consume();
            markup = error ?? (hint.StartsWith("合并") ? hint : $"{hint} {Format(amount)}");
            return;
        }
        if ((keys & 2) != 0) { Reset(); return; }
        keys |= M.Peek<ushort>(Keys + 4) & 0xF0;
        Consume();
        if (mouse is >= 1 and <= 4) cursor = mouse - 1;
        if ((keys & 0x30) != 0) cursor = (cursor + ((keys & 16) != 0 ? 1 : 3)) % 4;
        int place = cursor switch { 0 => 1000, 1 => 100, 2 => 10, _ => 1 };
        int digit = amount / place % 10;
        if ((keys & 0xC0) != 0 || mouse is 5 or 6)
            amount += ((digit + ((keys & 64) != 0 || mouse == 5 ? 1 : 9)) % 10 - digit) * place;
        if ((keys & 1024) != 0 || mouse == 7) amount = total;
        if (((keys & 1) != 0 || mouse == 8) && amount > 0 && amount <= total) choosing = true;
        markup = Editor();
    }

    private static void Consume()
    {
        M.Poke<ushort>(Keys) = 0;
        M.Poke<ushort>(Keys + 4) = 0;
    }
    private static string Format(int w) => $"{w/100}.{w%100:D2}t";
    private static string Editor()
    {
        string digits = amount.ToString("D4");
        string html = $"<div class='line'>废铁分装　持有 {Format(total)}</div>";
        // All glyphs share one baseline. Arrows never participate in text layout.
        const string positions = "01.23t";
        for (int i = 0; i < positions.Length; i++)
        {
            char token = positions[i];
            bool selected = token - '0' == cursor;
            char glyph = char.IsAsciiDigit(token) ? digits[token - '0'] : token;
            html += $"<div class='digit{(selected ? " active" : "")}' style='left:{5 + 15*i}%'><div class='number'>{glyph}</div>";
            if (selected) html += "<div class='arrow up'>▲</div><div class='arrow down'>▼</div>";
            html += "</div>";
        }
        string left = amount == 0 ? "请选择重量" : amount > total ? "超过持有重量" : amount == total ? "原格腾空" : $"剩余 {Format(total-amount)}";
        return html + $"<div class='line bottom'>{left}　X全部　A确认</div>";
    }

#if ANDROID
    private readonly record struct OverlayRect(uint X0, uint Y0, uint X1, uint Y1)
    {
        public bool IsValid => X1 > X0 && Y1 > Y0;
    }
#endif
    private static string? drawn;
    private static OverlayRect bounds;
    internal static unsafe void Draw()
    {
        var text = markup;
#if ANDROID
        var s = MetalMax3.Android.AndroidHost.Renderer?.SubScreenBounds ?? default;
        var area = new OverlayRect(s.X0, s.Y0, s.X1, s.Y1);
#else
        var area = OverlayViewport.ListTarget;
#endif
        if (text == drawn && area == bounds) return;
        bounds = area;
        if (text == null || !area.IsValid)
        {
            if (drawn != null) UiBridge.mm3_ui_scrap(null, "");
            drawn = null;
            return;
        }
        drawn = text;
        bool hint = !text.StartsWith('<');
        int w = (int)(area.X1-area.X0), h = (int)(area.Y1-area.Y0);
        int* rect = stackalloc int[] { (int)area.X0+w/8, (int)area.Y0+h*(hint? 85:25)/100, w*3/4, h*(hint? 14:50)/100 };
        UiBridge.mm3_ui_scrap(rect, text);
    }

    private static int DigitClick(int x, int y)
    {
        int index = (x-42)*6/172;
        if (index == 2) return 0;
        int column = index < 2 ? index : index-1;
        if (column != cursor) return column+1;
        return y < 84 ? 5 : y >= 106 ? 6 : column+1;
    }

    internal static bool Click(int x, int y)
    {
        if (markup?.StartsWith('<') != true) return false;
        y -= 192;
        int action = y is >= 120 and < 144 ? (x >= 169 ? 8 : x >= 113 ? 7 : 0) :
            y is >= 71 and < 120 && x is >= 42 and < 186 ? DigitClick(x, y) : 0;
        Interlocked.Exchange(ref click, action);
        return true;
    }
}
