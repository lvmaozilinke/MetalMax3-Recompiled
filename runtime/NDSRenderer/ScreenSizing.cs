namespace NDSRenderer;

/// <summary>Which screens the renderer shows, and how.</summary>
public enum ScreenSizing
{
    /// <summary>Both screens, with the top screen above the bottom one.</summary>
    Even,

    /// <summary>Only the top screen.</summary>
    TopOnly,

    /// <summary>Only the bottom screen.</summary>
    BottomOnly,

    /// <summary>
    /// Only the screen that the game draws 3D on. If the game keeps swapping which screen gets the 3D, you get both
    /// screens instead.
    /// </summary>
    Auto,

    /// <summary>
    /// A view that's one screen tall and scrolls between the top screen and the bottom one. Pass how far down to
    /// scroll to <see cref="FrameRenderer.Submit"/>, where 0 shows the top screen and 192 shows the bottom one.
    /// Please note that while both screens are in view, sprites on the top screen carry on past its bottom edge,
    /// so the bottom screen leaves out any sprites that start above it.
    /// </summary>
    Scrolled,

    /// <summary>
    /// Same as <see cref="Scrolled"/>, but it only shows <see cref="FrameMargins.CroppedWidth"/> past each side of the
    /// screens, and only as many lines as it takes to fill a window that's wider than that.
    /// <see cref="FrameMargins.CroppedLines"/> tells you how many lines that is.
    /// </summary>
    Cropped,

    /// <summary>Both screens side by side horizontally (Top on left, Bottom on right).</summary>
    Horizontal,

    /// <summary>Both screens side by side horizontally, swapped (Bottom on left, Top on right).</summary>
    HorizontalSwapped,

    /// <summary>Full main (top) screen with the bottom screen overlaid in a corner (Picture-in-Picture).</summary>
    CornerOverlay,

    /// <summary>Full bottom screen with the top screen overlaid in a corner (Picture-in-Picture).</summary>
    CornerOverlaySwapped,

    /// <summary>User-defined normalized top and bottom screen rectangles anywhere inside the window.</summary>
    Custom,

    /// <summary>User-defined normalized rectangles with top and bottom screens swapped.</summary>
    CustomSwapped,
}

/// <summary>Corner where the overlaid secondary screen sits in <see cref="ScreenSizing.CornerOverlay"/>.</summary>
public enum PipCorner
{
    TopLeft = 0,
    TopRight = 1,
    BottomLeft = 2,
    BottomRight = 3,
}

/// <summary>Texture filtering mode used when blitting DS frames to the window.</summary>
public enum GraphicsFilter
{
    Auto = 0,
    Pixel = 1,
    Smooth = 2,
    /// <summary>锐化：3x3 拉普拉斯增强，消除放大后的阶梯感。</summary>
    Sharp = 3,
    /// <summary>扫描线：模拟 CRT 水平扫描线。</summary>
    Scanline = 4,
    /// <summary>LCD 子像素：模拟液晶 RGB 条纹掩码。</summary>
    Lcd = 5,
    /// <summary>NDS LCD 色彩校正：模拟真实 NDS 屏幕偏冷色温与略低对比度。</summary>
    NdsColor = 6,
    /// <summary>亮度/对比度：滑条 50 为中性，左暗右亮。</summary>
    Brightness = 7,
    /// <summary>饱和度：滑条 50 为原始，0 灰度，100 双倍饱和。</summary>
    Saturation = 8,
    /// <summary>NTSC 渗色：模拟复合视频信号的色度渗色。</summary>
    Ntsc = 9,
    /// <summary>强锐化：8 邻域非锐化掩模。</summary>
    UltraSharp = 10,
    /// <summary>DMG 绿屏：初代 Game Boy 四阶绿色映射。</summary>
    Dmg = 11,
    /// <summary>高清增强：对比度自适应锐化（CAS 思路）。</summary>
    HdEnhance = 12,
}

/// <summary>
/// 叠加视口专属的“聚焦”布局：下屏在呈现画面中的归一化矩形与上下屏亮度不透明度。
/// 坐标以完整窗口（扣除黑边后的游戏画面）为 0..1，因此窗口/全屏尺寸变化后位置仍按比例准确落位。
/// </summary>
public readonly record struct OverlayLayout(
    float X,
    float Y,
    float Width,
    float Height,
    float BottomOpacity = 1f,
    float TopOpacity = 1f,
    float TopX = 0f,
    float TopY = 0f,
    float TopWidth = 1f,
    float TopHeight = 1f);

/// <summary>Presentation options for Picture-in-Picture corner overlay and texture filtering.</summary>
public readonly record struct ViewOptions(
    PipCorner PipCorner = PipCorner.TopLeft,
    int PipScalePercent = 33,
    GraphicsFilter Filter = GraphicsFilter.Auto,
    bool PipPreferOutside = false,
    bool InBattle = false,
    bool BattleHudSplit = false,
    int HorizontalSplit = 0,
    int HorizontalSmallPos = 1,
    int FilterStrength = 100,
    GraphicsFilter BottomFilter = GraphicsFilter.Auto,
    int BottomFilterStrength = 100,
    int BattleTransitionMode = 0,
    int BattleTransitionStrength = 75,
    OverlayLayout? OverlayLayout = null,
    int PipBorderWidth = ViewOptions.DefaultPipBorderWidth,
    uint NameTint = 0)
{
    /// <summary>战斗拆分 HUD 卡片的整体缩放倍率（PC 默认 1.0，安卓端可放大以提高小屏可读性）。</summary>
    public float BattleHudScale { get; init; } = 1.0f;

    /// <summary>画中画副屏黑边的可调范围（物理像素；负值向内收，0 无黑边，正值向外扩）。</summary>
    public const int MinPipBorderWidth = -32;
    public const int MaxPipBorderWidth = 32;
    public const int DefaultPipBorderWidth = 29;

    /// <summary>
    /// 左右并排(横屏)时上屏/下屏的相对缩放系数：<c>HorizontalSplit</c>=-150 时上屏 3/2、下屏 1/2；
    /// 0 时两屏均等(与原行为一致)；150 时上屏 1/2、下屏 3/2。两屏均保持 256:192 的原始宽高比。
    /// </summary>
    public (double Top, double Bottom) HorizontalScales()
    {
        int split = Math.Clamp(HorizontalSplit, -150, 150);
        return (1.0 - split / 300.0, 1.0 + split / 300.0);
    }
}
