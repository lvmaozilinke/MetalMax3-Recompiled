using System.Buffers;
using System.Diagnostics;
using NTRModern;

namespace NDSRenderer;

/// <summary>
/// 一段 GX 命令流里“用同一套矩阵设置绘制的一串命令”。
/// <para>
/// 它从命令流设置矩阵模式、或者在非矩阵操作之后重新加载/恢复矩阵的地方开始。
/// <see cref="Key"/> 覆盖 opcode 与多边形/纹理属性(不含 alpha 与多边形 ID,它们在物体淡出、前后遮挡变化时会变),
/// 因此同一物体在两个场景里即使矩阵(或顶点)动了,也能拿到相同的键。
/// </para>
/// </summary>
internal struct GxChunk
{
    /// <summary>FNV-1a 哈希键(覆盖 opcode、矩阵模式、纹理参数、调色板、多边形属性低 16 位)。</summary>
    public ulong Key;

    /// <summary>该 Chunk 在命令流里的首个 entry 下标。</summary>
    public int First;

    /// <summary>该 Chunk 覆盖的 entry 数。</summary>
    public int Entries;
}

/// <summary>
/// 一次 <see cref="GxCommandMatcher.PreparePlan"/> 预计算出的对齐结果:120Hz 渲染时每帧都要用到它,
/// 但 LCS 动态规划 / Chunk 切分 / 相机切镜判定只在这里算一次。
/// </summary>
internal sealed class GxMatchPlan
{
    /// <summary>是否发生了相机切镜。为 <c>true</c> 时整帧不做任何混合。</summary>
    public bool IsCameraCut { get; init; }

    /// <summary>
    /// 两帧里“命令流结构一致”的区间对。<c>Length</c> 为 entry 数,
    /// <c>PrevStart</c> / <c>CurrStart</c> 分别是上一帧 / 当前帧里的首个 entry 下标。
    /// </summary>
    public List<(int PrevStart, int CurrStart, int Length)> MatchedRanges { get; init; } = [];

    /// <summary>当前帧每条 entry 执行时的矩阵模式(<c>0..3</c>,即 <c>0x10</c> 命令的 <c>param &amp; 3</c>)。</summary>
    public byte[] CurrMatrixModes { get; init; } = [];

    /// <summary>当前帧里相机矩阵加载的位置(首个 Position / PositionAndVector 模式下的 <c>0x16</c> / <c>0x17</c>),无则 <c>-1</c>。</summary>
    public int CurrCameraIndex { get; init; } = -1;

    /// <summary>
    /// 两帧在对齐区间内、参数真的不同的矩阵命令条目数(调试与“是否在动”判断用)。
    /// 为 0 说明两帧几何完全相同(静止场景),此时混合也不会产生任何变化。
    /// </summary>
    public int ChangedMatrixParams { get; init; }

    /// <summary>空计划:不可插值。</summary>
    public static GxMatchPlan Empty { get; } = new();
}

/// <summary>
/// GX 命令流的对齐与矩阵混合(方案 A:命令流矩阵插值)。
/// <para>
/// 这是 <c>FFCCEOT-Recomp/runtime/src/gx_match.cpp</c> 的 C# 移植:先把两帧的命令流按“矩阵设置起点”切成
/// <see cref="GxChunk"/>,再用按 entry 数加权的 LCS 把两帧的 Chunk 对齐,最后只在对齐区间里把
/// <em>矩阵参数</em>从当前帧向上一帧混合——顶点数据不动,所以不会出现旧版逐顶点插值
/// 那种“顶点错配导致的残影”,性能也从“逐多边形配对 + 逐顶点插值”降到“每帧几十个矩阵命令”。
/// </para>
/// <para>
/// 矩阵参数是 1.19.12 定点数。两个场景之间位移超过阈值的矩阵命令属于“跳变”(切镜、瞬移),不混合:
/// 物体矩阵在被判定为跳变时保持当前帧原样,相机矩阵跳变则直接判定为切镜、整帧停止插值。
/// </para>
/// <para>
/// 物体矩阵的 3×3 部分用极分解拆成“旋转 × 缩放/剪切”,旋转走四元数最短弧 SLERP(逐元素插值会让
/// 转动物体在中间帧缩小:30° 转动在中点会缩 3.4%),缩放/剪切与平移走线性插值。
/// </para>
/// </summary>
internal static class GxCommandMatcher
{
    /// <summary>旋转/缩放元素上 0.5 的跳变阈值(1.19.12 定点数)。</summary>
    private const int JumpLinear = 0x800;

    /// <summary>平移元素上 16 个单位的跳变阈值(1.19.12 定点数)。</summary>
    private const int JumpTranslation = 0x10000;

    /// <summary>LCS 动态规划的规模上限(<c>n * m</c> 个单元),超过则放弃对齐,防止极端场景卡顿。</summary>
    private const long MaxAlignCells = 16_000_000;

    /// <summary>两帧之间转动超过 120° 视为跳变:接近 180° 时方向本身就无意义。</summary>
    private const double JumpAngle = 120.0 * Math.PI / 180.0;

    /// <summary>矩阵的“拉伸部分”(缩放与剪切)元素跳变阈值。</summary>
    private const double JumpStretch = 0.5;

    /// <summary>1.19.12 定点数的比例因子。</summary>
    private const double FixedScale = 4096.0;

    private const ulong FnvOffsetBasis = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;

    /// <summary>极分解牛顿迭代的轮数上限。</summary>
    private const int PolarIterations = 30;

    private enum Linear
    {
        /// <summary>已按“旋转 SLERP + 缩放/剪切线性”写好输出。</summary>
        Blended,

        /// <summary>跳变(缩放/剪切或转角超阈值),应保持当前帧原样。</summary>
        Jumped,

        /// <summary>退化矩阵 / 只有一侧是镜像:调用方改走逐元素线性插值。</summary>
        Unsupported,
    }

    /// <summary>GX 命令的参数个数(<c>0</c> 表示未知 opcode)。</summary>
    public static int ParamCount(byte op) => op switch
    {
        0x10 or 0x12 or 0x13 or 0x14 => 1,
        0x11 or 0x15 => 0,
        0x16 or 0x18 => 16,
        0x17 or 0x19 => 12,
        0x1A => 9,
        0x1B or 0x1C => 3,
        0x20 or 0x21 or 0x22 => 1,
        0x23 => 2,
        0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x29 or 0x2A or 0x2B => 1,
        0x30 or 0x31 or 0x32 or 0x33 => 1,
        0x34 => 32,
        0x40 => 1,
        0x41 => 0,
        0x50 or 0x60 => 1,
        0x70 => 3,
        0x71 => 2,
        0x72 => 1,
        _ => 0,
    };

    /// <summary>一条命令在命令流里占用的 entry 数:有多个参数就一条参数一个 entry,否则至少一个。</summary>
    public static int EntryCount(byte op)
    {
        int count = ParamCount(op);
        return count > 1 ? count : 1;
    }

    /// <summary>是否矩阵相关命令(<c>0x10..0x1C</c>)。</summary>
    public static bool IsMatrixOp(byte op) => op is >= 0x10 and <= 0x1C;

    /// <summary>是否自带参数、需要参与混合的矩阵命令(<c>0x16..0x1C</c>)。</summary>
    public static bool IsMatrixParamOp(byte op) => op is >= 0x16 and <= 0x1C;

    /// <summary>快速路径:两帧 entry 数相同且逐条 opcode 相同。</summary>
    public static bool SameOpcodes(ReadOnlySpan<GxEntry> a, ReadOnlySpan<GxEntry> b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }

        for (int i = 0; i < a.Length; i++)
        {
            if (a[i].Op != b[i].Op)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>取快照实际有效的 entry 区间(受 <see cref="GxSceneSnapshot.Count"/> 限制,并做防御性截断)。</summary>
    public static ReadOnlySpan<GxEntry> EntriesOf(GxSceneSnapshot snapshot)
    {
        var entries = snapshot.Entries;
        if (entries is null)
        {
            return ReadOnlySpan<GxEntry>.Empty;
        }

        int count = snapshot.Count;
        if (count <= 0)
        {
            return ReadOnlySpan<GxEntry>.Empty;
        }

        if (count > entries.Length)
        {
            count = entries.Length;
        }

        return entries.AsSpan(0, count);
    }

    /// <summary>
    /// 按“矩阵设置起点”把命令流切成 <see cref="GxChunk"/>,并为每段算 FNV-1a 键。
    /// 键覆盖 opcode、矩阵模式(<c>0x10</c>)、纹理参数(<c>0x2A</c>)、调色板(<c>0x2B</c>)
    /// 与多边形属性低 16 位(<c>0x29 &amp; 0xFFFF</c>,去掉会随淡出/遮挡变化的 alpha 与多边形 ID)。
    /// </summary>
    public static List<GxChunk> BuildChunks(ReadOnlySpan<GxEntry> e)
    {
        var chunks = new List<GxChunk>();
        byte prevOp = 0;
        ulong hash = 0;

        for (int i = 0; i < e.Length;)
        {
            byte op = e[i].Op;
            int n = Math.Min(EntryCount(op), e.Length - i);
            bool starts = op is 0x10 or 0x12 or 0x14 or 0x15 or 0x16 or 0x17;
            if (chunks.Count == 0 || (starts && !IsMatrixOp(prevOp)))
            {
                chunks.Add(new GxChunk { First = i });
                hash = FnvOffsetBasis;
            }

            hash = Mix(hash, op);
            if (op is 0x10 or 0x2A or 0x2B)
            {
                hash = Mix(hash, e[i].Param);
            }

            if (op == 0x29)
            {
                // 去掉 alpha 与多边形 ID:它们会随淡出、前后遮挡变化,但不代表换了一个物体。
                hash = Mix(hash, e[i].Param & 0xFFFFu);
            }

            var chunk = chunks[^1];
            chunk.Key = hash;
            chunk.Entries += n;
            chunks[^1] = chunk;

            prevOp = op;
            i += n;
        }

        return chunks;
    }

    /// <summary>
    /// 按 entry 数加权的 LCS 动态规划,把两帧的 Chunk 对齐。
    /// 返回 <c>(a 的 Chunk 下标, b 的 Chunk 下标)</c> 序列;规模超过 <see cref="MaxAlignCells"/> 时返回空。
    /// </summary>
    public static List<(int A, int B)> AlignChunks(List<GxChunk> a, List<GxChunk> b)
    {
        var result = new List<(int A, int B)>();
        int n = a.Count;
        int m = b.Count;
        if (n == 0 || m == 0 || (long)n * m > MaxAlignCells)
        {
            return result;
        }

        int stride = m + 1;
        int cells = (n + 1) * stride;
        uint[] dp = ArrayPool<uint>.Shared.Rent(cells);
        try
        {
            // dp[i][j]:a[i..] 与 b[j..] 能匹配上的 entry 总数。
            Array.Clear(dp, 0, cells);
            for (int i = n - 1; i >= 0; i--)
            {
                int row = i * stride;
                int nextRow = (i + 1) * stride;
                for (int j = m - 1; j >= 0; j--)
                {
                    dp[row + j] = a[i].Key == b[j].Key
                        ? dp[nextRow + j + 1] + (uint)b[j].Entries
                        : Math.Max(dp[nextRow + j], dp[row + j + 1]);
                }
            }

            for (int i = 0, j = 0; i < n && j < m;)
            {
                if (a[i].Key == b[j].Key && dp[i * stride + j] == dp[(i + 1) * stride + j + 1] + (uint)b[j].Entries)
                {
                    result.Add((i, j));
                    i++;
                    j++;
                }
                else if (dp[(i + 1) * stride + j] >= dp[i * stride + j + 1])
                {
                    i++;
                }
                else
                {
                    j++;
                }
            }
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(dp);
        }

        return result;
    }

    /// <summary>
    /// 预计算一帧的对齐计划(每个时间戳只算一次,不要在 120Hz 的渲染循环里重复调用):
    /// 相机切镜判定、匹配命令区间、当前帧每条 entry 的矩阵模式、相机矩阵位置。
    /// </summary>
    public static GxMatchPlan PreparePlan(GxSceneSnapshot prev, GxSceneSnapshot curr)
    {
        var a = EntriesOf(prev);
        var b = EntriesOf(curr);
        if (a.Length == 0 || b.Length == 0)
        {
            return GxMatchPlan.Empty;
        }

        int camB = CameraLoad(b);
        var modes = BuildMatrixModes(b);

        bool cameraCut = false;
        int camA = CameraLoad(a);
        if (camA >= 0 && camB >= 0 && b[camB].Op == a[camA].Op)
        {
            int lenA = EntryCount(a[camA].Op);
            int lenB = EntryCount(b[camB].Op);
            if (camB + lenB <= b.Length && camA + lenA <= a.Length)
            {
                cameraCut = Jumped(a, camA, b, camB, outside3x3: false);
            }
        }

        var ranges = new List<(int PrevStart, int CurrStart, int Length)>();
        if (SameOpcodes(a, b))
        {
            ranges.Add((0, 0, b.Length));
        }
        else
        {
            var ca = BuildChunks(a);
            var cb = BuildChunks(b);
            foreach (var (i, j) in AlignChunks(ca, cb))
            {
                // 只混合两侧 entry 数完全一致的区间:参数布局相同,逐条对应才有意义。
                if (ca[i].Entries == cb[j].Entries && cb[j].Entries > 0)
                {
                    ranges.Add((ca[i].First, cb[j].First, cb[j].Entries));
                }
            }
        }

        // 调试/运动判定:统计对齐区间内参数真正不同的矩阵条目数(静止场景为 0)。
        int changedMatrixParams = 0;
        foreach (var range in ranges)
        {
            int ia = range.PrevStart;
            int ib = range.CurrStart;
            int length = range.Length;
            if (ia < 0 || ib < 0 || length <= 0 || ia + length > a.Length || ib + length > b.Length)
            {
                continue;
            }

            for (int k = 0; k < length;)
            {
                byte op = b[ib + k].Op;
                int len = Math.Min(EntryCount(op), length - k);
                if (IsMatrixParamOp(op) && len == EntryCount(op))
                {
                    for (int p = 0; p < len; p++)
                    {
                        if (a[ia + k + p].Param != b[ib + k + p].Param)
                        {
                            changedMatrixParams++;
                            break;
                        }
                    }
                }

                k += len;
            }
        }

        return new GxMatchPlan
        {
            IsCameraCut = cameraCut,
            MatchedRanges = ranges,
            CurrMatrixModes = modes,
            CurrCameraIndex = camB,
            ChangedMatrixParams = changedMatrixParams,
        };
    }

    /// <summary>
    /// 按 <paramref name="alpha"/> ∈ [0, 1] 生成混合后的命令流:<c>0.0</c> 取上一帧的矩阵、<c>1.0</c> 取当前帧。
    /// <para>
    /// <paramref name="output"/> 会先被写成当前帧命令流的完整拷贝,然后只在
    /// <see cref="GxMatchPlan.MatchedRanges"/> 里把“变化了的矩阵参数”向上一帧混合。返回真正混合过的参数个数,
    /// 为 0 说明两帧无矩阵变化(或对齐区间为空),调用方可以安全回落到当前帧快照。
    /// </para>
    /// </summary>
    public static int Blend(GxSceneSnapshot prev, GxSceneSnapshot curr, GxMatchPlan plan, float alpha, GxEntry[] output)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(plan);

        var a = EntriesOf(prev);
        var b = EntriesOf(curr);
        int count = b.Length;
        if (output.Length < count)
        {
            throw new ArgumentException("输出缓冲区小于当前场景的命令数。", nameof(output));
        }

        b.CopyTo(output.AsSpan(0, count));

        if (count == 0 || a.Length == 0 || plan.IsCameraCut || plan.MatchedRanges.Count == 0)
        {
            return 0;
        }

        if (float.IsNaN(alpha))
        {
            alpha = 1f;
        }

        alpha = Math.Clamp(alpha, 0f, 1f);
        if (alpha >= 1f)
        {
            return 0;
        }

        double t = alpha;
        var outSpan = output.AsSpan(0, count);
        var modes = plan.CurrMatrixModes;
        int camera = plan.CurrCameraIndex;
        int blended = 0;
        int snapped = 0;

        foreach (var range in plan.MatchedRanges)
        {
            int ia = range.PrevStart;
            int ib = range.CurrStart;
            int length = range.Length;
            if (ia < 0 || ib < 0 || length <= 0 || ia + length > a.Length || ib + length > count)
            {
                continue;
            }

            BlendRange(a, outSpan, modes, camera, ia, ib, length, t, ref blended, ref snapped);
        }

        return blended;
    }

    /// <summary>把一段“两侧命令流结构一致”的区间里的矩阵参数从当前帧向上一帧混合。</summary>
    private static void BlendRange(
        ReadOnlySpan<GxEntry> a,
        Span<GxEntry> b,
        byte[] modes,
        int camera,
        int ia,
        int ib,
        int length,
        double t,
        ref int blended,
        ref int snapped)
    {
        Span<int> rows = stackalloc int[3];
        // 每个参数“相对上一帧是否真的变了”的提前快照。
        // 必须在 BlendLinear 写回输出缓冲区之前计算:3×3 的 9 个参数被极分解重写后
        // 原本“没变”的项也会和输出不等(参照实现用的是未被修改的当前场景对照)。
        Span<bool> paramChanged = stackalloc bool[32];
        for (int k = 0; k < length;)
        {
            byte op = b[ib + k].Op;
            int len = Math.Min(EntryCount(op), length - k);
            int ja = ia + k;
            int jb = ib + k;
            k += len;

            if (!IsMatrixParamOp(op) || len != EntryCount(op) || len > paramChanged.Length)
            {
                continue;
            }

            bool changed = false;
            for (int p = 0; p < len; p++)
            {
                bool differs = a[ja + p].Param != b[jb + p].Param;
                paramChanged[p] = differs;
                changed |= differs;
            }

            if (!changed)
            {
                continue;
            }

            // 物体矩阵沿最短弧转动;相机保持逐元素(和 RT64 一样,相机逐元素看起来更好,而且它的跳变正是切镜的判据)。
            int mode = jb < modes.Length ? modes[jb] : 0;
            var linear = Linear.Unsupported;
            if ((mode == 1 || mode == 2) && jb != camera && LinearRows(op, rows))
            {
                if (Jumped(a, ja, b, jb, outside3x3: true))
                {
                    // 平移/w 分量跳变:这不是运动而是瞬移,保持当前帧。
                    snapped++;
                    continue;
                }

                linear = BlendLinear(a, ja, b, jb, t);
                if (linear == Linear.Jumped)
                {
                    snapped++;
                    continue;
                }
            }

            if (linear == Linear.Unsupported && Jumped(a, ja, b, jb, outside3x3: false))
            {
                snapped++;
                continue;
            }

            for (int p = 0; p < len; p++)
            {
                if (!paramChanged[p])
                {
                    continue;
                }

                blended++;
                bool in3x3 = linear == Linear.Blended && InLinearRows(rows, p);
                if (!in3x3)
                {
                    // 3×3 之外的参数(平移、w 列)直接线性插值;3×3 已由极分解写回。
                    b[jb + p] = new GxEntry(b[jb + p].Op, LerpParam(a[ja + p].Param, b[jb + p].Param, t));
                }
            }
        }
    }

    /// <summary>
    /// 命令 <c>a[ia]</c> / <c>b[ib]</c> 是否发生了跳变。给定 <paramref name="outside3x3"/> 时只检查 3×3 之外的部分
    /// (平移行、4×4 的 w 列),用于 3×3 已经按旋转混合的场合。
    /// </summary>
    private static bool Jumped(ReadOnlySpan<GxEntry> a, int ia, ReadOnlySpan<GxEntry> b, int ib, bool outside3x3)
    {
        byte op = b[ib].Op;
        int n = Math.Min(EntryCount(op), Math.Min(a.Length - ia, b.Length - ib));
        for (int k = 0; k < n; k++)
        {
            bool in3x3 = (op is 0x16 or 0x18) ? k < 12 && k % 4 != 3 : (op is >= 0x17 and <= 0x1A) && k < 9;
            if (outside3x3 && in3x3)
            {
                continue;
            }

            long d = (long)unchecked((int)b[ib + k].Param) - unchecked((int)a[ia + k].Param);

            // 平移行:4×4 的最后三个参数(在 w 之前)、4×3 加载/乘、以及 translate。
            bool translation = op == 0x1C ||
                               (op is 0x17 or 0x19 && k >= 9) ||
                               (op is 0x16 or 0x18 && k >= 12 && k < 15);
            long threshold = translation ? JumpTranslation : JumpLinear;
            if (Math.Abs(d) > threshold)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>相机:Position 模式下的第一次矩阵加载(本作的投影矩阵保持不变)。无则 <c>-1</c>。</summary>
    private static int CameraLoad(ReadOnlySpan<GxEntry> e)
    {
        uint mode = 0;
        for (int i = 0; i < e.Length; i += EntryCount(e[i].Op))
        {
            if (e[i].Op == 0x10)
            {
                mode = e[i].Param & 3;
            }

            if (e[i].Op is 0x16 or 0x17 && mode is 1 or 2)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// 算出每条 entry 执行时的矩阵模式(<c>0..3</c>,来自 <c>0x10</c> 命令),并顺带给出相机矩阵加载位置。
    /// 物体矩阵就是 Position 模式下的矩阵加载。
    /// </summary>
    private static byte[] BuildMatrixModes(ReadOnlySpan<GxEntry> e)
    {
        if (e.Length == 0)
        {
            return [];
        }

        var modes = new byte[e.Length];
        byte mode = 0;
        for (int i = 0; i < e.Length; i += EntryCount(e[i].Op))
        {
            if (e[i].Op == 0x10)
            {
                mode = (byte)(e[i].Param & 3);
            }

            int n = Math.Min(EntryCount(e[i].Op), e.Length - i);
            for (int k = 0; k < n; k++)
            {
                modes[i + k] = mode;
            }
        }

        return modes;
    }

    /// <summary>矩阵命令的 3×3 部分在每个参数里的起始下标(每行一个)。</summary>
    private static bool LinearRows(byte op, Span<int> rows)
    {
        switch (op)
        {
            case 0x16:
            case 0x18:
                rows[0] = 0;
                rows[1] = 4;
                rows[2] = 8;
                return true;
            case 0x17:
            case 0x19:
            case 0x1A:
                rows[0] = 0;
                rows[1] = 3;
                rows[2] = 6;
                return true;
            default:
                return false;
        }
    }

    private static bool InLinearRows(ReadOnlySpan<int> rows, int p) =>
        (p >= rows[0] && p < rows[0] + 3) ||
        (p >= rows[1] && p < rows[1] + 3) ||
        (p >= rows[2] && p < rows[2] + 3);

    /// <summary>
    /// 把 <c>b[ib]</c> 的 3×3 部分按比例 <paramref name="t"/> 从 <paramref name="a"/> 混合过来:
    /// 旋转走最短弧,其余(<c>M = S R</c>,S 为缩放与剪切)线性。
    /// 两侧退化或只有一侧镜像时返回 <see cref="Linear.Unsupported"/>,调用方改走逐元素插值。
    /// </summary>
    private static Linear BlendLinear(ReadOnlySpan<GxEntry> a, int ia, Span<GxEntry> b, int ib, double t)
    {
        Span<int> rows = stackalloc int[3];
        if (!LinearRows(b[ib].Op, rows))
        {
            return Linear.Unsupported;
        }

        Span<double> ma = stackalloc double[9];
        Span<double> mb = stackalloc double[9];
        for (int r = 0; r < 3; r++)
        {
            for (int k = 0; k < 3; k++)
            {
                ma[(r * 3) + k] = unchecked((int)a[ia + rows[r] + k].Param) / FixedScale;
                mb[(r * 3) + k] = unchecked((int)b[ib + rows[r] + k].Param) / FixedScale;
            }
        }

        Span<double> qa = stackalloc double[9];
        Span<double> qb = stackalloc double[9];
        if (!RotationOf(ma, qa) || !RotationOf(mb, qb))
        {
            return Linear.Unsupported;
        }

        bool mirroredA = Det(qa) < 0;
        bool mirroredB = Det(qb) < 0;
        if (mirroredA != mirroredB)
        {
            return Linear.Unsupported;
        }

        if (mirroredA)
        {
            // 镜像相当于“取反矩阵的旋转”(3D 里取反会翻转行列式符号)。
            for (int i = 0; i < 9; i++)
            {
                qa[i] = -qa[i];
                qb[i] = -qb[i];
            }
        }

        // M = S R,S = M R^T;镜像的负号留在 S 里。
        Span<double> sa = stackalloc double[9];
        Span<double> sb = stackalloc double[9];
        Span<double> scratch = stackalloc double[9];
        Transpose(qa, scratch);
        Mul(ma, scratch, sa);
        Transpose(qb, scratch);
        Mul(mb, scratch, sb);

        for (int i = 0; i < 9; i++)
        {
            if (Math.Abs(sb[i] - sa[i]) > JumpStretch)
            {
                return Linear.Jumped;
            }
        }

        Span<double> pa = stackalloc double[4];
        Span<double> pb = stackalloc double[4];
        ToQuat(qa, pa);
        ToQuat(qb, pb);

        double dot = (pa[0] * pb[0]) + (pa[1] * pb[1]) + (pa[2] * pb[2]) + (pa[3] * pb[3]);
        if (dot < 0)
        {
            // 同一个旋转有两个四元数:取走近路的那一个。
            for (int i = 0; i < 4; i++)
            {
                pb[i] = -pb[i];
            }

            dot = -dot;
        }

        double angle = 2 * Math.Acos(Math.Min(1.0, dot));
        if (angle > JumpAngle)
        {
            return Linear.Jumped;
        }

        Span<double> p = stackalloc double[4];
        if (dot > 0.9999)
        {
            // 几乎同一个旋转:归一化的线性插值已经足够精确。
            for (int i = 0; i < 4; i++)
            {
                p[i] = pa[i] + ((pb[i] - pa[i]) * t);
            }
        }
        else
        {
            double half = Math.Acos(dot);
            double sinHalf = Math.Sin(half);
            double wa = Math.Sin((1 - t) * half) / sinHalf;
            double wb = Math.Sin(t * half) / sinHalf;
            for (int i = 0; i < 4; i++)
            {
                p[i] = (pa[i] * wa) + (pb[i] * wb);
            }
        }

        double norm = Math.Sqrt((p[0] * p[0]) + (p[1] * p[1]) + (p[2] * p[2]) + (p[3] * p[3]));
        if (!(norm > 1e-12))
        {
            return Linear.Unsupported;
        }

        for (int i = 0; i < 4; i++)
        {
            p[i] /= norm;
        }

        Span<double> s = stackalloc double[9];
        for (int i = 0; i < 9; i++)
        {
            s[i] = sa[i] + ((sb[i] - sa[i]) * t);
        }

        Span<double> rotation = stackalloc double[9];
        Span<double> m = stackalloc double[9];
        FromQuat(p, rotation);
        Mul(s, rotation, m);

        for (int r = 0; r < 3; r++)
        {
            for (int k = 0; k < 3; k++)
            {
                int index = ib + rows[r] + k;
                double v = Math.Round(m[(r * 3) + k] * FixedScale, MidpointRounding.AwayFromZero);
                v = Math.Clamp(v, -2147483648.0, 2147483647.0);
                b[index] = new GxEntry(b[index].Op, unchecked((uint)(int)v));
            }
        }

        return Linear.Blended;
    }

    /// <summary>把参数从当前帧(<paramref name="curr"/>)向上一帧(<paramref name="prev"/>)线性插值。</summary>
    private static uint LerpParam(uint prev, uint curr, double t)
    {
        if (prev == curr)
        {
            return curr;
        }

        // 与参考实现一致:以当前帧为起点向上一帧倒退 (1 - alpha),定点数上做截断而不是四舍五入。
        int from = unchecked((int)curr);
        int to = unchecked((int)prev);
        long back = (long)((to - (long)from) * (1.0 - t));
        return unchecked((uint)(int)(from + back));
    }

    private static ulong Mix(ulong hash, ulong value)
    {
        hash ^= value;
        hash *= FnvPrime;
        return hash;
    }

    private static double Det(ReadOnlySpan<double> m) =>
        (m[0] * ((m[4] * m[8]) - (m[5] * m[7]))) -
        (m[1] * ((m[3] * m[8]) - (m[5] * m[6]))) +
        (m[2] * ((m[3] * m[7]) - (m[4] * m[6])));

    private static void Mul(ReadOnlySpan<double> a, ReadOnlySpan<double> b, Span<double> r)
    {
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++)
            {
                r[(i * 3) + j] = (a[i * 3] * b[j]) + (a[(i * 3) + 1] * b[3 + j]) + (a[(i * 3) + 2] * b[6 + j]);
            }
        }
    }

    private static void Transpose(ReadOnlySpan<double> m, Span<double> r)
    {
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++)
            {
                r[(i * 3) + j] = m[(j * 3) + i];
            }
        }
    }

    /// <summary>
    /// 矩阵的旋转部分:用牛顿迭代 <c>Q &lt;- (Q + Q^-T) / 2</c> 求极分解的正交因子。
    /// 退化矩阵(被缩放成 0 的物体)返回 <c>false</c>。
    /// </summary>
    private static bool RotationOf(ReadOnlySpan<double> m, Span<double> q)
    {
        if (Math.Abs(Det(m)) < 1e-9)
        {
            return false;
        }

        for (int i = 0; i < 9; i++)
        {
            q[i] = m[i];
        }

        Span<double> invT = stackalloc double[9];
        for (int iteration = 0; iteration < PolarIterations; iteration++)
        {
            double d = Det(q);
            if (Math.Abs(d) < 1e-12)
            {
                return false;
            }

            // 逆转置矩阵 = 余子式矩阵 / 行列式。
            for (int i = 0; i < 3; i++)
            {
                int i1 = (i + 1) % 3;
                int i2 = (i + 2) % 3;
                for (int j = 0; j < 3; j++)
                {
                    int j1 = (j + 1) % 3;
                    int j2 = (j + 2) % 3;
                    invT[(i * 3) + j] =
                        ((q[(i1 * 3) + j1] * q[(i2 * 3) + j2]) - (q[(i1 * 3) + j2] * q[(i2 * 3) + j1])) / d;
                }
            }

            double change = 0;
            for (int i = 0; i < 9; i++)
            {
                double v = (q[i] + invT[i]) / 2;
                change = Math.Max(change, Math.Abs(v - q[i]));
                q[i] = v;
            }

            if (change < 1e-12)
            {
                return true;
            }
        }

        return true;
    }

    /// <summary>3×3 旋转矩阵转四元数(<c>w, x, y, z</c>)。</summary>
    private static void ToQuat(ReadOnlySpan<double> m, Span<double> q)
    {
        double trace = m[0] + m[4] + m[8];
        if (trace > 0)
        {
            double s = Math.Sqrt(trace + 1) * 2;
            q[0] = s / 4;
            q[1] = (m[7] - m[5]) / s;
            q[2] = (m[2] - m[6]) / s;
            q[3] = (m[3] - m[1]) / s;
        }
        else if (m[0] > m[4] && m[0] > m[8])
        {
            double s = Math.Sqrt(1 + m[0] - m[4] - m[8]) * 2;
            q[0] = (m[7] - m[5]) / s;
            q[1] = s / 4;
            q[2] = (m[1] + m[3]) / s;
            q[3] = (m[2] + m[6]) / s;
        }
        else if (m[4] > m[8])
        {
            double s = Math.Sqrt(1 + m[4] - m[0] - m[8]) * 2;
            q[0] = (m[2] - m[6]) / s;
            q[1] = (m[1] + m[3]) / s;
            q[2] = s / 4;
            q[3] = (m[5] + m[7]) / s;
        }
        else
        {
            double s = Math.Sqrt(1 + m[8] - m[0] - m[4]) * 2;
            q[0] = (m[3] - m[1]) / s;
            q[1] = (m[2] + m[6]) / s;
            q[2] = (m[5] + m[7]) / s;
            q[3] = s / 4;
        }
    }

    /// <summary>四元数(<c>w, x, y, z</c>)转 3×3 旋转矩阵。</summary>
    private static void FromQuat(ReadOnlySpan<double> q, Span<double> m)
    {
        double w = q[0];
        double x = q[1];
        double y = q[2];
        double z = q[3];
        m[0] = 1 - (2 * ((y * y) + (z * z)));
        m[1] = 2 * ((x * y) - (w * z));
        m[2] = 2 * ((x * z) + (w * y));
        m[3] = 2 * ((x * y) + (w * z));
        m[4] = 1 - (2 * ((x * x) + (z * z)));
        m[5] = 2 * ((y * z) - (w * x));
        m[6] = 2 * ((x * z) - (w * y));
        m[7] = 2 * ((y * z) + (w * x));
        m[8] = 1 - (2 * ((x * x) + (y * y)));
    }
}

/// <summary>
/// GX 命令流插值器的会话状态(方案 A 第 3 部分)。
/// <para>
/// 与旧版逐顶点插值器同一套线程模型:<see cref="OnSubmit"/> 在模拟器线程
/// (<c>Video.FrameFinished</c>)调用,<see cref="TryBuildBlended"/> 在渲染线程调用。
/// 对齐计划(<see cref="GxMatchPlan"/>)在提交时只算一次,渲染线程只做矩阵参数的混合与重放。
/// </para>
/// <para>
/// <see cref="TryBuildBlended"/> 交出的 <see cref="ReadOnlySpan{T}"/> 指向内部复用的混合缓冲区,
/// 调用方必须持有 <see cref="SyncRoot"/> 才能使用,并且要在同一把锁内完成
/// “<see cref="TryBuildBlended"/> + <c>GxReplayer.Replay</c>”,这样既绝对线程安全又零拷贝。
/// </para>
/// </summary>
internal sealed class GxInterpolator
{
    private const double MinSceneMs = 8.0;
    private const double MaxSceneMs = 300.0;
    private const double DefaultSceneMs = 1000.0 / 60.0;

    /// <summary>
    /// 可混合的最短场景间隔(毫秒):更短说明两次提交在同一个 VBlank 里(追赶),混合会制造出不存在的中间姿态。
    /// 可用 <c>MM3_GX_INTERP_MIN_MS</c> 覆盖(仅调试用)。
    /// </summary>
    private static readonly double MinBlendIntervalMs = ReadIntervalOverride("MM3_GX_INTERP_MIN_MS", 4.0);

    /// <summary>
    /// 可混合的最长场景间隔(毫秒):超过 4 个 60Hz 帧就当作载入 / 暂停 / 切镜跳变,不混合。
    /// 可用 <c>MM3_GX_INTERP_MAX_MS</c> 覆盖(仅调试用)。
    /// </summary>
    private static readonly double MaxBlendIntervalMs = ReadIntervalOverride("MM3_GX_INTERP_MAX_MS", 66.7);

    /// <summary>
    /// “慢但同一场景”的延展上限(毫秒):帧率不足时场景间隔可能达到 100ms+,
    /// 只要两帧命令流高度一致(同一场景)就照常混合,避免低帧率下反而关掉插值。
    /// </summary>
    private const double SlowSameSceneMaxMs = 300.0;

    /// <summary>“慢但同一场景”需要的命令流对齐率下限。</summary>
    private const double SlowSameSceneMinMatch = 0.9;

    /// <summary>从环境变量读取场景间隔门槛覆盖值(仅调试用;未设置或非法时用默认值)。</summary>
    private static double ReadIntervalOverride(string name, double fallback)
    {
        string? raw = Environment.GetEnvironmentVariable(name);
        return double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double value)
               && value > 0.0
            ? value
            : fallback;
    }

    /// <summary>场景间隔的指数平滑系数。</summary>
    private const double DurationSmoothing = 0.25;

    private readonly object _lock = new();

    private GxSceneSnapshot? _prev;
    private GxSceneSnapshot? _curr;
    private GxSceneSnapshot? _lastIncoming;
    private GxEntry[] _prevEntriesBuf = [];
    private GxEntry[] _currEntriesBuf = [];
    private GxMatchPlan? _plan;
    private GxEntry[] _blendBuffer = [];

    private bool _hasSceneDuration;

    /// <summary>混合缓冲区的同步根。渲染线程读混合结果期间必须持有它。</summary>
    public object SyncRoot => _lock;

    /// <summary>上一帧与当前帧是否可以插值(有对齐区间且没有切镜)。</summary>
    public bool CanInterpolate { get; private set; }

    /// <summary>当前场景快照提交时的 <see cref="Stopwatch"/> 时间戳。</summary>
    public long CurrTimestamp { get; private set; }

    /// <summary>平滑后的场景间隔,单位是 <see cref="Stopwatch"/> tick(已 clamp 到 12ms..80ms)。</summary>
    public double SceneDurationTicks { get; private set; } = Stopwatch.Frequency * DefaultSceneMs / 1000.0;

    /// <summary>当前场景的 <c>SWAP_BUFFERS</c> 参数。</summary>
    public uint? CurrSwapParameters => _curr?.SwapParameters;

    /// <summary>调试:最近一次对齐是否被判为切镜。</summary>
    public bool LastPlanCameraCut { get; private set; }

    /// <summary>调试:最近一次对齐的匹配区间数。</summary>
    public int LastMatchedRangeCount { get; private set; }

    /// <summary>调试:上一帧 / 当前帧的命令条目数。</summary>
    public int LastPrevEntries { get; private set; }

    /// <summary>调试:当前帧的命令条目数。</summary>
    public int LastCurrEntries { get; private set; }

    /// <summary>调试:最近一次提交间隔(毫秒)。</summary>
    public double LastIntervalMs { get; private set; }

    /// <summary>调试:相邻场景提交间隔是否在可插值范围内(排除载入停顿与一帧追赶)。</summary>
    public bool LastIntervalPlausible { get; private set; }

    /// <summary>调试:当前对 prev/curr 在对齐区间内真实变化的矩阵参数条目数(&gt;0 = 场景在动)。</summary>
    public int LastChangedMatrixParams { get; private set; }

    /// <summary>清空全部状态(关闭/重新开启插值时调用)。混合缓冲区保留,避免下次重新分配。</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _prev = null;
            _curr = null;
            _lastIncoming = null;
            _plan = null;
            CurrTimestamp = 0;
            _hasSceneDuration = false;
            SceneDurationTicks = Stopwatch.Frequency * DefaultSceneMs / 1000.0;
            CanInterpolate = false;
            LastPlanCameraCut = false;
            LastMatchedRangeCount = 0;
            LastPrevEntries = 0;
            LastCurrEntries = 0;
            LastIntervalMs = 0.0;
            LastIntervalPlausible = false;
            LastChangedMatrixParams = 0;
        }
    }

    /// <summary>
    /// 提交一帧的 3D 场景快照。<paramref name="nowTicks"/> 是 <see cref="Stopwatch.GetTimestamp"/> 的值。
    /// 若传入的就是当前场景(这一帧没有新的 <c>SWAP_BUFFERS</c>),直接返回:不覆盖
    /// <c>_prev</c> / <c>_curr</c>,也不重置时间戳。
    /// </summary>
    public void OnSubmit(GxSceneSnapshot incoming, long nowTicks)
    {
        if (incoming is null)
        {
            return;
        }

        lock (_lock)
        {
            if (_curr is null)
            {
                if (_currEntriesBuf.Length < incoming.Count)
                {
                    _currEntriesBuf = new GxEntry[Math.Max(incoming.Count, 4096)];
                }

                incoming.Entries.AsSpan(0, incoming.Count).CopyTo(_currEntriesBuf);
                _curr = new GxSceneSnapshot(incoming.StartState, _currEntriesBuf, incoming.Count, incoming.SwapParameters, incoming.HideFarBackground);
                _lastIncoming = incoming;
                CurrTimestamp = nowTicks;
                _prev = null;
                _plan = null;
                CanInterpolate = false;
                return;
            }

            if (ReferenceEquals(incoming, _lastIncoming))
            {
                // 重复帧(没有新的 SWAP_BUFFERS):保持 _prev / _curr 与时间戳不动。
                return;
            }

            _lastIncoming = incoming;
            double intervalMs = (nowTicks - CurrTimestamp) * 1000.0 / Stopwatch.Frequency;
            LastIntervalMs = intervalMs;
            LastPrevEntries = GxCommandMatcher.EntriesOf(_curr).Length;
            LastCurrEntries = GxCommandMatcher.EntriesOf(incoming).Length;

            // 自适应插值门槛(FFCCEOT 的 gap 门槛在本作的等价形式):
            // 本作正常每个 VBlank(60Hz)提交一个 3D 场景,interval ≈ 16.7ms。
            // - interval 太小(<门槛):两次连续提交属于“追赶”,混合会制造出不存在的中间姿态;
            // - interval 太大(>门槛):载入、菜单、暂停后的跳变,参照实现直接显示真帧。
            // 两种情况都不混合(显示真帧),同时把场景间隔重置为当前值,避免下一帧 alpha 被拉伸。
            bool plausible = intervalMs >= MinBlendIntervalMs && intervalMs <= MaxBlendIntervalMs;

            (_prevEntriesBuf, _currEntriesBuf) = (_currEntriesBuf, _prevEntriesBuf);
            if (_currEntriesBuf.Length < incoming.Count)
            {
                _currEntriesBuf = new GxEntry[Math.Max(incoming.Count, 4096)];
            }

            incoming.Entries.AsSpan(0, incoming.Count).CopyTo(_currEntriesBuf);
            var ownedCurr = new GxSceneSnapshot(incoming.StartState, _currEntriesBuf, incoming.Count, incoming.SwapParameters, incoming.HideFarBackground);
            _prev = _curr;
            _curr = ownedCurr;
            CurrTimestamp = nowTicks;

            // LCS 对齐 / 切镜判定每帧只算一次,渲染线程不再重复。
            _plan = GxCommandMatcher.PreparePlan(_prev, _curr);
            LastPlanCameraCut = _plan.IsCameraCut;
            LastMatchedRangeCount = _plan.MatchedRanges.Count;
            LastChangedMatrixParams = _plan.ChangedMatrixParams;

            // 低帧率下的同场景延展:间隔超过常规门槛但整体对齐率极高,说明只是卡顿而不是载入/切镜,
            // 仍然混合(否则卡顿的场景反而不插值,看起来更僵)。
            double matchRatio = 0.0;
            if (_plan.MatchedRanges.Count > 0 && LastCurrEntries > 0)
            {
                int matchedEntries = 0;
                foreach (var range in _plan.MatchedRanges)
                {
                    matchedEntries += range.Length;
                }

                matchRatio = matchedEntries / (double)LastCurrEntries;
            }

            // “慢但同一场景”除了对齐率,还要求两帧命令流规模相近:
            // 否则“小场景完全是大场景子集”时对齐率会是 100%,但它们实际上是两个不同场景。
            double entryScale = LastPrevEntries > 0 && LastCurrEntries > 0
                ? (double)LastPrevEntries / LastCurrEntries
                : 1.0;
            bool slowSameScene = !plausible
                                 && intervalMs > MaxBlendIntervalMs
                                 && intervalMs <= SlowSameSceneMaxMs
                                 && matchRatio >= SlowSameSceneMinMatch
                                 && entryScale is >= 0.8 and <= 1.25
                                 && !_plan.IsCameraCut;
            // 常规路径也要求一定的结构相似度:跨场景时即使间隔正常也不能混合。
            bool blendable = (plausible || slowSameScene) && matchRatio >= 0.8;
            LastIntervalPlausible = blendable;
            if (blendable)
            {
                AccumulateSceneDuration((long)(intervalMs * Stopwatch.Frequency / 1000.0));
            }
            else
            {
                ResetSceneDuration(intervalMs);
            }

            CanInterpolate = blendable && !_plan.IsCameraCut && _plan.MatchedRanges.Count > 0;
        }
    }

    /// <summary>
    /// 按 <paramref name="alpha"/> ∈ [0, 1] 生成混合后的可重放命令流。
    /// <para>
    /// <paramref name="alpha"/> 为 <c>1</c>(或不可插值)时直接返回当前帧快照的 entry 区间(零拷贝);
    /// 否则就地写进内部复用的缓冲区并返回其切片。返回 <c>false</c> 表示没有产生混合
    /// (<paramref name="blendedEntries"/> 仍是可重放的当前帧命令流,调用方可直接使用或回落到原路径)。
    /// </para>
    /// <para>调用方必须持有 <see cref="SyncRoot"/>。</para>
    /// </summary>
    public bool TryBuildBlended(
        float alpha,
        out GxStartState? startState,
        out ReadOnlySpan<GxEntry> blendedEntries,
        out uint? swapParameters,
        out bool hideFarBackground)
    {
        lock (_lock)
        {
            var curr = _curr;
            var prev = _prev;
            var plan = _plan;
            if (curr is null)
            {
                startState = null;
                blendedEntries = ReadOnlySpan<GxEntry>.Empty;
                swapParameters = null;
                hideFarBackground = false;
                return false;
            }

            startState = curr.StartState;
            swapParameters = curr.SwapParameters;
            hideFarBackground = curr.HideFarBackground;

            var currSpan = GxCommandMatcher.EntriesOf(curr);
            int count = currSpan.Length;
            if (count == 0)
            {
                blendedEntries = currSpan;
                return false;
            }

            if (float.IsNaN(alpha))
            {
                alpha = 1f;
            }

            alpha = Math.Clamp(alpha, 0f, 1f);
            bool canBlend = CanInterpolate
                            && alpha < 1f
                            && prev is not null
                            && plan is not null
                            && !plan.IsCameraCut
                            && plan.MatchedRanges.Count > 0;
            if (!canBlend)
            {
                blendedEntries = currSpan;
                return false;
            }

            if (_blendBuffer.Length < count)
            {
                // 向上取整到 2 的幂,减少场景命令数缓慢增长时的重复分配。
                int size = Math.Max(count, 256);
                size = (int)BitOperationsRoundUpToPowerOf2((uint)size);
                _blendBuffer = new GxEntry[size];
            }

            int blended = GxCommandMatcher.Blend(prev!, curr, plan!, alpha, _blendBuffer);
            if (blended == 0)
            {
                // 没有任何矩阵参数变化:混合结果与当前帧完全一致,直接给零拷贝的当前帧。
                blendedEntries = currSpan;
                return false;
            }

            blendedEntries = _blendBuffer.AsSpan(0, count);
            return true;
        }
    }

    private static uint BitOperationsRoundUpToPowerOf2(uint value)
    {
        value--;
        value |= value >> 1;
        value |= value >> 2;
        value |= value >> 4;
        value |= value >> 8;
        value |= value >> 16;
        return value + 1;
    }

    /// <summary>直接重置场景间隔(跳过平滑):用于载入/暂停后的第一对场景。</summary>
    private void ResetSceneDuration(double intervalMs)
    {
        if (double.IsNaN(intervalMs) || intervalMs <= 0)
        {
            intervalMs = DefaultSceneMs;
        }

        // 载入异常长的间隔不能当作下一帧的时长,回到默认 60Hz 场景间隔。
        if (intervalMs > MaxBlendIntervalMs)
        {
            intervalMs = DefaultSceneMs;
        }

        SceneDurationTicks = Math.Clamp(intervalMs, MinSceneMs, MaxSceneMs) * Stopwatch.Frequency / 1000.0;
        _hasSceneDuration = false;
    }

    /// <summary>把新场景间隔平滑进 <see cref="SceneDurationTicks"/>。</summary>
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
            SceneDurationTicks = ticks;
            _hasSceneDuration = true;
            return;
        }

        SceneDurationTicks = (SceneDurationTicks * (1.0 - DurationSmoothing)) + (ticks * DurationSmoothing);
    }
}
