using System.Runtime.InteropServices;

namespace NTRModern;

/// <summary>
/// 几何引擎 GX 命令流重放器(方案 A 第 2 部分)。
/// <para>
/// 输入一帧的 <see cref="GxStartState"/> 与混合后的 <see cref="GxEntry"/> 命令流,输出与
/// <see cref="GeometryEngine"/> 逐位一致的 <see cref="GeometryEngine.Vertex"/> /
/// <see cref="GeometryEngine.Polygon"/> 集合,可直接重建 <see cref="VideoFrame.RenderingInput"/>。
/// </para>
/// <para>
/// 设计与纪律:
/// <list type="bullet">
/// <item><description>
/// <b>无副作用</b>:内部状态全部是实例字段,绝不读写 <see cref="GeometryEngine"/> 的静态可变状态,
/// 也不触碰 <see cref="SystemClock"/> / <see cref="Interrupts"/> / GXFIFO / DMA。
/// 唯一的静态成员是只读常量表和只读常量数组,构造完成后不会被写入。
/// 唯一读取的外部可变状态是 <see cref="GeometryDebug.RenderScale3D"/>、
/// <see cref="GeometryDebug.BattleBgWidenScale"/> 与 <see cref="Video.VisibleLines"/>
/// (前者是渲染侧只读配置,后两者是编译期常量)。
/// </description></item>
/// <item><description>
/// <b>线程安全</b>:单个实例不是线程安全的(和几何引擎一样是串行状态机),
/// 但不同实例之间没有任何共享可变状态,因此每线程一个实例即可在渲染线程上安全重放。
/// 多个渲染线程各自持有实例也可以并发调用。
/// </description></item>
/// <item><description>
/// <b>绝不抛异常</b>:任何不完整/异常状态(缺失 VIEWPORT / TEXIMAGE_PARAM / PLTT_BASE、
/// 矩阵栈越界、未知命令、除零、索引越界……)都只会安全地丢弃当前多边形或当前命令,
/// 不会把异常抛到渲染线程上。
/// </description></item>
/// <item><description>
/// <b>低 GC</b>:顶点/多边形/裁剪/边距缓冲全部是实例级复用列表,矩阵运算使用实例级
/// <c>int[]</c> 展开缓冲,裁剪用两个复用的 <see cref="ClipVertex"/> 列表双缓冲。
/// 每次提交多边形仍会分配 <c>int[]</c>(顶点索引 / 深度 / 归一化 W),
/// 这与原引擎一致,因为 <see cref="GeometryEngine.Polygon"/> 本身就是数组载体。
/// </description></item>
/// </list>
/// </para>
/// <para>
/// <b>返回值生命周期</b>:<see cref="Replay"/> 返回的四个列表都是实例内部复用列表,
/// 在下一次 <see cref="Replay"/> 调用前有效。调用方若需要跨帧保留,必须自行拷贝。
/// </para>
/// </summary>
public sealed class GxReplayer
{
    // ---- 与 GeometryEngine 完全一致的常量 ----

    private const int MaxPolygons = 2048;
    private const int MaxVertices = 6144;
    // 与 GeometryEngine 保持一致：宽屏扩展区独立扩容，避免角色/NPC 精灵被顶点上限截断。
    private const int MaxMarginPolygons = 4096;
    private const int MaxMarginVertices = 16384;

    private const int Triangles = 0;
    private const int Quads = 1;
    private const int TriangleStrips = 2;
    private const int QuadStrips = 3;

    private const uint BackSurface = 1 << 6;
    private const uint FrontSurface = 1 << 7;
    private const uint FarPlaneIntersecting = 1 << 12;
    private const uint OneDotPolygonsBehind = 1 << 13;

    private const int TextureFormatShift = 26;
    private const int DirectTexture = 7;
    private const int TransformationModeShift = 30;
    private const int TexCoordSource = 1;
    private const int NormalSource = 2;
    private const int VertexSource = 3;

    private const int OneDotDepthToW = 9;
    private const ushort OneDotDepthMask = 0x7FFF;
    private const ushort OneDotDepthAtBoot = OneDotDepthMask;

    private const uint WBuffering = 1 << 1;
    private const int ScreenWMask = 0xFFFFFF;
    private const int WSizeStep = 4;
    private const int NormalizedWBits = 16;
    private const long ZScale = 0x4000;
    private const long ZBias = 0x3FFF;
    private const long DepthScale = 0x200;
    private const long ZeroWDepth = 0x7FFE00;
    private const long MaxDepth = 0xFFFFFF;

    private const int ColorFractionBits = 12;
    private const int ColorFraction = (1 << ColorFractionBits) - 1;

    private const long MarginReach = 256;
    private const long FarBackgroundDepth = 16_000_000;

    private const int One = 1 << 12;

    private const int ProjectionMode = 0;
    private const int PositionMode = 1;
    private const int PositionAndVectorMode = 2;
    private const int TextureMode = 3;
    private const int UnknownMode = -1;

    // ---- 命令字节 ----

    private const byte NOP = 0x00;
    private const byte MTX_MODE = 0x10;
    private const byte MTX_PUSH = 0x11;
    private const byte MTX_POP = 0x12;
    private const byte MTX_STORE = 0x13;
    private const byte MTX_RESTORE = 0x14;
    private const byte MTX_IDENTITY = 0x15;
    private const byte MTX_LOAD_4x4 = 0x16;
    private const byte MTX_LOAD_4x3 = 0x17;
    private const byte MTX_MULT_4x4 = 0x18;
    private const byte MTX_MULT_4x3 = 0x19;
    private const byte MTX_MULT_3x3 = 0x1A;
    private const byte MTX_SCALE = 0x1B;
    private const byte MTX_TRANS = 0x1C;
    private const byte COLOR = 0x20;
    private const byte NORMAL = 0x21;
    private const byte TEXCOORD = 0x22;
    private const byte VTX_16 = 0x23;
    private const byte VTX_10 = 0x24;
    private const byte VTX_XY = 0x25;
    private const byte VTX_XZ = 0x26;
    private const byte VTX_YZ = 0x27;
    private const byte VTX_DIFF = 0x28;
    private const byte POLYGON_ATTR = 0x29;
    private const byte TEXIMAGE_PARAM = 0x2A;
    private const byte PLTT_BASE = 0x2B;
    private const byte DIF_AMB = 0x30;
    private const byte SPE_EMI = 0x31;
    private const byte LIGHT_VECTOR = 0x32;
    private const byte LIGHT_COLOR = 0x33;
    private const byte SHININESS = 0x34;
    private const byte BEGIN_VTXS = 0x40;
    private const byte END_VTXS = 0x41;
    private const byte SWAP_BUFFERS = 0x50;
    private const byte VIEWPORT = 0x60;

    /// <summary>单位矩阵(只读,禁止写入)。</summary>
    private static readonly int[] Identity = [One, 0, 0, 0, 0, One, 0, 0, 0, 0, One, 0, 0, 0, 0, One];

    /// <summary>裁剪轴顺序(与 <see cref="GeometryEngine"/> 一致:Z、Y、X)。</summary>
    private static readonly int[] ClipAxes = [2, 1, 0];

    /// <summary>三角形 / 四边形 / 条带的顶点提交顺序(只读,禁止写入)。</summary>
    private static readonly int[] TriangleOrder = [0, 1, 2];
    private static readonly int[] FlippedTriangleOrder = [1, 0, 2];
    private static readonly int[] QuadOrder = [0, 1, 2, 3];
    private static readonly int[] QuadStripOrder = [0, 1, 3, 2];

    /// <summary>每条命令的参数个数表(-1 = 未知命令)。表本身只读,不含任何运行时状态。</summary>
    private static readonly sbyte[] Arities = CreateArityTable();

    /// <summary>32 位大表,用于 <see cref="SHININESS"/> 的 128 字节镜像。</summary>
    private readonly byte[] _shininess = new byte[128];

    private readonly Matrix _projection = new();
    private readonly Matrix _position = new();
    private readonly Matrix _vector = new();
    private readonly Matrix _texture = new();
    private readonly Matrix _projectionStack = new();
    private readonly Matrix _clipCoordinates = new();
    private readonly Matrix[] _positionStack = CreateStack();
    private readonly Matrix[] _vectorStack = CreateStack();

    private readonly int[] _diffuse = new int[3];
    private readonly int[] _ambient = new int[3];
    private readonly int[] _specular = new int[3];
    private readonly int[] _emission = new int[3];
    private readonly int[] _lightDirection = new int[12];
    private readonly int[] _lightColor = new int[12];
    private readonly int[] _specRecip = new int[4];

    private readonly List<GeometryEngine.Vertex> _vertices = new(MaxVertices);
    private readonly List<GeometryEngine.Polygon> _polygons = new(MaxPolygons);
    private readonly List<GeometryEngine.Vertex> _marginVertices = new(MaxMarginVertices);
    private readonly List<GeometryEngine.Polygon> _marginPolygons = new(MaxMarginPolygons);

    /// <summary>应用 <c>hideFarBackground</c> 过滤后的输出多边形(复用)。</summary>
    private readonly List<GeometryEngine.Polygon> _outputPolygons = new(MaxPolygons);

    private readonly List<GeometryEngine.Vertex> _submitScratch = new(8);
    private readonly List<GeometryEngine.Vertex> _clipResultScratch = new(8);
    private readonly List<GeometryEngine.Vertex> _onScreenScratch = new(8);
    private readonly List<GeometryEngine.Vertex> _marginScratch = new(8);
    private readonly List<ClipVertex> _clipA = new(8);
    private readonly List<ClipVertex> _clipB = new(8);

    /// <summary>多参数命令的参数收集缓冲(最大 32 个参数 = SHININESS)。</summary>
    private readonly int[] _parameters = new int[32];

    /// <summary>多边形顶点索引/深度/归一化 W 的实例级复用池(下一次 Replay 前有效)。</summary>
    private readonly List<int[]> _intArrayPool = new((MaxPolygons + MaxMarginPolygons) * 3);
    private int _intArrayPoolCursor;
    private bool _marginOnly;

    /// <summary>从复用池获取指定长度的 int[]；若长度不匹配则仅替换当前槽位。</summary>
    private int[] RentIntArray(int length)
    {
        int cursor = _intArrayPoolCursor++;
        if (cursor < _intArrayPool.Count)
        {
            int[] existing = _intArrayPool[cursor];
            if (existing.Length == length)
            {
                return existing;
            }

            var replacement = new int[length];
            _intArrayPool[cursor] = replacement;
            return replacement;
        }

        var created = new int[length];
        _intArrayPool.Add(created);
        return created;
    }

    /// <summary>矩阵展开缓冲(4x4)。</summary>
    private readonly int[] _expanded = new int[16];

    private readonly (GeometryEngine.Vertex Vertex, int Index)[] _pendingSlots = new (GeometryEngine.Vertex, int)[4];

    // ---- 可变实例状态(与原几何引擎的静态字段一一对应) ----

    private int _mode = UnknownMode;
    private int _positionPointer;
    private int _projectionPointer;
    private bool _isClipCurrent;
    private bool _skipMargin;

    private uint? _polygonAttributes;
    private uint? _textureParameters;
    private uint? _paletteBase;
    private ushort _oneDotDepth = OneDotDepthAtBoot;
    private uint? _viewport;
    private uint? _swapParameters;
    /// <summary>录制帧时的宽屏战斗背景拉宽倍率(不读实时静态值,避免录制/重放不一致)。</summary>
    private float _battleBgWidenScale = 1.0f;

    private bool _useShininessTable;

    private int? _primitive;
    private uint _attributesInUse;
    private int _pending;
    private int _stripPolygons;
    private (byte Red, byte Green, byte Blue)? _color;
    private (short S, short T)? _rawTexCoord;
    private (short S, short T)? _texCoord;
    private (short X, short Y, short Z)? _vertexPosition;

    /// <summary>
    /// 把一帧的 GX 命令流重放为完整几何输出。
    /// </summary>
    /// <param name="startState">该帧第一条命令执行前的完整几何引擎状态。</param>
    /// <param name="entries">该帧按执行顺序排列的命令条目;多参数命令展开为多条同 Op 条目。</param>
    /// <param name="swapParameters">该帧 SWAP_BUFFERS 的参数;为 null 时回落到 <paramref name="startState"/> 里的上一帧参数。</param>
    /// <param name="hideFarBackground">是否按投影深度过滤远景背景多边形(等价 <see cref="GeometryDebug.HideFarBackground"/>)。</param>
    /// <param name="vertices">输出顶点表(实例内部复用列表,下次重放前有效)。</param>
    /// <param name="polygons">输出多边形表(实例内部复用列表,下次重放前有效)。</param>
    /// <param name="marginVertices">输出边距顶点表(实例内部复用列表,下次重放前有效)。</param>
    /// <param name="marginPolygons">输出边距多边形表(实例内部复用列表,下次重放前有效)。</param>
    internal void Replay(
        GxStartState startState,
        ReadOnlySpan<GxEntry> entries,
        uint? swapParameters,
        bool hideFarBackground,
        out IReadOnlyList<GeometryEngine.Vertex> vertices,
        out IReadOnlyList<GeometryEngine.Polygon> polygons,
        out IReadOnlyList<GeometryEngine.Vertex> marginVertices,
        out IReadOnlyList<GeometryEngine.Polygon> marginPolygons,
        bool marginOnly = false,
        bool skipMargin = false)
    {
        ArgumentNullException.ThrowIfNull(startState);

        _marginOnly = marginOnly;
        _skipMargin = skipMargin;
        ResetFrame(startState, swapParameters);

        int index = 0;
        while (index < entries.Length)
        {
            GxEntry entry = entries[index];
            index++;

            // NOP / 未知及测试命令(0x70..0x72):安全跳过。
            // SWAP_BUFFERS 不跳: 它会把帧内后续多边形用的 W-buffer 参数切到新值。
            if (entry.Op is NOP || entry.Op is >= 0x70 and <= 0x72)
            {
                continue;
            }

            int arity = entry.Op < Arities.Length ? Arities[entry.Op] : -1;
            if (arity < 0)
            {
                continue;
            }

            if (arity <= 1)
            {
                _parameters[0] = unchecked((int)entry.Param);
                ExecuteSafely(entry.Op, _parameters.AsSpan(0, 1));
                continue;
            }

            // 多参数命令在流里展开成连续的同 Op 条目,这里按顺序收集;
            // 万一流被截断,缺失的参数按 0 补齐(绝不因此抛异常)。
            _parameters[0] = unchecked((int)entry.Param);
            int count = 1;
            while (count < arity && index < entries.Length && entries[index].Op == entry.Op)
            {
                _parameters[count++] = unchecked((int)entries[index].Param);
                index++;
            }

            for (int i = count; i < arity; i++)
            {
                _parameters[i] = 0;
            }

            ExecuteSafely(entry.Op, _parameters.AsSpan(0, arity));
        }

        _outputPolygons.Clear();
        if (hideFarBackground)
        {
            for (int i = 0; i < _polygons.Count; i++)
            {
                GeometryEngine.Polygon candidate = _polygons[i];
                if (candidate.Depths.Length == 0 || candidate.Depths[0] < FarBackgroundDepth)
                {
                    _outputPolygons.Add(candidate);
                }
            }
        }
        else
        {
            for (int i = 0; i < _polygons.Count; i++)
            {
                _outputPolygons.Add(_polygons[i]);
            }
        }

        vertices = _vertices;
        polygons = _outputPolygons;
        marginVertices = _marginVertices;
        marginPolygons = _marginPolygons;
    }

    /// <summary>
    /// 便捷重载:直接重放一帧录制好的场景快照。
    /// </summary>
    internal void Replay(
        GxSceneSnapshot scene,
        out IReadOnlyList<GeometryEngine.Vertex> vertices,
        out IReadOnlyList<GeometryEngine.Polygon> polygons,
        out IReadOnlyList<GeometryEngine.Vertex> marginVertices,
        out IReadOnlyList<GeometryEngine.Polygon> marginPolygons)
    {
        ArgumentNullException.ThrowIfNull(scene);
        int count = Math.Clamp(scene.Count, 0, scene.Entries.Length);
        Replay(
            scene.StartState,
            scene.Entries.AsSpan(0, count),
            scene.SwapParameters,
            scene.HideFarBackground,
            out vertices,
            out polygons,
            out marginVertices,
            out marginPolygons);
    }

    /// <summary>
    /// 重放并直接组装成 <see cref="VideoFrame.RenderingInput"/>(供 NDSRenderer 使用)。
    /// <paramref name="controlRegisters"/> 会被原样引用,不会拷贝。
    /// </summary>
    internal VideoFrame.RenderingInput ReplayToRenderingInput(
        GxStartState startState,
        ReadOnlySpan<GxEntry> entries,
        uint? swapParameters,
        bool hideFarBackground,
        ushort disp3dCnt,
        byte[] controlRegisters)
    {
        Replay(
            startState,
            entries,
            swapParameters,
            hideFarBackground,
            out IReadOnlyList<GeometryEngine.Vertex> vertices,
            out IReadOnlyList<GeometryEngine.Polygon> polygons,
            out IReadOnlyList<GeometryEngine.Vertex> marginVertices,
            out IReadOnlyList<GeometryEngine.Polygon> marginPolygons);

        return new VideoFrame.RenderingInput(
            vertices,
            polygons,
            marginVertices,
            marginPolygons,
            swapParameters ?? startState.SwapParameters,
            disp3dCnt,
            controlRegisters);
    }

    // ------------------------------------------------------------------
    // 帧初始化
    // ------------------------------------------------------------------

    private void ResetFrame(GxStartState state, uint? swapParameters)
    {
        // 矩阵“是否加载过”必须用快照里的位:真实引擎里显式加载的全零矩阵仍然是“已加载”。
        _projection.LoadFrom(state.Projection);
        _projection.IsKnown = state.ProjectionKnown;
        _position.LoadFrom(state.Position);
        _position.IsKnown = state.PositionKnown;
        _vector.LoadFrom(state.Vector);
        _vector.IsKnown = state.VectorKnown;
        _texture.LoadFrom(state.Texture);
        _texture.IsKnown = state.TextureKnown;
        _projectionStack.LoadFrom(state.ProjectionStack);
        _projectionStack.IsKnown = state.ProjectionStackKnown;
        ReadOnlySpan<int> positionStack = state.PositionStack.AsSpan();
        ReadOnlySpan<int> vectorStack = state.VectorStack.AsSpan();
        for (int level = 0; level < 32; level++)
        {
            _positionStack[level].LoadFrom(Slice16(positionStack, level * 16));
            _positionStack[level].IsKnown = state.PositionStackKnown[level];
            _vectorStack[level].LoadFrom(Slice16(vectorStack, level * 16));
            _vectorStack[level].IsKnown = state.VectorStackKnown[level];
        }

        _positionPointer = state.PositionPointer;
        _projectionPointer = state.ProjectionPointer;
        _mode = state.Mode;
        _isClipCurrent = false;

        _polygonAttributes = state.PolygonAttributes;
        _textureParameters = state.TextureParameters;
        _paletteBase = state.PaletteBase;
        _oneDotDepth = state.OneDotDepth;
        _viewport = state.Viewport;
        // 快照里的 SwapParameters 是“帧首时真实引擎的实时值”(开始记录第一条命令之前)。
        // 帧内自己的 SWAP_BUFFERS 会在重放时把它改成新值,与真实引擎一致。
        _swapParameters = state.SwapParameters ?? 0;
        _battleBgWidenScale = state.BattleBgWidenScale;

        CopyInto(state.Shininess, _shininess);
        CopyInto(state.Diffuse, _diffuse);
        CopyInto(state.Ambient, _ambient);
        CopyInto(state.Specular, _specular);
        CopyInto(state.Emission, _emission);
        CopyInto(state.LightDirection, _lightDirection);
        CopyInto(state.LightColor, _lightColor);
        CopyInto(state.SpecRecip, _specRecip);
        _useShininessTable = state.UseShininessTable;

        _color = state.HasColor ? (state.ColorR, state.ColorG, state.ColorB) : null;
        _rawTexCoord = state.HasRawTexCoord ? (state.RawTexS, state.RawTexT) : null;
        _texCoord = state.HasTexCoord ? (state.TexS, state.TexT) : null;
        _vertexPosition = state.HasPosition ? (state.PosX, state.PosY, state.PosZ) : null;

        _primitive = null;
        _attributesInUse = 0;
        _pending = 0;
        _stripPolygons = 0;
        Forget();

        _vertices.Clear();
        _polygons.Clear();
        _marginVertices.Clear();
        _marginPolygons.Clear();
        _outputPolygons.Clear();
        _submitScratch.Clear();
        _clipResultScratch.Clear();
        _onScreenScratch.Clear();
        _marginScratch.Clear();
        _clipA.Clear();
        _clipB.Clear();
        _intArrayPoolCursor = 0;
        Array.Clear(_expanded);
        Array.Clear(_parameters);

        static void CopyInto<T>(T[] source, T[] destination)
        {
            if (source is null)
            {
                return;
            }

            Array.Copy(source, destination, Math.Min(source.Length, destination.Length));
        }
    }

    // ------------------------------------------------------------------
    // 命令执行
    // ------------------------------------------------------------------

    /// <summary>
    /// 执行单条命令;任何异常都被吞掉,保证渲染线程永不因为几何状态异常而崩溃。
    /// 出错的命令等价于"被硬件忽略",后续命令继续按流推进。
    /// </summary>
    private void ExecuteSafely(byte command, ReadOnlySpan<int> parameters)
    {
        try
        {
            Execute(command, parameters);
        }
        catch (GxFault)
        {
            // 状态不完整:静默忽略这条命令。
        }
        catch (Exception)
        {
            // 防御性兜底:索引越界 / 除零 / 空引用等一律忽略。
        }
    }

    private void Execute(byte command, ReadOnlySpan<int> parameters)
    {
        if (parameters.Length == 0 && Arities[command] > 0)
        {
            return;
        }

        if (command is >= MTX_POP and <= MTX_TRANS)
        {
            _isClipCurrent = false;
        }

        switch (command)
        {
            case NOP or END_VTXS:
                break;
            case COLOR:
                SetColor(parameters[0]);
                break;
            case NORMAL:
                SetNormal(parameters[0]);
                break;
            case TEXCOORD:
                SetTexCoord(parameters[0]);
                break;
            case >= VTX_16 and <= VTX_DIFF:
                SetVertex(command, parameters);
                break;
            case BEGIN_VTXS:
                BeginVertexList(parameters[0]);
                break;
            case MTX_MODE:
                _mode = parameters[0] & 3;
                break;
            case MTX_PUSH:
                Push();
                break;
            case MTX_POP:
                Pop(parameters[0]);
                break;
            case MTX_STORE:
                Store(parameters[0]);
                break;
            case MTX_RESTORE:
                Restore(parameters[0]);
                break;
            case MTX_IDENTITY:
                LoadCurrent(Identity, includesVector: true);
                break;
            case MTX_LOAD_4x4 or MTX_LOAD_4x3:
                LoadCurrent(Expand(command, parameters), includesVector: true);
                break;
            case MTX_MULT_4x4 or MTX_MULT_4x3 or MTX_MULT_3x3 or MTX_SCALE or MTX_TRANS:
                MultiplyCurrent(Expand(command, parameters), includesVector: command != MTX_SCALE);
                break;
            case POLYGON_ATTR:
                _polygonAttributes = (uint)parameters[0];
                break;
            case TEXIMAGE_PARAM:
                _textureParameters = (uint)parameters[0];
                break;
            case PLTT_BASE:
                _paletteBase = (uint)parameters[0];
                break;
            case SWAP_BUFFERS:
                // 帧级交换由调用方负责(参数走 Replay 入参),这里不产生任何副作用。
                _swapParameters = (uint)parameters[0] & 3;
                break;
            case VIEWPORT:
                _viewport = (uint)parameters[0];
                break;
            case SHININESS:
                CopyShininess(parameters);
                break;
            case DIF_AMB:
                SetDiffuseAmbient(parameters[0]);
                break;
            case SPE_EMI:
                SetSpecularEmission(parameters[0]);
                break;
            case LIGHT_VECTOR:
                SetLightVector(parameters[0]);
                break;
            case LIGHT_COLOR:
                SetLightColor(parameters[0]);
                break;
            default:
                // 未知命令(含 0x70..0x72 测试命令):安全跳过。
                break;
        }
    }

    private void CopyShininess(ReadOnlySpan<int> parameters)
    {
        int count = Math.Min(parameters.Length, 32);
        ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(parameters[..count]);
        bytes.CopyTo(_shininess);
    }

    private static sbyte[] CreateArityTable()
    {
        sbyte[] table = new sbyte[256];
        Array.Fill(table, (sbyte)-1);
        foreach ((int command, int count) in ((int, int)[])[
            (0x00, 0),
            (0x10, 1), (0x11, 0), (0x12, 1), (0x13, 1), (0x14, 1), (0x15, 0), (0x16, 16),
            (0x17, 12), (0x18, 16), (0x19, 12), (0x1A, 9), (0x1B, 3), (0x1C, 3),
            (0x20, 1), (0x21, 1), (0x22, 1), (0x23, 2), (0x24, 1), (0x25, 1), (0x26, 1),
            (0x27, 1), (0x28, 1), (0x29, 1), (0x2A, 1), (0x2B, 1),
            (0x30, 1), (0x31, 1), (0x32, 1), (0x33, 1), (0x34, 32),
            (0x40, 1), (0x41, 0), (0x50, 1), (0x60, 1), (0x70, 3), (0x71, 2), (0x72, 1)])
        {
            table[command] = (sbyte)count;
        }

        return table;
    }

    // ------------------------------------------------------------------
    // 矩阵操作
    // ------------------------------------------------------------------

    private int CurrentMode() => _mode != UnknownMode ? _mode : throw GxFault.Instance;

    /// <summary>在当前 <see cref="MTX_MODE"/> 指向的矩阵上执行一次写入。</summary>
    private void LoadCurrent(ReadOnlySpan<int> values, bool includesVector)
    {
        switch (CurrentMode())
        {
            case ProjectionMode:
                _projection.Load(values);
                break;
            case PositionMode:
                _position.Load(values);
                break;
            case PositionAndVectorMode:
                _position.Load(values);
                if (includesVector)
                {
                    _vector.Load(values);
                }

                break;
            case TextureMode:
                _texture.Load(values);
                break;
        }
    }

    /// <summary>在当前 <see cref="MTX_MODE"/> 指向的矩阵上执行一次右乘。</summary>
    private void MultiplyCurrent(ReadOnlySpan<int> factor, bool includesVector)
    {
        switch (CurrentMode())
        {
            case ProjectionMode:
                _projection.MultiplyBy(factor);
                break;
            case PositionMode:
                _position.MultiplyBy(factor);
                break;
            case PositionAndVectorMode:
                _position.MultiplyBy(factor);
                if (includesVector)
                {
                    _vector.MultiplyBy(factor);
                }

                break;
            case TextureMode:
                _texture.MultiplyBy(factor);
                break;
        }
    }

    private void Push()
    {
        switch (CurrentMode())
        {
            case ProjectionMode:
                _projectionStack.CopyFrom(_projection);
                _projectionPointer ^= 1;
                break;
            case PositionMode or PositionAndVectorMode:
                _positionStack[_positionPointer & 31].CopyFrom(_position);
                _vectorStack[_positionPointer & 31].CopyFrom(_vector);
                _positionPointer = (_positionPointer + 1) & 63;
                break;
            default:
                // 纹理矩阵栈不受支持:与原引擎一致地拒绝执行(这里只是不改变状态)。
                throw GxFault.Instance;
        }
    }

    private void Pop(int parameter)
    {
        switch (CurrentMode())
        {
            case ProjectionMode:
                _projectionPointer ^= 1;
                _projection.CopyFrom(_projectionStack);
                break;
            case PositionMode or PositionAndVectorMode:
                int offset = (parameter << 26) >> 26;
                _positionPointer = (_positionPointer - offset) & 63;
                _position.CopyFrom(_positionStack[_positionPointer & 31]);
                _vector.CopyFrom(_vectorStack[_positionPointer & 31]);
                break;
            default:
                throw GxFault.Instance;
        }
    }

    private void Store(int parameter)
    {
        switch (CurrentMode())
        {
            case ProjectionMode:
                _projectionStack.CopyFrom(_projection);
                break;
            case PositionMode or PositionAndVectorMode:
                int address = parameter & 31;
                _positionStack[address].CopyFrom(_position);
                _vectorStack[address].CopyFrom(_vector);
                break;
            default:
                throw GxFault.Instance;
        }
    }

    private void Restore(int parameter)
    {
        switch (CurrentMode())
        {
            case ProjectionMode:
                _projection.CopyFrom(_projectionStack);
                break;
            case PositionMode or PositionAndVectorMode:
                int address = parameter & 31;
                _position.CopyFrom(_positionStack[address]);
                _vector.CopyFrom(_vectorStack[address]);
                break;
            default:
                throw GxFault.Instance;
        }
    }

    /// <summary>
    /// 把命令参数展开成 4x4 定点矩阵,写入实例复用缓冲 <see cref="_expanded"/>。
    /// 语义与 <c>GeometryEngine.Expand</c> 逐位一致。
    /// </summary>
    private ReadOnlySpan<int> Expand(byte command, ReadOnlySpan<int> m)
    {
        int[] result = _expanded;
        switch (command)
        {
            case MTX_LOAD_4x4 or MTX_MULT_4x4:
                for (int i = 0; i < 16; i++)
                {
                    result[i] = m[i];
                }

                break;
            case MTX_LOAD_4x3 or MTX_MULT_4x3:
                for (int row = 0; row < 4; row++)
                {
                    result[(row * 4) + 0] = m[(row * 3) + 0];
                    result[(row * 4) + 1] = m[(row * 3) + 1];
                    result[(row * 4) + 2] = m[(row * 3) + 2];
                    result[(row * 4) + 3] = row == 3 ? One : 0;
                }

                break;
            case MTX_MULT_3x3:
                for (int row = 0; row < 3; row++)
                {
                    result[(row * 4) + 0] = m[(row * 3) + 0];
                    result[(row * 4) + 1] = m[(row * 3) + 1];
                    result[(row * 4) + 2] = m[(row * 3) + 2];
                    result[(row * 4) + 3] = 0;
                }

                for (int column = 0; column < 4; column++)
                {
                    result[(3 * 4) + column] = column == 3 ? One : 0;
                }

                break;
            case MTX_SCALE:
                for (int i = 0; i < 16; i++)
                {
                    result[i] = 0;
                }

                result[0] = m[0];
                result[5] = m[1];
                result[10] = m[2];
                result[15] = One;
                break;
            default:
                for (int i = 0; i < 16; i++)
                {
                    result[i] = 0;
                }

                result[0] = One;
                result[5] = One;
                result[10] = One;
                result[12] = m[0];
                result[13] = m[1];
                result[14] = m[2];
                result[15] = One;
                break;
        }

        return result;
    }

    private Matrix ClipMatrix()
    {
        if (!_isClipCurrent)
        {
            _clipCoordinates.CopyFrom(_projection);
            _clipCoordinates.MultiplyBy(_position.Values);
            _clipCoordinates.IsKnown &= _position.IsKnown;
            _isClipCurrent = true;
        }

        return _clipCoordinates;
    }

    // ------------------------------------------------------------------
    // 顶点 / 颜色 / 光照 / 纹理坐标
    // ------------------------------------------------------------------

    private void SetColor(int parameter) => SetColorChannels(parameter & 0x1F, (parameter >> 5) & 0x1F, (parameter >> 10) & 0x1F);

    private void SetColorChannels(int r, int g, int b)
    {
        _color = (Expand5(r), Expand5(g), Expand5(b));

        static byte Expand5(int value) => (byte)((value * 2) + ((value + 31) / 32));
    }

    private void SetDiffuseAmbient(int parameter)
    {
        _diffuse[0] = parameter & 0x1F;
        _diffuse[1] = (parameter >> 5) & 0x1F;
        _diffuse[2] = (parameter >> 10) & 0x1F;
        _ambient[0] = (parameter >> 16) & 0x1F;
        _ambient[1] = (parameter >> 21) & 0x1F;
        _ambient[2] = (parameter >> 26) & 0x1F;
        if ((parameter & 0x8000) != 0)
        {
            SetColorChannels(_diffuse[0], _diffuse[1], _diffuse[2]);
        }
    }

    private void SetSpecularEmission(int parameter)
    {
        _specular[0] = parameter & 0x1F;
        _specular[1] = (parameter >> 5) & 0x1F;
        _specular[2] = (parameter >> 10) & 0x1F;
        _useShininessTable = (parameter & 0x8000) != 0;
        _emission[0] = (parameter >> 16) & 0x1F;
        _emission[1] = (parameter >> 21) & 0x1F;
        _emission[2] = (parameter >> 26) & 0x1F;
    }

    private void SetLightVector(int parameter)
    {
        int light = (parameter >> 30) & 3;
        int x = (parameter << 22) >> 22;
        int y = (parameter << 12) >> 22;
        int z = (parameter << 2) >> 22;
        int[] m = _vector.Values;
        int tx = (x * m[0]) + (y * m[4]) + (z * m[8]);
        int ty = (x * m[1]) + (y * m[5]) + (z * m[9]);
        int tz = (x * m[2]) + (y * m[6]) + (z * m[10]);
        int offset = light * 3;
        _lightDirection[offset + 0] = (-(tx >> 12) << 21) >> 21;
        _lightDirection[offset + 1] = (-(ty >> 12) << 21) >> 21;
        _lightDirection[offset + 2] = (-(tz >> 12) << 21) >> 21;
        int den = -((tz << 9) >> 21) + (1 << 9);
        _specRecip[light] = den == 0 ? 0 : (1 << 18) / den;
    }

    private void SetLightColor(int parameter)
    {
        int light = (parameter >> 30) & 3;
        int offset = light * 3;
        _lightColor[offset + 0] = parameter & 0x1F;
        _lightColor[offset + 1] = (parameter >> 5) & 0x1F;
        _lightColor[offset + 2] = (parameter >> 10) & 0x1F;
    }

    private void SetNormal(int parameter)
    {
        int nx = (parameter << 22) >> 22;
        int ny = (parameter << 12) >> 22;
        int nz = (parameter << 2) >> 22;
        if (_textureParameters is not null && TransformationMode == NormalSource && _rawTexCoord is { } raw)
        {
            int[] t = KnownTexture().Values;
            long ds = (((long)nx * t[0]) + ((long)ny * t[4]) + ((long)nz * t[8])) >> 21;
            long dt = (((long)nx * t[1]) + ((long)ny * t[5]) + ((long)nz * t[9])) >> 21;
            _texCoord = ((short)(raw.S + ds), (short)(raw.T + dt));
        }

        int[] m = _vector.Values;
        int ntx = (((nx * m[0]) + (ny * m[4]) + (nz * m[8])) << 9) >> 21;
        int nty = (((nx * m[1]) + (ny * m[5]) + (nz * m[9])) << 9) >> 21;
        int ntz = (((nx * m[2]) + (ny * m[6]) + (nz * m[10])) << 9) >> 21;

        uint attr = _polygonAttributes ?? 0;
        uint r = (uint)_emission[0] << 14;
        uint g = (uint)_emission[1] << 14;
        uint b = (uint)_emission[2] << 14;

        for (int i = 0; i < 4; i++)
        {
            if ((attr & (1u << i)) == 0)
            {
                continue;
            }

            int offset = i * 3;
            int dot = ((_lightDirection[offset + 0] * ntx) >> 9)
                + ((_lightDirection[offset + 1] * nty) >> 9)
                + ((_lightDirection[offset + 2] * ntz) >> 9);

            int shinelevel;
            if (dot > 0)
            {
                int diffdot = (dot << 21) >> 21;
                r += (uint)(_diffuse[0] * _lightColor[offset + 0] * diffdot) & 0xFFFFF;
                g += (uint)(_diffuse[1] * _lightColor[offset + 1] * diffdot) & 0xFFFFF;
                b += (uint)(_diffuse[2] * _lightColor[offset + 2] * diffdot) & 0xFFFFF;

                dot = ((dot + ntz) << 21) >> 21;
                dot = ((dot * dot) >> 10) & 0x3FF;
                shinelevel = ((dot * _specRecip[i]) >> 8) - (1 << 9);
                if (shinelevel < 0)
                {
                    shinelevel = 0;
                }
                else
                {
                    shinelevel = (shinelevel << 18) >> 18;
                    if (shinelevel < 0)
                    {
                        shinelevel = 0;
                    }
                    else if (shinelevel > 0x1FF)
                    {
                        shinelevel = 0x1FF;
                    }
                }
            }
            else
            {
                shinelevel = 0;
            }

            if (_useShininessTable)
            {
                shinelevel = _shininess[shinelevel >> 2] << 1;
            }

            r += (uint)(((_specular[0] * shinelevel) + (_ambient[0] << 9)) * _lightColor[offset + 0]);
            g += (uint)(((_specular[1] * shinelevel) + (_ambient[1] << 9)) * _lightColor[offset + 1]);
            b += (uint)(((_specular[2] * shinelevel) + (_ambient[2] << 9)) * _lightColor[offset + 2]);
        }

        SetColorChannels(
            Math.Min((int)(r >> 14), 31),
            Math.Min((int)(g >> 14), 31),
            Math.Min((int)(b >> 14), 31));
    }

    private void SetTexCoord(int parameter)
    {
        _rawTexCoord = ((short)parameter, (short)(parameter >> 16));
        switch (TransformationMode)
        {
            case 0:
                _texCoord = _rawTexCoord;
                break;
            case TexCoordSource:
                int[] m = KnownTexture().Values;
                long s = (short)parameter;
                long t = (short)(parameter >> 16);
                _texCoord = ((short)(((s * m[0]) + (t * m[4]) + m[8] + m[12]) >> 12), (short)(((s * m[1]) + (t * m[5]) + m[9] + m[13]) >> 12));
                break;
            default:
                _texCoord = null;
                break;
        }
    }

    private Matrix KnownTexture() => _texture.IsKnown ? _texture : throw GxFault.Instance;

    private int TextureFormat => (int)((_textureParameters ?? throw GxFault.Instance) >> TextureFormatShift) & 7;

    private int TransformationMode => (int)((_textureParameters ?? throw GxFault.Instance) >> TransformationModeShift);

    private void BeginVertexList(int parameter)
    {
        _attributesInUse = _polygonAttributes ?? throw GxFault.Instance;
        _primitive = parameter & 3;
        _pending = 0;
        _stripPolygons = 0;
    }

    private void SetVertex(byte command, ReadOnlySpan<int> parameters)
    {
        int primitive = _primitive ?? throw GxFault.Instance;
        int p = parameters[0];
        _vertexPosition = command switch
        {
            VTX_16 => ((short)p, (short)(p >> 16), (short)(parameters.Length > 1 ? parameters[1] : 0)),
            VTX_10 => (TenBits(p, 0, 6), TenBits(p, 10, 6), TenBits(p, 20, 6)),
            VTX_XY => ((short)p, (short)(p >> 16), KnownPosition().Z),
            VTX_XZ => ((short)p, KnownPosition().Y, (short)(p >> 16)),
            VTX_YZ => (KnownPosition().X, (short)p, (short)(p >> 16)),
            _ => ((short)(KnownPosition().X + TenBits(p, 0, 0)), (short)(KnownPosition().Y + TenBits(p, 10, 0)), (short)(KnownPosition().Z + TenBits(p, 20, 0))),
        };

        // 先算完变换再入槽:变换失败时不会留下"半个顶点"污染后续提交。
        GeometryEngine.Vertex vertex = Transform(_vertexPosition.Value);
        if (_pending is < 0 or > 3)
        {
            _pending = 0;
        }

        _pendingSlots[_pending] = (vertex, -1);
        _pending++;

        switch (primitive)
        {
            case Triangles when _pending == 3:
                Submit(TriangleOrder);
                _pending = 0;
                break;
            case Quads when _pending == 4:
                Submit(QuadOrder);
                _pending = 0;
                break;
            case TriangleStrips when _pending == 3:
                Submit(_stripPolygons % 2 == 0 ? TriangleOrder : FlippedTriangleOrder);
                (_pendingSlots[0], _pendingSlots[1], _pending) = (_pendingSlots[1], _pendingSlots[2], 2);
                _stripPolygons++;
                break;
            case QuadStrips when _pending == 4:
                Submit(QuadStripOrder);
                (_pendingSlots[0], _pendingSlots[1], _pending) = (_pendingSlots[2], _pendingSlots[3], 2);
                _stripPolygons++;
                break;
        }

        static short TenBits(int value, int shift, int fractionWidening) => (short)(((value << (22 - shift)) >> 22) << fractionWidening);
    }

    private (short X, short Y, short Z) KnownPosition() => _vertexPosition ?? throw GxFault.Instance;

    private GeometryEngine.Vertex Transform((short X, short Y, short Z) position)
    {
        Matrix clip = ClipMatrix();
        if (!clip.IsKnown)
        {
            throw GxFault.Instance;
        }

        int[] m = clip.Values;
        long x = position.X;
        long y = position.Y;
        long z = position.Z;
        int Row(int column) => (int)(((x * m[column]) + (y * m[4 + column]) + (z * m[8 + column]) + ((long)One * m[12 + column])) >> 12);

        var color = _color ?? throw GxFault.Instance;
        (short S, short T)? texCoord = TransformationMode == VertexSource ? VertexSourceTexCoord(position) : _texCoord;
        return new GeometryEngine.Vertex(Row(0), Row(1), Row(2), Row(3), color.Red, color.Green, color.Blue, texCoord?.S ?? 0, texCoord?.T ?? 0, texCoord is not null);
    }

    private (short S, short T) VertexSourceTexCoord((short X, short Y, short Z) position)
    {
        int[] m = KnownTexture().Values;
        var raw = _rawTexCoord ?? throw GxFault.Instance;
        long S(int column, short start) => ((position.X * (long)m[column]) + (position.Y * (long)m[4 + column]) + (position.Z * (long)m[8 + column]) + ((long)start << 20)) >> 20;
        return ((short)S(0, raw.S), (short)S(1, raw.T));
    }

    // ------------------------------------------------------------------
    // 多边形提交与裁剪(逐条复刻 GeometryEngine.Polygons)
    // ------------------------------------------------------------------

    /// <summary>
    /// 提交一个多边形。外层包裹异常兜底:任何缺失状态(VIEWPORT / TEXIMAGE_PARAM / PLTT_BASE 等)
    /// 都只会丢弃这一个多边形,且必定重建共享顶点索引表,不会污染下一个多边形。
    /// </summary>
    private void Submit(ReadOnlySpan<int> order)
    {
        try
        {
            SubmitCore(order);
        }
        catch (GxFault)
        {
            Forget();
        }
        catch (Exception)
        {
            Forget();
        }
    }

    private void SubmitCore(ReadOnlySpan<int> order)
    {
        List<GeometryEngine.Vertex> polygon = _submitScratch;
        polygon.Clear();
        for (int i = 0; i < order.Length; i++)
        {
            polygon.Add(_pendingSlots[order[i]].Vertex);
        }

        Int128 facing = Facing(polygon);
        bool isShown = facing == 0 || ((_attributesInUse & (facing > 0 ? FrontSurface : BackSurface)) != 0);
        if (!isShown || ((_attributesInUse & FarPlaneIntersecting) == 0 && AnyBeyondW(polygon)))
        {
            Forget();
            return;
        }

        // 战斗远景背景横向拓宽:必须在边距副本与主画面裁剪之前完成,两者才拿到同一份几何。
        if (_battleBgWidenScale > 1.001f && IsBattleBackgroundPolygon(polygon))
        {
            WidenBackground(polygon, _battleBgWidenScale);
        }

        if (!_skipMargin)
        {
            AddMarginPolygon(polygon, facing >= 0);
        }
        if (_marginOnly)
        {
            return;
        }

        bool isClipped = AnyOutside(polygon, Reach.Screen);
        if (isClipped)
        {
            polygon = Clip(polygon, Reach.Screen);
        }

        if (polygon.Count == 0)
        {
            Forget();
            return;
        }

        uint viewport = _viewport ?? throw GxFault.Instance;
        List<GeometryEngine.Vertex> onScreen = _onScreenScratch;
        onScreen.Clear();
        for (int i = 0; i < polygon.Count; i++)
        {
            onScreen.Add(OnScreen(polygon[i], viewport));
        }

        polygon = onScreen;
        if (IsHiddenOneDot(polygon))
        {
            Forget();
            return;
        }

        int sharedCount = 0;
        if (!isClipped)
        {
            for (int i = 0; i < order.Length; i++)
            {
                if (_pendingSlots[order[i]].Index >= 0)
                {
                    sharedCount++;
                }
            }
        }

        if (_polygons.Count >= MaxPolygons || _vertices.Count + polygon.Count - sharedCount > MaxVertices)
        {
            // 原实现在这里还会置 DISP3DCNT 的溢出位;重放器不允许产生任何引擎副作用,故只丢弃。
            Forget();
            return;
        }

        uint textureParameters = _textureParameters ?? throw GxFault.Instance;
        int format = (int)(textureParameters >> TextureFormatShift) & 7;
        if (format != 0 && AnyWithoutTexCoord(polygon))
        {
            throw GxFault.Instance;
        }

        uint paletteBase = format is 0 or DirectTexture ? 0 : _paletteBase ?? throw GxFault.Instance;
        bool usesWBuffer = ((_swapParameters ?? throw GxFault.Instance) & WBuffering) != 0;

        int[] indices = RentIntArray(polygon.Count);
        for (int i = 0; i < polygon.Count; i++)
        {
            int pendingIndex = isClipped ? -1 : order[i];
            if (pendingIndex >= 0 && _pendingSlots[pendingIndex].Index >= 0)
            {
                indices[i] = _pendingSlots[pendingIndex].Index;
                continue;
            }

            indices[i] = _vertices.Count;
            _vertices.Add(polygon[i]);
            if (pendingIndex >= 0)
            {
                _pendingSlots[pendingIndex].Index = indices[i];
            }
        }

        if (isClipped)
        {
            Forget();
        }

        var (depths, ws) = Depths(polygon, usesWBuffer);
        _polygons.Add(new GeometryEngine.Polygon(_attributesInUse, textureParameters, paletteBase, indices, facing >= 0, depths, ws));
    }

    /// <summary>
    /// 判断多边形是否属于"远景 3D 背景":要求全部顶点的投影深度都达到
    /// <see cref="FarBackgroundDepth"/>。
    /// </summary>
    private bool IsBattleBackgroundPolygon(List<GeometryEngine.Vertex> polygon)
    {
        if (polygon.Count == 0)
        {
            return false;
        }

        bool usesWBuffer = ((_swapParameters ?? 0) & WBuffering) != 0;
        int size = 0;
        for (int i = 0; i < polygon.Count; i++)
        {
            GeometryEngine.Vertex vertex = polygon[i];
            int candidate = 0;
            // W 还是未裁剪的 clip-space W:必须显式封顶,否则 >=32 的移位会按 &31 回绕成死循环。
            while (candidate < 32 && ((uint)vertex.W >> candidate) != 0)
            {
                candidate += WSizeStep;
            }

            if (candidate > size)
            {
                size = candidate;
            }
        }

        for (int i = 0; i < polygon.Count; i++)
        {
            GeometryEngine.Vertex vertex = polygon[i];
            long depth = usesWBuffer
                ? size < NormalizedWBits ? vertex.W : (vertex.W >> (size - NormalizedWBits)) << (size - NormalizedWBits)
                : vertex.W != 0 ? ((((long)vertex.Z * ZScale) / vertex.W) + ZBias) * DepthScale
                : ZeroWDepth;
            if (depth < FarBackgroundDepth)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>只缩放 clip-space 的 X,保持 Y / Z / W 与 UV 不变。</summary>
    private static void WidenBackground(List<GeometryEngine.Vertex> polygon, float scale)
    {
        for (int i = 0; i < polygon.Count; i++)
        {
            GeometryEngine.Vertex vertex = polygon[i];
            long widened = (long)Math.Round(vertex.X * (double)scale);
            polygon[i] = vertex with { X = (int)Math.Clamp(widened, int.MinValue, int.MaxValue) };
        }
    }

    private void AddMarginPolygon(List<GeometryEngine.Vertex> polygon, bool isFrontFacing)
    {
        if (_viewport is not { } viewport || _textureParameters is not { } textureParameters || _swapParameters is not { } swapParameters)
        {
            return;
        }

        int format = (int)(textureParameters >> TextureFormatShift) & 7;
        uint? paletteBase = format is 0 or DirectTexture ? 0 : _paletteBase;
        if (paletteBase is null || (format != 0 && AnyWithoutTexCoord(polygon)))
        {
            return;
        }

        long viewportWidth = ((viewport >> 16) & 0xFF) - (viewport & 0xFF) + 1;
        var reach = new Reach(viewportWidth + (2 * MarginReach), viewportWidth);
        List<GeometryEngine.Vertex> clipped = AnyOutside(polygon, reach) ? Clip(polygon, reach) : polygon;
        if (clipped.Count == 0)
        {
            return;
        }

        List<GeometryEngine.Vertex> onScreen = _marginScratch;
        onScreen.Clear();
        for (int i = 0; i < clipped.Count; i++)
        {
            onScreen.Add(OnScreen(clipped[i], viewport));
        }

        clipped = onScreen;
        if (IsHiddenOneDot(clipped) || _marginPolygons.Count >= MaxMarginPolygons || _marginVertices.Count + clipped.Count > MaxMarginVertices)
        {
            return;
        }

        int[] indices = RentIntArray(clipped.Count);
        for (int i = 0; i < clipped.Count; i++)
        {
            indices[i] = _marginVertices.Count;
            _marginVertices.Add(clipped[i]);
        }

        var (depths, ws) = Depths(clipped, (swapParameters & WBuffering) != 0);
        _marginPolygons.Add(new GeometryEngine.Polygon(_attributesInUse, textureParameters, paletteBase.Value, indices, isFrontFacing, depths, ws));
    }

    private void Forget()
    {
        for (int i = 0; i < _pendingSlots.Length; i++)
        {
            _pendingSlots[i].Index = -1;
        }
    }

    private static Int128 Facing(List<GeometryEngine.Vertex> polygon)
    {
        var (a, b, c) = (polygon[0], polygon[1], polygon[2]);
        return (a.X * (((Int128)b.Y * c.W) - ((Int128)c.Y * b.W)))
            - (a.Y * (((Int128)b.X * c.W) - ((Int128)c.X * b.W)))
            + (a.W * (((Int128)b.X * c.Y) - ((Int128)c.X * b.Y)));
    }

    private static bool IsOutside(GeometryEngine.Vertex vertex, Reach reachX)
    {
        var clipVertex = ClipVertex.From(vertex);
        return clipVertex.IsOutside(0, 1, reachX) || clipVertex.IsOutside(0, -1, reachX) || Math.Abs((long)vertex.Y) > vertex.W || Math.Abs((long)vertex.Z) > vertex.W;
    }

    /// <summary>裁剪结果写入实例复用缓冲 <see cref="_clipResultScratch"/>。</summary>
    private List<GeometryEngine.Vertex> Clip(List<GeometryEngine.Vertex> polygon, Reach reachX)
    {
        List<ClipVertex> a = _clipA;
        List<ClipVertex> b = _clipB;
        a.Clear();
        b.Clear();
        for (int i = 0; i < polygon.Count; i++)
        {
            a.Add(ClipVertex.From(polygon[i]));
        }

        for (int axisIndex = 0; axisIndex < ClipAxes.Length; axisIndex++)
        {
            int axis = ClipAxes[axisIndex];
            Reach reach = axis == 0 ? reachX : Reach.Screen;

            b.Clear();
            ClipAgainst(a, b, axis, 1, reach);
            a.Clear();
            ClipAgainst(b, a, axis, -1, reach);

            for (int i = 0; i < a.Count; i++)
            {
                a[i] = a[i].WithWholeColors();
            }
        }

        List<GeometryEngine.Vertex> result = _clipResultScratch;
        result.Clear();
        for (int i = 0; i < a.Count; i++)
        {
            result.Add(a[i].ToVertex());
        }

        return result;
    }

    private static void ClipAgainst(List<ClipVertex> vertices, List<ClipVertex> clipped, int axis, int side, Reach reach)
    {
        int count = vertices.Count;
        for (int i = 0; i < count; i++)
        {
            ClipVertex vertex = vertices[i];
            if (!vertex.IsOutside(axis, side, reach))
            {
                clipped.Add(vertex);
                continue;
            }

            ClipVertex previous = vertices[(i + count - 1) % count];
            if (!previous.IsOutside(axis, side, reach))
            {
                clipped.Add(vertex.TowardsInside(previous, axis, side, reach));
            }

            ClipVertex next = vertices[(i + 1) % count];
            if (!next.IsOutside(axis, side, reach))
            {
                clipped.Add(vertex.TowardsInside(next, axis, side, reach));
            }
        }
    }

    private static GeometryEngine.Vertex OnScreen(GeometryEngine.Vertex vertex, uint viewport)
    {
        int w = vertex.W & ScreenWMask;
        if (w == 0)
        {
            return vertex with { W = 0, ScreenX = 0, ScreenY = 0 };
        }

        long x1 = viewport & 0xFF;
        long y1 = (viewport >> 8) & 0xFF;
        long x2 = (viewport >> 16) & 0xFF;
        long y2 = viewport >> 24;
        if (x2 < x1 || y2 < y1)
        {
            // 原实现抛 NotSupportedException;这里降级成"丢弃该多边形"。
            throw GxFault.Instance;
        }

        long scale = GeometryDebug.RenderScale3D > 1 ? GeometryDebug.RenderScale3D : 1;
        long width = (x2 - x1 + 1) * scale;
        long height = (y2 - y1 + 1) * scale;

        long x = ((vertex.X + (long)w) * width / (2L * w)) + (x1 * scale);
        long line = (((long)w - vertex.Y) * height / (2L * w)) + ((Video.VisibleLines - 1 - y2) * scale);
        return vertex with { W = w, ScreenX = (int)x, ScreenY = (int)line };
    }

    private bool IsHiddenOneDot(List<GeometryEngine.Vertex> polygon)
    {
        if ((_attributesInUse & OneDotPolygonsBehind) != 0)
        {
            return false;
        }

        if (polygon.Count == 0)
        {
            return true;
        }

        long depth = (long)_oneDotDepth << OneDotDepthToW;
        GeometryEngine.Vertex first = polygon[0];
        for (int i = 0; i < polygon.Count; i++)
        {
            GeometryEngine.Vertex vertex = polygon[i];
            if ((vertex.ScreenX, vertex.ScreenY) != (first.ScreenX, first.ScreenY) || vertex.W <= depth)
            {
                return false;
            }
        }

        return true;
    }

    private (int[] Depths, int[] NormalizedWs) Depths(List<GeometryEngine.Vertex> polygon, bool usesWBuffer)
    {
        int size = 0;
        for (int i = 0; i < polygon.Count; i++)
        {
            uint w = (uint)polygon[i].W;
            // 封顶 32 位,避免异常 W 造成移位回绕死循环。
            while (size < 32 && (w >> size) != 0)
            {
                size += WSizeStep;
            }
        }

        int[] depths = RentIntArray(polygon.Count);
        int[] normalizedWs = RentIntArray(polygon.Count);
        for (int i = 0; i < polygon.Count; i++)
        {
            GeometryEngine.Vertex vertex = polygon[i];
            (int w, int shifted) = size < NormalizedWBits
                ? (vertex.W << (NormalizedWBits - size), vertex.W)
                : (vertex.W >> (size - NormalizedWBits), (vertex.W >> (size - NormalizedWBits)) << (size - NormalizedWBits));
            long depth = usesWBuffer ? shifted
                : vertex.W != 0 ? ((((long)vertex.Z * ZScale) / vertex.W) + ZBias) * DepthScale
                : ZeroWDepth;
            depths[i] = (int)Math.Clamp(depth, 0, MaxDepth);
            normalizedWs[i] = w;
        }

        return (depths, normalizedWs);
    }

    private static bool AnyBeyondW(List<GeometryEngine.Vertex> polygon)
    {
        for (int i = 0; i < polygon.Count; i++)
        {
            if (polygon[i].Z > polygon[i].W)
            {
                return true;
            }
        }

        return false;
    }

    private static bool AnyOutside(List<GeometryEngine.Vertex> polygon, Reach reach)
    {
        for (int i = 0; i < polygon.Count; i++)
        {
            if (IsOutside(polygon[i], reach))
            {
                return true;
            }
        }

        return false;
    }

    private static bool AnyWithoutTexCoord(List<GeometryEngine.Vertex> polygon)
    {
        for (int i = 0; i < polygon.Count; i++)
        {
            if (!polygon[i].HasTexCoord)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>安全切片:越界时返回空跨度(由 <see cref="Matrix.LoadFrom"/> 零填充)。</summary>
    private static ReadOnlySpan<int> Slice16(ReadOnlySpan<int> values, int offset)
    {
        return offset >= 0 && offset + 16 <= values.Length ? values.Slice(offset, 16) : default;
    }

    private static Matrix[] CreateStack()
    {
        Matrix[] stack = new Matrix[32];
        for (int i = 0; i < stack.Length; i++)
        {
            stack[i] = new Matrix();
        }

        return stack;
    }

    // ------------------------------------------------------------------
    // 内部类型
    // ------------------------------------------------------------------

    /// <summary>
    /// 重放期间可预期的"几何状态不完整"信号。用单例避免每次分配异常对象,
    /// 只在状态异常(正常游戏不会出现)时抛出,由 <see cref="ExecuteSafely"/> 就地吞掉。
    /// </summary>
    private sealed class GxFault : Exception
    {
        public static readonly GxFault Instance = new();

        private GxFault()
            : base("几何引擎状态不完整")
        {
        }
    }

    /// <summary>
    /// 定点 1.12 的 4x4 矩阵,行为与 <c>GeometryEngine.Matrix</c> 完全一致。
    /// </summary>
    private sealed class Matrix
    {
        public readonly int[] Values = new int[16];

        public bool IsKnown { get; set; }

        /// <summary>
        /// 从帧首快照载入。<see cref="GxStartState"/> 不携带"是否已设置"标志,
        /// 因此用"非全零即视为已知"的判据:未设置过的矩阵在真机上恒为全零。
        /// </summary>
        public void LoadFrom(ReadOnlySpan<int> source)
        {
            // 快照是外部可写对象:长度不足时零填充,绝不因为数据畸形而抛异常。
            int count = Math.Min(16, source.Length);
            source[..count].CopyTo(Values);
            if (count < 16)
            {
                Values.AsSpan(count).Clear();
            }

            IsKnown = !IsAllZero(Values);
        }

        public void CopyFrom(Matrix other)
        {
            other.Values.CopyTo(Values, 0);
            IsKnown = other.IsKnown;
        }

        public void Load(ReadOnlySpan<int> values)
        {
            values[..16].CopyTo(Values);
            IsKnown = true;
        }

        public void MultiplyBy(ReadOnlySpan<int> m)
        {
            Span<int> result = stackalloc int[16];
            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 4; x++)
                {
                    long sum = 0;
                    for (int k = 0; k < 4; k++)
                    {
                        sum += (long)m[(y * 4) + k] * Values[(k * 4) + x];
                    }

                    result[(y * 4) + x] = (int)(sum >> 12);
                }
            }

            result.CopyTo(Values);
        }

        private static bool IsAllZero(ReadOnlySpan<int> values)
        {
            for (int i = 0; i < values.Length; i++)
            {
                if (values[i] != 0)
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>NDS 裁剪体积用"分子/分母"表达横向可达范围。</summary>
    private readonly struct Reach
    {
        public static readonly Reach Screen = new(1, 1);

        public readonly long Numerator;
        public readonly long Denominator;

        public Reach(long numerator, long denominator)
        {
            Numerator = numerator;
            Denominator = denominator;
        }
    }

    /// <summary>裁剪工作顶点:颜色保持 12 位小数精度,便于插值后再还原。</summary>
    private readonly struct ClipVertex
    {
        private readonly int _x;
        private readonly int _y;
        private readonly int _z;
        private readonly int _w;
        private readonly int _red;
        private readonly int _green;
        private readonly int _blue;
        private readonly short _s;
        private readonly short _t;
        private readonly bool _hasTexCoord;

        private ClipVertex(int x, int y, int z, int w, int red, int green, int blue, short s, short t, bool hasTexCoord)
        {
            _x = x;
            _y = y;
            _z = z;
            _w = w;
            _red = red;
            _green = green;
            _blue = blue;
            _s = s;
            _t = t;
            _hasTexCoord = hasTexCoord;
        }

        public static ClipVertex From(GeometryEngine.Vertex vertex) => new(
            vertex.X,
            vertex.Y,
            vertex.Z,
            vertex.W,
            Fixed(vertex.Red),
            Fixed(vertex.Green),
            Fixed(vertex.Blue),
            vertex.S,
            vertex.T,
            vertex.HasTexCoord);

        public bool IsOutside(int axis, int side, Reach reach)
        {
            long coordinate = Coordinate(axis) * reach.Denominator;
            long limit = _w * reach.Numerator;
            return side > 0 ? coordinate > limit : coordinate < -limit;
        }

        public ClipVertex TowardsInside(ClipVertex inside, int axis, int side, Reach reach)
        {
            long numerator = (_w * reach.Numerator) - (side * Coordinate(axis) * reach.Denominator);
            long denominator = numerator - ((inside._w * reach.Numerator) - (side * inside.Coordinate(axis) * reach.Denominator));
            int Along(int from, int to) => (int)(from + ((long)(to - from) * numerator / denominator));

            int w = Along(_w, inside._w);
            int limit = (int)(side * w * reach.Numerator / reach.Denominator);
            return new ClipVertex(
                axis == 0 ? limit : Along(_x, inside._x),
                axis == 1 ? limit : Along(_y, inside._y),
                axis == 2 ? limit : Along(_z, inside._z),
                w,
                Along(_red, inside._red),
                Along(_green, inside._green),
                Along(_blue, inside._blue),
                (short)Along(_s, inside._s),
                (short)Along(_t, inside._t),
                _hasTexCoord && inside._hasTexCoord);
        }

        public ClipVertex WithWholeColors() => new(_x, _y, _z, _w, Whole(_red), Whole(_green), Whole(_blue), _s, _t, _hasTexCoord);

        public GeometryEngine.Vertex ToVertex() => new(_x, _y, _z, _w, Expanded(_red), Expanded(_green), Expanded(_blue), _s, _t, _hasTexCoord);

        private int Coordinate(int axis) => axis switch
        {
            0 => _x,
            1 => _y,
            _ => _z,
        };

        private static int Fixed(byte color) => ((color >> 1) << ColorFractionBits) + ColorFraction;

        private static int Whole(int color) => (color & ~ColorFraction) + ColorFraction;

        private static byte Expanded(int color) => (byte)((color >> ColorFractionBits) == 0 ? 0 : ((color >> ColorFractionBits) * 2) + 1);
    }
}
