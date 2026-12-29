namespace NTRModern;

internal static partial class GeometryEngine
{
    private const int MaxPolygons = 2048;
    private const int MaxVertices = 6144;
    // 宽屏扩展区裁剪范围比主屏更宽，沿用主屏 2048/6144 上限会导致地形/建筑先占满顶点数，
    // 从而静默丢弃后续提交的角色与 NPC 精灵。这里独立扩容，原版主屏限制保持不变。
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
    private const long RAMCountResetDelay = 10;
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

    // 双缓冲 3D 顶点/多边形列表：CompleteSwap 时 O(1) 交换引用，消除每帧 ~112KB MarginVertices.ToArray() 进入 LOH 与 14MB/s GC/OOM 风暴。
    private static List<Vertex> VertexRAM = new(MaxVertices);
    private static List<Polygon> PolygonRAM = new(MaxPolygons);
    private static List<Vertex> MarginVertices = new(MaxMarginVertices);
    private static List<Polygon> MarginPolygons = new(MaxMarginPolygons);
    private static List<Vertex> _renderingVertexRAM = new(MaxVertices);
    private static List<Polygon> _renderingPolygonRAM = new(MaxPolygons);
    private static List<Vertex> _renderingMarginVertices = new(MaxMarginVertices);
    private static List<Polygon> _renderingMarginPolygons = new(MaxMarginPolygons);
    private static readonly List<Polygon> _filteredPolygonRAM = new(MaxPolygons);
    private static readonly (Vertex Vertex, int Index)[] Pending = new (Vertex, int)[4];
    // 复用临时裁剪与投影缓冲区，避免每个多边形（含被裁剪丢弃的）在热路径上分配 8+ 个 List，消除 40~795 次/秒 Gen0 GC 风暴。
    private static readonly List<ClipVertex> ClipScratchA = new(16);
    private static readonly List<ClipVertex> ClipScratchB = new(16);
    private static readonly List<Vertex> ClipResultScratch = new(16);
    private static readonly List<Vertex> OnScreenScratch = new(16);

    private static int? _primitive;
    private static uint _attributesInUse;
    private static int _pending;
    private static int _stripPolygons;
    private static (byte Red, byte Green, byte Blue)? _color;
    private static (short S, short T)? _rawTexCoord;
    private static (short S, short T)? _texCoord;
    private static (short X, short Y, short Z)? _position;
    private static bool _isRAMCountKnown;
    private static long? _ramCountResetAt;
    private static uint? _listSwapParameters;

    public static IReadOnlyList<Vertex> RenderingVertices { get; private set; } = [];

    public static IReadOnlyList<Polygon> RenderingPolygons { get; private set; } = [];

    public static uint? RenderingSwapParameters { get; private set; }

    public static IReadOnlyList<Vertex> RenderingMarginVertices { get; private set; } = [];

    public static IReadOnlyList<Polygon> RenderingMarginPolygons { get; private set; } = [];

    private static int TextureFormat => (int)((TextureParameters ?? throw Unknown("TEXIMAGE_PARAM")) >> TextureFormatShift) & 7;

    private static int TransformationMode => (int)((TextureParameters ?? throw Unknown("TEXIMAGE_PARAM")) >> TransformationModeShift);

    private static void ResetPolygons()
    {
        VertexRAM.Clear();
        PolygonRAM.Clear();
        MarginVertices.Clear();
        MarginPolygons.Clear();
        _renderingVertexRAM.Clear();
        _renderingPolygonRAM.Clear();
        _renderingMarginVertices.Clear();
        _renderingMarginPolygons.Clear();
        _filteredPolygonRAM.Clear();
        (RenderingVertices, RenderingPolygons, RenderingSwapParameters, _listSwapParameters) = ([], [], null, null);
        (RenderingMarginVertices, RenderingMarginPolygons) = ([], []);
        (_primitive, _attributesInUse, _pending, _stripPolygons) = (null, 0, 0, 0);
        (_color, _rawTexCoord, _texCoord, _position) = (null, null, null, null);
        (_isRAMCountKnown, _ramCountResetAt) = (false, null);
    }

    private static uint ReadRAMCount() => _isRAMCountKnown
        ? (uint)PolygonRAM.Count | ((uint)VertexRAM.Count << 16)
        : throw new NotSupportedException("The ARM9 read RAM_COUNT before the first SWAP_BUFFERS.");

    private static NotSupportedException Unknown(string state)
    {
        return new NotSupportedException($"The geometry engine used {state} before the game set it.");
    }

    private static readonly int[] Diffuse = new int[3];
    private static readonly int[] Ambient = new int[3];
    private static readonly int[] Specular = new int[3];
    private static readonly int[] Emission = new int[3];
    private static readonly int[,] LightDirection = new int[4, 3];
    private static readonly int[,] LightColor = new int[4, 3];
    private static readonly int[] SpecRecip = new int[4];
    private static bool _useShininessTable;

    private static void ResetLighting()
    {
        Array.Clear(Diffuse);
        Array.Clear(Ambient);
        Array.Clear(Specular);
        Array.Clear(Emission);
        Array.Clear(LightDirection);
        Array.Clear(LightColor);
        Array.Clear(SpecRecip);
        _useShininessTable = false;
    }

    /// <summary>
    /// 把本文件中持有的灯光、顶点颜色、纹理坐标与位置状态拷贝进帧首快照(供 GX 命令流录制使用)。
    /// </summary>
    private static void CapturePolygonStartState(GxStartState state)
    {
        Array.Copy(Diffuse, state.Diffuse, Diffuse.Length);
        Array.Copy(Ambient, state.Ambient, Ambient.Length);
        Array.Copy(Specular, state.Specular, Specular.Length);
        Array.Copy(Emission, state.Emission, Emission.Length);
        for (int light = 0; light < 4; light++)
        {
            for (int channel = 0; channel < 3; channel++)
            {
                state.LightDirection[(light * 3) + channel] = LightDirection[light, channel];
                state.LightColor[(light * 3) + channel] = LightColor[light, channel];
            }
        }

        Array.Copy(SpecRecip, state.SpecRecip, SpecRecip.Length);
        state.UseShininessTable = _useShininessTable;
        if (_color is { } color)
        {
            (state.HasColor, state.ColorR, state.ColorG, state.ColorB) = (true, color.Red, color.Green, color.Blue);
        }
        else
        {
            (state.HasColor, state.ColorR, state.ColorG, state.ColorB) = (false, 0, 0, 0);
        }

        if (_rawTexCoord is { } rawTexCoord)
        {
            (state.HasRawTexCoord, state.RawTexS, state.RawTexT) = (true, rawTexCoord.S, rawTexCoord.T);
        }
        else
        {
            (state.HasRawTexCoord, state.RawTexS, state.RawTexT) = (false, 0, 0);
        }

        if (_texCoord is { } texCoord)
        {
            (state.HasTexCoord, state.TexS, state.TexT) = (true, texCoord.S, texCoord.T);
        }
        else
        {
            (state.HasTexCoord, state.TexS, state.TexT) = (false, 0, 0);
        }

        if (_position is { } position)
        {
            (state.HasPosition, state.PosX, state.PosY, state.PosZ) = (true, position.X, position.Y, position.Z);
        }
        else
        {
            (state.HasPosition, state.PosX, state.PosY, state.PosZ) = (false, 0, 0, 0);
        }
    }

    private static void SetColor(int parameter) => SetColorChannels(parameter & 0x1F, (parameter >> 5) & 0x1F, (parameter >> 10) & 0x1F);

    private static void SetColorChannels(int r, int g, int b)
    {
        _color = (Expand(r), Expand(g), Expand(b));

        static byte Expand(int value) => (byte)((value * 2) + ((value + 31) / 32));
    }

    private static void SetDiffuseAmbient(int parameter)
    {
        Diffuse[0] = parameter & 0x1F;
        Diffuse[1] = (parameter >> 5) & 0x1F;
        Diffuse[2] = (parameter >> 10) & 0x1F;
        Ambient[0] = (parameter >> 16) & 0x1F;
        Ambient[1] = (parameter >> 21) & 0x1F;
        Ambient[2] = (parameter >> 26) & 0x1F;
        if ((parameter & 0x8000) != 0)
        {
            SetColorChannels(Diffuse[0], Diffuse[1], Diffuse[2]);
        }
    }

    private static void SetSpecularEmission(int parameter)
    {
        Specular[0] = parameter & 0x1F;
        Specular[1] = (parameter >> 5) & 0x1F;
        Specular[2] = (parameter >> 10) & 0x1F;
        _useShininessTable = (parameter & 0x8000) != 0;
        Emission[0] = (parameter >> 16) & 0x1F;
        Emission[1] = (parameter >> 21) & 0x1F;
        Emission[2] = (parameter >> 26) & 0x1F;
    }

    private static void SetLightVector(int parameter)
    {
        int light = (parameter >> 30) & 3;
        int x = (parameter << 22) >> 22;
        int y = (parameter << 12) >> 22;
        int z = (parameter << 2) >> 22;
        int[] m = Vector.Values;
        int tx = (x * m[0]) + (y * m[4]) + (z * m[8]);
        int ty = (x * m[1]) + (y * m[5]) + (z * m[9]);
        int tz = (x * m[2]) + (y * m[6]) + (z * m[10]);
        LightDirection[light, 0] = (-(tx >> 12) << 21) >> 21;
        LightDirection[light, 1] = (-(ty >> 12) << 21) >> 21;
        LightDirection[light, 2] = (-(tz >> 12) << 21) >> 21;
        int den = -((tz << 9) >> 21) + (1 << 9);
        SpecRecip[light] = den == 0 ? 0 : (1 << 18) / den;
    }

    private static void SetLightColor(int parameter)
    {
        int light = (parameter >> 30) & 3;
        LightColor[light, 0] = parameter & 0x1F;
        LightColor[light, 1] = (parameter >> 5) & 0x1F;
        LightColor[light, 2] = (parameter >> 10) & 0x1F;
    }

    private static long SetNormal(int parameter)
    {
        int nx = (parameter << 22) >> 22;
        int ny = (parameter << 12) >> 22;
        int nz = (parameter << 2) >> 22;
        if (TextureParameters is not null && TransformationMode == NormalSource && _rawTexCoord is { } raw)
        {
            int[] t = KnownTexture().Values;
            long ds = (((long)nx * t[0]) + ((long)ny * t[4]) + ((long)nz * t[8])) >> 21;
            long dt = (((long)nx * t[1]) + ((long)ny * t[5]) + ((long)nz * t[9])) >> 21;
            _texCoord = ((short)(raw.S + ds), (short)(raw.T + dt));
        }

        int[] m = Vector.Values;
        int ntx = (((nx * m[0]) + (ny * m[4]) + (nz * m[8])) << 9) >> 21;
        int nty = (((nx * m[1]) + (ny * m[5]) + (nz * m[9])) << 9) >> 21;
        int ntz = (((nx * m[2]) + (ny * m[6]) + (nz * m[10])) << 9) >> 21;

        uint attr = PolygonAttributes ?? 0;
        uint r = (uint)Emission[0] << 14;
        uint g = (uint)Emission[1] << 14;
        uint b = (uint)Emission[2] << 14;
        int activeLights = 0;

        for (int i = 0; i < 4; i++)
        {
            if ((attr & (1u << i)) == 0)
            {
                continue;
            }

            int dot = ((LightDirection[i, 0] * ntx) >> 9)
                + ((LightDirection[i, 1] * nty) >> 9)
                + ((LightDirection[i, 2] * ntz) >> 9);

            int shinelevel;
            if (dot > 0)
            {
                int diffdot = (dot << 21) >> 21;
                r += (uint)(Diffuse[0] * LightColor[i, 0] * diffdot) & 0xFFFFF;
                g += (uint)(Diffuse[1] * LightColor[i, 1] * diffdot) & 0xFFFFF;
                b += (uint)(Diffuse[2] * LightColor[i, 2] * diffdot) & 0xFFFFF;

                dot = ((dot + ntz) << 21) >> 21;
                dot = ((dot * dot) >> 10) & 0x3FF;
                shinelevel = ((dot * SpecRecip[i]) >> 8) - (1 << 9);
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
                shinelevel = Shininess[shinelevel >> 2] << 1;
            }

            r += (uint)(((Specular[0] * shinelevel) + (Ambient[0] << 9)) * LightColor[i, 0]);
            g += (uint)(((Specular[1] * shinelevel) + (Ambient[1] << 9)) * LightColor[i, 1]);
            b += (uint)(((Specular[2] * shinelevel) + (Ambient[2] << 9)) * LightColor[i, 2]);
            activeLights++;
        }

        SetColorChannels(
            Math.Min((int)(r >> 14), 31),
            Math.Min((int)(g >> 14), 31),
            Math.Min((int)(b >> 14), 31));
        return Math.Max(activeLights, 1) * SystemClock.BusCycle;
    }

    private static void SetTexCoord(int parameter)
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

    private static Matrix KnownTexture() => Texture.IsKnown ? Texture : throw Unknown("the texture matrix");

    private static void BeginVertexList(int parameter)
    {
        _attributesInUse = PolygonAttributes ?? throw Unknown("POLYGON_ATTR");
        _primitive = parameter & 3;
        (_pending, _stripPolygons) = (0, 0);
    }

    private static void SetVertex(byte command, ReadOnlySpan<int> parameters)
    {
        int primitive = _primitive ?? throw new NotSupportedException("The geometry engine got a vertex before BEGIN_VTXS.");
        int p = parameters[0];
        _position = command switch
        {
            VTX_16 => ((short)p, (short)(p >> 16), (short)parameters[1]),
            VTX_10 => (TenBits(p, 0, 6), TenBits(p, 10, 6), TenBits(p, 20, 6)),
            VTX_XY => ((short)p, (short)(p >> 16), KnownPosition().Z),
            VTX_XZ => ((short)p, KnownPosition().Y, (short)(p >> 16)),
            VTX_YZ => (KnownPosition().X, (short)p, (short)(p >> 16)),
            _ => ((short)(KnownPosition().X + TenBits(p, 0, 0)), (short)(KnownPosition().Y + TenBits(p, 10, 0)), (short)(KnownPosition().Z + TenBits(p, 20, 0))),
        };

        Pending[_pending++] = (Transform(_position.Value), -1);
        switch (primitive)
        {
            case Triangles when _pending == 3:
                Submit(OrderTri);
                _pending = 0;
                break;
            case Quads when _pending == 4:
                Submit(OrderQuad);
                _pending = 0;
                break;
            case TriangleStrips when _pending == 3:
                Submit(_stripPolygons % 2 == 0 ? OrderTri : OrderTriFlip);
                (Pending[0], Pending[1], _pending) = (Pending[1], Pending[2], 2);
                _stripPolygons++;
                break;
            case QuadStrips when _pending == 4:
                Submit(OrderQuadStrip);
                (Pending[0], Pending[1], _pending) = (Pending[2], Pending[3], 2);
                _stripPolygons++;
                break;
        }

        static short TenBits(int value, int shift, int fractionWidening) => (short)(((value << (22 - shift)) >> 22) << fractionWidening);
    }

    private static (short X, short Y, short Z) KnownPosition() => _position ?? throw Unknown("the last vertex position");

    private static Vertex Transform((short X, short Y, short Z) position)
    {
        var clip = ClipMatrix();
        if (!clip.IsKnown)
        {
            throw Unknown("the position or projection matrix");
        }

        int[] m = clip.Values;
        long x = position.X;
        long y = position.Y;
        long z = position.Z;
        int Row(int column) => (int)(((x * m[column]) + (y * m[4 + column]) + (z * m[8 + column]) + ((long)One * m[12 + column])) >> 12);

        var color = _color ?? throw Unknown("the vertex color");
        var texCoord = TransformationMode == VertexSource ? VertexSourceTexCoord(position) : _texCoord;
        return new Vertex(Row(0), Row(1), Row(2), Row(3), color.Red, color.Green, color.Blue, texCoord?.S ?? 0, texCoord?.T ?? 0, texCoord is not null);
    }

    private static (short S, short T) VertexSourceTexCoord((short X, short Y, short Z) position)
    {
        int[] m = KnownTexture().Values;
        var raw = _rawTexCoord ?? throw Unknown("TEXCOORD");
        long S(int column, short start) => ((position.X * (long)m[column]) + (position.Y * (long)m[4 + column]) + (position.Z * (long)m[8 + column]) + ((long)start << 20)) >> 20;
        return ((short)S(0, raw.S), (short)S(1, raw.T));
    }

    // ---- 热路径去 LINQ:全部改成普通 for 循环 + 复用缓冲,语义与原实现逐条对应 ----

    /// <summary>
    /// 单线程几何热路径复用的临时多边形缓冲。每次 <see cref="Submit"/> 开头都会 <c>Clear()</c>
    /// 并完整重建,且从不被外部持有,因此不会把状态带到下一次调用。
    /// 几何引擎只在 ARM9 上串行推进,<see cref="Submit"/> 不会被重入。
    /// </summary>
    private static readonly List<Vertex> SubmitScratch = new(8);
    // 仅在模拟线程 CompleteSwap 写入，紧接着同一线程 OnGxSubmit -> GxInterpolator.OnSubmit 拷入双缓冲，零跨线程竞态。
    private static GxEntry[]? _gxRecordSnapshot;

    private static readonly int[] ClipAxes = [2, 1, 0];
    private static readonly int[] OrderTri = [0, 1, 2];
    private static readonly int[] OrderTriFlip = [1, 0, 2];
    private static readonly int[] OrderQuad = [0, 1, 2, 3];
    private static readonly int[] OrderQuadStrip = [0, 1, 3, 2];

    private static bool AnyBeyondW(List<Vertex> polygon)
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

    private static bool AnyOutside(List<Vertex> polygon, Reach reach)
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

    private static bool AnyWithoutTexCoord(List<Vertex> polygon)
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

    private static void Submit(int[] order)
    {
        // 复用缓冲:每次调用都 Clear() 后完整重建,不会把上一次的状态带进来。
        // 几何引擎只在 ARM9 上串行推进,Submit 不会被重入。
        var polygon = SubmitScratch;
        polygon.Clear();
        for (int i = 0; i < order.Length; i++)
        {
            polygon.Add(Pending[order[i]].Vertex);
        }

        Int128 facing = Facing(polygon);
        bool isShown = facing == 0 || (_attributesInUse & (facing > 0 ? FrontSurface : BackSurface)) != 0;
        if (!isShown || ((_attributesInUse & FarPlaneIntersecting) == 0 && AnyBeyondW(polygon)))
        {
            Forget();
            return;
        }

        // A2:战斗 L 型远景背景横向拓宽。必须在 AddMarginPolygon 与 Clip 之前完成,
        // 这样边距副本和主画面拿到的是同一份已拓宽的几何。WidenScale == 1.0 时完全跳过(基线行为)。
        if (GeometryDebug.BattleBgWidenScale > 1.001f && IsBattleBackgroundPolygon(polygon))
        {
            WidenBackground(polygon, GeometryDebug.BattleBgWidenScale);
        }

        AddMarginPolygon(polygon, facing >= 0);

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

        uint viewport = Viewport ?? throw Unknown("VIEWPORT");
        OnScreenScratch.Clear();
        for (int i = 0; i < polygon.Count; i++)
        {
            OnScreenScratch.Add(OnScreen(polygon[i], viewport));
        }

        polygon = OnScreenScratch;
        if (IsHiddenOneDot(polygon))
        {
            Forget();
            return;
        }

        // 只需要"未被裁剪且仍有效的顶点数",无需真的构造数组。
        int sharedCount = 0;
        if (!isClipped)
        {
            for (int i = 0; i < order.Length; i++)
            {
                if (Pending[order[i]].Index >= 0)
                {
                    sharedCount++;
                }
            }
        }

        if (PolygonRAM.Count >= MaxPolygons || VertexRAM.Count + polygon.Count - sharedCount > MaxVertices)
        {
            Engine2D.A.SetPolygonVertexRAMOverflow();
            Forget();
            return;
        }

        uint textureParameters = TextureParameters ?? throw Unknown("TEXIMAGE_PARAM");
        int format = TextureFormat;
        if (format != 0 && AnyWithoutTexCoord(polygon))
        {
            throw Unknown("TEXCOORD");
        }

        uint paletteBase = format is 0 or DirectTexture ? 0 : PaletteBase ?? throw Unknown("PLTT_BASE");
        bool usesWBuffer = ((SwapParameters ?? throw Unknown("the SWAP_BUFFERS parameters")) & WBuffering) != 0;
        int[] indices = RentIntArray(polygon.Count);
        for (int i = 0; i < polygon.Count; i++)
        {
            int pendingIndex = isClipped ? -1 : order[i];
            if (pendingIndex >= 0 && Pending[pendingIndex].Index >= 0)
            {
                indices[i] = Pending[pendingIndex].Index;
                continue;
            }

            indices[i] = VertexRAM.Count;
            VertexRAM.Add(polygon[i]);
            if (pendingIndex >= 0)
            {
                Pending[pendingIndex].Index = indices[i];
            }
        }

        if (isClipped)
        {
            Forget();
        }

        var (depths, ws) = Depths(polygon, usesWBuffer);
        PolygonRAM.Add(new Polygon(_attributesInUse, textureParameters, paletteBase, indices, facing >= 0, depths, ws, BattleSprite.Executing));
    }

    /// <summary>
    /// 判断一个多边形是否属于"远景 3D 背景"(A2 拓宽对象)。
    /// 判据与 <see cref="GeometryDebug.HideFarBackground"/> 一致:投影深度 &gt;= <see cref="FarBackgroundDepth"/>。
    /// 要求<b>全部</b>顶点都达到阈值,避免误伤站在背景前面的角色/物件。
    /// </summary>
    private static bool IsBattleBackgroundPolygon(List<Vertex> polygon)
    {
        if (polygon.Count == 0)
        {
            return false;
        }

        bool usesWBuffer = ((SwapParameters ?? 0) & WBuffering) != 0;
        int size = 0;
        foreach (var vertex in polygon)
        {
            int candidate = 0;
            // 这里的 W 还是未裁剪的 clip-space W(尚未经 OnScreen 掩码),必须显式封顶,
            // 否则 uint 移位在 candidate >= 32 时按 &31 回绕,会无限循环。
            while (candidate < 32 && ((uint)vertex.W >> candidate) != 0)
            {
                candidate += WSizeStep;
            }

            if (candidate > size)
            {
                size = candidate;
            }
        }

        foreach (var vertex in polygon)
        {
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

    /// <summary>
    /// 只缩放 clip-space 的 X,保持 Y / Z / W 与 UV 不变。
    /// 顶点在屏幕上被横向推开,原本正好铺满 256px 的背景几何遂覆盖到边距窗口,
    /// 且 UV 跨度不变 → 原始贴图被完整横向拉伸铺满 16:9,不产生黑边。
    /// </summary>
    private static void WidenBackground(List<Vertex> polygon, float scale)
    {
        for (int i = 0; i < polygon.Count; i++)
        {
            var vertex = polygon[i];
            long widened = (long)Math.Round(vertex.X * (double)scale);
            polygon[i] = vertex with { X = (int)Math.Clamp(widened, int.MinValue, int.MaxValue) };
        }
    }

    private static void AddMarginPolygon(List<Vertex> polygon, bool isFrontFacing)
    {
        if (Viewport is not { } viewport || TextureParameters is not { } textureParameters || SwapParameters is not { } swapParameters)
        {
            return;
        }

        int format = (int)(textureParameters >> TextureFormatShift) & 7;
        uint? paletteBase = format is 0 or DirectTexture ? 0 : PaletteBase;
        if (paletteBase is null || (format != 0 && AnyWithoutTexCoord(polygon)))
        {
            return;
        }

        long viewportWidth = ((viewport >> 16) & 0xFF) - (viewport & 0xFF) + 1;
        var reach = new Reach(viewportWidth + (2 * MarginReach), viewportWidth);
        var clipped = AnyOutside(polygon, reach) ? Clip(polygon, reach) : polygon;
        if (clipped.Count == 0)
        {
            return;
        }

        OnScreenScratch.Clear();
        for (int i = 0; i < clipped.Count; i++)
        {
            OnScreenScratch.Add(OnScreen(clipped[i], viewport));
        }

        clipped = OnScreenScratch;
        if (IsHiddenOneDot(clipped) || MarginPolygons.Count >= MaxMarginPolygons || MarginVertices.Count + clipped.Count > MaxMarginVertices)
        {
            return;
        }

        int[] indices = RentIntArray(clipped.Count);
        for (int i = 0; i < clipped.Count; i++)
        {
            indices[i] = MarginVertices.Count;
            MarginVertices.Add(clipped[i]);
        }

        var (depths, ws) = Depths(clipped, (swapParameters & WBuffering) != 0);
        MarginPolygons.Add(new Polygon(_attributesInUse, textureParameters, paletteBase.Value, indices, isFrontFacing, depths, ws, BattleSprite.Executing));
    }

    private static void Forget()
    {
        for (int i = 0; i < Pending.Length; i++)
        {
            Pending[i].Index = -1;
        }
    }

    private static Int128 Facing(List<Vertex> polygon)
    {
        var (a, b, c) = (polygon[0], polygon[1], polygon[2]);
        return (a.X * (((Int128)b.Y * c.W) - ((Int128)c.Y * b.W)))
            - (a.Y * (((Int128)b.X * c.W) - ((Int128)c.X * b.W)))
            + (a.W * (((Int128)b.X * c.Y) - ((Int128)c.X * b.Y)));
    }

    private static bool IsOutside(Vertex vertex, Reach reachX)
    {
        var clipVertex = ClipVertex.From(vertex);
        return clipVertex.IsOutside(0, 1, reachX) || clipVertex.IsOutside(0, -1, reachX) || Math.Abs((long)vertex.Y) > vertex.W || Math.Abs((long)vertex.Z) > vertex.W;
    }

    // Scratch buffers never escape Clip. Each geometry thread owns its pair.
    [ThreadStatic] private static List<ClipVertex>? s_clipInput;
    [ThreadStatic] private static List<ClipVertex>? s_clipScratch;

    private static List<Vertex> Clip(List<Vertex> polygon, Reach reachX)
    {
        var vertices = s_clipInput ??= new List<ClipVertex>(10);
        var scratch = s_clipScratch ??= new List<ClipVertex>(10);
        vertices.Clear();
        for (int i = 0; i < polygon.Count; i++)
        {
            vertices.Add(ClipVertex.From(polygon[i]));
        }

        for (int a = 0; a < ClipAxes.Length; a++)
        {
            int axis = ClipAxes[a];
            var reach = axis == 0 ? reachX : Reach.Screen;
            ClipAgainst(vertices, scratch, axis, 1, reach);
            ClipAgainst(scratch, vertices, axis, -1, reach);
            // 原实现在每轮后做一次 WithWholeColors();就地改写,省掉一次列表分配。
            for (int i = 0; i < vertices.Count; i++)
            {
                vertices[i] = vertices[i].WithWholeColors();
            }
        }

        ClipResultScratch.Clear();
        for (int i = 0; i < vertices.Count; i++)
        {
            ClipResultScratch.Add(vertices[i].ToVertex());
        }

        return ClipResultScratch;
    }

    private static void ClipAgainst(List<ClipVertex> vertices, List<ClipVertex> clipped, int axis, int side, Reach reach)
    {
        clipped.Clear();
        int count = vertices.Count;
        for (int i = 0; i < count; i++)
        {
            var vertex = vertices[i];
            if (!vertex.IsOutside(axis, side, reach))
            {
                clipped.Add(vertex);
                continue;
            }

            // 原实现每个顶点分配一个 ClipVertex[2];这里按同样的"前一个邻居、后一个邻居"顺序直接取。
            var previous = vertices[(i + count - 1) % count];
            if (!previous.IsOutside(axis, side, reach))
            {
                clipped.Add(vertex.TowardsInside(previous, axis, side, reach));
            }

            var next = vertices[(i + 1) % count];
            if (!next.IsOutside(axis, side, reach))
            {
                clipped.Add(vertex.TowardsInside(next, axis, side, reach));
            }
        }
    }

    private static Vertex OnScreen(Vertex vertex, uint viewport)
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
            throw new NotSupportedException($"The geometry engine used the inverted VIEWPORT 0x{viewport:X8}.");
        }

        // A2:3D 内部渲染倍率。>1 时把屏幕坐标直接算到高分辨率网格(视口宽高与偏移等效乘以倍率),
        // 保留精确的高分辨率像素坐标,不再先截断成 256x192 整数再放大 —— 那是移动时“果冻抖动”的根因。
        // RenderScale3D == 1 时下面的公式与原版完全一致(scale 恒为 1,乘除法退化回原式)。
        long scale = GeometryDebug.RenderScale3D > 1 ? GeometryDebug.RenderScale3D : 1;
        long width = (x2 - x1 + 1) * scale;
        long height = (y2 - y1 + 1) * scale;

        long x = ((vertex.X + (long)w) * width / (2L * w)) + (x1 * scale);
        long line = (((long)w - vertex.Y) * height / (2L * w)) + ((Video.VisibleLines - 1 - y2) * scale);
        return vertex with { W = w, ScreenX = (int)x, ScreenY = (int)line };
    }

    private static bool IsHiddenOneDot(List<Vertex> polygon)
    {
        if ((_attributesInUse & OneDotPolygonsBehind) != 0)
        {
            return false;
        }

        int count = polygon.Count;
        if (count == 0)
        {
            return true;
        }

        long depth = (long)OneDotDepth << OneDotDepthToW;
        int x0 = polygon[0].ScreenX;
        int y0 = polygon[0].ScreenY;
        for (int i = 0; i < count; i++)
        {
            var vertex = polygon[i];
            if (vertex.ScreenX != x0 || vertex.ScreenY != y0 || vertex.W <= depth)
            {
                return false;
            }
        }
        return true;
    }

    private static (int[] Depths, int[] NormalizedWs) Depths(List<Vertex> polygon, bool usesWBuffer)
    {
        int size = 0;
        foreach (var vertex in polygon)
        {
            while (((uint)vertex.W >> size) != 0)
            {
                size += WSizeStep;
            }
        }

        int[] depths = RentIntArray(polygon.Count);
        int[] normalizedWs = RentIntArray(polygon.Count);
        for (int i = 0; i < polygon.Count; i++)
        {
            var vertex = polygon[i];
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

    private static long SwapBuffers(uint parameter, long at)
    {
        bool isIncomplete = _pending != 0 && !(_primitive is TriangleStrips or QuadStrips && _stripPolygons > 0 && _pending == 2);
        if (isIncomplete)
        {
            throw new NotSupportedException("The geometry engine ran SWAP_BUFFERS in the middle of a polygon.");
        }

        (_listSwapParameters, SwapParameters) = (SwapParameters, parameter & 3);
        long vblank = Video.NextVBlankAfter(at);
        _ramCountResetAt = vblank + (RAMCountResetDelay * SystemClock.BusCycle);
        return vblank - at;
    }

    private static void CompleteSwap(long now)
    {
        if (_ramCountResetAt is not { } resetAt || resetAt > now)
        {
            return;
        }

        (VertexRAM, _renderingVertexRAM) = (_renderingVertexRAM, VertexRAM);
        (PolygonRAM, _renderingPolygonRAM) = (_renderingPolygonRAM, PolygonRAM);
        (MarginVertices, _renderingMarginVertices) = (_renderingMarginVertices, MarginVertices);
        (MarginPolygons, _renderingMarginPolygons) = (_renderingMarginPolygons, MarginPolygons);

        GeometryDebug.Snapshot(_renderingVertexRAM, _renderingPolygonRAM);
        IReadOnlyList<Polygon> polys;
        if (GeometryDebug.HideFarBackground)
        {
            _filteredPolygonRAM.Clear();
            for (int i = 0; i < _renderingPolygonRAM.Count; i++)
            {
                var candidate = _renderingPolygonRAM[i];
                if (candidate.Depths.Length == 0 || candidate.Depths[0] < 16_000_000)
                {
                    _filteredPolygonRAM.Add(candidate);
                }
            }
            polys = _filteredPolygonRAM;
        }
        else
        {
            polys = _renderingPolygonRAM;
        }

        (RenderingVertices, RenderingPolygons, RenderingSwapParameters) = (_renderingVertexRAM, polys, _listSwapParameters);
        (RenderingMarginVertices, RenderingMarginPolygons) = (_renderingMarginVertices, _renderingMarginPolygons);
        // F9 性能录制:记录本次 Swap 的几何量(仅字段写入,零分配)。
        GeometryDebug.RecordSwap(RenderingPolygons.Count, RenderingVertices.Count, RenderingMarginPolygons.Count);
        // 方案 A 第 1 部分:把本帧录制的 GX 命令流与帧首状态打包成快照,透传给 VideoFrame.RenderingInput。
        if (GxRecordingEnabled && _gxRecordStartState is { } startState && _gxRecordEntries.Count > 0)
        {
            int count = _gxRecordEntries.Count;
            var snapshotBuffer = _gxRecordSnapshot;
            if (snapshotBuffer is null || snapshotBuffer.Length < count)
            {
                int size = Math.Max(count, 4096);
                snapshotBuffer = new GxEntry[size];
                _gxRecordSnapshot = snapshotBuffer;
            }

            _gxRecordEntries.CopyTo(0, snapshotBuffer, 0, count);
            RenderingGxScene = new GxSceneSnapshot(startState, snapshotBuffer, count, _listSwapParameters, GeometryDebug.HideFarBackground);
            _gxStartStateSlot = (_gxStartStateSlot + 1) & (GxStartStatePool.Length - 1);
        }
        else
        {
            RenderingGxScene = null;
        }

        _gxRecordEntries.Clear();
        _gxRecordStartState = null;
        VertexRAM.Clear();
        PolygonRAM.Clear();
        MarginVertices.Clear();
        MarginPolygons.Clear();
        FlipIntArrayPool();
        (_isRAMCountKnown, _ramCountResetAt) = (true, null);
    }

    // 双缓冲按长度分桶的 int[] 池：CompleteSwap 时切库，消除每帧数千个 indices/depths/ws 数组分配与 Gen0/Gen1 抖动。
    private const int MaxPooledPolyVerts = 12;
    private static readonly List<int[]>[][] IntPoolBanks =
    [
        CreateIntPoolBuckets(),
        CreateIntPoolBuckets(),
    ];
    private static readonly int[][] IntPoolCursors = [new int[MaxPooledPolyVerts + 1], new int[MaxPooledPolyVerts + 1]];
    private static int _intPoolBank;

    private static List<int[]>[] CreateIntPoolBuckets()
    {
        var buckets = new List<int[]>[MaxPooledPolyVerts + 1];
        for (int i = 0; i <= MaxPooledPolyVerts; i++)
        {
            buckets[i] = [];
        }
        return buckets;
    }

    private static int[] RentIntArray(int length)
    {
        if ((uint)length > MaxPooledPolyVerts)
        {
            return new int[length];
        }
        var bucket = IntPoolBanks[_intPoolBank][length];
        int idx = IntPoolCursors[_intPoolBank][length]++;
        if (idx < bucket.Count)
        {
            return bucket[idx];
        }
        var arr = new int[length];
        bucket.Add(arr);
        return arr;
    }

    private static void FlipIntArrayPool()
    {
        _intPoolBank ^= 1;
        Array.Clear(IntPoolCursors[_intPoolBank]);
    }

    internal readonly record struct Vertex(int X, int Y, int Z, int W, byte Red, byte Green, byte Blue, short S, short T, bool HasTexCoord, int ScreenX = 0, int ScreenY = 0);
	
	internal sealed record Polygon(uint Attributes, uint TextureParameters, uint PaletteBase, int[] Vertices, bool IsFrontFacing, int[] Depths, int[] NormalizedWs, BattleSprite? Sprite = null);

    private readonly record struct Reach(long Numerator, long Denominator)
    {
        public static readonly Reach Screen = new(1, 1);
    }

    private readonly record struct ClipVertex(int X, int Y, int Z, int W, int Red, int Green, int Blue, short S, short T, bool HasTexCoord)
    {
        public static ClipVertex From(Vertex vertex) => new(vertex.X, vertex.Y, vertex.Z, vertex.W, Fixed(vertex.Red), Fixed(vertex.Green), Fixed(vertex.Blue), vertex.S, vertex.T, vertex.HasTexCoord);

        public bool IsOutside(int axis, int side, Reach reach)
        {
            long coordinate = Coordinate(axis) * reach.Denominator;
            long limit = W * reach.Numerator;
            return side > 0 ? coordinate > limit : coordinate < -limit;
        }

        public ClipVertex TowardsInside(ClipVertex inside, int axis, int side, Reach reach)
        {
            long numerator = (W * reach.Numerator) - (side * Coordinate(axis) * reach.Denominator);
            long denominator = numerator - ((inside.W * reach.Numerator) - (side * inside.Coordinate(axis) * reach.Denominator));
            int Along(int from, int to) => (int)(from + ((long)(to - from) * numerator / denominator));

            int w = Along(W, inside.W);
            int limit = (int)(side * w * reach.Numerator / reach.Denominator);
            return new ClipVertex(
                axis == 0 ? limit : Along(X, inside.X),
                axis == 1 ? limit : Along(Y, inside.Y),
                axis == 2 ? limit : Along(Z, inside.Z),
                w,
                Along(Red, inside.Red),
                Along(Green, inside.Green),
                Along(Blue, inside.Blue),
                (short)Along(S, inside.S),
                (short)Along(T, inside.T),
                HasTexCoord && inside.HasTexCoord);
        }

        public ClipVertex WithWholeColors() => this with { Red = Whole(Red), Green = Whole(Green), Blue = Whole(Blue) };

        public Vertex ToVertex() => new(X, Y, Z, W, Expanded(Red), Expanded(Green), Expanded(Blue), S, T, HasTexCoord);

        private static int Fixed(byte color) => ((color >> 1) << ColorFractionBits) + ColorFraction;

        private static int Whole(int color) => (color & ~ColorFraction) + ColorFraction;

        private static byte Expanded(int color) => (byte)(color >> ColorFractionBits == 0 ? 0 : ((color >> ColorFractionBits) * 2) + 1);

        private int Coordinate(int axis) => axis switch
        {
            0 => X,
            1 => Y,
            _ => Z,
        };
    }
}
