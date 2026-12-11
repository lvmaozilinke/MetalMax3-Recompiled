using NDSRenderer;
using NTRModern;

namespace MetalMax3;

internal enum AppLanguage
{
    ZhCn = 0,
    ZhTw = 1,
    En = 2,
    Ja = 3,
}

internal enum ScreenLayoutMode
{
    Stacked = 0,
    TopOnly = 1,
    BottomOnly = 2,
    Auto3D = 3,
    Horizontal = 4,
    CornerOverlay = 5,
}

internal enum ControlSlot
{
    Up = 0,
    Down = 1,
    Left = 2,
    Right = 3,
    A = 4,
    B = 5,
    X = 6,
    Y = 7,
    L = 8,
    R = 9,
    Select = 10,
    Start = 11,
    OpenMenu = 12,
    Fullscreen = 13,
    FastForward = 14,
}

internal sealed unsafe class HostSettings
{
    public AppLanguage Language { get; set; } = AppLanguage.ZhCn;
    public ScreenLayoutMode Layout { get; set; } = ScreenLayoutMode.Horizontal;
    public bool SwapScreens { get; set; } = false;
    public int Scale { get; set; } = 2;
    public bool Fullscreen { get; set; } = false;
    public int MarginWidth { get; set; } = 0;
    public int Volume { get; set; } = 100;
    public bool Muted { get; set; } = false;
    public bool SkipLauncher { get; set; } = false;
    public float UiScale { get; set; } = 0.0f;
    public PipCorner PipCorner { get; set; } = PipCorner.TopLeft;
    public int PipSize { get; set; } = 1; // 0=25%, 1=33%, 2=42%, 3=52%, 4=62%, 5=72%, 6=12%, 7=16%, 8=20%
    public bool PipPreferOutside { get; set; } = true;
    public GraphicsFilter Filter { get; set; } = GraphicsFilter.Auto;
    public int FastForwardSpeed { get; set; } = 0; // 0=2x, 1=4x, 2=Unlimited
    public bool PauseUnfocused { get; set; } = false;
    public int FieldCameraDist { get; set; } = 0; // 0=100%, 1=115%, 2=130%, 3=145%
    public int BattleCameraZoom { get; set; } = 0; // 0=100%, 1=115%, 2=125%, 3=135%
    public bool BattleHudSplit { get; set; } = false;
    /// <summary>遇敌率优化(低遇敌)。默认关闭;开启后由宿主侧挂载 ARM9 遇敌曲线补丁。</summary>
    public bool EncounterRateOpt { get; set; } = false;
    public bool ShowPerfOverlay { get; set; } = false;
    /// <summary>3D 内部渲染分辨率倍率。仅允许 1(原版 256x192) / 2(512x384) / 4(1024x768) / 6(1536x1152)。默认 4。</summary>
    public int RenderScale3D { get; set; } = 4;
    /// <summary>模拟 CPU 周期预算档位(旧 INI 兼容字段)。0=原版(1.0x), 1=流畅(1.5x), 2=满速60帧(2.0x)。
    /// 现在宿主在 <c>InjectSettingsEnvDefaults()</c> 里恒按满速 2.0x 注入,不再由设置菜单控制。</summary>
    public int CpuBudgetMode { get; set; } = 0;
    /// <summary>战斗 3D 高清背景材质包开关(默认关闭)。</summary>
    public bool HdBattleBg { get; set; } = false;
    public string? CustomRomPath { get; set; }

    public int[] KeyScancodes { get; } = CreateDefaultScancodes();
    public int[] PadBindings { get; } = new int[UiBridge.ControlCount];

    public static int[] CreateDefaultScancodes() =>
    [
        Sdl3Native.SDL_SCANCODE_W,   // Up
        Sdl3Native.SDL_SCANCODE_S,   // Down
        Sdl3Native.SDL_SCANCODE_A,   // Left
        Sdl3Native.SDL_SCANCODE_D,   // Right
        Sdl3Native.SDL_SCANCODE_K,   // A
        Sdl3Native.SDL_SCANCODE_J,   // B
        Sdl3Native.SDL_SCANCODE_U,   // X
        Sdl3Native.SDL_SCANCODE_I,   // Y
        Sdl3Native.SDL_SCANCODE_Q,   // L
        Sdl3Native.SDL_SCANCODE_E,   // R
        Sdl3Native.SDL_SCANCODE_1,   // Select
        Sdl3Native.SDL_SCANCODE_2,   // Start
        Sdl3Native.SDL_SCANCODE_F1,  // OpenMenu
        Sdl3Native.SDL_SCANCODE_F11, // Fullscreen
        Sdl3Native.SDL_SCANCODE_TAB, // FastForward
    ];

    public static Buttons ButtonForSlot(int slot) => (ControlSlot)slot switch
    {
        ControlSlot.Up => Buttons.Up,
        ControlSlot.Down => Buttons.Down,
        ControlSlot.Left => Buttons.Left,
        ControlSlot.Right => Buttons.Right,
        ControlSlot.A => Buttons.A,
        ControlSlot.B => Buttons.B,
        ControlSlot.X => Buttons.X,
        ControlSlot.Y => Buttons.Y,
        ControlSlot.L => Buttons.L,
        ControlSlot.R => Buttons.R,
        ControlSlot.Select => Buttons.Select,
        ControlSlot.Start => Buttons.Start,
        _ => Buttons.None,
    };

    public UiBridge.Mm3UiSettings ToNative()
    {
        var n = new UiBridge.Mm3UiSettings
        {
            Language = (int)Language,
            ScreenLayout = (int)Layout,
            SwapScreens = SwapScreens ? 1 : 0,
            WindowScale = Scale,
            Fullscreen = Fullscreen ? 1 : 0,
            MarginWidth = MarginWidth,
            Volume = Volume,
            Muted = Muted ? 1 : 0,
            SkipLauncher = SkipLauncher ? 1 : 0,
            UiScale = UiScale,
            PipCorner = (int)PipCorner,
            PipSize = PipSize,
            PipPreferOutside = PipPreferOutside ? 1 : 0,
            GraphicsFilter = (int)Filter,
            FastForwardSpeed = FastForwardSpeed,
            PauseUnfocused = PauseUnfocused ? 1 : 0,
            FieldCameraDist = FieldCameraDist,
            BattleCameraZoom = BattleCameraZoom,
            BattleHudSplit = BattleHudSplit ? 1 : 0,
            EncounterRateOpt = EncounterRateOpt ? 1 : 0,
            ShowPerfOverlay = ShowPerfOverlay ? 1 : 0,
            RenderScale3D = RenderScale3D,
            CpuBudgetMode = CpuBudgetMode,
            HdBattleBg = HdBattleBg ? 1 : 0,
        };
        for (int i = 0; i < UiBridge.ControlCount; i++)
        {
            n.KeyBindings[i] = KeyScancodes[i];
            n.PadBindings[i] = PadBindings[i];
        }
        return n;
    }

    public void FromNative(in UiBridge.Mm3UiSettings n)
    {
        Language = (AppLanguage)Math.Clamp(n.Language, 0, 3);
        Layout = (ScreenLayoutMode)Math.Clamp(n.ScreenLayout, 0, 5);
        SwapScreens = n.SwapScreens != 0;
        Scale = Math.Clamp(n.WindowScale, 1, 6);
        Fullscreen = n.Fullscreen != 0;
        MarginWidth = Math.Clamp(n.MarginWidth, 0, 64);
        Volume = Math.Clamp(n.Volume, 0, 100);
        Muted = n.Muted != 0;
        SkipLauncher = n.SkipLauncher != 0;
        UiScale = n.UiScale;
        PipCorner = (PipCorner)Math.Clamp(n.PipCorner, 0, 3);
        PipSize = Math.Clamp(n.PipSize, 0, 8);
        PipPreferOutside = n.PipPreferOutside != 0;
        Filter = (GraphicsFilter)Math.Clamp(n.GraphicsFilter, 0, 2);
        FastForwardSpeed = Math.Clamp(n.FastForwardSpeed, 0, 2);
        PauseUnfocused = n.PauseUnfocused != 0;
        FieldCameraDist = Math.Clamp(n.FieldCameraDist, 0, 3);
        BattleCameraZoom = Math.Clamp(n.BattleCameraZoom, 0, 3);
        BattleHudSplit = n.BattleHudSplit != 0;
        EncounterRateOpt = n.EncounterRateOpt != 0;
        ShowPerfOverlay = n.ShowPerfOverlay != 0;
        RenderScale3D = TryNormalizeRenderScale3D(n.RenderScale3D, out int renderScale) ? renderScale : 4;
        CpuBudgetMode = Math.Clamp(n.CpuBudgetMode, 0, 2);
        HdBattleBg = n.HdBattleBg != 0;
        for (int i = 0; i < UiBridge.ControlCount; i++)
        {
            KeyScancodes[i] = n.KeyBindings[i];
            PadBindings[i] = n.PadBindings[i];
        }
    }

    /// <summary>3D 内部渲染倍率是否合法：只接受 1 / 2 / 3 / 4。</summary>
    public static bool IsValidRenderScale3D(int scale) => scale is 1 or 2 or 3 or 4;

    /// <summary>
    /// 归一化 3D 内部渲染倍率：1 / 2 / 3 / 4 原样接受；
    /// 旧配置里的 6×/8× 兼容降级为 4×(1024×768 推荐)，其它非法值返回 false 回退默认 4×。
    /// </summary>
    public static bool TryNormalizeRenderScale3D(int raw, out int scale)
    {
        switch (raw)
        {
            case 1: scale = 1; return true;
            case 2: scale = 2; return true;
            case 3: scale = 3; return true;
            default:
                // 4×(1024×768 推荐)及以上（含旧配置的 6×/8×）统一归一化为 4×。
                if (raw >= 4)
                {
                    scale = 4;
                    return true;
                }
                scale = 4;
                return false;
        }
    }

    public int GetPipPercent() => PipSize switch
    {
        6 => 12,
        7 => 16,
        8 => 20,
        0 => 25,
        2 => 42,
        3 => 52,
        4 => 62,
        5 => 72,
        _ => 33,
    };

    public float GetFieldCameraScale() => FieldCameraDist switch
    {
        1 => 1.15f,
        2 => 1.30f,
        3 => 1.45f,
        _ => 1.00f,
    };

    public double GetBattleCameraZoom() => BattleCameraZoom switch
    {
        1 => 1.15,
        2 => 1.25,
        3 => 1.35,
        _ => 1.00,
    };

    public float GetFastForwardMultiplier() => FastForwardSpeed switch
    {
        1 => 4.0f,
        2 => 0.0f,
        _ => 2.0f,
    };

    public static HostSettings Load(string path)
    {
        var s = new HostSettings();
        if (!File.Exists(path)) return s;

        foreach (string rawLine in File.ReadAllLines(path))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';')) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line[..eq].Trim();
            string val = line[(eq + 1)..].Trim();

            switch (key)
            {
                case "ui.language":
                    s.Language = val switch
                    {
                        "zh-CN" => AppLanguage.ZhCn,
                        "zh-TW" => AppLanguage.ZhTw,
                        "en" => AppLanguage.En,
                        "ja" => AppLanguage.Ja,
                        _ => s.Language,
                    };
                    break;
                case "ui.skip_launcher":
                    if (bool.TryParse(val, out bool sl)) s.SkipLauncher = sl;
                    break;
                case "ui.scale":
                    if (float.TryParse(val, System.Globalization.CultureInfo.InvariantCulture, out float us)) s.UiScale = us;
                    break;
                case "rom.path":
                    if (!string.IsNullOrWhiteSpace(val)) s.CustomRomPath = val;
                    break;
                case "display.layout":
                    s.Layout = val switch
                    {
                        "stacked" => ScreenLayoutMode.Stacked,
                        "top" => ScreenLayoutMode.TopOnly,
                        "bottom" => ScreenLayoutMode.BottomOnly,
                        "auto" => ScreenLayoutMode.Auto3D,
                        "horizontal" => ScreenLayoutMode.Horizontal,
                        "corner" => ScreenLayoutMode.CornerOverlay,
                        _ => s.Layout,
                    };
                    break;
                case "display.pip_corner":
                    s.PipCorner = val switch
                    {
                        "topleft" => PipCorner.TopLeft,
                        "topright" => PipCorner.TopRight,
                        "bottomleft" => PipCorner.BottomLeft,
                        "bottomright" => PipCorner.BottomRight,
                        _ => s.PipCorner,
                    };
                    break;
                case "display.pip_size":
                    s.PipSize = val switch
                    {
                        "tiny" => 6,
                        "xsmall" => 7,
                        "mini" => 8,
                        "small" => 0,
                        "large" => 2,
                        "xlarge" => 3,
                        "2xlarge" => 4,
                        "max" => 5,
                        "medium" => 1,
                        _ => s.PipSize,
                    };
                    break;
                case "display.pip_prefer_outside":
                    if (bool.TryParse(val, out bool ppo)) s.PipPreferOutside = ppo;
                    break;
                case "display.filter":
                    s.Filter = val switch
                    {
                        "pixel" => GraphicsFilter.Pixel,
                        "smooth" => GraphicsFilter.Smooth,
                        "auto" => GraphicsFilter.Auto,
                        _ => s.Filter,
                    };
                    break;
                case "display.swap":
                    if (bool.TryParse(val, out bool swap)) s.SwapScreens = swap;
                    break;
                case "display.scale":
                    if (int.TryParse(val, out int scale)) s.Scale = Math.Clamp(scale, 1, 6);
                    break;
                case "display.fullscreen":
                    if (bool.TryParse(val, out bool fs)) s.Fullscreen = fs;
                    break;
                case "display.margin_width":
                    if (int.TryParse(val, out int mw)) s.MarginWidth = Math.Clamp(mw, 0, 64);
                    break;
                case "display.field_camera_dist":
                    if (int.TryParse(val, out int fcd)) s.FieldCameraDist = Math.Clamp(fcd, 0, 3);
                    break;
                case "display.battle_camera_zoom":
                    if (int.TryParse(val, out int bcz)) s.BattleCameraZoom = Math.Clamp(bcz, 0, 3);
                    break;
                case "display.battle_hud_split":
                    if (bool.TryParse(val, out bool bhs)) s.BattleHudSplit = bhs;
                    break;
                case "gameplay.encounter_rate_opt":
                    if (bool.TryParse(val, out bool ero)) s.EncounterRateOpt = ero;
                    break;
                case "display.perf_overlay":
                    if (bool.TryParse(val, out bool po)) s.ShowPerfOverlay = po;
                    break;
                case "video.render_scale_3d":
                    // 旧 INI 里的 8× 兼容降级映射为 6×，其它非法值保持默认。
                    if (int.TryParse(val, out int rs3) && TryNormalizeRenderScale3D(rs3, out int nrs3)) s.RenderScale3D = nrs3;
                    break;
                case "performance.cpu_budget_mode":
                    if (int.TryParse(val, out int cbm)) s.CpuBudgetMode = Math.Clamp(cbm, 0, 2);
                    break;
                case "video.hd_battle_bg":
                    if (bool.TryParse(val, out bool hdbg)) s.HdBattleBg = hdbg;
                    break;
                case "emulation.ff_speed":
                    s.FastForwardSpeed = val switch
                    {
                        "4x" => 1,
                        "max" => 2,
                        "2x" => 0,
                        _ => s.FastForwardSpeed,
                    };
                    break;
                case "emulation.pause_unfocused":
                    if (bool.TryParse(val, out bool pu)) s.PauseUnfocused = pu;
                    break;
                case "audio.volume":
                    if (int.TryParse(val, out int vol)) s.Volume = Math.Clamp(vol, 0, 100);
                    break;
                case "audio.muted":
                    if (bool.TryParse(val, out bool muted)) s.Muted = muted;
                    break;
                default:
                    if (key.StartsWith("controls.scancode.", StringComparison.Ordinal) &&
                        Enum.TryParse<ControlSlot>(key["controls.scancode.".Length..], true, out var scSlot) &&
                        int.TryParse(val, out int sc) && sc >= 0 && sc < 512)
                    {
                        s.KeyScancodes[(int)scSlot] = sc;
                    }
                    else if (key.StartsWith("controls.pad.", StringComparison.Ordinal) &&
                             Enum.TryParse<ControlSlot>(key["controls.pad.".Length..], true, out var pSlot) &&
                             int.TryParse(val, out int pb))
                    {
                        s.PadBindings[(int)pSlot] = pb;
                    }
                    break;
            }
        }
        return s;
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var lines = new List<string>
        {
            "# Metal Max 3 Static Recompilation Settings",
            $"ui.language = {Language switch { AppLanguage.ZhCn => "zh-CN", AppLanguage.ZhTw => "zh-TW", AppLanguage.En => "en", AppLanguage.Ja => "ja", _ => "zh-CN" }}",
            $"ui.skip_launcher = {(SkipLauncher ? "true" : "false")}",
            $"ui.scale = {UiScale.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
            $"display.layout = {Layout switch { ScreenLayoutMode.Stacked => "stacked", ScreenLayoutMode.TopOnly => "top", ScreenLayoutMode.BottomOnly => "bottom", ScreenLayoutMode.Auto3D => "auto", ScreenLayoutMode.Horizontal => "horizontal", ScreenLayoutMode.CornerOverlay => "corner", _ => "horizontal" }}",
            $"display.pip_corner = {PipCorner switch { PipCorner.TopRight => "topright", PipCorner.BottomLeft => "bottomleft", PipCorner.BottomRight => "bottomright", _ => "topleft" }}",
            $"display.pip_size = {PipSize switch { 6 => "tiny", 7 => "xsmall", 8 => "mini", 0 => "small", 2 => "large", 3 => "xlarge", 4 => "2xlarge", 5 => "max", _ => "medium" }}",
            $"display.pip_prefer_outside = {(PipPreferOutside ? "true" : "false")}",
            $"display.filter = {Filter switch { GraphicsFilter.Pixel => "pixel", GraphicsFilter.Smooth => "smooth", _ => "auto" }}",
            $"display.swap = {(SwapScreens ? "true" : "false")}",
            $"display.scale = {Scale}",
            $"display.fullscreen = {(Fullscreen ? "true" : "false")}",
            $"display.margin_width = {MarginWidth}",
            $"display.field_camera_dist = {FieldCameraDist}",
            $"display.battle_camera_zoom = {BattleCameraZoom}",
            $"display.battle_hud_split = {(BattleHudSplit ? "true" : "false")}",
            $"gameplay.encounter_rate_opt = {(EncounterRateOpt ? "true" : "false")}",
            $"display.perf_overlay = {(ShowPerfOverlay ? "true" : "false")}",
            $"video.render_scale_3d = {RenderScale3D}",
            $"performance.cpu_budget_mode = {CpuBudgetMode}",
            $"video.hd_battle_bg = {(HdBattleBg ? "true" : "false")}",
            $"emulation.ff_speed = {FastForwardSpeed switch { 1 => "4x", 2 => "max", _ => "2x" }}",
            $"emulation.pause_unfocused = {(PauseUnfocused ? "true" : "false")}",
            $"audio.volume = {Volume}",
            $"audio.muted = {(Muted ? "true" : "false")}",
        };
        if (!string.IsNullOrWhiteSpace(CustomRomPath))
        {
            lines.Add($"rom.path = {CustomRomPath}");
        }
        for (int i = 0; i < UiBridge.ControlCount; i++)
        {
            string slotName = ((ControlSlot)i).ToString().ToLowerInvariant();
            lines.Add($"controls.scancode.{slotName} = {KeyScancodes[i]}");
            lines.Add($"controls.pad.{slotName} = {PadBindings[i]}");
        }
        File.WriteAllLines(path, lines);
    }
}
