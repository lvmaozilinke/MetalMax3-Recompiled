using MetalMax3.NativeGame.Entity.Item;
using MetalMax3.NativeGame.Entity.Vehicle;
using MetalMax3.NativeGame.Service;
using NTRModern;

namespace MetalMax3;

/// <summary>
/// 联机对战模式规则校验器：建房或加入房间前检查当前队伍/战车是否满足目标模式限制。
/// </summary>
internal static class WanModeValidator
{
    public const string ModeFree = "free";
    public const string ModeTank100T = "tank_100t";
    public const string ModeBikeOnly = "bike_only";
    public const string ModeOnFoot = "on_foot";
    public const string ModeTrade = "trade";

    public const int MaxTank100THundredths = 10000; // 100.00t

    public static string NormalizeMode(string? modeId)
    {
        string m = (modeId ?? "").Trim().ToLowerInvariant();
        return m switch
        {
            ModeFree => ModeFree,
            ModeTank100T => ModeTank100T,
            ModeBikeOnly => ModeBikeOnly,
            ModeOnFoot => ModeOnFoot,
            ModeTrade => ModeTrade,
            _ => ModeFree,
        };
    }

    public static string GetModeLabel(string? modeId) => NormalizeMode(modeId) switch
    {
        ModeTank100T => "战车 100T 限制战",
        ModeBikeOnly => "摩托限定战",
        ModeOnFoot => "白刃战（徒步）",
        ModeTrade => "道具 / 战车交换",
        _ => "无限制战",
    };

    private static bool IsBikeChassis(int chassisItemId) =>
        chassisItemId is (>= 1198 and <= 1220) or (>= 1257 and <= 1278);

    /// <summary>
    /// 校验当前运行中主存里的队伍载具是否符合指定联机模式。
    /// 若尚未启动游戏或不在大世界/存档中，则放行并返回提醒文案。
    /// </summary>
    public static bool ValidateLiveParty(string? modeId, bool gameRunning, out string message)
    {
        string mode = NormalizeMode(modeId);
        if (mode is ModeFree or ModeTrade)
        {
            message = "";
            return true;
        }

        if (!gameRunning || WanHooks.MainRam is null)
        {
            message = $"已选择「{GetModeLabel(mode)}」，进入游戏后请确保队伍符合模式规则。";
            return true;
        }

        try
        {
            IReadOnlyList<NativeVehicleInfo> vehicles = NativeVehicleService.FromLiveRam();
            if (mode == ModeOnFoot)
            {
                if (vehicles.Count > 0)
                {
                    message = $"白刃战禁止带车参战（当前队伍有 {vehicles.Count} 辆载具），请先在车库寄存车辆。";
                    return false;
                }

                message = "";
                return true;
            }

            if (mode == ModeBikeOnly)
            {
                foreach (var v in vehicles)
                {
                    if (v.ChassisItemId != 0 && !IsBikeChassis(v.ChassisItemId))
                    {
                        message = $"摩托限定战仅允许摩托车参战，当前队伍包含非摩托载具「{v.Name}」。";
                        return false;
                    }
                }

                message = "";
                return true;
            }

            if (mode == ModeTank100T)
            {
                int totalHundredths = 0;
                foreach (var v in vehicles)
                {
                    foreach (var eq in v.EquipmentSlots)
                    {
                        if (eq.ItemId != 0)
                        {
                            totalHundredths += VehicleEquipmentCatalog.Get(eq.ItemId)?.WeightHundredths ?? 0;
                        }
                    }

                    foreach (var cargo in v.CargoItems)
                    {
                        if (cargo.ItemId != 0)
                        {
                            totalHundredths += NativeItemInfoService.Get(cargo.ItemId)?.WeightHundredths ?? 0;
                        }
                    }
                }

                if (totalHundredths > MaxTank100THundredths)
                {
                    message = $"当前战车总重 {totalHundredths / 100.0:F2}t，超过「战车 100T 限制战」上限（100.00t）。";
                    return false;
                }

                message = "";
                return true;
            }

            message = "";
            return true;
        }
        catch
        {
            message = $"已选择「{GetModeLabel(mode)}」，读取当前队伍失败，进入对局前请确认存档符合规则。";
            return true;
        }
    }
}
