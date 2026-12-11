using System.Diagnostics;
using NTRModern;
using Polygon = NTRModern.GeometryEngine.Polygon;
using RenderingInput = NTRModern.VideoFrame.RenderingInput;
using Vertex = NTRModern.GeometryEngine.Vertex;

namespace NDSRenderer;

/// <summary>
/// 路线 1 Phase 3:3D 帧间插值器(60 / 120Hz 平滑渲染)。
/// <para>
/// 维护最近两个<em>不同</em>的 3D 场景快照(<c>_prev</c> / <c>_curr</c>),按“身份键 + 屏幕位移”把两帧的多边形
/// 一一配对,再由 <see cref="BuildInterpolated"/> 在两者之间做线性插值,让 30fps 的大世界场景在 60/120Hz
/// 显示器上仍然平滑。整个功能默认关闭,只有 <see cref="FrameRenderer.InterpolationEnabled"/> 为 <c>true</c>
/// 时才会被调用;关闭时本类完全不参与,原版路径零额外开销。
/// </para>
/// <para>
/// 线程模型:<see cref="OnSubmit"/> 在模拟器线程(<see cref="Video.FrameFinished"/>)里调用,
/// <see cref="BuildInterpolated"/> 在渲染线程里调用。渲染线程必须持有 <see cref="SyncRoot"/> 才能安全使用
/// <see cref="BuildInterpolated"/> 交出的列表(列表会被下一次提交复用/覆盖)。
/// </para>
/// </summary>
internal sealed class FrameInterpolator
{
    /// <summary>顺序优先的搜索窗口半径:优先在 <c>[i - 32, i + 32]</c> 内找配对,避免跨屏/跨层误配。</summary>
    private const int MatchingWindow = 32;

    /// <summary>防鬼影位移闸门基数(乘以 3D 内部渲染倍率)。超过这个位移的多边形不参与配对。</summary>
    private const int BaseMaxDisplacement = 36;

    /// <summary>主列表配对率下限(百分比)。低于此值说明在切屏 / 进出战斗 / 开菜单,直接停用插值。</summary>
    private const int MinMainPairPercent = 25;

    private const double MinSceneMs = 12.0;
    private const double MaxSceneMs = 80.0;
    private const double DefaultSceneMs = 1000.0 / 60.0;

    /// <summary>场景间隔的指数平滑系数。</summary>
    private const double DurationSmoothing = 0.25;

    /// <summary>一个输出多边形:当前场景里的一个多边形,加上它在上一场景里的配对对象。</summary>
    private sealed class Slot
    {
        /// <summary>当前场景的多边形(只读快照,不会被修改)。</summary>
        public Polygon? Current;

        /// <summary>上一场景里配对成功的多边形;为 <c>null</c> 表示未配对(保持 <see cref="Current"/> 原样)。</summary>
        public Polygon? Previous;

        /// <summary>未配对时预展开的当前帧顶点(按多边形独立展开,和 <see cref="Output"/> 的索引一一对应)。</summary>
        public Vertex[]? StaticVertices;

        /// <summary>复用的输出多边形:<c>Vertices</c> / <c>Depths</c> 数组逐帧就地改写。</summary>
        public Polygon Output = null!;
    }

    private readonly object _lock = new();

    private readonly List<Slot> _mainSlots = [];
    private readonly List<Slot> _marginSlots = [];
    private readonly List<Vertex> _mainVertices = [];
    private readonly List<Polygon> _mainPolygons = [];
    private readonly List<Vertex> _marginVertices = [];
    private readonly List<Polygon> _marginPolygons = [];
    private bool[] _prevOccupied = new bool[256];

    private RenderingInput? _prev;
    private RenderingInput? _curr;
    private IReadOnlyList<Polygon>? _currPolygons;
    private long _tCurr;
    private double _sceneDurationTicks = Stopwatch.Frequency * DefaultSceneMs / 1000.0;
    private bool _hasSceneDuration;

    /// <summary>配对表的同步根。渲染线程读插值结果时必须持有它。</summary>
    public object SyncRoot => _lock;

    /// <summary>上一帧与当前帧是否可插值(受防鬼影闸门控制)。</summary>
    public bool CanInterpolate { get; private set; }

    /// <summary>当前场景快照提交时的 <see cref="Stopwatch"/> 时间戳。</summary>
    public long CurrTimestamp => _tCurr;

    /// <summary>平滑后的场景间隔,单位是 <see cref="Stopwatch"/> tick(已 clamp 到 12ms..80ms)。</summary>
    public double SceneDurationTicks => _sceneDurationTicks;

    /// <summary>当前场景的 <c>SWAP_BUFFERS</c> 参数,用于插值后的透明度排序。</summary>
    public uint? CurrSwapParameters => _curr?.SwapParameters;

    /// <summary>清空全部状态(关闭/重新开启插值时调用)。</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _prev = null;
            _curr = null;
            _currPolygons = null;
            _tCurr = 0;
            _hasSceneDuration = false;
            _sceneDurationTicks = Stopwatch.Frequency * DefaultSceneMs / 1000.0;
            CanInterpolate = false;
            _mainSlots.Clear();
            _marginSlots.Clear();
            _mainVertices.Clear();
            _mainPolygons.Clear();
            _marginVertices.Clear();
            _marginPolygons.Clear();
        }
    }

    /// <summary>
    /// 提交一帧的 3D 场景快照。<paramref name="nowTicks"/> 是 <see cref="Stopwatch.GetTimestamp"/> 的值,
    /// <paramref name="scale3D"/> 是当前 3D 内部渲染倍率(1 / 2 / 4),用于缩放位移闸门。
    /// 若多边形列表与当前场景是同一个引用(这一帧没有新的 <c>SWAP_BUFFERS</c>),直接返回:
    /// 不覆盖 <c>_prev</c> / <c>_curr</c>,也不重置时间戳。
    /// </summary>
    public void OnSubmit(RenderingInput incoming, long nowTicks, int scale3D)
    {
        lock (_lock)
        {
            if (_curr is null || _currPolygons is null)
            {
                _curr = incoming;
                _currPolygons = incoming.Polygons;
                _tCurr = nowTicks;
                _prev = null;
                CanInterpolate = false;
                return;
            }

            if (ReferenceEquals(incoming.Polygons, _currPolygons))
            {
                // 重复帧(没有新的 SWAP_BUFFERS):保持 _prev / _curr 与 _tCurr 不动。
                return;
            }

            AccumulateSceneDuration(nowTicks - _tCurr);

            _prev = _curr;
            _curr = incoming;
            _currPolygons = incoming.Polygons;
            _tCurr = nowTicks;

            RebuildPairing(scale3D);
        }
    }

    /// <summary>
    /// 按 <paramref name="alpha"/> ∈ [0, 1] 生成插值后的多边形:配对多边形逐顶点插值
    /// <c>ScreenX</c> / <c>ScreenY</c> 与 <c>Depths[k]</c>(UV / 颜色 / W 保持当前帧不变),
    /// 未配对多边形原样保留当前帧。顶点按多边形独立展开进复用列表,互不覆盖,也尽量不产生 GC。
    /// </summary>
    public void BuildInterpolated(
        float alpha,
        out IReadOnlyList<Vertex> mainVertices,
        out IReadOnlyList<Polygon> mainPolygons,
        out IReadOnlyList<Vertex> marginVertices,
        out IReadOnlyList<Polygon> marginPolygons)
    {
        lock (_lock)
        {
            if (!CanInterpolate || _curr is null || _prev is null)
            {
                // 不可插值时给出当前帧原样快照(调用方据此安全回落)。
                var current = _curr;
                mainVertices = current?.Vertices ?? Array.Empty<Vertex>();
                mainPolygons = current?.Polygons ?? Array.Empty<Polygon>();
                marginVertices = current?.MarginVertices ?? Array.Empty<Vertex>();
                marginPolygons = current?.MarginPolygons ?? Array.Empty<Polygon>();
                return;
            }

            alpha = float.IsNaN(alpha) ? 0f : Math.Clamp(alpha, 0f, 1f);
            BuildSlots(_mainSlots, _mainVertices, _mainPolygons, alpha, _curr.Vertices, _prev.Vertices);
            BuildSlots(_marginSlots, _marginVertices, _marginPolygons, alpha, _curr.MarginVertices, _prev.MarginVertices);
            mainVertices = _mainVertices;
            mainPolygons = _mainPolygons;
            marginVertices = _marginVertices;
            marginPolygons = _marginPolygons;
        }
    }

    /// <summary>把新场景间隔平滑进 <see cref="_sceneDurationTicks"/>。</summary>
    private void AccumulateSceneDuration(long deltaTicks)
    {
        double milliseconds = deltaTicks * 1000.0 / Stopwatch.Frequency;
        if (double.IsNaN(milliseconds) || milliseconds <= 0)
        {
            milliseconds = DefaultSceneMs;
        }

        milliseconds = Math.Clamp(milliseconds, MinSceneMs, MaxSceneMs);
        double ticks = milliseconds * Stopwatch.Frequency / 1000.0;
        if (!_hasSceneDuration)
        {
            _sceneDurationTicks = ticks;
            _hasSceneDuration = true;
            return;
        }

        _sceneDurationTicks = (_sceneDurationTicks * (1.0 - DurationSmoothing)) + (ticks * DurationSmoothing);
    }

    /// <summary>重建主列表 / 边距列表的配对表,并更新 <see cref="CanInterpolate"/>。</summary>
    private void RebuildPairing(int scale3D)
    {
        var current = _curr;
        var previous = _prev;
        if (current is null || previous is null || current.Polygons.Count == 0 || previous.Polygons.Count == 0)
        {
            CanInterpolate = false;
            return;
        }

        int maxDisplacement = BaseMaxDisplacement * Math.Max(1, scale3D);
        int paired = BuildSlotList(current.Polygons, current.Vertices, previous.Polygons, previous.Vertices, _mainSlots, maxDisplacement);
        if (paired == 0 || (paired * 100) < (current.Polygons.Count * MinMainPairPercent))
        {
            // 切屏 / 进出战斗 / 开菜单:配对率过低,继续插值会出现残影,直接停用。
            CanInterpolate = false;
            return;
        }

        BuildSlotList(current.MarginPolygons, current.MarginVertices, previous.MarginPolygons, previous.MarginVertices, _marginSlots, maxDisplacement);
        CanInterpolate = true;
    }

    /// <summary>
    /// 为一组多边形建立配对表。身份键为
    /// <c>(TextureParameters, PaletteBase, Attributes &amp; 0xFFFF, Vertices.Length)</c>;
    /// 在同一顺序窗口内挑“未被占用 + 键相同 + 最大屏幕位移在闸门内”且位移最小的候选。
    /// 返回配对成功的数量。
    /// </summary>
    private int BuildSlotList(
        IReadOnlyList<Polygon> currentPolygons,
        IReadOnlyList<Vertex> currentVertices,
        IReadOnlyList<Polygon> previousPolygons,
        IReadOnlyList<Vertex> previousVertices,
        List<Slot> slots,
        int maxDisplacement)
    {
        int currentCount = currentPolygons.Count;
        int previousCount = previousPolygons.Count;
        EnsureOccupiedCapacity(previousCount);
        Array.Clear(_prevOccupied, 0, previousCount);

        int paired = 0;
        int used = 0;
        for (int i = 0; i < currentCount; i++)
        {
            var currentPolygon = currentPolygons[i];
            int best = -1;
            int bestDisplacement = int.MaxValue;
            int start = Math.Max(0, i - MatchingWindow);
            int end = Math.Min(previousCount - 1, i + MatchingWindow);
            for (int j = start; j <= end; j++)
            {
                if (_prevOccupied[j])
                {
                    continue;
                }

                var candidate = previousPolygons[j];
                if (!SameIdentity(currentPolygon, candidate))
                {
                    continue;
                }

                int displacement = MaxDisplacement(currentPolygon, currentVertices, candidate, previousVertices);
                if (displacement > maxDisplacement || displacement >= bestDisplacement)
                {
                    continue;
                }

                bestDisplacement = displacement;
                best = j;
                if (displacement == 0)
                {
                    break;
                }
            }

            if (best >= 0)
            {
                _prevOccupied[best] = true;
                paired++;
            }

            var slot = RentSlot(slots, used++);
            ConfigureSlot(slot, currentPolygon, currentVertices, best >= 0 ? previousPolygons[best] : null);
        }

        if (slots.Count > used)
        {
            // 多边形数量变少(场景切换)时截断配对表;同一批 Slot 的数组池由下一次扩张自然复用。
            slots.RemoveRange(used, slots.Count - used);
        }

        return paired;
    }

    private static Slot RentSlot(List<Slot> slots, int index)
    {
        if (index < slots.Count)
        {
            return slots[index];
        }

        var slot = new Slot();
        slots.Add(slot);
        return slot;
    }

    /// <summary>配置一个输出槽,并尽量复用上一次的 <see cref="Slot.Output"/> 数组。</summary>
    private static void ConfigureSlot(Slot slot, Polygon current, IReadOnlyList<Vertex> currentVertices, Polygon? previous)
    {
        int count = current.Vertices.Length;
        var previousOutput = slot.Output;
        int[] indices = previousOutput is not null && previousOutput.Vertices.Length == count ? previousOutput.Vertices : new int[count];
        int[] depths = previousOutput is not null && previousOutput.Depths.Length == count ? previousOutput.Depths : new int[count];

        slot.Current = current;
        slot.Previous = previous;
        slot.Output = new Polygon(
            current.Attributes,
            current.TextureParameters,
            current.PaletteBase,
            indices,
            current.IsFrontFacing,
            depths,
            // W 不参与插值,归一化 W 直接共享当前帧的数组,避免逐帧复制。
            current.NormalizedWs);

        if (previous is not null)
        {
            slot.StaticVertices = null;
            return;
        }

        // 未配对:把当前帧的顶点按多边形独立展开并缓存,后续每帧只需复制进输出列表。
        var statics = slot.StaticVertices;
        if (statics is null || statics.Length != count)
        {
            statics = new Vertex[count];
            slot.StaticVertices = statics;
        }

        var currentIndices = current.Vertices;
        for (int v = 0; v < count; v++)
        {
            statics[v] = currentVertices[currentIndices[v]];
        }
    }

    /// <summary>把配对表展开成最终的顶点 / 多边形列表(顶点按多边形独立展开,索引连续)。</summary>
    private static void BuildSlots(
        List<Slot> slots,
        List<Vertex> vertices,
        List<Polygon> polygons,
        float alpha,
        IReadOnlyList<Vertex> currentVertices,
        IReadOnlyList<Vertex> previousVertices)
    {
        vertices.Clear();
        polygons.Clear();
        for (int s = 0; s < slots.Count; s++)
        {
            var slot = slots[s];
            var current = slot.Current;
            var output = slot.Output;
            if (current is null || output is null)
            {
                continue;
            }

            var currentIndices = current.Vertices;
            var currentDepths = current.Depths;
            var outputIndices = output.Vertices;
            var outputDepths = output.Depths;
            int count = currentIndices.Length;
            int baseIndex = vertices.Count;

            var previous = slot.Previous;
            if (previous is not null)
            {
                var previousIndices = previous.Vertices;
                var previousDepths = previous.Depths;
                for (int v = 0; v < count; v++)
                {
                    var here = currentVertices[currentIndices[v]];
                    var there = previousVertices[previousIndices[v]];
                    vertices.Add(here with
                    {
                        ScreenX = Interpolate(there.ScreenX, here.ScreenX, alpha),
                        ScreenY = Interpolate(there.ScreenY, here.ScreenY, alpha),
                    });
                    outputDepths[v] = Interpolate(previousDepths[v], currentDepths[v], alpha);
                    outputIndices[v] = baseIndex + v;
                }
            }
            else
            {
                var statics = slot.StaticVertices;
                for (int v = 0; v < count; v++)
                {
                    vertices.Add(statics is not null && v < statics.Length ? statics[v] : currentVertices[currentIndices[v]]);
                    outputDepths[v] = currentDepths[v];
                    outputIndices[v] = baseIndex + v;
                }
            }

            polygons.Add(output);
        }
    }

    /// <summary>线性插值:0 返回上一场景,1 返回当前场景。</summary>
    private static int Interpolate(int from, int to, float alpha)
    {
        if (from == to || alpha <= 0f)
        {
            return from;
        }

        if (alpha >= 1f)
        {
            return to;
        }

        return from + (int)MathF.Round((to - from) * alpha);
    }

    /// <summary>两个多边形的顶点最大屏幕位移(按顶点序号对应,取 X/Y 的最大分量)。</summary>
    private static int MaxDisplacement(Polygon current, IReadOnlyList<Vertex> currentVertices, Polygon previous, IReadOnlyList<Vertex> previousVertices)
    {
        int max = 0;
        var currentIndices = current.Vertices;
        var previousIndices = previous.Vertices;
        for (int v = 0; v < currentIndices.Length; v++)
        {
            var here = currentVertices[currentIndices[v]];
            var there = previousVertices[previousIndices[v]];
            int dx = here.ScreenX - there.ScreenX;
            int dy = here.ScreenY - there.ScreenY;
            if (dx < 0)
            {
                dx = -dx;
            }

            if (dy < 0)
            {
                dy = -dy;
            }

            if (dx > max)
            {
                max = dx;
            }

            if (dy > max)
            {
                max = dy;
            }
        }

        return max;
    }

    private static bool SameIdentity(Polygon a, Polygon b) =>
        a.TextureParameters == b.TextureParameters &&
        a.PaletteBase == b.PaletteBase &&
        (a.Attributes & 0xFFFFu) == (b.Attributes & 0xFFFFu) &&
        a.Vertices.Length == b.Vertices.Length;

    private void EnsureOccupiedCapacity(int count)
    {
        if (_prevOccupied.Length < count)
        {
            int size = _prevOccupied.Length;
            while (size < count)
            {
                size *= 2;
            }

            _prevOccupied = new bool[size];
        }
    }
}
