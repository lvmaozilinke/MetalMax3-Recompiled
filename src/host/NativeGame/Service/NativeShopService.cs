using MetalMax3.NativeGame.Entity.Item;

namespace MetalMax3.NativeGame.Service;

/// <summary>读取商店共通卖价和印章店进度，供卖出窗口预览。</summary>
internal static class NativeShopService
{
    private const uint StampTotalAddress = 0x0219F7BE;
    private const uint RewardTableAddress = 0x020FDE40;
    private const int RewardCount = 24;

    internal const int StampTotalMax = ushort.MaxValue;

    internal sealed record SaleQuote(int ItemId, int Quantity, int UnitPrice, int TotalPrice, int EarnedStamps);
    internal sealed record StampReward(int ItemId, int RequiredStamps);
    internal sealed record StampProgress(int Total, int MaxTotal, IReadOnlyList<StampReward> Rewards);

    /// <summary>读取累计印章及奖励门槛。奖励门槛不表示礼品已领取。</summary>
    internal static StampProgress GetStampProgress() => ReadStampProgress(NativeGameMemory.ReadLiveRam());

    internal static StampProgress ReadStampProgress(byte[] ram)
    {
        var rewards = new StampReward[RewardCount];
        for (int i = 0; i < rewards.Length; i++)
        {
            uint row = RewardTableAddress + (uint)i * 4;
            rewards[i] = new StampReward(NativeGameMemory.ReadU16(ram, row),
                NativeGameMemory.ReadU16(ram, row + 2));
        }
        return new StampProgress(NativeGameMemory.ReadU16(ram, StampTotalAddress), StampTotalMax, rewards);
    }

    /// <summary>
    /// 检查原版的静态禁售条件并计算单项报价。数量和持有来源由调用方校验。
    /// </summary>
    /// <remarks>
    /// FUN_0203D284 拒绝原价不大于 2、底盘、物品记录 +0x09 等于 2。
    /// FUN_0203E918 先按件截断到 3/4 原价，印章店再乘数量并整除 100。
    /// 此处只报价。装备是否装在车上、车辆类型和实例限制由原版店内分支检查。
    /// </remarks>
    internal static SaleQuote? QuoteSaleItem(int itemId, int quantity)
    {
        var item = NativeItemCatalog.Get(itemId);
        if (quantity <= 0 || item is null || item.Price <= 2 || item.Category == 11 || (item.Flags >> 8) == 2)
            return null;

        int unitPrice = item.Price * 3 / 4;
        if (quantity > int.MaxValue / unitPrice)
            return null;

        int total = unitPrice * quantity;
        return new SaleQuote(itemId, quantity, unitPrice, total, total / 100);
    }
}
