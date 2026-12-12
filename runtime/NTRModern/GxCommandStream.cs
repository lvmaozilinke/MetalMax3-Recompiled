namespace NTRModern;

/// <summary>
/// 一条 GX 命令流条目：命令字节 + 该命令的一个 32 位参数。
/// 多参数命令(如 MTX_LOAD_4x4)会展开成多条同 <see cref="Op"/> 的条目，按发送顺序排列。
/// </summary>
public readonly record struct GxEntry(byte Op, uint Param);

/// <summary>
/// 一帧第一条 GX 命令执行前的完整几何引擎状态快照，供 <c>GxReplayer</c> 还原起始状态并重放命令流。
/// 所有字段均为 <c>public</c>，可直接读写。
/// </summary>
public sealed class GxStartState
{
    /// <summary>投影矩阵，4x4 行主序，定点 1.12。</summary>
    public int[] Projection = new int[16];

    /// <summary>位置/模型视图矩阵。</summary>
    public int[] Position = new int[16];

    /// <summary>法线(向量)矩阵。</summary>
    public int[] Vector = new int[16];

    /// <summary>纹理矩阵。</summary>
    public int[] Texture = new int[16];

    /// <summary>投影矩阵栈(单层)。</summary>
    public int[] ProjectionStack = new int[16];

    /// <summary>位置矩阵栈，32 层展平，第 i 层偏移 <c>i * 16</c>。</summary>
    public int[] PositionStack = new int[32 * 16];

    /// <summary>向量矩阵栈，32 层展平，第 i 层偏移 <c>i * 16</c>。</summary>
    public int[] VectorStack = new int[32 * 16];

    /// <summary>位置矩阵栈指针(与真机一致的 6 位回绕值)。</summary>
    public int PositionPointer;

    /// <summary>投影矩阵栈指针。</summary>
    public int ProjectionPointer;

    /// <summary>当前 MTX_MODE(0=投影 1=位置 2=位置+向量 3=纹理，-1 表示尚未设置)。</summary>
    public int Mode;

    /// <summary>POLYGON_ATTR 的值。</summary>
    public uint? PolygonAttributes;

    /// <summary>TEXIMAGE_PARAM 的值。</summary>
    public uint? TextureParameters;

    /// <summary>PLTT_BASE 的值。</summary>
    public uint? PaletteBase;

    /// <summary>DISP_1DOT_DEPTH 的值。</summary>
    public ushort OneDotDepth;

    /// <summary>VIEWPORT 的值。</summary>
    public uint? Viewport;

    /// <summary>最近一次 SWAP_BUFFERS 的参数。</summary>
    public uint? SwapParameters;

    /// <summary>投影矩阵是否被显式加载过(<c>Matrix.IsKnown</c>)。</summary>
    public bool ProjectionKnown;

    /// <summary>位置矩阵是否被显式加载过。</summary>
    public bool PositionKnown;

    /// <summary>法向(向量)矩阵是否被显式加载过。</summary>
    public bool VectorKnown;

    /// <summary>纹理矩阵是否被显式加载过。</summary>
    public bool TextureKnown;

    /// <summary>投影矩阵栈是否被显式加载过。</summary>
    public bool ProjectionStackKnown;

    /// <summary>位置矩阵栈各层是否被显式加载过(32 层)。</summary>
    public bool[] PositionStackKnown = new bool[32];

    /// <summary>向量矩阵栈各层是否被显式加载过(32 层)。</summary>
    public bool[] VectorStackKnown = new bool[32];

    /// <summary>
    /// 录制该帧时 <c>GeometryDebug.BattleBgWidenScale</c> 的取值。
    /// 宽屏战斗背景会按此倍率拉宽远景多边形,必须与当时录制的几何一致。
    /// </summary>
    public float BattleBgWidenScale = 1.0f;

    /// <summary>镜面反射高光表(128 字节)。</summary>
    public byte[] Shininess = new byte[128];

    /// <summary>漫反射颜色，3 个 5 位分量。</summary>
    public int[] Diffuse = new int[3];

    /// <summary>环境光颜色，3 个 5 位分量。</summary>
    public int[] Ambient = new int[3];

    /// <summary>镜面反射颜色，3 个 5 位分量。</summary>
    public int[] Specular = new int[3];

    /// <summary>自发光颜色，3 个 5 位分量。</summary>
    public int[] Emission = new int[3];

    /// <summary>4 个光源的方向向量，展平为 <c>light * 3 + channel</c>。</summary>
    public int[] LightDirection = new int[12];

    /// <summary>4 个光源的颜色，展平为 <c>light * 3 + channel</c>。</summary>
    public int[] LightColor = new int[12];

    /// <summary>4 个光源的镜面反射衰减参数。</summary>
    public int[] SpecRecip = new int[4];

    /// <summary>SPE_EMI 是否启用了高光表。</summary>
    public bool UseShininessTable;

    /// <summary>当前顶点颜色是否已设置。</summary>
    public bool HasColor;

    /// <summary>当前顶点颜色的红分量。</summary>
    public byte ColorR;

    /// <summary>当前顶点颜色的绿分量。</summary>
    public byte ColorG;

    /// <summary>当前顶点颜色的蓝分量。</summary>
    public byte ColorB;

    /// <summary>原始纹理坐标(未变换)是否已设置。</summary>
    public bool HasRawTexCoord;

    /// <summary>原始纹理坐标 S。</summary>
    public short RawTexS;

    /// <summary>原始纹理坐标 T。</summary>
    public short RawTexT;

    /// <summary>变换后的纹理坐标是否已设置。</summary>
    public bool HasTexCoord;

    /// <summary>变换后的纹理坐标 S。</summary>
    public short TexS;

    /// <summary>变换后的纹理坐标 T。</summary>
    public short TexT;

    /// <summary>当前顶点位置是否已设置。</summary>
    public bool HasPosition;

    /// <summary>当前顶点位置 X。</summary>
    public short PosX;

    /// <summary>当前顶点位置 Y。</summary>
    public short PosY;

    /// <summary>当前顶点位置 Z。</summary>
    public short PosZ;
}

/// <summary>
/// 一帧的 GX 命令流快照：帧首状态 + 该帧按顺序执行的所有 GX 命令。
/// </summary>
public sealed class GxSceneSnapshot
{
    public GxSceneSnapshot(GxStartState startState, GxEntry[] entries, int count, uint? swapParameters, bool hideFarBackground)
    {
        StartState = startState;
        Entries = entries;
        Count = count;
        SwapParameters = swapParameters;
        HideFarBackground = hideFarBackground;
    }

    /// <summary>该帧第一条 GX 命令执行前的几何引擎状态。</summary>
    public GxStartState StartState { get; }

    /// <summary>按执行顺序排列的 GX 命令条目；有效长度为 <see cref="Count"/>。</summary>
    public GxEntry[] Entries { get; }

    /// <summary>有效条目数。</summary>
    public int Count { get; }

    /// <summary>该帧 SWAP_BUFFERS 的参数。</summary>
    public uint? SwapParameters { get; }

    /// <summary>录制该帧时 <c>GeometryDebug.HideFarBackground</c> 的取值。</summary>
    public bool HideFarBackground { get; }
}
