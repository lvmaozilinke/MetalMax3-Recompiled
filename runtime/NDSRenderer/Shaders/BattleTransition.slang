// 战斗进入转场：只作用于上屏；转场期间下屏统一压黑，由宿主在切入战斗后决定下屏如何出现。
// 模式：1=弹簧臂镜头推进，2=扫描线黑帘，3=EVA 风格警告 HUD，4=风车旋转揭示，
//       5=超时空旋涡，6=墨染，7=像素崩解，8=镜面碎裂，9=显像管。
// Amount 表示用户设置的转场强度 [0,1]；各模式的节奏与阶段由 Progress 驱动。

struct BattleTransitionParameters
{
    uint Mode;
    uint Width;
    uint Height;
    uint TopHeight;
    float Progress;
    float Amount;
    float Aspect;
    float Reserved1;
};

[[vk::push_constant]]
ConstantBuffer<BattleTransitionParameters> transition;

[[vk::binding(0, 0)]]
RWTexture2D<float4> sourceImage;

[[vk::binding(1, 0)]]
RWTexture2D<float4> targetImage;

[[vk::binding(2, 0)]]
RWTexture2D<float4> fromImage;

float2 Rotate2(float2 p, float a)
{
    float c = cos(a);
    float s = sin(a);
    return float2(p.x * c - p.y * s, p.x * s + p.y * c);
}

float EaseInOutCubic(float t)
{
    t = saturate(t);
    float u = 1.0 - t;
    return t < 0.5 ? (4.0 * t * t * t) : (1.0 - 4.0 * u * u * u);
}

float EaseOutCubic(float t)
{
    t = saturate(t);
    float u = 1.0 - t;
    return 1.0 - u * u * u;
}

int2 TopMaxPixel()
{
    return int2(int(transition.Width) - 1, int(transition.TopHeight) - 1);
}

float4 LoadCurrentPixel(int2 p)
{
    return sourceImage[uint2(clamp(p, int2(0, 0), TopMaxPixel()))];
}

float4 LoadFromPixel(int2 p)
{
    return fromImage[uint2(clamp(p, int2(0, 0), TopMaxPixel()))];
}

float4 SampleCurrent(float2 uv)
{
    float2 pixel = uv * float2(float(transition.Width), float(transition.TopHeight)) - 0.5;
    float2 base = floor(pixel);
    float2 f = pixel - base;
    int2 p = int2(base);
    float4 c00 = LoadCurrentPixel(p);
    float4 c10 = LoadCurrentPixel(p + int2(1, 0));
    float4 c01 = LoadCurrentPixel(p + int2(0, 1));
    float4 c11 = LoadCurrentPixel(p + int2(1, 1));
    return lerp(lerp(c00, c10, f.x), lerp(c01, c11, f.x), f.y);
}

float4 SampleFrom(float2 uv)
{
    float2 pixel = uv * float2(float(transition.Width), float(transition.TopHeight)) - 0.5;
    float2 base = floor(pixel);
    float2 f = pixel - base;
    int2 p = int2(base);
    float4 c00 = LoadFromPixel(p);
    float4 c10 = LoadFromPixel(p + int2(1, 0));
    float4 c01 = LoadFromPixel(p + int2(0, 1));
    float4 c11 = LoadFromPixel(p + int2(1, 1));
    return lerp(lerp(c00, c10, f.x), lerp(c01, c11, f.x), f.y);
}

// 画面边缘做镜像延拓，镜头偏转或放大时不会把边缘像素无限拉伸成条纹。
float2 MirrorUv(float2 uv)
{
    float2 a = abs(uv) * 0.5;
    float2 f = (a - floor(a)) * 2.0;
    return float2(f.x > 1.0 ? 2.0 - f.x : f.x,
                  f.y > 1.0 ? 2.0 - f.y : f.y);
}

float Hash21(float2 p)
{
    float3 p3 = frac(float3(p.x, p.y, p.x) * 0.1031);
    p3 += dot(p3, float3(p3.y, p3.z, p3.x) + 33.33);
    return frac((p3.x + p3.y) * p3.z);
}

float ValueNoise(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    f = f * f * (3.0 - 2.0 * f);
    float a = Hash21(i);
    float b = Hash21(i + float2(1.0, 0.0));
    float c = Hash21(i + float2(0.0, 1.0));
    float d = Hash21(i + float2(1.0, 1.0));
    return lerp(lerp(a, b, f.x), lerp(c, d, f.x), f.y);
}

float Fbm(float2 p)
{
    float sum = 0.0;
    float amp = 0.55;
    for (int i = 0; i < 4; i++)
    {
        sum += amp * ValueNoise(p);
        p = p * 2.03 + float2(17.1, 9.3);
        amp *= 0.5;
    }
    return sum;
}

float SdBox(float2 p, float2 b)
{
    float2 d = abs(p) - b;
    return length(max(d, float2(0.0, 0.0))) + min(max(d.x, d.y), 0.0);
}

// 以半径 r 的正六边形距离场：内部为负。
float SdHexagon(float2 p, float r)
{
    float3 k = float3(-0.866025404, 0.5, 0.577350269);
    p = abs(p);
    p -= 2.0 * min(dot(k.xy, p), 0.0) * k.xy;
    p -= float2(clamp(p.x, -k.z * r, k.z * r), r);
    return length(p) * sign(p.y);
}

float Fill(float signedDistance, float aa)
{
    return saturate(0.5 - signedDistance / max(aa, 0.00001));
}

float Stroke(float signedDistance, float halfWidth, float aa)
{
    return Fill(abs(signedDistance) - halfWidth, aa);
}

float4 CameraColor(float2 uv, float aspect, float k, float mixNew)
{
    float2 centered = (uv - 0.5) * float2(aspect, 1.0);
    float yaw = 0.155 * k;
    float pitch = -0.060 * k;
    float roll = 0.090 * k;
    // 镜头只做克制的推近/后拉；越界部分交给镜像延拓，避免把边缘拉成夸张的长条。
    float zoom = 1.0 + 0.255 * max(k, 0.0) + 0.045 * max(-k, 0.0);
    float2 shift = float2(0.040 * k, -0.032 * k * k);
    float w = 1.0 + yaw * centered.x * 1.20 + pitch * centered.y * 1.40;
    w = max(w, 0.68);
    float2 q = centered / w;
    q *= zoom;
    q = Rotate2(q, roll);
    q += shift;
    float2 sampleUv = MirrorUv(float2(q.x / aspect, q.y) + 0.5);
    float4 oldColor = SampleFrom(sampleUv);
    if (mixNew <= 0.0001)
    {
        return oldColor;
    }
    return lerp(oldColor, SampleCurrent(sampleUv), saturate(mixNew));
}

// 1) 弹簧臂镜头：先轻微后拉蓄势，再加速冲向战斗；落位后由欠阻尼弹簧带一次回弹收束。
float3 RenderCamera(float2 uv, float progress, float strength, float aspect)
{
    float cut = 0.82;
    float k;
    float mixNew;
    if (progress < cut)
    {
        float t = progress / cut;
        float dive = pow(t, 2.35);
        float wind = sin(3.14159265 * saturate(t / 0.78));
        float windFade = 1.0 - smoothstep(0.42, 0.84, t);
        k = dive - 0.085 * wind * windFade;
        mixNew = 0.0;
    }
    else
    {
        float t = (progress - cut) / (1.0 - cut);
        float damp = exp(-4.6 * t) * (cos(14.0 * t) + (4.6 / 14.0) * sin(14.0 * t));
        float tail = saturate(1.0 - t);
        k = damp * tail * tail;
        mixNew = smoothstep(cut, cut + 0.070, progress);
    }
    k *= strength;

    float2 centered = (uv - 0.5) * float2(aspect, 1.0);
    float4 color;
    if (abs(k) > 0.001)
    {
        float2 radial = centered * (0.012 * abs(k));
        float2 blurUv = float2(radial.x / aspect, radial.y);
        float4 c0 = CameraColor(uv, aspect, k, mixNew);
        float4 c1 = CameraColor(uv - blurUv, aspect, k, mixNew);
        float4 c2 = CameraColor(uv + blurUv * 0.6, aspect, k, mixNew);
        color = c0 * 0.5 + c1 * 0.25 + c2 * 0.25;
    }
    else
    {
        color = CameraColor(uv, aspect, k, mixNew);
    }

    float vignette = dot(centered, centered);
    color.rgb *= 1.0 - 0.13 * abs(k) * vignette;
    return saturate(color.rgb);
}

// 2) 扫描线黑帘：横向扫描条逐根加粗，圆角矩形的暗幕从四边向中心收紧；全黑后由中心向外散开。
float3 RenderScanline(float2 uv, float progress, float strength, float aspect)
{
    float cut = 0.82;
    float2 focus = (uv - float2(0.5, 0.52)) * float2(aspect, 1.0);
    float2 extent = float2(aspect * 0.5, 0.5);
    float2 q = abs(focus) / extent;
    float shape = pow(pow(q.x, 4.0) + pow(q.y, 4.0), 0.25);
    float lineCount = 52.0;
    float radial;
    float edgeFade;
    float linePhase;
    float lineWidth;
    float lineSoftness;
    float barMix;
    float4 baseColor;

    if (progress < cut)
    {
        float t = progress / cut;
        float e = t * t * (3.0 - 2.0 * t);
        float radius = 1.08 - 1.20 * e;
        float inside = 0.0;
        if (radius > 0.0)
        {
            inside = 1.0 - smoothstep(max(radius - 0.035, 0.0), radius + 0.015, shape);
        }
        radial = inside;
        float openLines = smoothstep(0.0, 1.0, t);
        lineWidth = (0.20 + 0.34 * strength) * openLines;
        lineSoftness = 0.085;
        linePhase = uv.y * lineCount + t * t * 2.4;
        barMix = smoothstep(0.0, 0.10, t);
        baseColor = SampleFrom(uv);
        edgeFade = (1.0 - smoothstep(0.0, 0.055, abs(shape - radius))) * smoothstep(0.03, 0.16, t);
    }
    else
    {
        float t = (progress - cut) / (1.0 - cut);
        // 全黑之后更快地从中心散开，避免切进战斗画面后还要等将近半秒。
        float e = EaseOutCubic(saturate(t * 1.65));
        float radius = -0.12 + 1.28 * e;
        float inside = 0.0;
        if (radius > 0.0)
        {
            inside = 1.0 - smoothstep(max(radius - 0.035, 0.0), radius + 0.015, shape);
        }
        radial = inside;
        float open = 1.0 - e;
        lineWidth = (0.20 + 0.34 * strength) * pow(open, 1.15);
        lineSoftness = 0.09;
        linePhase = uv.y * lineCount - e * 1.8;
        barMix = smoothstep(0.0, 0.20, open);
        baseColor = SampleCurrent(uv);
        edgeFade = (1.0 - smoothstep(0.0, 0.055, abs(shape - radius))) * smoothstep(0.0, 0.20, open);
    }

    float lines = smoothstep(lineWidth, lineWidth + lineSoftness, frac(linePhase));
    float bars = lerp(1.0, lines, barMix);
    float visible = radial * bars;

    float3 color = baseColor.rgb * visible;
    float3 edgeColor = float3(0.28, 0.68, 1.0) * (0.52 + 0.25 * strength);
    color += edgeColor * edgeFade * 0.72;
    return saturate(color);
}

// 3) EVA 风格警告 HUD：橙黑斜纹警示带、旋转六边形徽标、像素字体 WARNING 与呼吸脉冲。
int GlyphRow(int glyph, int row)
{
    if (glyph == 0) // W
    {
        if (row < 3) return 17;
        if (row < 6) return 21;
        return 10;
    }
    if (glyph == 1) // A
    {
        if (row == 0) return 14;
        if (row == 3) return 31;
        return 17;
    }
    if (glyph == 2) // R
    {
        if (row == 0 || row == 3) return 30;
        if (row == 4) return 20;
        if (row == 5) return 18;
        return 17;
    }
    if (glyph == 3) // N
    {
        if (row == 1) return 25;
        if (row == 2) return 21;
        if (row == 3) return 19;
        return 17;
    }
    if (glyph == 4) // I
    {
        if (row == 0 || row == 6) return 31;
        return 4;
    }
    if (glyph == 5) // G
    {
        if (row == 0 || row == 6) return 14;
        if (row == 2) return 16;
        if (row == 3) return 23;
        return 17;
    }
    return 0;
}

float3 RenderWarning(float2 uv, float progress, float strength, float aspect, float topHeight)
{
    float cut = 0.82;
    float pre = saturate(progress / cut);
    float post = saturate((progress - cut) / (1.0 - cut));
    float kSpring;
    float mixNew;
    if (progress < cut)
    {
        float dive = pow(pre, 2.25);
        float wind = sin(3.14159265 * saturate(pre / 0.76));
        float windFade = 1.0 - smoothstep(0.38, 0.82, pre);
        kSpring = (dive - 0.065 * wind * windFade) * strength;
        mixNew = 0.0;
    }
    else
    {
        float damp = exp(-4.3 * post) * (cos(12.5 * post) + (4.3 / 12.5) * sin(12.5 * post));
        float tail = saturate(1.0 - post);
        kSpring = damp * tail * tail * strength;
        mixNew = smoothstep(cut, cut + 0.065, progress);
    }

    float2 centered = (uv - 0.5) * float2(aspect, 1.0);
    float2 radial = centered * (0.010 * abs(kSpring));
    float2 blurOffset = float2(radial.x / aspect, radial.y);
    float3 baseColor = CameraColor(uv, aspect, kSpring, mixNew).rgb * 0.5
        + CameraColor(uv - blurOffset, aspect, kSpring, mixNew).rgb * 0.25
        + CameraColor(uv + blurOffset * 0.6, aspect, kSpring, mixNew).rgb * 0.25;
    float alert;
    float hudAlpha;
    if (progress < cut)
    {
        alert = smoothstep(0.0, 0.16, pre);
        hudAlpha = smoothstep(0.0, 0.07, pre);
    }
    else
    {
        alert = 1.0 - smoothstep(0.0, 0.56, post);
        hudAlpha = 1.0 - smoothstep(0.46, 1.0, post);
    }

    float breath = 0.5 - 0.5 * cos(progress * 6.2831853 * 3.0);
    float hud = saturate(hudAlpha * (0.72 + 0.28 * strength));
    float alertTint = alert * strength;

    float lum = dot(baseColor, float3(0.299, 0.587, 0.114));
    float3 graded = lerp(baseColor, float3(lum) * float3(1.12, 0.76, 0.56) + float3(0.035, 0.012, 0.006),
        alertTint * 0.26);
    float vignette = smoothstep(0.22, 0.95, length(centered) * 1.1);
    graded *= 1.0 - 0.27 * abs(kSpring) * dot(centered, centered);
    graded *= 1.0 - 0.24 * alertTint * vignette;
    float scan = 0.5 + 0.5 * cos(uv.y * topHeight * 3.14159265);
    graded *= 1.0 - 0.055 * alertTint * scan;
    float3 color = graded;

    // 警戒贴图整组入场：从右侧滑入并带回弹余摆，入场后仍随呼吸节奏轻轻游移，退场时向右上漂走。
    float entry = 1.0 - EaseOutCubic(saturate(pre * 4.5));
    float wave = progress * 6.2831853 * 3.0;
    float jitter = 0.0045 * sin(progress * 6.2831853 * 17.0) * (1.0 - smoothstep(0.38, 0.82, pre));
    float exit = smoothstep(0.15, 0.78, post);
    float2 hudShift = float2(
        0.235 * entry + 0.013 * sin(wave) + 0.006 * sin(wave * 2.0) + jitter + 0.14 * exit,
        0.034 * entry + 0.009 * cos(wave * 0.75) - 0.024 * exit);
    float2 s = float2((uv.x - 0.5) * aspect, uv.y) - hudShift;
    float aa = 1.2 / max(topHeight, 1.0);

    // 顶部警示条纹带：橙黑斜纹随呼吸明暗变化，不遮挡主体画面。
    float bandD = SdBox(s - float2(0.0, 0.046), float2(0.71, 0.019));
    float band = Fill(bandD, aa);
    float diag = frac((s.x - s.y * 0.72) * 43.0 - progress * 7.5);
    float stripes = smoothstep(0.47, 0.53, diag);
    float3 bandHot = lerp(float3(0.84, 0.30, 0.055), float3(1.0, 0.68, 0.22), breath);
    float3 bandColor = lerp(float3(0.060, 0.016, 0.018), bandHot * (0.82 + 0.18 * breath), stripes);
    color = lerp(color, bandColor, band * hud * 0.96);
    color = lerp(color, float3(1.0, 0.58, 0.18), Stroke(bandD, 0.0028, aa) * hud * (0.55 + 0.30 * breath));
    float capsD = min(SdBox(s - float2(-0.735, 0.046), float2(0.012, 0.027)),
                      SdBox(s - float2(0.735, 0.046), float2(0.012, 0.027)));
    color = lerp(color, float3(1.0, 0.61, 0.17), Fill(capsD, aa) * hud * (0.62 + 0.30 * breath));

    // 上方六边形警戒徽标：旋转交叠的双六边形、中心和光环都跟随呼吸节拍。
    float cy = 0.146;
    float2 emblem = float2(s.x, s.y - cy);
    float emblemScale = 1.0 + 0.055 * (breath - 0.5);
    emblem /= emblemScale;
    float rot = progress * 6.2831853 * 0.30 + 0.10 * sin(progress * 6.2831853 * 3.0);
    float outerD = SdHexagon(Rotate2(emblem, rot), 0.072);
    float innerD = SdHexagon(Rotate2(emblem, -rot * 1.25), 0.055);
    float halo = exp(-max(outerD, 0.0) / 0.022);
    color += float3(0.95, 0.36, 0.07) * halo * (0.15 + 0.22 * breath) * hud;
    float3 hexFill = lerp(float3(0.105, 0.022, 0.014), float3(0.31, 0.085, 0.018), breath);
    color = lerp(color, hexFill, Fill(outerD, aa) * hud * 0.94);
    color = lerp(color, float3(1.0, 0.65 + 0.12 * breath, 0.24),
        Stroke(outerD, 0.0042 + 0.0014 * breath, aa) * hud * (0.78 + 0.22 * breath));
    color = lerp(color, float3(0.95, 0.38, 0.09), Stroke(innerD, 0.0028, aa) * hud * (0.55 + 0.35 * breath));
    color = lerp(color, float3(0.075, 0.014, 0.008), Fill(innerD, aa) * hud * 0.52);

    float barD = SdBox(emblem - float2(0.0, 0.010), float2(0.0085, 0.025)) - 0.0018;
    float dotD = length(emblem - float2(0.0, -0.033)) - 0.0105;
    float ex = min(barD, dotD);
    float exGlow = exp(-max(ex, 0.0) / 0.012);
    color += float3(1.0, 0.46, 0.10) * exGlow * (0.28 + 0.22 * breath) * hud;
    color = lerp(color, float3(1.0, 0.93, 0.78), Fill(ex, aa) * hud * (0.90 + 0.10 * breath));

    // 徽标两旁的标尺刻度，像机体警戒 HUD 一样贴在屏幕上方。
    float ax = abs(s.x);
    float rail = Fill(SdBox(float2(ax - 0.585, s.y - cy), float2(0.100, 0.0026)), aa);
    float tickA = Fill(SdBox(float2(ax - 0.505, s.y - cy), float2(0.0030, 0.016)), aa);
    float tickB = Fill(SdBox(float2(ax - 0.470, s.y - cy), float2(0.0018, 0.009)), aa);
    float railMask = saturate(max(rail, max(tickA, tickB)));
    color = lerp(color, float3(1.0, 0.57, 0.17), railMask * hud * (0.45 + 0.35 * breath));
    float beadX = 0.49 + 0.09 * (0.5 - 0.5 * cos(progress * 6.2831853 * 3.0));
    float bead = exp(-pow((ax - beadX) / 0.006, 2.0)) * exp(-pow((s.y - cy) / 0.015, 2.0));
    color += float3(1.0, 0.51, 0.12) * bead * hud * 0.55;

    // WARNING 像素字：7 个字母的列宽是 41 格，N 在第五格重复一次，末尾为 G。
    float textHeight = 0.062;
    float2 tp = float2(s.x, s.y - 0.257) / textHeight;
    float2 g = float2(tp.x * 7.0 + 20.5, tp.y * 7.0 + 3.5);
    float textMask = 0.0;
    if (g.x >= 0.0 && g.x < 41.0 && g.y >= 0.0 && g.y < 7.0)
    {
        int ix = int(floor(g.x));
        int iy = int(floor(g.y));
        int charIndex = ix / 6;
        int colInChar = ix - charIndex * 6;
        if (charIndex < 7 && colInChar < 5)
        {
            int glyph = charIndex == 5 ? 3 : (charIndex == 6 ? 5 : charIndex);
            int mask = GlyphRow(glyph, iy);
            if (((mask >> (4 - colInChar)) & 1) != 0)
            {
                textMask = 1.0;
                float2 cell = frac(g);
                float edge = min(min(cell.x, 1.0 - cell.x), min(cell.y, 1.0 - cell.y));
                textMask = smoothstep(0.0, 0.10, edge);
            }
        }
    }
    float3 textColor = lerp(float3(0.96, 0.78, 0.57), float3(1.0, 0.60, 0.22), 0.35 + 0.25 * breath);
    color = lerp(color, textColor, textMask * hud * (0.86 + 0.14 * breath));

    float ruleD = SdBox(s - float2(0.0, 0.292), float2(0.32, 0.0022));
    float ruleTicks = Fill(SdBox(float2(ax - 0.34, s.y - 0.292), float2(0.008, 0.008)), aa);
    float ruleMask = saturate(max(Fill(ruleD, aa), ruleTicks));
    color = lerp(color, float3(1.0, 0.52, 0.14), ruleMask * hud * (0.42 + 0.26 * breath));

    float sweepY = 0.012 + 0.27 * frac(progress * 3.3);
    float sweepGlow = exp(-pow((s.y - sweepY) / 0.013, 2.0));
    float sweepMask = 1.0 - smoothstep(0.68, 0.76, abs(s.x));
    color += float3(0.55, 0.25, 0.06) * sweepGlow * sweepMask * hud * (0.09 + 0.05 * breath);
    return saturate(color);
}

// 4) 风车：八叶暗色金属风车从中心旋出铺满上屏，切入战斗后由中心扩开漩涡孔洞露出战斗场景。
float3 RenderPinwheel(float2 uv, float progress, float strength, float aspect, float topHeight)
{
    float cut = 0.82;
    float pre = saturate(progress / cut);
    float post = saturate((progress - cut) / (1.0 - cut));

    float3 worldColor = progress < cut
        ? SampleFrom(0.5 + (uv - 0.5) * (1.0 - 0.055 * EaseOutCubic(pre))).rgb
        : SampleCurrent(uv).rgb;

    float2 q = (uv - 0.5) * float2(aspect, 1.0);
    float r = length(q);
    float theta = atan2(q.y, q.x);

    // 旋转快速起势、到切入前自然收住；花瓣与切入后的漩涡孔洞共用同一套旋臂坐标。
    float spin = 6.2831853 * 1.75 * EaseOutCubic(progress);
    float sector = 8.0 * (theta - spin + 0.62 * r) / 6.2831853;
    float u = frac(sector);
    float bladeIndex = floor(sector);
    float parity = frac(bladeIndex * 0.5) * 2.0;
    float lobe = saturate(sin(3.14159265 * u));
    float ridge = pow(lobe, 1.35);
    float streak = pow(lobe, 6.0);

    float radius = 0.025 + 1.405 * EaseInOutCubic(pre);
    float outer = radius * (0.935 + 0.065 * lobe);
    float soft = 1.15 / max(topHeight, 1.0) + 0.003 * radius;

    float3 coolDark = float3(0.012, 0.024, 0.050);
    float3 coolLight = float3(0.115, 0.345, 0.46);
    float3 warmDark = float3(0.038, 0.018, 0.017);
    float3 warmLight = float3(0.74, 0.39, 0.13);
    float3 dark = lerp(coolDark, warmDark, parity);
    float3 light = lerp(coolLight, warmLight, parity);
    float3 blade = lerp(dark, light, 0.14 + 0.84 * ridge);
    blade = lerp(blade, light * 1.30 + float3(0.025, 0.022, 0.016), streak * 0.22);
    blade *= 0.78 + 0.26 * saturate(r / max(radius, 0.001));
    blade *= 0.82 + 0.18 * strength;

    float hubR = min(0.050, radius * 0.38);
    float hubAA = 1.15 / max(topHeight, 1.0);
    float hubMask = (1.0 - smoothstep(hubR - hubAA, hubR + hubAA, r)) * step(0.004, radius);
    blade = lerp(blade, float3(0.026, 0.038, 0.070), hubMask);
    float ringD = abs(r - hubR * 0.68);
    float ring = (1.0 - smoothstep(hubR * 0.09 - hubAA, hubR * 0.09 + hubAA, ringD)) * hubMask;
    blade = lerp(blade, float3(0.96, 0.70, 0.34), ring * 0.80);
    float core = (1.0 - smoothstep(hubR * 0.23 - hubAA, hubR * 0.23 + hubAA, r)) * hubMask;
    blade = lerp(blade, float3(1.0, 0.91, 0.72), core * 0.90);

    float disc = 1.0 - smoothstep(max(outer - soft, 0.0), max(outer + soft, 0.0001), r);
    float outerRim = 1.0 - smoothstep(0.0, 0.008 + 0.006 * radius, abs(r - outer));
    float3 rimTint = lerp(float3(0.38, 0.72, 0.88), float3(1.0, 0.64, 0.24), parity);
    blade = lerp(blade, rimTint, outerRim * 0.72 * step(0.015, radius));

    float3 color = lerp(worldColor, blade, disc);

    // 切入战斗后，从风车中心向外旋开孔洞：先看到中心战斗画面，再扩大到整屏。
    float holeRadius = 1.45 * EaseInOutCubic(post);
    float holeEdge = holeRadius * (0.91 + 0.09 * lobe);
    float reveal = (1.0 - smoothstep(max(holeEdge - soft, 0.0), max(holeEdge + soft, 0.0001), r))
        * step(0.0001, holeRadius);
    color = lerp(color, SampleCurrent(uv).rgb, reveal);

    float opening = step(0.0001, holeRadius) * (1.0 - smoothstep(0.0, 0.12, post));
    float holeRim = 1.0 - smoothstep(0.0, 0.008 + 0.012 * holeRadius, abs(r - holeEdge));
    color += lerp(float3(0.38, 0.72, 0.88), float3(1.0, 0.64, 0.24), parity)
        * holeRim * opening * 0.50 * strength;
    return saturate(color);
}

// 5) 超时空：世界被径向旋涡卷向中心，切屏后新场景从高扭转状态反向回正。
float3 RenderWarp(float2 uv, float progress, float strength, float aspect)
{
    float cut = 0.82;
    float2 centered = (uv - 0.5) * float2(aspect, 1.0);
    float r = length(centered);
    float angle = atan2(centered.y, centered.x);
    float3 color;
    if (progress < cut)
    {
        float t = saturate(progress / cut);
        float drive = pow(t, 1.85);
        float weight = 0.45 + 0.55 * strength;
        float twist = 2.55 * drive * weight / (0.28 + r * 0.85);
        float zoom = 1.0 + 0.82 * pow(t, 2.4) * (0.65 + 0.35 * strength);
        float2 q = Rotate2(centered, twist) / zoom;
        float2 suv = MirrorUv(float2(q.x / aspect, q.y) + 0.5);
        float3 base = SampleFrom(suv).rgb;
        float rays = pow(abs(sin(angle * 24.0 + r * 11.0 - t * 22.0)), 28.0);
        float rayFade = smoothstep(0.08, 0.72, t) * smoothstep(0.04, 0.30, r);
        float3 accent = lerp(float3(0.25, 0.65, 1.0), float3(0.88, 0.96, 1.0), t);
        base += accent * rays * rayFade * (0.20 + 0.25 * strength);
        base += float3(0.45, 0.80, 1.0) * exp(-r * r * 7.0) * pow(t, 4.0) * 0.55;
        color = base;
    }
    else
    {
        float u = saturate((progress - cut) / (1.0 - cut));
        float e = EaseOutCubic(u);
        float settle = 1.0 - e;
        float twist = 2.9 * settle * settle * (0.45 + 0.55 * strength) / (0.28 + r * 0.85);
        float zoom = 1.0 + 0.95 * settle * (0.65 + 0.35 * strength);
        float2 q = Rotate2(centered, twist) / zoom;
        float2 suv = MirrorUv(float2(q.x / aspect, q.y) + 0.5);
        float3 base = SampleCurrent(suv).rgb;
        float flash = exp(-u * 9.0) * (1.0 - u);
        float rays = pow(abs(sin(angle * 24.0 + r * 9.0 - u * 7.0)), 28.0)
            * (1.0 - u) * smoothstep(0.02, 0.25, r);
        base += float3(0.71, 0.90, 1.0) * (flash * 0.65 + rays * 0.22);
        color = base;
    }
    return saturate(color);
}

// 6) 墨染：带分形噪声的墨迹从四周漫入，吞没画面后从中心洇开露出新场景。
float3 RenderInk(float2 uv, float progress, float strength, float aspect)
{
    float cut = 0.82;
    float2 centered = (uv - 0.5) * float2(aspect, 1.0);
    float2 cuv = float2(uv.x * aspect, uv.y);
    float r = length(centered);
    float maxR = length(float2(aspect * 0.5, 0.5));
    float3 color;
    if (progress < cut)
    {
        float t = saturate(progress / cut);
        float n = Fbm(cuv * 5.2 + float2(sin(t * 3.1) * 0.40, cos(t * 2.7) * 0.40));
        float n2 = Fbm(cuv * 11.0 + float2(-t * 1.30, t * 0.80));
        float field = r + (n - 0.5) * 0.44 + (n2 - 0.5) * 0.10;
        float drive = pow(t, 1.55);
        float threshold = -0.34 + (maxR + 0.88) * drive;
        float inkMask = smoothstep(0.0, 0.035, t)
            * (1.0 - smoothstep(threshold - 0.030, threshold + 0.030, field));
        float3 ink = lerp(float3(0.006, 0.011, 0.024), float3(0.048, 0.060, 0.112), n * 0.8);
        ink += float3(0.08, 0.15, 0.19) * n2 * 0.15;
        color = lerp(SampleFrom(uv).rgb, ink, saturate(inkMask));
        float rim = 1.0 - smoothstep(0.0, 0.035, abs(field - threshold));
        color += float3(0.06, 0.19, 0.22) * rim * drive * (0.25 + 0.25 * strength);
    }
    else
    {
        float u = saturate((progress - cut) / (1.0 - cut));
        float e = EaseOutCubic(u);
        float n = Fbm(cuv * 5.0 + float2(1.7 + e * 0.40, 4.0 - e * 0.30));
        float n2 = Fbm(cuv * 10.5 + float2(-e * 0.90, 2.2 + e * 0.50));
        float field = r + (n - 0.5) * 0.44 + (n2 - 0.5) * 0.10;
        float hole = -0.36 + (maxR + 0.92) * e;
        float clear = smoothstep(0.0, 0.04, u)
            * (1.0 - smoothstep(hole - 0.035, hole + 0.035, field));
        float3 ink = lerp(float3(0.006, 0.011, 0.024), float3(0.048, 0.060, 0.112), n * 0.8);
        ink += float3(0.08, 0.15, 0.19) * n2 * 0.15;
        color = lerp(ink, SampleCurrent(uv).rgb, saturate(clear));
        float rim = 1.0 - smoothstep(0.0, 0.035, abs(field - hole));
        color += float3(0.09, 0.20, 0.24) * rim * (1.0 - u) * (0.25 + 0.25 * strength);
    }
    return saturate(color);
}

// 7) 像素崩解：画面先粗粒像素化，再按哈希错峰旋转缩小消失；新画面从中心像素块向外聚合复原。
float3 RenderPixelBreak(float2 uv, float progress, float strength, float aspect)
{
    float cut = 0.82;
    float rows = 12.0;
    float cols = max(8.0, round(rows * aspect));
    float2 cells = float2(cols, rows);
    float2 g = uv * cells;
    float2 id = floor(g);
    float2 local = frac(g) - 0.5;
    float2 center = (id + 0.5) / cells;
    float h = Hash21(id + float2(11.3, 27.9));
    float h2 = Hash21(id + float2(5.7, 3.1));
    float aa = 1.2 / rows;
    float3 color;
    if (progress < cut)
    {
        float t = saturate(progress / cut);
        float pixelMix = smoothstep(0.0, 0.30, t);
        float3 c = SampleFrom(lerp(uv, center, pixelMix)).rgb;
        float tt = saturate(t * (0.86 + 0.28 * strength));
        float delay = h * 0.42;
        float bt = saturate((tt - delay) / (1.0 - delay));
        float scale = 1.0 - bt * bt * bt;
        float rot = (h2 - 0.5) * 3.2 * bt * bt + (h - 0.5) * 0.5 * bt;
        float2 p = Rotate2(local, rot) / max(scale, 0.01);
        float extent = max(abs(p.x), abs(p.y));
        float mask = (1.0 - smoothstep(0.5 - aa, 0.5 + aa, extent)) * step(0.015, scale);
        float3 tint = lerp(float3(0.07, 0.12, 0.22), float3(0.30, 0.45, 0.65), h);
        c = lerp(c, c * 0.55 + tint * 0.30, smoothstep(0.0, 0.80, bt));
        color = lerp(float3(0.0, 0.0, 0.0), c, mask);
    }
    else
    {
        float u = saturate((progress - cut) / (1.0 - cut));
        float tt = saturate(u * (0.86 + 0.28 * strength));
        float e = EaseOutCubic(tt);
        float pixelMix = 1.0 - smoothstep(0.55, 1.0, u);
        float3 c = SampleCurrent(lerp(uv, center, pixelMix)).rgb;
        float dist = length((center - 0.5) * float2(aspect, 1.0))
            / length(float2(aspect * 0.5, 0.5));
        float delay = clamp(dist * 0.55 + h * 0.20, 0.0, 0.76);
        float bt = saturate((e - delay) / (1.0 - delay));
        float scale = EaseOutCubic(bt);
        float rot = (h2 - 0.5) * 3.4 * (1.0 - scale);
        float2 p = Rotate2(local, rot) / max(scale, 0.01);
        float extent = max(abs(p.x), abs(p.y));
        float mask = (1.0 - smoothstep(0.5 - aa, 0.5 + aa, extent)) * step(0.001, scale);
        c += float3(0.25, 0.45, 0.65) * ((1.0 - bt) * 0.35 * h) * (0.4 + 0.6 * strength);
        color = lerp(float3(0.0, 0.0, 0.0), c, mask);
    }
    return saturate(color);
}

// 8) 镜面碎裂：每格沿对角线拆成两片三角玻璃，带冷色高光旋转、外推并逐片消失；再反向拼回新场景。
float3 RenderMirrorBreak(float2 uv, float progress, float strength, float aspect)
{
    float cut = 0.82;
    float rows = 9.0;
    float cols = max(6.0, round(rows * aspect));
    float2 cells = float2(cols, rows);
    float2 g = uv * cells;
    float2 id = floor(g);
    float2 local = frac(g) - 0.5;
    float side = local.x + local.y >= 0.0 ? 1.0 : -1.0;
    float h = Hash21(id + float2(side * 17.3 + 2.1, side * 8.1 + 5.7));
    float h2 = Hash21(id + float2(side * 3.7 + 9.3, side * 22.4 + 1.2));
    float2 centroid = float2(side / 6.0, side / 6.0);
    float2 screenCenter = (id + 0.5) / cells - 0.5;
    float2 dir = screenCenter * float2(aspect, 1.0);
    dir = normalize(dir + float2(0.0001, 0.0001));
    dir = float2(dir.x / aspect, dir.y);
    float aa = 1.1 / rows;
    float3 color;
    if (progress < cut)
    {
        float t = saturate(progress / cut);
        float tt = saturate(t * (0.84 + 0.32 * strength));
        float delay = h * 0.22;
        float bt = saturate((tt - delay) / (1.0 - delay));
        float fall = bt * bt;
        float scale = 1.0 - fall;
        float rot = (h2 - 0.5) * 2.6 * fall;
        float2 push = dir * fall * (0.75 + 1.35 * h2);
        float2 p = local - push - centroid;
        float2 q = Rotate2(p, rot) / max(scale, 0.04) + centroid;
        float edge = side * (q.x + q.y);
        float extent = max(abs(q.x), abs(q.y));
        float wedge = smoothstep(-aa, aa, edge);
        float inside = 1.0 - smoothstep(0.5 - aa, 0.5 + aa, extent);
        float mask = wedge * inside * step(0.03, scale);
        float2 suv = (id + q) / cells;
        float3 c = SampleFrom(MirrorUv(suv)).rgb;
        float rim = (1.0 - smoothstep(0.0, 0.075, abs(edge))) * 0.65
            + (1.0 - smoothstep(0.0, 0.085, abs(extent - 0.5))) * 0.40;
        c += float3(0.35, 0.58, 0.78) * rim * fall * (0.40 + 0.30 * h);
        c += float3(0.16, 0.23, 0.32) * fall * 0.20;
        color = lerp(float3(0.0, 0.0, 0.0), c, mask);
    }
    else
    {
        float u = saturate((progress - cut) / (1.0 - cut));
        float tt = saturate(u * (0.86 + 0.28 * strength));
        float e = EaseOutCubic(tt);
        float settle = 1.0 - e;
        float scale = 0.22 + 0.78 * e;
        float rot = (h2 - 0.5) * 2.6 * settle;
        float2 push = dir * settle * settle * (1.05 + 1.25 * h2);
        float2 p = local - push - centroid;
        float2 q = Rotate2(p, rot) / scale + centroid;
        float edge = side * (q.x + q.y);
        float extent = max(abs(q.x), abs(q.y));
        float wedge = smoothstep(-aa, aa, edge);
        float inside = 1.0 - smoothstep(0.5 - aa, 0.5 + aa, extent);
        float mask = wedge * inside;
        float2 suv = (id + q) / cells;
        float3 c = SampleCurrent(MirrorUv(suv)).rgb;
        float rim = (1.0 - smoothstep(0.0, 0.075, abs(edge))) * 0.65
            + (1.0 - smoothstep(0.0, 0.085, abs(extent - 0.5))) * 0.40;
        c += float3(0.30, 0.52, 0.78) * rim * settle * (0.45 + 0.30 * h);
        c += float3(0.20, 0.38, 0.55) * settle * settle * 0.22;
        color = lerp(float3(0.0, 0.0, 0.0), c, mask);
    }
    return saturate(color);
}

// 9) 显像管：老电视关机，先纵向压成亮线，再横向收成光点；开机时反向从光点展开新画面。
float3 RenderCRT(float2 uv, float progress, float strength, float aspect)
{
    float cut = 0.82;
    float pre = saturate(progress / cut);
    float post = saturate((progress - cut) / (1.0 - cut));
    bool beforeCut = progress < cut;
    float z = beforeCut ? pre : 1.0 - post;
    float sy = 1.0 - 0.992 * pow(saturate(z / 0.62), 3.0);
    float ax = saturate((z - 0.30) / 0.70);
    float sx = 1.0 - 0.992 * pow(ax, 3.0);
    sy = max(sy, 0.008);
    sx = max(sx, 0.008);

    float2 centered = (uv - 0.5) * float2(aspect, 1.0);
    float2 q = float2(centered.x / sx, centered.y / sy);
    float2 suv = MirrorUv(float2(q.x / aspect, q.y) + 0.5);
    float4 sample = beforeCut ? SampleFrom(suv) : SampleCurrent(suv);
    float2 box = abs(float2(centered.x / (sx * aspect * 0.5), centered.y / (sy * 0.5)));
    float inside = (1.0 - smoothstep(1.0, 1.04, box.x))
        * (1.0 - smoothstep(1.0, 1.04, box.y));
    float crunch = smoothstep(0.12, 0.82, z);
    float boost = 1.0 + 1.15 * crunch * (0.55 + 0.45 * strength);
    float3 color = sample.rgb * inside * boost;
    float lineH = exp(-abs(centered.y) / (0.0016 + sy * 0.008))
        * exp(-pow(centered.x / (sx * aspect * 0.5 + 0.055), 2.0));
    color += float3(0.56, 0.82, 1.0) * lineH * crunch * (0.42 + 0.28 * strength);
    return saturate(color);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= transition.Width || id.y >= transition.Height)
    {
        return;
    }

    uint2 pos = id.xy;
    uint topHeight = transition.TopHeight;
    if (pos.y >= topHeight)
    {
        // 转场期间下屏保持纯黑，直到宿主结束转场或播放拆分下屏的逐卡入场动画。
        targetImage[pos] = float4(0.0, 0.0, 0.0, 1.0);
        return;
    }

    float2 uv = (float2(pos) + 0.5) / float2(float(transition.Width), float(topHeight));
    float aspect = max(transition.Aspect, 0.001);
    float progress = saturate(transition.Progress);
    float strength = saturate(transition.Amount);
    float topFloat = float(topHeight);
    uint mode = transition.Mode;
    float3 color;

    if (progress <= 0.0 || progress >= 1.0)
    {
        // 首尾两帧保持原画面；下屏仍然压黑，直到宿主正式结束转场。
        color = sourceImage[pos].rgb;
    }
    else if (mode == 1)
    {
        color = RenderCamera(uv, progress, strength, aspect);
    }
    else if (mode == 2)
    {
        color = RenderScanline(uv, progress, strength, aspect);
    }
    else if (mode == 3)
    {
        color = RenderWarning(uv, progress, strength, aspect, topFloat);
    }
    else if (mode == 4)
    {
        color = RenderPinwheel(uv, progress, strength, aspect, topFloat);
    }
    else if (mode == 5)
    {
        color = RenderWarp(uv, progress, strength, aspect);
    }
    else if (mode == 6)
    {
        color = RenderInk(uv, progress, strength, aspect);
    }
    else if (mode == 7)
    {
        color = RenderPixelBreak(uv, progress, strength, aspect);
    }
    else if (mode == 8)
    {
        color = RenderMirrorBreak(uv, progress, strength, aspect);
    }
    else
    {
        color = RenderCRT(uv, progress, strength, aspect);
    }

    targetImage[pos] = float4(color, 1.0);
}
