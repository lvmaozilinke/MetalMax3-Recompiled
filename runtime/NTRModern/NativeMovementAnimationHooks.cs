namespace NTRModern;

/// <summary>
/// 八方向斜向移动会在一帧内分别请求两个轴。被墙挡住的轴会先清除行走标志并
/// 把动画计时清零，随后另一个成功轴又把行走标志置回，导致角色移动但动画停帧。
/// 这里记录同一动画帧内发生过的清除/行走请求，在动画更新前补回被临时清掉的计时。
/// 从待机重新起步时还要强制触发原版的模式变更初始化，否则会残留待机倒计时。
/// </summary>
public static class NativeMovementAnimationHooks
{
    private const uint LeaderSprite = 0x0219C9F0u;
    private const uint AnimFlagsOffset = 0x94u;
    private const uint AnimPhaseOffset = 0x90u;
    private const ushort LoopFlag = 0x4;

    private static bool _active;
    private static uint _sprite;
    private static ushort _flagsBefore;
    private static ushort _phaseBefore;
    private static bool _walkingBefore;
    private static bool _walkModeRequested;
    private static bool _walkModeCleared;

    /// <summary>
    /// Hooked at the entry of FUN_02032B14 (sprite animation loop-mode setter).
    /// The first setter call of a frame snapshots the animation phase before any
    /// blocked-axis clear can reset it.
    /// </summary>
    public static void ObserveAnimationModeSet(uint sprite, uint looping)
    {
        if (sprite != LeaderSprite)
            return;

        if (!_active || _sprite != sprite)
        {
            _active = true;
            _sprite = sprite;
            _flagsBefore = ARM9.Memory.Read16(sprite + AnimFlagsOffset);
            _phaseBefore = ARM9.Memory.Read16(sprite + AnimPhaseOffset);
            _walkingBefore = (_flagsBefore & LoopFlag) != 0;
            _walkModeRequested = false;
            _walkModeCleared = false;
        }

        if (looping != 0)
        {
            _walkModeRequested = true;
            return;
        }

        if ((ARM9.Memory.Read16(sprite + AnimFlagsOffset) & LoopFlag) != 0)
            _walkModeCleared = true;
    }

    /// <summary>
    /// Hooked at the entry of FUN_0202CC0C (leader sprite animation update).
    /// If one axis succeeded while another temporarily cleared the walk mode,
    /// restore the walking bit and the phase that the blocked axis discarded.
    /// When starting from idle, force the original mode-change initialization.
    /// </summary>
    public static void BeforeAnimationUpdate(uint sprite)
    {
        if (!_active || sprite != _sprite)
            return;

        if (_walkModeRequested && (_walkModeCleared || !_walkingBefore))
        {
            if (_walkingBefore)
            {
                // 已处于行走循环时，被挡轴的清除+成功轴的恢复原本都不会改变状态。
                // 恢复帧首的 flags，避免每次临时清除都置上 bit3 而强制动画逐帧推进。
                ARM9.Memory.Write16(sprite + AnimFlagsOffset, _flagsBefore);
                ARM9.Memory.Write32(sprite + AnimPhaseOffset, _phaseBefore);
            }
            else
            {
                // 从待机重新起步时，其他动画路径可能已经清掉了 bit3。
                // 强制置回模式变更位，让原版动画更新重新初始化步频倒计时和动作。
                ARM9.Memory.Write16(
                    sprite + AnimFlagsOffset,
                    (ushort)(_flagsBefore | LoopFlag | 8));
                ARM9.Memory.Write32(sprite + AnimPhaseOffset, _phaseBefore);
            }
        }

        _active = false;
        _sprite = 0;
        _walkModeRequested = false;
        _walkModeCleared = false;
    }
}
