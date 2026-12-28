using MetalMax3.NativeGame.Entity.Item;

namespace MetalMax3.NativeGame.Service;

/// <summary>读取商店共通卖价和印章店进度，供卖出窗口预览。</summary>
internal static class NativeShopService
{
    private const uint StampTotalAddress = 0x0219F7BE;
    private const uint NextRewardIndexAddress = 0x0219F7D3;
    private const uint RewardTableAddress = 0x020FDE40;
    private const int RewardCount = 24;
    private const uint VehicleBase = 0x021A1B8Cu;
    private const int VehicleStride = 0x256;
    private const int VehicleEquipSlots = 9;
    private const int VehicleCargoMax = 18;
    private const uint VehicleCapacityOffset = 0x20u;
    internal const string EmptySlotReason = "空栏位";
    internal const string LockedSlotReason = "未开启";
    private const uint MoneyAddress = 0x0219F768u;
    private const long MoneyMax = 0x7FFFFFFF;

    internal const int StampTotalMax = ushort.MaxValue;

    internal sealed record SaleQuote(int ItemId, int Quantity, int UnitPrice, int TotalPrice, int EarnedStamps);
    internal enum StampRewardStatus { Locked, Pending, Claimed }
    internal sealed record StampReward(int Index, int ItemId, int RequiredStamps, StampRewardStatus Status);
    internal sealed record StampProgress(int Total, int MaxTotal, int ClaimedCount, IReadOnlyList<StampReward> Rewards);

    /// <summary>可卖物品来源：背包四类，或战车货舱/装备。</summary>
    internal enum SaleSourceKind { Bag, Vehicle }

    /// <summary>
    /// 自绘卖出列表的一行。<c>SelectionCode</c> 是原版 <c>FUN_0203FC2C</c> 的返回值（r6），
    /// 交回 <c>FUN_0204B374</c> 后由原版继续走数量框、收购确认、结算、印章与奖品流程。
    /// </summary>
    internal sealed record SaleRow(
        SaleSourceKind SourceKind,
        int SourceId,
        int Slot,
        int SelectionCode,
        int ItemId,
        string Name,
        int Quantity,
        int UnitPrice,
        int TotalPrice,
        int EarnedStamps,
        bool Sellable,
        string? BlockReason,
        int? WeightHundredths = null);

    /// <summary>读取累计印章和每档奖品的已发放、达标未发放或未达标状态。</summary>
    internal static StampProgress GetStampProgress() => ReadStampProgress(NativeGameMemory.ReadLiveRam());

    internal static StampProgress ReadStampProgress(byte[] ram)
    {
        int total = NativeGameMemory.ReadU16(ram, StampTotalAddress);
        // FUN_0204B01C 发放成功后递增这个索引。小于它的所有档位都已发放。
        int nextRewardIndex = (sbyte)NativeGameMemory.ReadU8(ram, NextRewardIndexAddress);
        int claimedCount = Math.Clamp(nextRewardIndex, 0, RewardCount);
        var rewards = new StampReward[RewardCount];
        for (int i = 0; i < rewards.Length; i++)
        {
            uint row = RewardTableAddress + (uint)i * 4;
            int requiredStamps = NativeGameMemory.ReadU16(ram, row + 2);
            StampRewardStatus status = i < claimedCount
                ? StampRewardStatus.Claimed
                : total >= requiredStamps ? StampRewardStatus.Pending : StampRewardStatus.Locked;
            rewards[i] = new StampReward(i, NativeGameMemory.ReadU16(ram, row), requiredStamps, status);
        }
        return new StampProgress(total, StampTotalMax, claimedCount, rewards);
    }

    /// <summary>
    /// 可出售规则的唯一判定入口（相当于「后端」）：新增禁售条件只改这里，
    /// 结果通过 <see cref="SaleRow.Sellable"/> / <see cref="SaleRow.BlockReason"/> 传给界面（「前端」）。
    /// </summary>
    /// <remarks>
    /// 目前包含：价格为 0 不可售（新加，便于后续扩展）、原版 FUN_0203D284 的静态禁售条件
    /// （原价 ≤ 2、底盘 Category=11、物品记录 +0x09 等于 2）。
    /// 装备是否装在车上、车辆类型和实例限制仍由原版店内分支检查。
    /// </remarks>
    /// <summary>
    /// 开放全部物品可售的总开关（测试/自由模式）：true 时只保留「未知物品」限制，
    /// 忽略价格过低/0 元/底盘/禁止出售等原版静态限制。想恢复原版限制改为 false。
    /// </summary>
    internal const bool AllowAllSales = false;

    internal static bool EvaluateSellable(NativeItemCatalogEntry? item, out string? reason)
    {
        reason = null;
        if (item is null) { reason = "未知物品"; return false; }
        if (item.ItemId >=699 && item.ItemId <= 702){ reason = "黏在车上了"; return false; }
        if (AllowAllSales) return true;
        if (item.Price <= 0) { reason = "价格为0"; return false; }   // 新增：0 元物品不可出售
        if (item.Price <= 2) { reason = "价格过低"; return false; }   // 原版 FUN_0203D284
        if (item.Category == 11) { reason = "底盘"; return false; }
        if ((item.Flags >> 8) == 2) { reason = "禁止出售"; return false; }
        return true;
    }

    /// <summary>
    /// 检查原版的静态禁售条件并计算单项报价。数量和持有来源由调用方校验。
    /// </summary>
    /// <remarks>
    /// FUN_0203E918 先按件截断到 3/4 原价，印章店再乘数量并整除 100。
    /// 此处只报价。装备是否装在车上、车辆类型和实例限制由原版店内分支检查。
    /// </remarks>
    internal static SaleQuote? QuoteSaleItem(int itemId, int quantity)
    {
        var item = NativeItemCatalog.Get(itemId);
        if (quantity <= 0 || !EvaluateSellable(item, out _))
            return null;

        int unitPrice = item.Price * 3 / 4;
        // 开放全物品可售后会碰到原价 0/1 的物品（卖价算出来为 0），避免下面除零，按 0 元报价。
        if (unitPrice > 0 && quantity > int.MaxValue / unitPrice)
            return null;

        int total = unitPrice * quantity;
        return new SaleQuote(itemId, quantity, unitPrice, total, total / 100);
    }

    /// <summary>
    /// 原版 <c>FUN_0203FC2C</c> 的类别编码 → <see cref="ItemCategory"/> 的映射。
    /// 由 <c>FUN_02075BC4</c> 的类别对象虚表实读确认（slot2 存档）：
    /// r1=0→0x0219FC78 道具(Special)、r1=1→0x0219F918 回复(Recovery)、
    /// r1=2→0x0219F960 战斗(Battle)、r1=3→0x0219FF6C 装备(Equipment)。
    /// </summary>
    internal static int GameCategoryToItemCategory(int gameCategory) => gameCategory switch
    {
        0 => (int)ItemCategory.Special,
        1 => (int)ItemCategory.Recovery,
        2 => (int)ItemCategory.Battle,
        3 => (int)ItemCategory.Equipment,
        _ => -1,
    };

    /// <summary>
    /// 按背包四类之一构建可卖物品行，行序与槽序一致，<c>SelectionCode</c> 等于原版
    /// <c>FUN_0203FC2C</c> 的返回编码（原始槽号 <c>item.Slot</c>）。
    /// <c>FUN_02075BC4</c> 调用的类别虚表函数（如 <c>FUN_0207679C</c>）把选中编码直接当作
    /// 背包数组的原始槽号索引，因此必须回传原始槽号而非非空槽顺序号，否则卖 A 会显示成 B。
    /// </summary>
    /// <param name="bag">背包快照（<see cref="NativeInventoryService.FromLiveRam"/> 或 FromStateFile）。</param>
    /// <param name="category">0=恢复 1=战斗 2=特殊 3=装备，与 UI 的 item_category 一致。</param>
    internal static IReadOnlyList<SaleRow> BuildBagSaleRows(InventorySnapshot bag, int category)
    {
        IReadOnlyList<NativeItem> slots = category switch
        {
            0 => bag.Recovery,
            1 => bag.Battle,
            2 => bag.Special,
            3 => bag.Equipment,
            _ => [],
        };
        var rows = new List<SaleRow>();
        foreach (NativeItem item in slots)
        {
            if (item.ItemId == 0) continue;
            NativeItemCatalogEntry? entry = NativeItemCatalog.Get(item.ItemId);
            SaleQuote? quote = QuoteSaleItem(item.ItemId, item.Quantity);
            rows.Add(new SaleRow(
                SaleSourceKind.Bag,
                category,
                item.Slot,
                item.Slot,
                item.ItemId,
                entry?.Name ?? NativeItemInfoService.Get(item.ItemId).Name,
                item.Quantity,
                quote?.UnitPrice ?? 0,
                quote?.TotalPrice ?? 0,
                quote?.EarnedStamps ?? 0,
                quote is not null,
                quote is null ? (EvaluateSellable(entry, out var r) ? null : r) : null));
        }
        return rows;
    }

    /// <summary>按车辆索引构建货仓+装备的可卖行，固定 27 行 = 18 货仓(前两页) + 9 装备(第三页)，
    /// 空槽也占位（<c>ItemId==0</c>、<c>Sellable=false</c>），与原版 <c>FUN_0203E774</c> 建表顺序一致。
    /// 返回编码与原版 <c>FUN_0204B3BE..0x0204B3F2</c> 一致：
    /// 低字节为槽序，高字节 0=装备槽(9)、1=货仓槽(18)。
    /// </summary>
    internal static IReadOnlyList<SaleRow> BuildVehicleSaleRows(int vehicleId) =>
        BuildVehicleSaleRows(NativeGameMemory.ReadLiveRam(), vehicleId);

    internal static uint GetVehicleSaleRecordAddress(SaleRow row)
    {
        uint offset = (row.SelectionCode & 0x100) != 0 ? 0xC8u : 0x14u;
        return VehicleBase + (uint)row.SourceId * VehicleStride + offset + (uint)row.Slot * 0x14u;
    }

    internal static IReadOnlyList<SaleRow> BuildVehicleSaleRows(byte[] ram, int vehicleId)
    {
        var rows = new List<SaleRow>();
        if (vehicleId is < 0 or >= 12) return rows;
        uint baseAddr = VehicleBase + (uint)vehicleId * VehicleStride;
        int cargoCapacity = Math.Clamp(NativeGameMemory.ReadU8(ram, baseAddr + VehicleCapacityOffset), 0, VehicleCargoMax);
        // 前两页：货仓 18 格（+0xC8 + slot*0x14），高字节 1；超出当前容量的格子标记为「未开启」。
        for (int slot = 0; slot < VehicleCargoMax; slot++)
        {
            if (slot >= cargoCapacity)
            {
                rows.Add(new SaleRow(SaleSourceKind.Vehicle, vehicleId, slot, 0x100 | slot,
                    0, "", 0, 0, 0, 0, false, LockedSlotReason));
                continue;
            }
            AddVehicleRow(rows, ram, baseAddr + 0xC8u + (uint)slot * 0x14u, vehicleId, 0x100 | slot, slot);
        }
        // 第三页：装备 9 格（+0x14 + slot*0x14），高字节 0
        for (int slot = 0; slot < VehicleEquipSlots; slot++)
            AddVehicleRow(rows, ram, baseAddr + 0x14u + (uint)slot * 0x14u, vehicleId, slot, slot);
        return rows;
    }

    private static void AddVehicleRow(List<SaleRow> rows, byte[] ram, uint addr, int vehicleId, int selectionCode, int slot)
    {
        int itemId = NativeGameMemory.ReadU16(ram, addr);
        if (itemId == 0)
        {
            rows.Add(new SaleRow(SaleSourceKind.Vehicle, vehicleId, slot, selectionCode,
                0, "", 0, 0, 0, 0, false, EmptySlotReason));
            return;
        }
        NativeItemCatalogEntry? entry = NativeItemCatalog.Get(itemId);
        SaleQuote? quote = QuoteSaleItem(itemId, 1);
        rows.Add(new SaleRow(
            SaleSourceKind.Vehicle,
            vehicleId,
            slot,
            selectionCode,
            itemId,
            entry?.Name ?? NativeItemInfoService.Get(itemId).Name,
            1,
            quote?.UnitPrice ?? 0,
            quote?.TotalPrice ?? 0,
            quote?.EarnedStamps ?? 0,
            quote is not null,
            quote is null ? (EvaluateSellable(entry, out var r) ? null : r) : null,
            NativeGameMemory.ReadU16(ram, addr + 0x12)));
    }

    /// <summary>读取战车名（8 个 u16 字形）与编号，供下屏战车模式标题栏使用。</summary>
    internal static (string Name, string No) ReadVehicleTitle(int vehicleId)
    {
        if (vehicleId is < 0 or >= 12) return ("", "NO. 5");
        byte[] ram = NativeGameMemory.ReadLiveRam();
        uint baseAddr = VehicleBase + (uint)vehicleId * VehicleStride;
        var glyphs = new ushort[8];
        for (int i = 0; i < glyphs.Length; i++)
            glyphs[i] = NativeGameMemory.ReadU16(ram, baseAddr + (uint)i * 2);
        string name = NativeGlyphMap.Decode(glyphs);
        return (string.IsNullOrWhiteSpace(name) ? $"战车{vehicleId + 1}" : name, $"NO. {vehicleId + 1}");
    }

    /// <summary>批量结算结果，供自绘汇总提示与原版奖品发放。</summary>
    internal sealed record BatchSaleResult(int TotalPrice, int EarnedStamps, int ItemCount, int StampTotal);

    /// <summary>一档可发放的印章奖品（下标与 <c>0x020FDE40</c> 门槛表一致）。</summary>
    internal sealed record StampRewardGrant(int Index, int ItemId, int RequiredStamps);

    /// <summary>
    /// 一次性结算所有已标 OK 的物品（每行按玩家选定的数量），复刻原版
    /// <c>FUN_0204B578..0x0204B638</c> 的加钱、扣库存与印章累计：
    /// <list type="bullet">
    /// <item>金额 = Σ(单件卖价 × 选定数量)，单件卖价 = 原价×3/4（<c>FUN_0203E918</c>）；</item>
    /// <item>金钱 <c>0x0219F768</c> 加总金额，上限 0x7FFFFFFF（0x0219F76C 是虚表指针，切勿写入）；</item>
    /// <item>背包扣选定数量，车辆清空对应槽；</item>
    /// <item>印章 = 总金额 ÷ 100，累计到 <c>0x0219F7BE</c>（u16 上限 65535）。</item>
    /// </list>
    /// 奖品发放不在本方法内直接改背包，而由调用方按 <see cref="GetClaimableRewards"/> 调原版
    /// <c>FUN_0204B01C</c>（显示获得奖品对话、正确入包并递增 <c>0x0219F7D3</c>）。
    /// </summary>
    /// <param name="countsStamps">是否累计印章（印章店 true，普通商店 false）。</param>
    internal static BatchSaleResult SettleBatchSale(IReadOnlyList<(SaleRow Row, int Qty)> picked, bool countsStamps = true)
    {
        int totalPrice = 0;
        var sold = new List<(SaleRow Row, int Qty)>();
        foreach (var (row, qty) in picked)
        {
            if (row.ItemId == 0 || !row.Sellable || qty <= 0) continue;
            int actualQty = Math.Min(qty, row.SourceKind == SaleSourceKind.Bag ? row.Quantity : 1);
            if (actualQty <= 0) continue;
            totalPrice += row.UnitPrice * actualQty;
            sold.Add((row, actualQty));
        }
        int currentStamps = NativeGameMemory.ReadU16(NativeGameMemory.ReadLiveRam(), StampTotalAddress);
        if (sold.Count == 0)
            return new BatchSaleResult(0, 0, 0, currentStamps);

        // 1) 加钱：0x0219F768 是单个 32 位金额，上限 0x7FFFFFFF。
        byte[] ram = NativeGameMemory.ReadLiveRam();
        long money = NativeGameMemory.ReadU32(ram, MoneyAddress);
        money = Math.Min(money + totalPrice, MoneyMax);
        NativeGameMemory.WriteU32(ram, MoneyAddress, (uint)money);

        // 2) 扣库存：背包按选定数量减；车辆清空对应槽。
        foreach (var (row, qty) in sold)
        {
            if (row.SourceKind == SaleSourceKind.Bag)
            {
                int remain = Math.Max(0, row.Quantity - qty);
                NativeInventoryService.SetQuantity(row.SourceId, row.Slot, remain);
            }
            else
            {
                uint baseAddr = VehicleBase + (uint)row.SourceId * VehicleStride;
                uint slotAddr = (row.SelectionCode & 0x100) != 0
                    ? baseAddr + 0xC8u + (uint)row.Slot * 0x14u
                    : baseAddr + 0x14u + (uint)row.Slot * 0x14u;
                NativeGameMemory.WriteU16(NativeGameMemory.ReadLiveRam(), slotAddr, 0);
            }
        }

        // 3) 印章 = 总价 ÷ 100，累计到 0x0219F7BE（u16 上限 65535）；仅积分店累计。
        int earnedStamps = countsStamps ? totalPrice / 100 : 0;
        int stamps = currentStamps;
        if (countsStamps)
        {
            stamps = Math.Min(stamps + earnedStamps, StampTotalMax);
            NativeGameMemory.WriteU16(NativeGameMemory.ReadLiveRam(), StampTotalAddress, (ushort)stamps);
        }

        return new BatchSaleResult(totalPrice, earnedStamps, sold.Count, stamps);
    }

    /// <summary>
    /// 按当前累计印章列出所有达标未发放的奖品档位（从 <c>0x0219F7D3</c> 下一档起按门槛表顺序）。
    /// 与 <c>0x0204B600..0x0204B638</c> 的判定一致：门槛 ≤ 印章 才可发放。
    /// </summary>
    internal static IReadOnlyList<StampRewardGrant> GetClaimableRewards(int stamps)
    {
        var grants = new List<StampRewardGrant>();
        byte[] ram = NativeGameMemory.ReadLiveRam();
        int next = Math.Clamp((int)(sbyte)NativeGameMemory.ReadU8(ram, NextRewardIndexAddress), 0, RewardCount);
        while (next < RewardCount)
        {
            uint row = RewardTableAddress + (uint)next * 4;
            int required = NativeGameMemory.ReadU16(ram, row + 2);
            if (stamps < required) break;
            int itemId = NativeGameMemory.ReadU16(ram, row);
            if (itemId == 0) break;
            grants.Add(new StampRewardGrant(next, itemId, required));
            next++;
        }
        return grants;
    }
}
