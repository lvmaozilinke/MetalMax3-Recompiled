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
}

/// <summary>Presentation options for Picture-in-Picture corner overlay and texture filtering.</summary>
public readonly record struct ViewOptions(
    PipCorner PipCorner = PipCorner.TopLeft,
    int PipScalePercent = 33,
    GraphicsFilter Filter = GraphicsFilter.Auto,
    bool PipPreferOutside = true,
    bool InBattle = false,
    bool BattleHudSplit = false);
