#include "Common.slang"
#include "CharacterArt.slang"

// A2:外部 3D 高清贴图表(binding 3)。
// 布局(uint 字数):[0] = 条目数 n;
//   随后 n 个条目,每个 HdEntryWords 字:
//     [0]=vramOfs(字节地址,与 battle_polys.txt 的 vramOfs 列一致)
//     [1]=origW  [2]=origH   (原版贴图尺寸,用于匹配)
//     [3]=pixelOffset        (像素区字偏移)
//     [4]=hdW    [5]=hdH     (外部高清贴图实际尺寸,可与 orig 不同)
//   像素区:每像素 1 字,打包 R | G<<8 | B<<16 | A<<24。
[[vk::binding(3, 0)]]
StructuredBuffer<uint> hdTextures;

//     [4]=hdW  [5]=hdH  [6]=format(0xFFFFFFFF=通配)  [7]=paletteBase(0xFFFFFFFF=通配)
static const uint HdEntryWords = 8;

static const uint PolygonWords = 55;
static const uint VertexWords = 5;
static const uint FirstVertexWord = 5;

static const uint EDGE_COLOR = 0x00;
static const uint ALPHA_TEST_REF = 0x10;
static const uint CLEAR_COLOR = 0x20;
static const uint CLEAR_DEPTH = 0x24;
static const uint CLRIMAGE_OFFSET = 0x26;
static const uint FOG_COLOR = 0x28;
static const uint FOG_OFFSET = 0x2C;
static const uint FOG_TABLE = 0x30;
static const uint TOON_TABLE = 0x50;

static const uint TextureMapping = 1u << 0;
static const uint HighlightShading = 1u << 1;
static const uint AlphaTest = 1u << 2;
static const uint AlphaBlending = 1u << 3;
static const uint AntiAliasing = 1u << 4;
static const uint EdgeMarking = 1u << 5;
static const uint FogAlphaOnly = 1u << 6;
static const uint FogEnable = 1u << 7;
static const uint RearPlaneBitmap = 1u << 14;
static const uint WBuffering = 1u << 1;

static const uint DepthEqual = 1u << 14;
static const uint UpdateTranslucentDepth = 1u << 11;
static const uint FogFlag = 1u << 15;
static const uint TranslucentFlag = 1u << 22;
static const uint EdgeFlags = 0xF;
static const uint CoverageShift = 8;
static const uint XMajorCoverage = 1u << 31;

static const uint FacingFlag = 1u << 4;
static const uint DotFlag = 1u << 5;
static const uint ShadowMaskFlag = 1u << 6;
static const uint ShadowFlag = 1u << 7;

static const uint RearColorSlot = 0x40000;
static const uint RearDepthSlot = 0x60000;

static const uint BatchSize = 64;

struct CachedSpan
{
    uint polygon;
    uint attributes;
    uint flags;
    int xstart;
    int xend;
    int wl;
    int wr;
    int zl;
    int zr;
    int colorL0;
    int colorL1;
    int colorL2;
    int colorR0;
    int colorR1;
    int colorR2;
    int texCoordL0;
    int texCoordL1;
    int texCoordR0;
    int texCoordR1;
    int leftLength;
    int rightLength;
    uint leftCoverage;
    uint rightCoverage;
    uint edgeFillFlags; // bit0: fillLeft, bit1: fillRight, bits 2..5: yEdge
};

// 只在 scale3D == 1 的原始 AA 覆盖前缀和里使用:此时 dispatch 的 x 恰好是组内 0..255。
groupshared uint drawsOpaque[256];
// 64 个多边形一批的扫描线 Span 缓存(约 6KB):同一 workgroup 内 256 个线程位于同一条扫描线 y,
// 64 线程并行完成 Y 剔除 + SetupSpan + Workgroup X 区间剔除,避免每像素重复计算 256 次 SetupSpan。
groupshared CachedSpan batchSpans[BatchSize];
groupshared uint batchActiveMask[2];

uint ControlByte(uint offset)
{
    return (frame[ControlRegistersStart + offset / 4] >> ((offset & 3) * 8)) & 0xFF;
}

uint ControlHalf(uint offset)
{
    return (frame[ControlRegistersStart + offset / 4] >> ((offset & 2) * 8)) & 0xFFFF;
}

uint ControlWord(uint offset)
{
    return frame[ControlRegistersStart + offset / 4];
}

uint DISP3DCNT()
{
    return frame[DISP3DCNTWord] & 0xFFFF;
}

bool UsesWBuffer()
{
    return ((frame[DISP3DCNTWord] >> 16) & WBuffering) != 0;
}

uint Expand(uint color5)
{
    return color5 == 0 ? 0 : color5 * 2 + 1;
}

uint ExpandColor(uint color)
{
    return Expand(color & 0x1F) | (Expand((color >> 5) & 0x1F) << 8) | (Expand((color >> 10) & 0x1F) << 16);
}

uint RearPlaneDepth(uint depth)
{
    return depth * 0x200 + ((depth + 1) / 0x8000) * 0x1FF;
}

uint ClearPolygonID()
{
    return ControlWord(CLEAR_COLOR) & 0x3F000000;
}

uint ClearDepth()
{
    return RearPlaneDepth(ControlHalf(CLEAR_DEPTH) & 0x7FFF);
}

struct Interpolator
{
    int x0;
    int xdiff;
    int x;
    int shift;
    bool linear;
    bool wbuffer;
    bool alongY;
    int xrecipZ;
    int w0n;
    int w0d;
    int w1d;
    uint yfactor;
    // 高精度(0..1)插值因子:仅供高清贴图采样(InterpolateHd),原版整数路径仍用 yfactor。
    float yfactorF;
};

Interpolator MakeInterpolator(int x0, int x1, int w0, int w1, bool wbuffer, bool alongY)
{
    Interpolator i;
    i.x0 = x0;
    i.xdiff = x1 - x0;
    i.x = 0;
    i.wbuffer = wbuffer;
    i.alongY = alongY;
    i.xrecipZ = i.xdiff != 0 ? (1 << 22) / i.xdiff : 0;
    int mask = alongY ? 0x7E : 0x7F;
    i.linear = w0 == w1 && (w0 & mask) == 0 && (w1 & mask) == 0;
    if (alongY)
    {
        i.w0n = w0 >> 1;
        i.w0d = (w0 + ((w0 & ~w1) & 1)) >> 1;
        i.w1d = w1 >> 1;
        i.shift = 9;
    }
    else
    {
        i.w0n = w0;
        i.w0d = w0;
        i.w1d = w1;
        i.shift = 8;
    }

    i.yfactor = 0;
    i.yfactorF = 0.0;
    return i;
}

void SetX(inout Interpolator i, int x)
{
    x -= i.x0;
    i.x = x;
    if (i.xdiff != 0 && (!i.linear || i.wbuffer))
    {
        // scale3D == 1 保持原版 32 位整数精确计算,基线逐位一致;
        // scale3D > 1 时原 32 位表达式在超宽/超高多边形会溢出,改用单精度浮点除法
        // (yfactor 仅需 0..512 整数精度,float 24-bit 尾数绰绰有余,且比 GPU 软件模拟 int64 除法快 20x+)。
        if (Scale3D() == 1u)
        {
            uint numerator = uint(x * i.w0n) << i.shift;
            uint denominator = uint(x * i.w0d) + uint((i.xdiff - x) * i.w1d);
            i.yfactor = denominator == 0u ? 0u : numerator / denominator;

            float fnum = float(x) * float(i.w0n) * float(1u << i.shift);
            float fden = float(x) * float(i.w0d) + float(i.xdiff - x) * float(i.w1d);
            i.yfactorF = fden == 0.0 ? 0.0 : clamp(fnum / fden, 0.0, 1.0);
        }
        else
        {
            float num = float(x) * float(i.w0n) * float(1u << i.shift);
            float den = float(x) * float(i.w0d) + float(i.xdiff - x) * float(i.w1d);
            i.yfactor = den == 0.0 ? 0u : uint(clamp(num / den, 0.0, float(1u << i.shift)));
            i.yfactorF = den == 0.0 ? 0.0 : clamp(num / den / float(1u << i.shift), 0.0, 1.0);
        }
    }
}

// ---------------------------------------------------------------------------------------------------
// 64-bit integer helpers.
//
// The interpolation maths below needs 64-bit intermediates because the products overflow 32 bits
// (e.g. displacement(<=1023) * factor(<=4096) * xrecipZ(<=2^22)). Vulkan only guarantees 32-bit integers,
// and plenty of Android GPUs (Adreno 6xx, older Mali) do not expose VkPhysicalDeviceFeatures::shaderInt64
// at all. Two SPIR-V variants are built from this one source:
//   * default            - uses real int64_t (fast path, desktop and modern mobile)
//   * MM3_NO_INT64=1     - emulates the exact same results with 32-bit limb arithmetic
// The emulation is bit-exact: no floats, no rounding.
// ---------------------------------------------------------------------------------------------------
#ifdef MM3_NO_INT64
// Pure 32-bit implementation. Vulkan only guarantees 32-bit integers and drivers such as Adreno 640 expose no
// shaderInt64 at all; using a 16-bit limb multiply blows the Adreno register allocator ("No spillable register?"),
// so instead every product is split by a shift that makes each partial product fit in 32 bits. The splits are
// exact (the high part is always a whole multiple of the same power of two that the shift divides by), so the
// results are bit-identical to the int64_t version - no floating point anywhere.

// (a * b) >> shift, arithmetic (floor) shift, for shift in {8, 9}. |a| <= 2^24 and b < 2^9 at every call site.
int MulShiftS(int a, int b, int shift)
{
    int aHi = a >> 9;          // a == aHi * 512 + aLo exactly, also for negative a
    int aLo = a & 0x1FF;
    int s = shift;
    return ((aHi * b) << (9 - s)) + ((aLo * b) >> s);
}

// (a * b * c) >> 22, exact, for a <= 1023 and b*c <= 2^22 (both hold for the interpolation call sites).
int Mul3Shift22(int a, int b, int c)
{
    int p = b * c;
    int pHi = p >> 11;
    int pLo = p & 0x7FF;
    int hiPart = a * pHi;
    int loPart = a * pLo;
    return (hiPart >> 11) + ((((hiPart & 0x7FF) << 11) + loPart) >= (1 << 22) ? 1 : 0);
}

// (a * b * c) >> 13, exact, same bounds as Mul3Shift22.
int Mul3Shift13(int a, int b, int c)
{
    int p = b * c;
    return (a * (p >> 13)) + ((a * (p & 0x1FFF)) >> 13);
}

int MulDiv(int a, int b, int c)
{
    // Bounded by the view size: |a| <= 6144, |b| <= 4096, so the product fits in 32 bits.
    return a * b / c;
}
#else
int MulShiftS(int a, int b, int shift)
{
    return int((int64_t(a) * int64_t(b)) >> shift);
}

// Same three names as the MM3_NO_INT64 branch, so the interpolation call sites below are shared by both
// variants and cannot drift apart again (the previous revision defined Mul3ShiftU here while the call sites
// still used Mul3Shift22/Mul3Shift13, which only compiled with -DMM3_NO_INT64).
int Mul3Shift22(int a, int b, int c)
{
    return int((int64_t(a) * b * c) >> 22);
}

int Mul3Shift13(int a, int b, int c)
{
    return int((int64_t(a) * b * c) >> 13);
}

int MulDiv(int a, int b, int c)
{
    return int(int64_t(a) * b / c);
}
#endif

int Interpolate(Interpolator i, int y0, int y1)
{
    if (i.xdiff == 0 || y0 == y1)
    {
        return y0;
    }

    if (!i.linear)
    {
        return y0 < y1
            ? y0 + int((uint(y1 - y0) * i.yfactor) >> i.shift)
            : y1 + int((uint(y0 - y1) * ((1u << i.shift) - i.yfactor)) >> i.shift);
    }

    return y0 < y1
        ? y0 + MulDiv(y1 - y0, i.x, i.xdiff)
        : y1 + MulDiv(y0 - y1, i.xdiff - i.x, i.xdiff);
}

/// 高精度(浮点插值因子)版本,仅供高清贴图采样:返回与原版相同的 12.4 定点纹理坐标(1/16 纹素),
/// 但不再把横跨整个多边形的透视插值因子截断到 8 位(1/256)。原版 8 位 yfactor 在 16:9 宽屏的
/// margin 多边形(±3W,跨度 3072px)上只产生 86 级 UV 台阶,每级约 1.5~1.8 个原版纹素;8x 高清下
/// 就是每 12px 跳变约 12 个高清纹素,造成地面高清贴图的竖向条带/扭曲发糊。VRAM 原图路径继续
/// 走 Interpolate(整数 yfactor),保持与 NDS 硬件/原版基线逐位一致。
int InterpolateHd(Interpolator i, int y0, int y1)
{
    if (i.xdiff == 0 || y0 == y1)
    {
        return y0;
    }

    if (!i.linear || i.wbuffer)
    {
        return int(round(float(y0) + float(y1 - y0) * i.yfactorF));
    }

    return Interpolate(i, y0, y1);
}

int InterpolateZ(Interpolator i, int z0, int z1)
{
    if (i.xdiff == 0 || z0 == z1)
    {
        return z0;
    }

    if (i.wbuffer)
    {
        return z0 < z1
            ? z0 + MulShiftS(z1 - z0, int(i.yfactor), i.shift)
            : z1 + MulShiftS(z0 - z1, int((1u << i.shift) - i.yfactor), i.shift);
    }

    int base = z0 < z1 ? z0 : z1;
    int displacement = z0 < z1 ? z1 - z0 : z0 - z1;
    int factor = z0 < z1 ? i.x : i.xdiff - i.x;
    if (i.alongY)
    {
        int shift = 0;
        while (displacement > 0x3FF)
        {
            displacement >>= 1;
            shift++;
        }

        return base + int(uint(Mul3Shift22(displacement, factor, i.xrecipZ)) << shift);
    }

    displacement >>= 9;
    return base + Mul3Shift13(displacement, factor, i.xrecipZ);
}

struct Slope
{
    int increment;
    bool negative;
    bool xMajor;
    Interpolator interp;
    int x0;
    int xmin;
    int xmax;
    int xlen;
    int ylen;
    int dx;
    int xcovIncrement;
};

Slope DummySlope(int x0, bool wbuffer)
{
    Slope s;
    s.increment = 0;
    s.negative = false;
    s.xMajor = false;
    s.interp = MakeInterpolator(0, 0, 0, 0, wbuffer, true);
    SetX(s.interp, 0);
    s.x0 = x0;
    s.xmin = x0;
    s.xmax = x0;
    s.xlen = 0;
    s.ylen = 0;
    s.dx = 0;
    s.xcovIncrement = 0;
    return s;
}

Slope MakeSlope(int x0, int x1, int y0, int y1, int w0, int w1, int y, bool wbuffer, bool isRight)
{
    Slope s;
    s.x0 = x0;
    if (x1 > x0)
    {
        s.xmin = x0;
        s.xmax = x1 - 1;
        s.negative = false;
    }
    else if (x1 < x0)
    {
        s.xmin = x1;
        s.xmax = x0 - 1;
        s.negative = true;
    }
    else
    {
        s.xmin = x0;
        s.xmax = x0;
        s.negative = false;
    }

    s.xlen = s.xmax + 1 - s.xmin;
    s.ylen = y1 - y0;
    if (s.ylen == 0)
    {
        s.increment = 0;
    }
    else if (s.ylen == s.xlen && s.xlen != 1)
    {
        s.increment = 0x40000;
    }
    else
    {
        int yrecip = (1 << 18) / s.ylen;
        s.increment = abs((x1 - x0) * yrecip);
    }

    s.xMajor = s.increment > 0x40000;
    if (isRight)
    {
        s.dx = s.xMajor ? (s.negative ? 0x20000 + 0x40000 : s.increment - 0x20000) : (s.increment != 0 && s.negative ? 0x40000 : 0);
    }
    else
    {
        s.dx = s.xMajor ? (s.negative ? (s.increment - 0x20000) + 0x40000 : 0x20000) : (s.increment != 0 && s.negative ? 0x40000 : 0);
    }

    s.dx += (y - y0) * s.increment;

    int offset = s.increment >= 0x40000 && (isRight != s.negative) ? 1 : 0;
    s.interp = MakeInterpolator(y0 - offset, y1 - offset, w0, w1, wbuffer, true);
    SetX(s.interp, y);
    s.xcovIncrement = s.xMajor ? (s.ylen << 10) / s.xlen : 0;
    return s;
}

int XValue(Slope s)
{
    int x = s.negative ? s.x0 - (s.dx >> 18) : s.x0 + (s.dx >> 18);
    return clamp(x, s.xmin, s.xmax);
}

void EdgeParameters(Slope s, bool isRight, bool swapped, out int length, out uint coverage)
{
    length = 1;
    if (s.xMajor)
    {
        if (!swapped || isRight)
        {
            length = isRight != s.negative ? (s.dx >> 18) - ((s.dx - s.increment) >> 18) : ((s.dx + s.increment) >> 18) - (s.dx >> 18);
        }

        int startX = s.dx >> 18;
        if (s.negative) startX = s.xlen - startX;
        if (isRight) startX = startX - length + 1;

        int startCoverage = (((startX << 10) + 0x1FF) * s.ylen) / s.xlen;
        coverage = XMajorCoverage | (uint(startCoverage & 0x3FF) << 12) | uint(s.xcovIncrement & 0x3FF);
        if (swapped) length = 1;
        return;
    }

    if (s.increment == 0)
    {
        coverage = swapped ? 0 : 31;
        return;
    }

    int value = ((s.dx >> 9) + (s.increment >> 10)) >> 4;
    if ((value >> 5) != (s.dx >> 18)) value = 31;
    value &= 0x1F;
    bool inverted = swapped ? isRight != s.negative : isRight == s.negative;
    coverage = uint(inverted ? 0x1F - value : value);
}

uint PolygonWord(uint polygon, uint word)
{
    bool useMarginList = parameters.margin > 0 || parameters.window != ScreenWindow;
    uint start = frame[useMarginList ? MarginPolygonsStartWord : PolygonsStartWord];
    return frame[start + polygon * PolygonWords + word];
}

// 顶点屏幕坐标已经是 3D 内部渲染网格坐标(C# 侧 OnScreen() 按 RenderScale3D 直接算出高分辨率值),
// 这里绝对不能再乘 scale3D,否则会双重放大。
int VertexX(uint polygon, uint vertex)
{
    return SignExtend(PolygonWord(polygon, FirstVertexWord + vertex * VertexWords) & 0xFFFF, 16);
}

int VertexY(uint polygon, uint vertex)
{
    return int(PolygonWord(polygon, FirstVertexWord + vertex * VertexWords) >> 16);
}

int VertexDepth(uint polygon, uint vertex)
{
    return int(PolygonWord(polygon, FirstVertexWord + vertex * VertexWords + 1));
}

int VertexW(uint polygon, uint vertex)
{
    return int(PolygonWord(polygon, FirstVertexWord + vertex * VertexWords + 2));
}

int VertexColor(uint polygon, uint vertex, uint channel)
{
    return int((PolygonWord(polygon, FirstVertexWord + vertex * VertexWords + 3) >> (channel * 10)) & 0x3FF);
}

int VertexTexCoord(uint polygon, uint vertex, uint axis)
{
    return SignExtend(PolygonWord(polygon, FirstVertexWord + vertex * VertexWords + 4) >> (axis * 16), 16);
}

struct Span
{
    int xstart;
    int xend;
    int wl;
    int wr;
    int zl;
    int zr;
    int colorL[3];
    int colorR[3];
    int texCoordL[2];
    int texCoordR[2];
    bool fillLeft;
    bool fillRight;
    int leftLength;
    int rightLength;
    uint leftCoverage;
    uint rightCoverage;
    uint yEdge;
};

uint NextVertex(uint vertex, uint count, bool forward)
{
    return forward ? (vertex + 1 == count ? 0 : vertex + 1) : (vertex == 0 ? count - 1 : vertex - 1);
}

Span SetupSpan(uint polygon, int y, uint polygonAlpha)
{
    uint flags = PolygonWord(polygon, 3);
    uint count = flags & 0xF;
    bool facing = (flags & FacingFlag) != 0;
    uint vtop = (flags >> 8) & 0xF;
    uint vbottom = (flags >> 12) & 0xF;
    // 包围盒高、顶点 Y 均已是高分辨率行号,不再乘 scale3D。
    int ytop = int(PolygonWord(polygon, 4) & 0xFFFF);
    int ybottom = int(PolygonWord(polygon, 4) >> 16);
    bool wbuffer = UsesWBuffer();

    uint curL = vtop, curR = vtop;
    uint nextL = NextVertex(vtop, count, facing);
    uint nextR = NextVertex(vtop, count, !facing);
    Slope left;
    Slope right;
    if (ybottom == ytop)
    {
        uint leftmost = 0, rightmost = 0;
        uint candidates[2] = { 1, count - 1 };
        for (uint c = 0; c < 2; c++)
        {
            uint i = candidates[c];
            if (VertexX(polygon, i) < VertexX(polygon, leftmost)) leftmost = i;
            if (VertexX(polygon, i) > VertexX(polygon, rightmost)) rightmost = i;
        }

        curL = leftmost;
        nextL = leftmost;
        curR = rightmost;
        nextR = rightmost;
        left = DummySlope(VertexX(polygon, curL), wbuffer);
        right = DummySlope(VertexX(polygon, curR), wbuffer);
    }
    else
    {
        while (y >= VertexY(polygon, nextL) && curL != vbottom)
        {
            curL = nextL;
            nextL = NextVertex(curL, count, facing);
        }

        while (y >= VertexY(polygon, nextR) && curR != vbottom)
        {
            curR = nextR;
            nextR = NextVertex(curR, count, !facing);
        }

        left = MakeSlope(VertexX(polygon, curL), VertexX(polygon, nextL), VertexY(polygon, curL), VertexY(polygon, nextL), VertexW(polygon, curL), VertexW(polygon, nextL), y, wbuffer, false);
        right = MakeSlope(VertexX(polygon, curR), VertexX(polygon, nextR), VertexY(polygon, curR), VertexY(polygon, nextR), VertexW(polygon, curR), VertexW(polygon, nextR), y, wbuffer, true);
    }

    Span span;
    span.xstart = XValue(left);
    span.xend = XValue(right);
    span.wl = Interpolate(left.interp, VertexW(polygon, curL), VertexW(polygon, nextL));
    span.wr = Interpolate(right.interp, VertexW(polygon, curR), VertexW(polygon, nextR));
    span.zl = InterpolateZ(left.interp, VertexDepth(polygon, curL), VertexDepth(polygon, nextL));
    span.zr = InterpolateZ(right.interp, VertexDepth(polygon, curR), VertexDepth(polygon, nextR));

    if (right.increment == 0 && (left.increment != 0 || span.xstart != span.xend) && span.xend != 0)
    {
        span.xend--;
    }

    uint dispcnt = DISP3DCNT();
    bool wireframe = polygonAlpha == 0;
    bool fillsAllEdges = (dispcnt & (AntiAliasing | EdgeMarking)) != 0 || (polygonAlpha < 31 && (dispcnt & AlphaBlending) != 0) || wireframe;
    bool isBottomLine = y == ybottom - 1;

    uint startCur, startNext, endCur, endNext;
    Interpolator startInterp;
    Interpolator endInterp;
    if (span.xstart > span.xend)
    {
        startCur = curR; startNext = nextR; endCur = curL; endNext = nextL;
        startInterp = right.interp;
        endInterp = left.interp;
        EdgeParameters(right, true, true, span.leftLength, span.leftCoverage);
        EdgeParameters(left, false, true, span.rightLength, span.rightCoverage);

        int temporary = span.xstart; span.xstart = span.xend; span.xend = temporary;
        temporary = span.wl; span.wl = span.wr; span.wr = temporary;
        temporary = span.zl; span.zl = span.zr; span.zr = temporary;

        bool nextXsDiffer = VertexX(polygon, startNext) != VertexX(polygon, endNext);
        span.fillLeft = fillsAllEdges || (right.negative || !right.xMajor) || (isBottomLine && right.xMajor && nextXsDiffer);
        span.fillRight = fillsAllEdges || (!left.negative && left.xMajor) || (!(left.negative && left.xMajor) && right.increment == 0)
            || (isBottomLine && left.xMajor && nextXsDiffer);
    }
    else
    {
        startCur = curL; startNext = nextL; endCur = curR; endNext = nextR;
        startInterp = left.interp;
        endInterp = right.interp;
        EdgeParameters(left, false, false, span.leftLength, span.leftCoverage);
        EdgeParameters(right, true, false, span.rightLength, span.rightCoverage);

        bool nextXsDiffer = VertexX(polygon, startNext) != VertexX(polygon, endNext);
        span.fillLeft = fillsAllEdges || (left.negative || !left.xMajor) || (isBottomLine && left.xMajor && nextXsDiffer)
            || (left.increment == right.increment && span.xstart + span.leftLength == span.xend + 1);
        span.fillRight = fillsAllEdges || (!right.negative && right.xMajor) || right.increment == 0 || (isBottomLine && right.xMajor && nextXsDiffer);
    }

    for (uint channel = 0; channel < 3; channel++)
    {
        span.colorL[channel] = Interpolate(startInterp, VertexColor(polygon, startCur, channel), VertexColor(polygon, startNext, channel));
        span.colorR[channel] = Interpolate(endInterp, VertexColor(polygon, endCur, channel), VertexColor(polygon, endNext, channel));
    }

    for (uint axis = 0; axis < 2; axis++)
    {
        span.texCoordL[axis] = Interpolate(startInterp, VertexTexCoord(polygon, startCur, axis), VertexTexCoord(polygon, startNext, axis));
        span.texCoordR[axis] = Interpolate(endInterp, VertexTexCoord(polygon, endCur, axis), VertexTexCoord(polygon, endNext, axis));
    }

    span.yEdge = y == ytop ? 0x4u : isBottomLine ? 0x8u : 0u;
    return span;
}

uint TextureByte(uint address)
{
    return VRAM8(0, Texture, address);
}

uint TextureHalf(uint address)
{
    return VRAM16(0, Texture, address);
}

uint TexturePaletteColor(uint address)
{
    return VRAM16(0, TexturePalette, address);
}

uint Mix(uint color0, uint color1, uint weight0, uint weight1, uint shift)
{
    uint red = ((color0 & 0x001F) * weight0 + (color1 & 0x001F) * weight1) >> shift;
    uint green = (((color0 & 0x03E0) * weight0 + (color1 & 0x03E0) * weight1) >> shift) & 0x03E0;
    uint blue = (((color0 & 0x7C00) * weight0 + (color1 & 0x7C00) * weight1) >> shift) & 0x7C00;
    return red | green | blue;
}

/// A2:按 (vramOfs 字节地址, origW, origH) 在外部高清贴图表中查找并采样。
/// <para>
/// <c>vramOfsByte</c> 是 <c>(TEXIMAGE_PARAM &amp; 0xFFFF) &lt;&lt; 3</c>,即字节地址 —— 与
/// <c>battle_polys.txt</c> 导出的 vramOfs 列同一单位。
/// 同时兼容按原始字段值(未 &lt;&lt;3)命名的贴图,避免单位歧义导致静默不命中。
/// </para>
/// <para>
/// <paramref name="s"/>/<paramref name="t"/> 是 wrap/clamp 之后的整纹素下标,<paramref name="sFrac"/>/
/// <paramref name="tFrac"/> 是原 12.4 定点中被截掉的 1/16 子纹素余量。两者合起来才是未截断的纹素坐标,
/// 因此 2x/4x 内部渲染时高清贴图能真正按子纹素采样,而不是每个 NDS 纹素吸附成一整块。
/// 采样走 2x2 双线性,输出 BGR555 + 5bit alpha。
/// </para>
bool HdTextureLookup(uint vramOfsByte, uint origWidth, uint origHeight, uint format, uint paletteBase, int s, int t, int sFrac, int tFrac, bool isFarBackground, out uint color, out uint alpha)
{
    color = 0;
    alpha = 31;
    uint count = hdTextures[0];
    // 高清贴图只允许远景背景多边形采样：非远景或未绑定 HD 表时直接短路，避免遍历 HD 条目。
    if (!isFarBackground || count == 0)
    {
        return false;
    }

    for (uint i = 0; i < count; i++)
    {
        uint entry = 1 + i * HdEntryWords;
        uint key = hdTextures[entry];
        uint entryFormat = hdTextures[entry + 6];
        uint entryPalette = hdTextures[entry + 7];
        if ((key != vramOfsByte && key != (vramOfsByte >> 3))
            || hdTextures[entry + 1] != origWidth
            || hdTextures[entry + 2] != origHeight
            || (entryFormat != 0xFFFFFFFFu && entryFormat != format)
            || (entryPalette != 0xFFFFFFFFu && entryPalette != paletteBase))
        {
            continue;
        }

        uint origW = hdTextures[entry + 1];
        uint origH = hdTextures[entry + 2];
        uint pixelOffset = hdTextures[entry + 3];
        uint hdW = hdTextures[entry + 4];
        uint hdH = hdTextures[entry + 5];
        if (origW == 0 || origH == 0 || hdW == 0 || hdH == 0)
        {
            return false;
        }

        // 未截断的纹素坐标(以原版纹素为单位,含 1/16 小数),再换算到高清纹素中心。
        float fx = (float(s) + float(sFrac) * (1.0 / 16.0)) * float(hdW) / float(origW) - 0.5;
        float fy = (float(t) + float(tFrac) * (1.0 / 16.0)) * float(hdH) / float(origH) - 0.5;
        float x0f = floor(fx);
        float y0f = floor(fy);
        float ax = fx - x0f;
        float ay = fy - y0f;
        int x0 = clamp(int(x0f), 0, int(hdW) - 1);
        int y0 = clamp(int(y0f), 0, int(hdH) - 1);
        int x1 = min(x0 + 1, int(hdW) - 1);
        int y1 = min(y0 + 1, int(hdH) - 1);

        uint p00 = hdTextures[pixelOffset + uint(y0) * hdW + uint(x0)];
        uint p10 = hdTextures[pixelOffset + uint(y0) * hdW + uint(x1)];
        uint p01 = hdTextures[pixelOffset + uint(y1) * hdW + uint(x0)];
        uint p11 = hdTextures[pixelOffset + uint(y1) * hdW + uint(x1)];

        float w00 = (1.0 - ax) * (1.0 - ay);
        float w10 = ax * (1.0 - ay);
        float w01 = (1.0 - ax) * ay;
        float w11 = ax * ay;

        float red = float(p00 & 0xFF) * w00 + float(p10 & 0xFF) * w10 + float(p01 & 0xFF) * w01 + float(p11 & 0xFF) * w11;
        float green = float((p00 >> 8) & 0xFF) * w00 + float((p10 >> 8) & 0xFF) * w10 + float((p01 >> 8) & 0xFF) * w01 + float((p11 >> 8) & 0xFF) * w11;
        float blue = float((p00 >> 16) & 0xFF) * w00 + float((p10 >> 16) & 0xFF) * w10 + float((p01 >> 16) & 0xFF) * w01 + float((p11 >> 16) & 0xFF) * w11;
        float alpha8 = float(p00 >> 24) * w00 + float(p10 >> 24) * w10 + float(p01 >> 24) * w01 + float(p11 >> 24) * w11;

        uint red5 = min(uint(red + 0.5), 0xFFu) >> 3;
        uint green5 = min(uint(green + 0.5), 0xFFu) >> 3;
        uint blue5 = min(uint(blue + 0.5), 0xFFu) >> 3;
        color = red5 | (green5 << 5) | (blue5 << 10);
        alpha = min(uint(alpha8 + 0.5), 0xFFu) >> 3;
        return true;
    }

    return false;
}

void TextureLookup(uint parameters, uint paletteBase, int s, int t, int sHd, int tHd, bool isFarBackground, out uint color, out uint alpha)
{
    uint address = (parameters & 0xFFFF) << 3;
    int width = 8 << ((parameters >> 20) & 7);
    int height = 8 << ((parameters >> 23) & 7);
    bool wrapS = (parameters & (1u << 16)) != 0;
    bool wrapT = (parameters & (1u << 17)) != 0;
    bool mirrorS = wrapS && (parameters & (1u << 18)) != 0;
    bool mirrorT = wrapT && (parameters & (1u << 19)) != 0;

    // A2:命中外部高清贴图则直接返回,未命中回落原 VRAM 路径。
    // 注意单位:TEXIMAGE_PARAM 的低 16 位是 8 字节为单位,<<3 后才是字节地址。
    // 高清路径使用高精度插值(InterpolateHd)得到的 12.4 定点坐标,按与 VRAM 路径完全相同的
    // wrap/mirror/clamp 规则取整纹素 + 1/16 子纹素余量。这样 16:9 margin 多边形不再因原版
    // 8 位 yfactor 的 1/256 量化而每 ~12px 跳一级 UV。
    {
        int sH = sHd >> 4;
        int tH = tHd >> 4;
        if (wrapS)
        {
            sH = (mirrorS && (sH & width) != 0) ? (width - 1) - (sH & (width - 1)) : sH & (width - 1);
        }
        else
        {
            sH = clamp(sH, 0, width - 1);
        }

        if (wrapT)
        {
            tH = (mirrorT && (tH & height) != 0) ? (height - 1) - (tH & (height - 1)) : tH & (height - 1);
        }
        else
        {
            tH = clamp(tH, 0, height - 1);
        }

        uint format = (parameters >> 26) & 7;
        if ((frame[CharacterTail()] & 64) != 0 && (format == 3 || format == 4))
        {
            uint stride = format == 3 ? uint(width)/2 : uint(width);
            uint refId = CharacterEntry(0,Texture,address + uint(tH)*stride);
            if (refId != 0)
            {
                uint h = refId >> 8;
                uint meta = characterAtlas[h+3];
                uint row = refId & 255;
                if ((meta & 256)==0 && (meta>>16)==stride &&
                    row<characterAtlas[h+2])
                {
                    if (uint(sH)>=characterAtlas[h+1]) { color=0; alpha=0; return; }
                    float2 f = float2(sHd & 15,tHd & 15)/16.0;
                    uint rgba = characterAtlas[CharacterSample(h,uint(sH),row,f)];
                    color = CharacterColor(rgba);
                    alpha = rgba >> 27;
                    return;
                }
            }
        }
        if (HdTextureLookup((parameters & 0xFFFF) << 3, uint(width), uint(height), format, paletteBase, sH, tH, sHd & 0xF, tHd & 0xF, isFarBackground, color, alpha))
        {
            return;
        }
    }

    // 保留 12.4 定点被截断的 1/16 余量:VRAM 路径仍用整纹素,高清路径用它做子纹素双线性。
    int sFrac = s & 0xF;
    int tFrac = t & 0xF;
    s >>= 4;
    t >>= 4;

    if (wrapS)
    {
        s = mirrorS && (s & width) != 0 ? (width - 1) - (s & (width - 1)) : s & (width - 1);
    }
    else
    {
        s = clamp(s, 0, width - 1);
    }

    if (wrapT)
    {
        t = mirrorT && (t & height) != 0 ? (height - 1) - (t & (height - 1)) : t & (height - 1);
    }
    else
    {
        t = clamp(t, 0, height - 1);
    }

    uint alpha0 = (parameters & (1u << 29)) != 0 ? 0 : 31;

    uint texel = uint(t * width + s);
    switch ((parameters >> 26) & 7)
    {
        case 1:
        {
            uint value = TextureByte(address + texel);
            color = TexturePaletteColor((paletteBase << 4) + ((value & 0x1F) << 1));
            alpha = ((value >> 3) & 0x1C) + (value >> 6);
            return;
        }
        case 2:
        {
            uint value = (TextureByte(address + (texel >> 2)) >> ((uint(s) & 3) << 1)) & 3;
            color = TexturePaletteColor((paletteBase << 3) + (value << 1));
            alpha = value == 0 ? alpha0 : 31;
            return;
        }
        case 3:
        {
            uint value = (TextureByte(address + (texel >> 1)) >> ((uint(s) & 1) * 4)) & 0xF;
            color = TexturePaletteColor((paletteBase << 4) + (value << 1));
            alpha = value == 0 ? alpha0 : 31;
            return;
        }
        case 4:
        {
            uint value = TextureByte(address + texel);
            color = TexturePaletteColor((paletteBase << 4) + (value << 1));
            alpha = value == 0 ? alpha0 : 31;
            return;
        }
        case 5:
        {
            address += (uint(t) & 0x3FC) * uint(width >> 2) + (uint(s) & 0x3FC) + (uint(t) & 3);
            address &= 0x7FFFF;
            uint slot1 = 0x20000 + ((address & 0x1FFFC) >> 1) + (address >= 0x40000 ? 0x10000 : 0);
            uint value = address >= 0x20000 && address < 0x40000 ? 0 : TextureByte(address) >> (2 * (uint(s) & 3));
            uint paletteInfo = TextureHalf(slot1);
            uint palette = (paletteBase << 4) + ((paletteInfo & 0x3FFF) << 2);
            uint mode = paletteInfo >> 14;
            alpha = 31;
            switch (value & 3)
            {
                case 0:
                    color = TexturePaletteColor(palette);
                    return;
                case 1:
                    color = TexturePaletteColor(palette + 2);
                    return;
                case 2:
                    color = mode == 1 ? Mix(TexturePaletteColor(palette), TexturePaletteColor(palette + 2), 1, 1, 1)
                        : mode == 3 ? Mix(TexturePaletteColor(palette), TexturePaletteColor(palette + 2), 5, 3, 3)
                        : TexturePaletteColor(palette + 4);
                    return;
                default:
                    if (mode == 2)
                    {
                        color = TexturePaletteColor(palette + 6);
                    }
                    else if (mode == 3)
                    {
                        color = Mix(TexturePaletteColor(palette), TexturePaletteColor(palette + 2), 3, 5, 3);
                    }
                    else
                    {
                        color = 0;
                        alpha = 0;
                    }

                    return;
            }
        }
        case 6:
        {
            uint value = TextureByte(address + texel);
            color = TexturePaletteColor((paletteBase << 4) + ((value & 7) << 1));
            alpha = value >> 3;
            return;
        }
        default:
        {
            color = TextureHalf(address + (texel << 1));
            alpha = (color & 0x8000) != 0 ? 31 : 0;
            return;
        }
    }
}

uint ToonColor(uint index)
{
    return ExpandColor(ControlHalf(TOON_TABLE + index * 2));
}

uint3 Unpack(uint color)
{
    return uint3(color & 0x3F, (color >> 8) & 0x3F, (color >> 16) & 0x3F);
}

uint Pack(uint3 color, uint alpha)
{
    return color.x | (color.y << 8) | (color.z << 16) | (alpha << 24);
}

bool IsFarBackgroundPolygon(uint polygon)
{
    uint flags = PolygonWord(polygon, 3);
    uint count = flags & 0xFu;
    if (count == 0u)
    {
        return false;
    }
    for (uint v = 0u; v < count; v++)
    {
        if (VertexDepth(polygon, v) < 16000000)
        {
            return false;
        }
    }
    return true;
}

uint PolygonPixel(uint polygon, uint3 vertexColor, int s, int t, int sHd, int tHd, bool farBackground)
{
    uint attributes = PolygonWord(polygon, 0);
    uint parameters = PolygonWord(polygon, 1);
    uint dispcnt = DISP3DCNT();
    uint mode = (attributes >> 4) & 3;
    uint polygonAlpha = (attributes >> 16) & 0x1F;
    if (polygonAlpha == 0)
    {
        polygonAlpha = 31;
    }

    bool isShaded = mode == 2;
    bool isHighlight = isShaded && (dispcnt & HighlightShading) != 0;
    uint3 shade = Unpack(ToonColor(vertexColor.x >> 1));
    if (isShaded && !isHighlight)
    {
        vertexColor = shade;
    }

    if ((dispcnt & TextureMapping) == 0 || ((parameters >> 26) & 7) == 0)
    {
        if (isHighlight)
        {
            return Pack(min(uint3(vertexColor.x, vertexColor.x, vertexColor.x) + shade, uint3(63, 63, 63)), polygonAlpha);
        }

        return Pack(vertexColor, polygonAlpha);
    }

    uint textureColor;
    uint textureAlpha;
    TextureLookup(parameters, PolygonWord(polygon, 2), s, t, sHd, tHd, farBackground, textureColor, textureAlpha);
    uint3 texture = Unpack(ExpandColor(textureColor));
    uint textureAlpha6 = Expand(textureAlpha);
    uint modulatedAlpha = (((textureAlpha6 + 1) * (Expand(polygonAlpha) + 1) - 1) / 64) >> 1;

    if (isHighlight)
    {
        return Pack(min((((texture + 1) * (shade + 1) - 1) >> 6) + shade, uint3(63, 63, 63)), modulatedAlpha);
    }

    if ((mode & 1) != 0)
    {
        uint3 color = textureAlpha == 0 ? vertexColor
            : textureAlpha == 31 ? texture
            : ((texture * textureAlpha6) + (vertexColor * (63 - textureAlpha6))) / 64;
        return Pack(color, polygonAlpha);
    }

    return Pack(((texture + 1) * (vertexColor + 1) - 1) >> 6, modulatedAlpha);
}

bool DepthTest(uint attributes, uint destinationDepth, int z)
{
    int destination = int(destinationDepth);
    return (attributes & DepthEqual) != 0 ? uint(destination - z + 0x200) <= 0x400 : z < destination;
}

struct Layers
{
    uint color[2];
    uint depth[2];
    uint attributes[2];
};

uint AlphaBlend(uint source, uint destination)
{
    uint sourceAlpha = source >> 24;
    uint destinationAlpha = destination >> 24;
    if ((DISP3DCNT() & AlphaBlending) == 0 || destinationAlpha == 0)
    {
        return source;
    }

    uint3 color = (Unpack(source) * (sourceAlpha + 1) + Unpack(destination) * (31 - sourceAlpha)) >> 5;
    return Pack(color, max(sourceAlpha, destinationAlpha));
}

void PlotTranslucent(inout Layers layers, uint layer, uint color, int z, bool updatesDepth, uint polygonAttributes, bool isShadow)
{
    uint destination = layers.attributes[layer];
    uint attributes = (polygonAttributes & 0xE0F0) | ((polygonAttributes >> 8) & 0xFF0000) | TranslucentFlag | (destination & 0xFF001F0F);
    if (isShadow && (destination & TranslucentFlag) == 0)
    {
        if ((destination & 0x3F000000) == (polygonAttributes & 0x3F000000))
        {
            return;
        }
    }
    else if ((destination & 0x007F0000) == (attributes & 0x007F0000))
    {
        return;
    }

    if ((destination & FogFlag) == 0)
    {
        attributes &= ~FogFlag;
    }

    layers.color[layer] = AlphaBlend(color, layers.color[layer]);
    if (updatesDepth)
    {
        layers.depth[layer] = uint(z);
    }

    layers.attributes[layer] = attributes;
}

void ClearLayers(inout Layers layers, uint x, uint y)
{
    uint dispcnt = DISP3DCNT();
    uint polygonID = ClearPolygonID();
    if ((dispcnt & RearPlaneBitmap) != 0)
    {
        uint offset = ControlHalf(CLRIMAGE_OFFSET);
        uint column = ((offset & 0xFF) + x) & 0xFF;
        uint row = (((offset >> 8) & 0xFF) + y) & 0xFF;
        uint colorValue = TextureHalf(RearColorSlot + (row << 9) + (column << 1));
        uint depthValue = TextureHalf(RearDepthSlot + (row << 9) + (column << 1));
        layers.color[0] = ExpandColor(colorValue) | ((colorValue & 0x8000) != 0 ? 31u << 24 : 0);
        layers.depth[0] = RearPlaneDepth(depthValue & 0x7FFF);
        layers.attributes[0] = polygonID | (depthValue & FogFlag);
    }
    else
    {
        uint clearColor = ControlWord(CLEAR_COLOR);
        layers.color[0] = ExpandColor(clearColor) | (((clearColor >> 16) & 0x1F) << 24);
        layers.depth[0] = ClearDepth();
        layers.attributes[0] = polygonID | (clearColor & FogFlag);
    }

    layers.color[1] = layers.color[0];
    layers.depth[1] = layers.depth[0];
    layers.attributes[1] = layers.attributes[0];
}

uint AlphaReference()
{
    return (DISP3DCNT() & AlphaTest) != 0 ? ControlByte(ALPHA_TEST_REF) & 0x1F : 0;
}

bool IsCovered(uint polygon, int y)
{
    // 包围盒已经是高分辨率行号(见 C# 侧 OnScreen / WritePolygons),不再乘 scale3D。
    int ytop = int(PolygonWord(polygon, 4) & 0xFFFF);
    int ybottom = int(PolygonWord(polygon, 4) >> 16);
    return y >= ytop && (y < ybottom || (y == ytop && ybottom == ytop));
}

[shader("compute")]
[numthreads(256, 1, 1)]
void Rasterize(uint3 id : SV_DispatchThreadID, uint3 gtid : SV_GroupThreadID, uint3 gid : SV_GroupID)
{
    // 运行期诊断(debugFlags bit4 = 16):整条 3D 光栅化直接返回，用来量它在帧时间里占多少。
    // 这个分支由 push constant 决定，全组一致，不会造成屏障分歧。
    if ((parameters.debugFlags & 16u) != 0)
    {
        return;
    }

    // 运行期诊断(debugFlags bit6 = 64):宽屏的两侧 Margin 窗口直接返回，只留主窗口。
    // 用来量"为了两侧扩展区多跑的两遍全屏光栅化"到底值多少帧时间。
    // window 是 push constant，全组一致，不会造成屏障分歧。
    if ((parameters.debugFlags & 64u) != 0 && parameters.window != ScreenWindow)
    {
        return;
    }

    // x / y 是 3D 内部渲染网格坐标(窗口内);nx / ny 是原版 256x192 网格坐标。
    int scale = int(Scale3D());
    uint tid = gtid.x;
    uint x = id.x;
    int y = int(id.y);
    int width3D = int(Width3D());

    // Workgroup 级可见列早退:左右窗口只覆盖边距列,其余列不可见。
    // 只有整个 256 线程组都不可见时才统一 return,跨界组用 activePixel 掩码屏蔽不可见列,
    // 确保组内所有线程始终一致到达 GroupMemoryBarrierWithGroupSync,杜绝 barrier 分歧死锁。
    int margin3D = int(parameters.margin) * scale;
    int wgXStart = int(gid.x) * 256;
    int wgXEnd = wgXStart + 255;
    int visXStart = wgXStart;
    int visXEnd = wgXEnd;
    bool activePixel = true;
    if (parameters.window == LeftWindow)
    {
        int leftMin = width3D - margin3D - 1;
        if (wgXEnd < leftMin)
        {
            return;
        }
        visXStart = max(wgXStart, leftMin);
        activePixel = int(x) >= leftMin;
    }
    else if (parameters.window == RightWindow)
    {
        if (wgXStart > margin3D)
        {
            return;
        }
        visXEnd = min(wgXEnd, margin3D);
        activePixel = int(x) <= margin3D;
    }

    int nx = int(x) / scale;
    int ny = y / scale;
    int origin = WindowOrigins[parameters.window];
    int origin3D = WindowOrigin3D(parameters.window);
    int windowEnd = origin3D + width3D;
    int px = origin3D + int(x);
    int wgPxMin = origin3D + visXStart;
    int wgPxMax = origin3D + visXEnd;

    Layers layers;
    // 后方平面位图是 256x256 的原版贴图,必须照旧用原版坐标索引。
    if (activePixel)
    {
        ClearLayers(layers, uint(origin + nx), uint(ny));
    }
    else
    {
        layers.color[0] = 0; layers.color[1] = 0;
        layers.depth[0] = 0; layers.depth[1] = 0;
        layers.attributes[0] = 0; layers.attributes[1] = 0;
    }

    bool isStenciled = false;
    uint dispcnt = DISP3DCNT();
    bool isAntiAliased = (dispcnt & AntiAliasing) != 0;
    bool needsAaSync = isAntiAliased && scale == 1;
    bool wbuffer = UsesWBuffer();
    uint alphaReference = AlphaReference();
    // 宽屏模式下(margin > 0),ScreenWindow 与 LeftWindow/RightWindow 统一光栅化同一份未在 x=0/256
    // 处裁切的 MarginPolygons,从根源消除主屏与两侧扩展区交界处的顶点色/深度插值色差与假描边。
    // 非宽屏(margin == 0)保持原版 MainPolygons,基线 100% 不变。
    bool useMarginList = parameters.margin > 0 || parameters.window != ScreenWindow;
    uint polygonCount = frame[useMarginList ? MarginPolygonCountWord : PolygonCountWord];
    // P1:多边形基址在当前窗口内是常量,先取一次,避免每个 (像素 x 多边形) 都重复读 frame。
    uint polygonsStart = frame[useMarginList ? MarginPolygonsStartWord : PolygonsStartWord];
    uint hdTexCount = hdTextures[0];

    for (uint batchBase = 0; batchBase < polygonCount; batchBase += BatchSize)
    {
        if (tid < 2u)
        {
            batchActiveMask[tid] = 0u;
        }
        GroupMemoryBarrierWithGroupSync();

        // Stage A:64 线程并行执行 Y 剔除 + SetupSpan + Workgroup X 区间相交剔除。
        // 同一 workgroup 的 256 个像素位于同一扫描线 y,每个多边形只需算 1 次 SetupSpan(而非 256 次)。
        if (tid < BatchSize)
        {
            uint polygon = batchBase + tid;
            if (polygon < polygonCount)
            {
                uint bounds = frame[polygonsStart + polygon * PolygonWords + 4];
                int ytop = int(bounds & 0xFFFF);
                int ybottom = int(bounds >> 16);
                if (y >= ytop && (y < ybottom || (y == ytop && ybottom == ytop)))
                {
                    uint flags = frame[polygonsStart + polygon * PolygonWords + 3];
                    int qMin = SignExtend((flags >> 16) & 0xFFu, 8);
                    int qMax = SignExtend((flags >> 24) & 0xFFu, 8);
                    int polyMinX = qMin * 32 - 1;
                    int polyMaxX = qMax * 32 + 32;
                    if ((qMin <= -128 || polyMinX <= wgPxMax) && (qMax >= 127 || polyMaxX >= wgPxMin))
                    {
                        uint attributes = frame[polygonsStart + polygon * PolygonWords + 0];
                        uint polygonAlpha = (attributes >> 16) & 0x1F;
                        Span s = SetupSpan(polygon, y, polygonAlpha);
                        int rightEnd = min(s.xend + 1, windowEnd);
                        if (s.xstart <= wgPxMax && rightEnd > wgPxMin)
                        {
                            CachedSpan cs;
                            cs.polygon = polygon;
                            cs.attributes = attributes;
                            cs.flags = flags;
                            cs.xstart = s.xstart;
                            cs.xend = s.xend;
                            cs.wl = s.wl;
                            cs.wr = s.wr;
                            cs.zl = s.zl;
                            cs.zr = s.zr;
                            cs.colorL0 = s.colorL[0];
                            cs.colorL1 = s.colorL[1];
                            cs.colorL2 = s.colorL[2];
                            cs.colorR0 = s.colorR[0];
                            cs.colorR1 = s.colorR[1];
                            cs.colorR2 = s.colorR[2];
                            cs.texCoordL0 = s.texCoordL[0];
                            cs.texCoordL1 = s.texCoordL[1];
                            cs.texCoordR0 = s.texCoordR[0];
                            cs.texCoordR1 = s.texCoordR[1];
                            cs.leftLength = s.leftLength;
                            cs.rightLength = s.rightLength;
                            cs.leftCoverage = s.leftCoverage;
                            cs.rightCoverage = s.rightCoverage;
                            cs.edgeFillFlags = (s.fillLeft ? 1u : 0u) | (s.fillRight ? 2u : 0u) | (s.yEdge << 2) | ((hdTexCount != 0u && IsFarBackgroundPolygon(polygon)) ? 64u : 0u);
                            batchSpans[tid] = cs;
                            InterlockedOr(batchActiveMask[tid >> 5], 1u << (tid & 31u));
                        }
                    }
                }
            }
        }
        GroupMemoryBarrierWithGroupSync();

        // Stage B:256 像素线程按严格递增顺序消费命中的多边形(保证画家/半透明/阴影顺序 100% 一致)。
        for (uint maskWord = 0u; maskWord < 2u; maskWord++)
        {
            uint m = batchActiveMask[maskWord];
            while (m != 0u)
            {
                uint bit = firstbitlow(m);
                m &= m - 1u;
                uint slot = (maskWord << 5) | bit;
                CachedSpan cs = batchSpans[slot];

                uint polygon = cs.polygon;
                uint attributes = cs.attributes;
                uint flags = cs.flags;
                bool isDot = (flags & DotFlag) != 0;
                bool isShadowMask = (flags & ShadowMaskFlag) != 0;
                bool isShadow = (flags & ShadowFlag) != 0;
                uint polygonAlpha = (attributes >> 16) & 0x1F;
                bool wireframe = polygonAlpha == 0;
                uint polygonAttributes = attributes & 0x3F008000;

                int start = cs.xstart;
                int leftEnd = min(min(cs.xstart + cs.leftLength, cs.xend + 1), windowEnd);
                int afterLeft = max(start, leftEnd);
                int innerEnd = min(min(cs.xend - cs.rightLength + 1, cs.xend + 1), windowEnd);
                int afterInner = max(afterLeft, innerEnd);
                int rightEnd = min(cs.xend + 1, windowEnd);

                uint yEdge = (cs.edgeFillFlags >> 2) & 0xFu;
                bool farBackground = (cs.edgeFillFlags & 64u) != 0u;
                uint edge = 0;
                bool isInSpan = false;
                if (activePixel)
                {
                    if (px >= start && px < leftEnd)
                    {
                        isInSpan = (cs.edgeFillFlags & 1u) != 0;
                        edge = yEdge | 1;
                    }
                    else if (px >= afterLeft && px < innerEnd)
                    {
                        isInSpan = !(wireframe && yEdge == 0);
                        edge = yEdge;
                    }
                    else if (px >= afterInner && px < rightEnd)
                    {
                        isInSpan = (cs.edgeFillFlags & 2u) != 0;
                        edge = yEdge | 2;
                    }
                }

                // 非 scale==1 AA 路径:不在多边形跨度内的像素直接跳过,省去全部插值、除法与纹理开销。
                if (!isInSpan && !needsAaSync)
                {
                    continue;
                }

                Interpolator across;
                int z = 0;
                if (isInSpan)
                {
                    across = MakeInterpolator(cs.xstart, cs.xend + 1, cs.wl, cs.wr, wbuffer, false);
                    SetX(across, px);
                    z = isDot ? VertexDepth(polygon, 0) : InterpolateZ(across, cs.zl, cs.zr);
                }

                if (isShadowMask)
                {
                    uint maskAlpha = wireframe ? 31 : polygonAlpha;
                    if (isInSpan && maskAlpha > alphaReference)
                    {
                        bool passes = DepthTest(attributes, layers.depth[0], z)
                            || ((layers.attributes[0] & EdgeFlags) != 0 && DepthTest(attributes, layers.depth[1], z));
                        if (passes)
                        {
                            isStenciled = true;
                        }
                    }

                    if (needsAaSync)
                    {
                        GroupMemoryBarrierWithGroupSync();
                        GroupMemoryBarrierWithGroupSync();
                    }

                    continue;
                }

                uint layer = 0;
                bool draws = isInSpan;
                if (draws && isShadow && isStenciled)
                {
                    isStenciled = false;
                    draws = false;
                }

                if (draws && !DepthTest(attributes, layers.depth[0], z))
                {
                    draws = (layers.attributes[0] & EdgeFlags) != 0 && DepthTest(attributes, layers.depth[1], z);
                    layer = 1;
                }

                uint color = 0;
                uint alpha = 0;
                if (draws)
                {
                    uint3 vertexColor;
                    int s;
                    int t;
                    int sHd;
                    int tHd;
                    if (isDot)
                    {
                        vertexColor = uint3(VertexColor(polygon, 0, 0), VertexColor(polygon, 0, 1), VertexColor(polygon, 0, 2)) >> 3;
                        s = VertexTexCoord(polygon, 0, 0);
                        t = VertexTexCoord(polygon, 0, 1);
                        sHd = s;
                        tHd = t;
                    }
                    else
                    {
                        vertexColor = uint3(
                            uint(Interpolate(across, cs.colorL0, cs.colorR0)) >> 3,
                            uint(Interpolate(across, cs.colorL1, cs.colorR1)) >> 3,
                            uint(Interpolate(across, cs.colorL2, cs.colorR2)) >> 3);
                        s = SignExtend(uint(Interpolate(across, cs.texCoordL0, cs.texCoordR0)), 16);
                        t = SignExtend(uint(Interpolate(across, cs.texCoordL1, cs.texCoordR1)), 16);
                        // 高清贴图采样用高精度 UV(只在已绑定高清贴图时计算):原版 8 位 yfactor 在
                        // 16:9 margin 多边形上每 ~12px 才跳一级 UV,8x 高清下会变成条带/扭曲。
                        sHd = s;
                        tHd = t;
                        if (farBackground || (frame[CharacterTail()] & 64) != 0)
                        {
                            sHd = SignExtend(uint(InterpolateHd(across, cs.texCoordL0, cs.texCoordR0)), 16);
                            tHd = SignExtend(uint(InterpolateHd(across, cs.texCoordL1, cs.texCoordR1)), 16);
                        }
                    }

                    color = PolygonPixel(polygon, vertexColor, s, t, sHd, tHd, farBackground);
                    alpha = color >> 24;
                    draws = alpha > alphaReference;
                }

                bool drawsOpaqueEdge = draws && alpha == 31 && (edge & 3) != 0;
                uint coverage = 0;
                if (isAntiAliased)
                {
                    if (scale == 1)
                    {
                        drawsOpaque[x] = drawsOpaqueEdge ? 1u : 0u;
                        GroupMemoryBarrierWithGroupSync();
                        uint edgeCoverage = (edge & 1) != 0 ? cs.leftCoverage : cs.rightCoverage;
                        if (drawsOpaqueEdge && (edgeCoverage & XMajorCoverage) != 0)
                        {
                            uint first = uint(((edge & 1) != 0 ? max(start, origin3D) : afterInner) - origin3D);
                            uint drawnBefore = 0;
                            for (uint before = first; before < x; before++)
                            {
                                drawnBefore += drawsOpaque[before];
                            }

                            uint startCoverage = (edgeCoverage >> 12) & 0x3FF;
                            uint xcov = (startCoverage == 0x3FF ? 0 : startCoverage) + drawnBefore * (edgeCoverage & 0x3FF);
                            coverage = (edge & 1) != 0 ? min(xcov >> 5, 31u) : uint(max(0x1F - int(xcov >> 5), 0));
                        }
                        else if (drawsOpaqueEdge)
                        {
                            coverage = edgeCoverage;
                        }

                        GroupMemoryBarrierWithGroupSync();
                    }
                    else
                    {
                        // IR:每个 3D 采样点远小于原版像素,原版基于 X 主边的 O(W^2) 前缀和已经没有意义,
                        // 直接当作整像素覆盖,避免 4x 下约 64 倍的光栅化开销。
                        coverage = drawsOpaqueEdge ? 0x1Fu : 0u;
                    }
                }

                if (!draws)
                {
                    continue;
                }

                if (alpha == 31)
                {
                    uint written = polygonAttributes | edge;
                    if (isAntiAliased && (edge & 3) != 0)
                    {
                        written |= coverage << CoverageShift;
                    }
                    else if (isAntiAliased && edge != 0)
                    {
                        written |= 0x1Fu << CoverageShift;
                    }

                    if (isAntiAliased && edge != 0 && layer == 0)
                    {
                        layers.color[1] = layers.color[0];
                        layers.depth[1] = layers.depth[0];
                        layers.attributes[1] = layers.attributes[0];
                    }

                    layers.depth[layer] = uint(z);
                    layers.color[layer] = color;
                    layers.attributes[layer] = written;
                }
                else
                {
                    bool updatesDepth = (attributes & UpdateTranslucentDepth) != 0;
                    uint destination = layers.attributes[layer];
                    PlotTranslucent(layers, layer, color, z, updatesDepth, polygonAttributes, isShadow);
                    if ((destination & EdgeFlags) != 0 && layer == 0)
                    {
                        PlotTranslucent(layers, 1, color, z, updatesDepth, polygonAttributes, isShadow);
                    }
                }
            }
        }

        // 必须等全组 256 线程全部读完本批 batchActiveMask / batchSpans,下一轮 tid<2 才能清零重写,
        // 否则空闲 warp 抢先进入下一轮清零 batchActiveMask,导致慢 warp 漏画多边形(出现 32px 水平黑块)。
        GroupMemoryBarrierWithGroupSync();
    }

    if (activePixel)
    {
        uint pixel = parameters.window * WindowSize3D() + uint(y) * Width3D() + x;
        for (uint layer = 0; layer < 2; layer++)
        {
            rendering[ColorLayers() + layer * BufferSize3D() + pixel] = layers.color[layer];
            rendering[DepthLayers() + layer * BufferSize3D() + pixel] = layers.depth[layer];
            rendering[AttributeLayers() + layer * BufferSize3D() + pixel] = layers.attributes[layer];
        }
    }
}

uint TopAttributes(int x, int y)
{
    if (y < 0 || y >= int(Lines3D()))
    {
        return ClearPolygonID();
    }

    uint win = parameters.window;
    int w = int(Width3D());
    if (x < 0)
    {
        if (parameters.margin > 0 && win == ScreenWindow) { win = LeftWindow; x += w; }
        else if (parameters.margin > 0 && win == RightWindow) { win = ScreenWindow; x += w; }
        else return ClearPolygonID();
    }
    else if (x >= w)
    {
        if (parameters.margin > 0 && win == ScreenWindow) { win = RightWindow; x -= w; }
        else if (parameters.margin > 0 && win == LeftWindow) { win = ScreenWindow; x -= w; }
        else return ClearPolygonID();
    }

    return rendering[win * WindowSize3D() + AttributeLayers() + uint(y) * Width3D() + uint(x)];
}

uint TopDepth(int x, int y)
{
    if (y < 0 || y >= int(Lines3D()))
    {
        return ClearDepth();
    }

    uint win = parameters.window;
    int w = int(Width3D());
    if (x < 0)
    {
        if (parameters.margin > 0 && win == ScreenWindow) { win = LeftWindow; x += w; }
        else if (parameters.margin > 0 && win == RightWindow) { win = ScreenWindow; x += w; }
        else return ClearDepth();
    }
    else if (x >= w)
    {
        if (parameters.margin > 0 && win == ScreenWindow) { win = RightWindow; x -= w; }
        else if (parameters.margin > 0 && win == LeftWindow) { win = ScreenWindow; x -= w; }
        else return ClearDepth();
    }

    return rendering[win * WindowSize3D() + DepthLayers() + uint(y) * Width3D() + uint(x)];
}

uint FogDensity(uint depth)
{
    uint offset = (ControlHalf(FOG_OFFSET) & 0x7FFF) * 0x200;
    uint shift = (DISP3DCNT() >> 8) & 0xF;
    uint index = 0;
    uint fraction = 0;
    if (depth >= offset)
    {
        uint scaled = ((depth - offset) >> 2) << shift;
        index = scaled >> 17;
        fraction = index >= 32 ? 0 : scaled & 0x1FFFF;
        index = min(index, 32u);
    }

    uint lower = ControlByte(FOG_TABLE + (index == 0 ? 0 : index - 1)) & 0x7F;
    uint upper = ControlByte(FOG_TABLE + min(index, 31u)) & 0x7F;
    uint density = (lower * (0x20000 - fraction) + upper * fraction) >> 17;
    return density >= 127 ? 128 : density;
}

uint Fog(uint color, uint depth)
{
    uint fogColor = ControlWord(FOG_COLOR);
    uint shift = (DISP3DCNT() >> 8) & 0xF;
    uint firstBoundary = (ControlHalf(FOG_OFFSET) & 0x7FFF) * 0x200 + (0x80000u >> shift);
    uint fogAlpha = depth < firstBoundary ? 31 : (fogColor >> 16) & 0x1F;
    uint density = FogDensity(depth);
    uint3 rgb = Unpack(color);
    if ((DISP3DCNT() & FogAlphaOnly) == 0)
    {
        rgb = (Unpack(ExpandColor(fogColor)) * density + rgb * (128 - density)) >> 7;
    }

    uint alpha = (fogAlpha * density + ((color >> 24) & 0x1F) * (128 - density)) >> 7;
    return Pack(rgb, alpha);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void FinishRendering(uint3 id : SV_DispatchThreadID)
{
    // 运行期诊断(debugFlags bit5 = 32):整条 3D 后处理直接返回。
    if ((parameters.debugFlags & 32u) != 0)
    {
        return;
    }

    if (id.x >= Width3D() || id.y >= Lines3D())
    {
        return;
    }

    // 与 Rasterize 同源的可见列早退:左右窗口只处理边距列。这里没有邻域读取需求,
    // 因而不留那 1 像素余量(边界列交给相邻窗口自己的 finished 像素)。
    int margin3D = int(parameters.margin) * int(Scale3D());
    if (parameters.window == LeftWindow && int(id.x) < int(Width3D()) - margin3D)
    {
        return;
    }

    if (parameters.window == RightWindow && int(id.x) >= margin3D)
    {
        return;
    }

    int x = int(id.x);
    int y = int(id.y);
    uint pixel = parameters.window * WindowSize3D() + id.y * Width3D() + id.x;
    uint dispcnt = DISP3DCNT();
    uint top = rendering[ColorLayers() + pixel];
    uint bottom = rendering[ColorLayers() + BufferSize3D() + pixel];
    uint attributes = rendering[AttributeLayers() + pixel];

    if ((dispcnt & EdgeMarking) != 0 && (attributes & EdgeFlags) != 0)
    {
        uint polygonID = attributes >> 24;
        uint depth = rendering[DepthLayers() + pixel];
        int2 neighbors[4] = { int2(x - 1, y), int2(x + 1, y), int2(x, y - 1), int2(x, y + 1) };
        bool isEdge = false;
        for (uint n = 0; n < 4; n++)
        {
            isEdge = isEdge || (polygonID != (TopAttributes(neighbors[n].x, neighbors[n].y) >> 24) && depth < TopDepth(neighbors[n].x, neighbors[n].y));
        }

        if (isEdge)
        {
            top = (ExpandColor(ControlHalf(EDGE_COLOR + (polygonID >> 3) * 2)) & 0x3F3F3F) | (top & 0xFF000000);
            attributes = (attributes & 0xFFFFE0FF) | 0x00001000;
        }
    }

    if ((dispcnt & FogEnable) != 0)
    {
        if ((attributes & FogFlag) != 0)
        {
            top = Fog(top, rendering[DepthLayers() + pixel]);
        }

        if ((attributes & EdgeFlags) != 0 && (rendering[AttributeLayers() + BufferSize3D() + pixel] & FogFlag) != 0)
        {
            bottom = Fog(bottom, rendering[DepthLayers() + BufferSize3D() + pixel]);
        }
    }

    if ((dispcnt & AntiAliasing) != 0 && (attributes & EdgeFlags) != 0)
    {
        uint coverage = (attributes >> CoverageShift) & 0x1F;
        if (coverage == 0)
        {
            top = bottom;
        }
        else if (coverage != 0x1F)
        {
            coverage++;
            uint bottomAlpha = (bottom >> 24) & 0x1F;
            uint3 rgb = Unpack(top);
            if (bottomAlpha > 0)
            {
                rgb = (rgb * coverage + Unpack(bottom) * (32 - coverage)) >> 5;
            }

            uint alpha = (((top >> 24) & 0x1F) * coverage + bottomAlpha * (32 - coverage)) >> 5;
            top = Pack(rgb, alpha);
        }
    }

    rendering[Output3D() + pixel] = top;
}
