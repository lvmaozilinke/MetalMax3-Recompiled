namespace MetalMax3.Android;

/// <summary>
/// Minimal Android-side settings store (plan §8.1).
/// <para>
/// The desktop host uses <c>data/settings.ini</c> with a much larger schema (UI language, key bindings, PiP,
/// camera tweaks). Android keeps its own small <c>android.ini</c> in <c>filesDir</c> so the two can evolve
/// independently without a shared struct layout; the layout/filter/PiP values use the same encoding as the
/// desktop settings so they map straight onto <c>ScreenSizing</c>/<c>ViewOptions</c>.
/// </para>
/// </summary>
internal sealed class AndroidSettings
{
    /// <summary>
    /// 0=stacked, 1=top only, 2=bottom only, 3=auto 3D, 4=horizontal, 5=corner overlay.
    /// <para>
    /// Defaults to horizontal: phones are 16:9+ in landscape, and stacking two 256x192 screens leaves huge side
    /// bars, while side-by-side fills the panel much better. Cycle with the 布局 button.
    /// </para>
    /// </summary>
    public int Layout { get; set; } = 4;

    public bool SwapScreens { get; set; }

    public int MarginWidth { get; set; }

    /// <summary>0=auto, 1=nearest, 2=linear (matches NDSRenderer.GraphicsFilter).</summary>
    public int Filter { get; set; }

    /// <summary>0=top-left, 1=top-right, 2=bottom-left, 3=bottom-right.</summary>
    public int PipCorner { get; set; }

    /// <summary>0..8, same table as the desktop PiP size setting.</summary>
    public int PipSize { get; set; } = 1;

    public bool PipPreferOutside { get; set; } = true;

    public bool BattleHudSplit { get; set; }

    /// <summary>
    /// Internal supersampling factor for the GPU rasterizer (1 = DS-native 256x192 per screen, 2 = 2x).
    /// The desktop default is driven by window size (up to 16x); a phone only needs a small factor. Defaults to 1
    /// because the fallback (-O0) shader path used by Adreno 6xx-class GPUs is pixel bound - 2x costs 4x the work
    /// for content that is only 256x192 to begin with.
    /// </summary>
    public int RenderScale { get; set; } = 1;

    /// <summary>
    /// 3D internal render scale (1..4): the compute rasterizer draws the 3D layer at 256*scale x 192*scale, which is
    /// what "4x / 1024x768 game resolution" means. Separate from <see cref="RenderScale"/> (the 2D composite
    /// supersampling factor) because they cost very different amounts and only this one affects 3D sharpness.
    /// </summary>
    public int RenderScale3D { get; set; } = 1;

    /// <summary>实验性 120FPS / 3D 帧间插值开关（将 MM3 原生 30Hz 3D 大世界插值补帧到 60/120Hz）。</summary>
    public bool Fps120Experimental { get; set; } = true;

    public int Volume { get; set; } = 100;

    public bool Muted { get; set; }

    // ---- on-screen pad (虚拟键盘) ------------------------------------------------------------------------------
    // Percentages rather than float so they round-trip through the ini cleanly.

    /// <summary>Control size as a percentage of the default (60..180).</summary>
    public int PadScalePercent { get; set; } = 100;

    /// <summary>Opacity percentage of the pad artwork (20..100).</summary>
    public int PadAlphaPercent { get; set; } = 100;

    /// <summary>0 = both sides, 1 = stick only, 2 = buttons only, 3 = hidden.</summary>
    public int PadAnchor { get; set; }

    /// <summary>Vertical position: 100 = bottom edge (default), 0 = top edge.</summary>
    public int PadVerticalPercent { get; set; } = 100;

    public int PipPercent => PipSize switch
    {
        0 => 25,
        1 => 33,
        2 => 42,
        3 => 52,
        4 => 62,
        5 => 72,
        6 => 12,
        7 => 16,
        8 => 20,
        _ => 33,
    };

    public void Load(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            foreach (string line in File.ReadAllLines(path))
            {
                int split = line.IndexOf('=');
                if (split <= 0)
                {
                    continue;
                }

                string key = line[..split].Trim();
                string value = line[(split + 1)..].Trim();
                switch (key)
                {
                    case "layout": Layout = Int(value, Layout); break;
                    case "swap_screens": SwapScreens = Bool(value, SwapScreens); break;
                    case "margin_width": MarginWidth = Int(value, MarginWidth); break;
                    case "filter": Filter = Int(value, Filter); break;
                    case "pip_corner": PipCorner = Int(value, PipCorner); break;
                    case "pip_size": PipSize = Int(value, PipSize); break;
                    case "pip_prefer_outside": PipPreferOutside = Bool(value, PipPreferOutside); break;
                    case "battle_hud_split": BattleHudSplit = Bool(value, BattleHudSplit); break;
                    case "volume": Volume = Int(value, Volume); break;
                    case "muted": Muted = Bool(value, Muted); break;
                    case "render_scale": RenderScale = Int(value, RenderScale); break;
                    case "render_scale_3d": RenderScale3D = Int(value, RenderScale3D); break;
                    case "fps_120_experimental": Fps120Experimental = Bool(value, Fps120Experimental); break;
                    case "pad_scale": PadScalePercent = Int(value, PadScalePercent); break;
                    case "pad_alpha": PadAlphaPercent = Int(value, PadAlphaPercent); break;
                    case "pad_anchor": PadAnchor = Int(value, PadAnchor); break;
                    case "pad_vertical": PadVerticalPercent = Int(value, PadVerticalPercent); break;
                }
            }
        }
        catch (IOException)
        {
        }
    }

    public void Save(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllLines(path,
            [
                $"layout={Layout}",
                $"swap_screens={(SwapScreens ? 1 : 0)}",
                $"margin_width={MarginWidth}",
                $"filter={Filter}",
                $"pip_corner={PipCorner}",
                $"pip_size={PipSize}",
                $"pip_prefer_outside={(PipPreferOutside ? 1 : 0)}",
                $"battle_hud_split={(BattleHudSplit ? 1 : 0)}",
                $"volume={Volume}",
                $"muted={(Muted ? 1 : 0)}",
                $"render_scale={RenderScale}",
                $"render_scale_3d={RenderScale3D}",
                $"fps_120_experimental={(Fps120Experimental ? 1 : 0)}",
                $"pad_scale={PadScalePercent}",
                $"pad_alpha={PadAlphaPercent}",
                $"pad_anchor={PadAnchor}",
                $"pad_vertical={PadVerticalPercent}",
            ]);
        }
        catch (IOException)
        {
        }
    }

    private static int Int(string text, int fallback) => int.TryParse(text, out int value) ? value : fallback;

    private static bool Bool(string text, bool fallback) => text switch
    {
        "1" => true,
        "0" => false,
        _ => fallback,
    };
}
