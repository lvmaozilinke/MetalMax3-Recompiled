// 战斗进入转场：只作用于上屏，下屏及其他像素直接复制。
// 模式：1=弹簧臂镜头推进，2=扫描线黑帘，3=EVA 风格警告 HUD，4=风车旋转揭示。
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
    float yaw = 0.43 * k;
    float pitch = -0.15 * k;
    float roll = 0.15 * k;
    float zoom = 1.0 + 2.45 * k * k;
    float2 shift = float2(0.115 * k, -0.050 * k * k);
    float w = 1.0 + yaw * centered.x * 1.40 + pitch * centered.y * 1.70;
    w = max(w, 0.36);
    float2 q = centered / w;
    q *= zoom;
    q = Rotate2(q, roll);
    q += shift;
    float2 sampleUv = float2(q.x / aspect, q.y) + 0.5;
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
        float2 radial = centered * (0.022 * abs(k));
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
    color.rgb *= 1.0 - 0.27 * abs(k) * vignette;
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
        float e = EaseOutCubic(t);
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
    float3 baseColor;
    float alert;
    float hudAlpha;
    if (progress < cut)
    {
        baseColor = SampleFrom(uv).rgb;
        alert = smoothstep(0.0, 0.16, pre);
        hudAlpha = smoothstep(0.0, 0.07, pre);
    }
    else
    {
        baseColor = SampleCurrent(uv).rgb;
        alert = 1.0 - smoothstep(0.0, 0.56, post);
        hudAlpha = 1.0 - smoothstep(0.46, 1.0, post);
    }

    float breath = 0.5 - 0.5 * cos(progress * 6.2831853 * 3.0);
    float hud = saturate(hudAlpha * (0.72 + 0.28 * strength));
    float alertTint = alert * strength;

    float lum = dot(baseColor, float3(0.299, 0.587, 0.114));
    float3 graded = lerp(baseColor, float3(lum) * float3(1.12, 0.76, 0.56) + float3(0.035, 0.012, 0.006),
        alertTint * 0.26);
    float2 screenCentered = (uv - 0.5) * float2(aspect, 1.0);
    float vignette = smoothstep(0.22, 0.95, length(screenCentered) * 1.1);
    graded *= 1.0 - 0.30 * alertTint * vignette;
    float scan = 0.5 + 0.5 * cos(uv.y * topHeight * 3.14159265);
    graded *= 1.0 - 0.055 * alertTint * scan;
    float3 color = graded;

    float2 s = float2((uv.x - 0.5) * aspect, uv.y);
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
    float sweepGlow = exp(-pow((uv.y - sweepY) / 0.013, 2.0));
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
        // 下屏不经过任何转场采样，逐像素复制原始画面。
        float4 untouched = sourceImage[pos];
        targetImage[pos] = float4(untouched.rgb, 1.0);
        return;
    }

    float2 uv = (float2(pos) + 0.5) / float2(float(transition.Width), float(topHeight));
    float aspect = max(transition.Aspect, 0.001);
    float progress = saturate(transition.Progress);
    float strength = saturate(transition.Amount);
    float topFloat = float(topHeight);
    uint mode = transition.Mode;
    float3 color;

    if (mode == 1)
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
    else
    {
        color = RenderPinwheel(uv, progress, strength, aspect, topFloat);
    }

    targetImage[pos] = float4(color, 1.0);
}
