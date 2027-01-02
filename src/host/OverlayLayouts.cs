using System.Globalization;
using NDSRenderer;

namespace MetalMax3;

/// <summary>叠加视口下屏布局的绑定记录。指纹取每帧下屏的低频亮度网格，不依赖具体菜单地址。</summary>
internal sealed class OverlayLayoutPreset
{
    public byte[] Fingerprint { get; set; } = [];
    public OverlayLayout Layout { get; set; }
}

/// <summary>
/// 「叠加视口位置优化」是整套自动定位功能的总开关，而不只是普通 PiP 的外置黑边偏好。
/// 关闭时不得应用任何画面绑定布局，也不得继续请求指纹截图或在后台匹配。
/// </summary>
internal static class OverlayLayoutPolicy
{
    public static OverlayLayout? GetActiveLayout(
        bool optimizationEnabled, bool editorActive, OverlayLayout editorLayout,
        int activePreset, IReadOnlyList<OverlayLayoutPreset> presets)
    {
        if (!optimizationEnabled)
        {
            return null;
        }
        if (editorActive)
        {
            return editorLayout;
        }
        if ((uint)activePreset < (uint)presets.Count)
        {
            return presets[activePreset].Layout;
        }
        return null;
    }

    public static bool ShouldDetect(
        bool optimizationEnabled, bool uiReady, bool emulationStarted, bool paused, bool editorActive) =>
        optimizationEnabled && uiReady && emulationStarted && !paused && !editorActive;
}

internal static class OverlayFingerprint
{
    public const int GridWidth = 16;
    public const int GridHeight = 12;

    /// <summary>把截图的完整下屏区域缩成 16x12 的 RGB 均值网格。可选 <paramref name="cropMarginX"/> 用于裁剪宽屏左右多余边距以对齐录制端视口。</summary>
    public static byte[] Compute(Screenshot screenshot, int cropMarginX = 0)
    {
        int top = screenshot.PixelsStartAtBottom ? 0 : screenshot.Height / 2;
        int height = screenshot.Height - top;
        int xStart = Math.Clamp(cropMarginX, 0, Math.Max(0, screenshot.Width / 2 - 8));
        int effWidth = screenshot.Width - 2 * xStart;
        if (effWidth <= 0 || height <= 0 || screenshot.Pixels.Length < screenshot.Width * screenshot.Height * 4)
        {
            return [];
        }

        byte[] result = new byte[GridWidth * GridHeight * 3];
        byte[] pixels = screenshot.Pixels;
        int width = screenshot.Width;
        // Rows are independent; parallelizing keeps the exact full-pixel average while
        // staying below one frame's CPU budget on high-resolution (upscaled) outputs.
        Parallel.For(0, GridHeight, gy =>
        {
            int y0 = top + gy * height / GridHeight;
            int y1 = top + (gy + 1) * height / GridHeight;
            int dst = gy * GridWidth * 3;
            for (int gx = 0; gx < GridWidth; gx++)
            {
                int x0 = xStart + gx * effWidth / GridWidth;
                int x1 = xStart + (gx + 1) * effWidth / GridWidth;
                long sumR = 0, sumG = 0, sumB = 0, count = 0;
                for (int y = y0; y < y1; y++)
                {
                    for (int x = x0; x < x1; x++)
                    {
                        int p = (y * width + x) * 4;
                        sumR += pixels[p];
                        sumG += pixels[p + 1];
                        sumB += pixels[p + 2];
                        count++;
                    }
                }
                if (count > 0)
                {
                    result[dst++] = (byte)(sumR / count);
                    result[dst++] = (byte)(sumG / count);
                    result[dst++] = (byte)(sumB / count);
                }
                else
                {
                    dst += 3;
                }
            }
        });
        return result;
    }

    public static double MeanAbsoluteDifference(byte[] a, byte[] b)
    {
        if (a.Length == 0 || a.Length != b.Length)
        {
            return double.PositiveInfinity;
        }
        long sum = 0;
        for (int i = 0; i < a.Length; i++)
        {
            sum += Math.Abs(a[i] - b[i]);
        }
        return sum / (double)a.Length;
    }
}

/// <summary>
/// 已录制的下屏聚焦布局。键是下屏画面的低频指纹；命中时应用布局，指纹不再匹配后恢复普通 PiP。
/// 文本格式：v2;{指纹HEX},{x},{y},{w},{h},{bottomOpacity},{topOpacity},{topX},{topY},{topWidth},{topHeight};...
/// 仍可读取旧版 v1（上屏默认铺满完整游戏画面）。
/// </summary>
internal sealed class OverlayLayoutStore
{
    public const int MaxPresets = 32;
    /// <summary>网格每通道的平均绝对差阈值；低于它认为“这是同一个菜单画面”。</summary>
    public const double MatchThreshold = 10.0;

    public List<OverlayLayoutPreset> Presets { get; } = [];

    public static OverlayLayout Normalize(OverlayLayout layout)
    {
        float w = Math.Clamp(float.IsFinite(layout.Width) ? layout.Width : 0.25f, 0.03f, 1f);
        float h = Math.Clamp(float.IsFinite(layout.Height) ? layout.Height : 0.2f, 0.03f, 1f);
        float x = Math.Clamp(float.IsFinite(layout.X) ? layout.X : 0f, 0f, Math.Max(0f, 1f - w));
        float y = Math.Clamp(float.IsFinite(layout.Y) ? layout.Y : 0f, 0f, Math.Max(0f, 1f - h));
        float bo = Math.Clamp(float.IsFinite(layout.BottomOpacity) ? layout.BottomOpacity : 1f, 0f, 1f);
        float to = Math.Clamp(float.IsFinite(layout.TopOpacity) ? layout.TopOpacity : 1f, 0f, 1f);
        float tw = Math.Clamp(float.IsFinite(layout.TopWidth) ? layout.TopWidth : 1f, 0.03f, 1f);
        float th = Math.Clamp(float.IsFinite(layout.TopHeight) ? layout.TopHeight : 1f, 0.03f, 1f);
        float tx = Math.Clamp(float.IsFinite(layout.TopX) ? layout.TopX : 0f, 0f, Math.Max(0f, 1f - tw));
        float ty = Math.Clamp(float.IsFinite(layout.TopY) ? layout.TopY : 0f, 0f, Math.Max(0f, 1f - th));
        return new OverlayLayout(x, y, w, h, bo, to, tx, ty, tw, th);
    }

    /// <summary>F12 编辑器中 Ctrl+C 写入剪贴板的布局文本（不带画面指纹，便于粘贴到其他画面）。</summary>
    public const string ClipboardPrefix = "MM3-OVERLAY-LAYOUT/1:";

    public static string SerializeClipboard(OverlayLayout layout)
    {
        layout = Normalize(layout);
        var inv = CultureInfo.InvariantCulture;
        return ClipboardPrefix + string.Join(',',
            layout.X.ToString("R", inv),
            layout.Y.ToString("R", inv),
            layout.Width.ToString("R", inv),
            layout.Height.ToString("R", inv),
            layout.BottomOpacity.ToString("R", inv),
            layout.TopOpacity.ToString("R", inv),
            layout.TopX.ToString("R", inv),
            layout.TopY.ToString("R", inv),
            layout.TopWidth.ToString("R", inv),
            layout.TopHeight.ToString("R", inv));
    }

    /// <summary>只接受本工具复制出的格式；限制必须是有限数值，避免把外部文本变成非法布局。</summary>
    public static bool TryParseClipboard(string? text, out OverlayLayout layout)
    {
        layout = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        string trimmed = text.Trim();
        if (!trimmed.StartsWith(ClipboardPrefix, StringComparison.Ordinal))
        {
            return false;
        }
        string[] parts = trimmed[ClipboardPrefix.Length..].Split(',');
        if (parts.Length != 10)
        {
            return false;
        }
        var values = new float[parts.Length];
        var inv = CultureInfo.InvariantCulture;
        for (int i = 0; i < parts.Length; i++)
        {
            if (!float.TryParse(parts[i].Trim(), NumberStyles.Float, inv, out float value) || !float.IsFinite(value))
            {
                return false;
            }
            values[i] = value;
        }
        layout = Normalize(new OverlayLayout(
            values[0], values[1], values[2], values[3], values[4], values[5],
            values[6], values[7], values[8], values[9]));
        return true;
    }

    public static OverlayLayoutStore Load(string? text)
    {
        var store = new OverlayLayoutStore();
        if (string.IsNullOrWhiteSpace(text))
        {
            return store;
        }
        string[] entries = text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (entries.Length == 0 || (entries[0] != "v1" && entries[0] != "v2"))
        {
            return store;
        }
        bool hasTopRect = entries[0] == "v2";
        var inv = CultureInfo.InvariantCulture;
        for (int i = 1; i < entries.Length && store.Presets.Count < MaxPresets; i++)
        {
            string[] parts = entries[i].Split(',');
            if (parts.Length != (hasTopRect ? 11 : 7))
            {
                continue;
            }
            byte[] fingerprint;
            try
            {
                fingerprint = Convert.FromHexString(parts[0]);
            }
            catch
            {
                continue;
            }
            if (fingerprint.Length != OverlayFingerprint.GridWidth * OverlayFingerprint.GridHeight * 3)
            {
                continue;
            }
            if (!float.TryParse(parts[1], NumberStyles.Float, inv, out float x)
                || !float.TryParse(parts[2], NumberStyles.Float, inv, out float y)
                || !float.TryParse(parts[3], NumberStyles.Float, inv, out float w)
                || !float.TryParse(parts[4], NumberStyles.Float, inv, out float h)
                || !float.TryParse(parts[5], NumberStyles.Float, inv, out float bottomOpacity)
                || !float.TryParse(parts[6], NumberStyles.Float, inv, out float topOpacity))
            {
                continue;
            }
            float topX = 0f, topY = 0f, topWidth = 1f, topHeight = 1f;
            if (hasTopRect
                && (!float.TryParse(parts[7], NumberStyles.Float, inv, out topX)
                    || !float.TryParse(parts[8], NumberStyles.Float, inv, out topY)
                    || !float.TryParse(parts[9], NumberStyles.Float, inv, out topWidth)
                    || !float.TryParse(parts[10], NumberStyles.Float, inv, out topHeight)))
            {
                continue;
            }
            store.Presets.Add(new OverlayLayoutPreset
            {
                Fingerprint = fingerprint,
                Layout = Normalize(new OverlayLayout(x, y, w, h, bottomOpacity, topOpacity, topX, topY, topWidth, topHeight)),
            });
        }
        return store;
    }

    public string Serialize()
    {
        var inv = CultureInfo.InvariantCulture;
        var parts = new List<string>(Presets.Count + 1) { "v2" };
        foreach (var preset in Presets)
        {
            var l = preset.Layout;
            parts.Add(string.Join(',',
                Convert.ToHexString(preset.Fingerprint),
                l.X.ToString("R", inv),
                l.Y.ToString("R", inv),
                l.Width.ToString("R", inv),
                l.Height.ToString("R", inv),
                l.BottomOpacity.ToString("R", inv),
                l.TopOpacity.ToString("R", inv),
                l.TopX.ToString("R", inv),
                l.TopY.ToString("R", inv),
                l.TopWidth.ToString("R", inv),
                l.TopHeight.ToString("R", inv)));
        }
        return string.Join(';', parts);
    }

    public int FindBest(byte[] fingerprint, out double error)
    {
        int best = -1;
        error = double.PositiveInfinity;
        for (int i = 0; i < Presets.Count; i++)
        {
            double d = OverlayFingerprint.MeanAbsoluteDifference(Presets[i].Fingerprint, fingerprint);
            if (d < error)
            {
                error = d;
                best = i;
            }
        }
        return best;
    }

    /// <summary>已录制过同一画面则更新其布局，否则追加一条；返回 true 表示新增。</summary>
    public bool Upsert(byte[] fingerprint, OverlayLayout layout)
    {
        if (fingerprint.Length == 0)
        {
            return false;
        }
        layout = Normalize(layout);
        int best = FindBest(fingerprint, out double error);
        if (best >= 0 && error <= MatchThreshold)
        {
            Presets[best].Layout = layout;
            return false;
        }
        if (Presets.Count >= MaxPresets)
        {
            Presets.RemoveAt(0);
        }
        Presets.Add(new OverlayLayoutPreset { Fingerprint = fingerprint, Layout = layout });
        return true;
    }
}
