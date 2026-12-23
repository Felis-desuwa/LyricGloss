using LyricGloss.Core.Rendering;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 副歌红光的像素活（<see cref="TextGlowMath"/>）。
///
/// 这一批钉的东西错了都不报错，只会让光「看着不对」：模糊的方差偏了，光就比设计稿宽一圈或窄一圈；
/// 尾巴截早了，光的外沿是一道看得见的硬边；多层合成溢出，贴字那圈发白；
/// DPI 拿到 NaN 时算出一张空图，副歌照样唱、光就是不亮。
/// </summary>
public class TextGlowMathTests
{
    /// <summary>一张 w×h 的 Pbgra32，(x0,y0)–(x1,y1) 这块填满白字（alpha 255），其余透明。</summary>
    private static byte[] Block(int width, int height, int x0, int y0, int x1, int y1)
    {
        var pixels = new byte[width * height * 4];
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var i = ((y * width) + x) * 4;
                pixels[i] = pixels[i + 1] = pixels[i + 2] = pixels[i + 3] = 255;
            }
        }

        return pixels;
    }

    /// <summary>
    /// 三遍扩展盒的冲激响应，方差要落在 σ² 的 5% 以内（CSS 的 text-shadow 定义就是 σ = 模糊半径 / 2）。
    /// 整数宽度的三盒在小 σ 上差 8–17%，这正是改用扩展盒的原因 —— 这条就是守它的。
    /// 方差按独立的定义现算（Σ x²·w / Σ w），不复用实现里的任何式子。
    /// </summary>
    [Theory]
    [InlineData(0.8)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(7.5)]
    [InlineData(12)]
    [InlineData(28)]
    public void 冲激响应的方差等于sigma平方(double sigma)
    {
        var size = (int)Math.Ceiling(sigma * 12) + 21;
        var center = size / 2;
        var data = new float[size * size];
        data[(center * size) + center] = 1;

        TextGlowMath.GaussianApprox(data, size, size, sigma);

        double weight = 0, varianceX = 0, varianceY = 0;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var w = data[(y * size) + x];
                weight += w;
                varianceX += w * (x - center) * (x - center);
                varianceY += w * (y - center) * (y - center);
            }
        }

        varianceX /= weight;
        varianceY /= weight;

        Assert.InRange(weight, 0.999, 1.001);   // 能量守恒：光不会凭空变亮或变暗
        Assert.InRange(varianceX, sigma * sigma * 0.95, sigma * sigma * 1.05);
        Assert.InRange(varianceY, sigma * sigma * 0.95, sigma * sigma * 1.05);
    }

    [Theory]
    [InlineData(0.1)]
    [InlineData(1)]
    [InlineData(5.3333)]
    [InlineData(40)]
    public void 扩展盒的方差精确落在目标上(double variance)
    {
        var (radius, fraction) = TextGlowMath.ExtendedBox(variance);

        Assert.InRange(fraction, 0, 1);

        // 按定义现算：中间 2r+1 格权重 1，两端各一格权重 α。
        double sum = 0, weight = (2 * radius) + 1 + (2 * fraction);
        for (var k = -radius; k <= radius; k++) sum += k * k;
        sum += 2 * fraction * (radius + 1) * (radius + 1);

        Assert.Equal(variance, sum / weight, 6);
    }

    /// <summary>
    /// 3σ 之外（按最宽那层算）alpha 必须 &lt; 1/255 —— 位图只往外扩了 3σ，
    /// 超出去还有光的话，位图边上就是一道硬边。用一大块实心字做最坏情况（半平面阶跃）。
    /// </summary>
    [Theory]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(12)]
    public void 三sigma之外没有光(double sigma)
    {
        // 在一张足够大的网格上直接模糊（不经过裁剪），量 3σ 之外还剩多少。
        const int W = 400, H = 300;
        const int X0 = 150, X1 = 250, Y0 = 100, Y1 = 200;
        var data = new float[W * H];
        for (var y = Y0; y < Y1; y++)
        {
            for (var x = X0; x < X1; x++) data[(y * W) + x] = 1;
        }

        TextGlowMath.GaussianApprox(data, W, H, sigma);

        var maxBeyond = 0f;
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                // 到实心块边缘的距离（像素中心到块的边界）
                var dx = Math.Max(0, Math.Max(X0 - (x + 0.5), (x + 0.5) - X1));
                var dy = Math.Max(0, Math.Max(Y0 - (y + 0.5), (y + 0.5) - Y1));
                if (Math.Max(dx, dy) <= 3 * sigma) continue;
                maxBeyond = Math.Max(maxBeyond, data[(y * W) + x]);
            }
        }

        Assert.True(maxBeyond < 1 / 255f, $"σ={sigma}：3σ 之外还有 {maxBeyond * 255:F2}/255");

        // 位图正好往外扩 3σ（向上取整）：再外面本来就没有光，扩多了只是白算。
        var glow = TextGlowMath.Build(Block(W, H, X0, Y0, X1, Y1), W, H, 1,
            [new GlowLayer(sigma * 2, 1)], TextGlowMath.GlowRgb, downsample: 1);
        Assert.Equal(Math.Ceiling(3 * sigma), X0 - glow.Left);
        Assert.Equal(Math.Ceiling(3 * sigma), (glow.Left + glow.DipWidth) - X1);
    }

    /// <summary>
    /// 多层按 over 合成：a = 1 − Π(1 − αₖ·Bₖ)。叠十层满 alpha 也不许超过 255，
    /// 预乘的颜色分量也不许超过 alpha（否则 WPF 合成时溢出发白）。
    /// </summary>
    [Fact]
    public void 多层合成不超过一()
    {
        const int W = 120, H = 80;
        var layers = Enumerable.Range(0, 10).Select(i => new GlowLayer(2 + i, 1)).ToArray();
        var glow = TextGlowMath.Build(Block(W, H, 20, 20, 100, 60), W, H, 1, layers, 0xFFFFFF, downsample: 1);

        var maxAlpha = 0;
        for (var i = 0; i < glow.Width * glow.Height; i++)
        {
            var a = glow.Pixels[(i * 4) + 3];
            maxAlpha = Math.Max(maxAlpha, a);
            Assert.True(glow.Pixels[i * 4] <= a && glow.Pixels[(i * 4) + 1] <= a && glow.Pixels[(i * 4) + 2] <= a);
        }

        Assert.Equal(255, maxAlpha);
    }

    /// <summary>
    /// 合成按 over 走而不是简单相加：两层各 0.5 的实心区，合起来是 0.75，不是 1。
    /// 相加的话贴字那圈（α1 + α0.85）整片糊成饱和红，看不出层次。
    /// </summary>
    [Fact]
    public void 两层按over合成而不是相加()
    {
        const int W = 200, H = 200;
        var glow = TextGlowMath.Build(Block(W, H, 20, 20, 180, 180), W, H, 1,
            [new GlowLayer(2, 0.5), new GlowLayer(2, 0.5)], 0xFF0000, downsample: 1);

        var cx = (int)(100 - glow.Left);
        var cy = (int)(100 - glow.Top);
        var alpha = glow.Pixels[((cy * glow.Width) + cx) * 4 + 3];
        Assert.InRange(alpha, 190, 193);   // 0.75 × 255 = 191.25
    }

    [Fact]
    public void 全透明输入给出空图()
    {
        const int W = 64, H = 32;
        foreach (var layers in new[] { ChorusNeon.OriginalTubeNear, ChorusNeon.OriginalWall, [new GlowLayer(4, 1)] })
        {
            var glow = TextGlowMath.Build(new byte[W * H * 4], W, H, 1, layers, TextGlowMath.GlowRgb, downsample: 1);

            Assert.True(glow.IsEmpty);
            Assert.True(TextGlowMath.Build([], 0, 0, 1, layers, TextGlowMath.GlowRgb, 1).IsEmpty);
            Assert.True(TextGlowMath.Build(new byte[16], 8, 8, 1, layers, TextGlowMath.GlowRgb, 1).IsEmpty);
        }
    }

    /// <summary>
    /// DPI 拿到 NaN / 0 / 负数 / 无穷时当 1 算 —— <c>Math.Clamp</c> 对 NaN 原样返回（docs/DEVELOPMENT.md），
    /// 不挡的话 σ 变成 NaN，整张图是空的，副歌照唱、光就是不亮。
    /// </summary>
    [Theory]
    [InlineData(double.NaN)]
    [InlineData(0)]
    [InlineData(-2)]
    [InlineData(double.PositiveInfinity)]
    public void 异常DPI按一倍算(double dpi)
    {
        const int W = 120, H = 60;
        var pixels = Block(W, H, 30, 20, 90, 40);

        // 两条路都过一遍：同色那条（老的）与各层颜色不同 / 往下落的那条（灯管）。
        foreach (var layers in new[] { [new GlowLayer(4, 1), new GlowLayer(12, 0.85)], ChorusNeon.OriginalTubeNear, ChorusNeon.OriginalWall })
        {
            var reference = TextGlowMath.Build(pixels, W, H, 1, layers, TextGlowMath.GlowRgb, 1);
            var glow = TextGlowMath.Build(pixels, W, H, dpi, layers, TextGlowMath.GlowRgb, 1);

            Assert.False(glow.IsEmpty);
            Assert.Equal(reference.Width, glow.Width);
            Assert.Equal(reference.Height, glow.Height);
            Assert.Equal(reference.Pixels, glow.Pixels);
            Assert.Equal(1, glow.PixelsPerDip);
        }

        // 译文外圈最小 σ 4：按一倍算是 2；不挡的话 NaN / 0 / 负数落成 1、无穷落成 4。
        Assert.Equal(2, TextGlowMath.DownsampleFor(ChorusNeon.TranslationTubeFar, dpi));
    }

    /// <summary>
    /// 看得见的范围之外的墨迹不发光（并排档里被歌词区裁掉的那半截字）。
    /// 范围里的字照样发光，光也照样往范围外晕开 —— 挡的是光源，不是光。
    /// </summary>
    [Fact]
    public void 看不见的墨迹不发光()
    {
        const int W = 300, H = 60;
        var pixels = Block(W, H, 20, 20, 280, 40);

        var clipped = TextGlowMath.Build(pixels, W, H, 1, [new GlowLayer(4, 1)], 0xFF0000, 1,
            visible: (0, 0, 100, 60));
        Assert.False(clipped.IsEmpty);

        // 光的右边界停在「看得见的墨迹 + 3σ」处，不是整段墨迹的右边。
        var right = clipped.Left + clipped.DipWidth;
        Assert.InRange(right, 100, 100 + 7);

        var nothing = TextGlowMath.Build(pixels, W, H, 1, [new GlowLayer(4, 1)], 0xFF0000, 1,
            visible: (0, 45, 300, 60));
        Assert.True(nothing.IsEmpty);

        var nan = TextGlowMath.Build(pixels, W, H, 1, [new GlowLayer(4, 1)], 0xFF0000, 1,
            visible: (double.NaN, 0, 100, 60));
        Assert.True(nan.IsEmpty);
    }

    /// <summary>
    /// 降采样只是省算力，位置与总亮度不能跟着变：同一块字按 1 倍与 4 倍算，
    /// 光心在同一处、总量相当。错了的话外圈光晕会整体偏出去几个像素。
    /// </summary>
    [Fact]
    public void 降采样不改变光的位置与总量()
    {
        const int W = 400, H = 200;
        var pixels = Block(W, H, 150, 60, 250, 140);
        var layers = new[] { new GlowLayer(28, 0.6) };

        var full = TextGlowMath.Build(pixels, W, H, 1, layers, 0xFF0000, 1);
        var quarter = TextGlowMath.Build(pixels, W, H, 1, layers, 0xFF0000, 4);

        (double Cx, double Cy, double Total) Moments(GlowBitmap g)
        {
            double sx = 0, sy = 0, total = 0;
            var cell = 1 / g.PixelsPerDip;
            for (var y = 0; y < g.Height; y++)
            {
                for (var x = 0; x < g.Width; x++)
                {
                    var a = g.Pixels[((y * g.Width) + x) * 4 + 3] * cell * cell;
                    sx += a * (g.Left + ((x + 0.5) * cell));
                    sy += a * (g.Top + ((y + 0.5) * cell));
                    total += a;
                }
            }

            return (sx / total, sy / total, total);
        }

        var a = Moments(full);
        var b = Moments(quarter);
        Assert.InRange(b.Cx - a.Cx, -1, 1);
        Assert.InRange(b.Cy - a.Cy, -1, 1);
        Assert.InRange(b.Total / a.Total, 0.95, 1.05);
        Assert.Equal(0.25, quarter.PixelsPerDip);
    }

    [Fact]
    public void 外扩距离与降采样倍数()
    {
        Assert.Equal(5, TextGlowMath.Reach(ChorusNeon.OriginalTubeNear));      // σ 1.5 × 3 = 4.5 → 5
        Assert.Equal(39, TextGlowMath.Reach(ChorusNeon.OriginalTubeFar));      // σ 13 × 3
        Assert.Equal(120, TextGlowMath.Reach(ChorusNeon.OriginalWall));        // σ 40 × 3
        Assert.Equal(5, TextGlowMath.Reach(ChorusNeon.TranslationTubeNear));
        Assert.Equal(12, TextGlowMath.Reach(ChorusNeon.TranslationTubeFar));   // σ 4 × 3
        Assert.Equal(36, TextGlowMath.Reach(ChorusNeon.TranslationWall));      // σ 12 × 3

        // 墙上那层往下落：位图底边要多扩这么多，顶边不动。
        Assert.Equal((0.0, 6.0), TextGlowMath.Shift(ChorusNeon.OriginalWall));
        Assert.Equal((0.0, 2.0), TextGlowMath.Shift(ChorusNeon.TranslationWall));
        Assert.Equal((0.0, 0.0), TextGlowMath.Shift(ChorusNeon.OriginalTubeFar));
        Assert.Equal((3.0, 1.0), TextGlowMath.Shift([new GlowLayer(4, 1, null, -3), new GlowLayer(4, 1, null, 1)]));
        Assert.Equal((0.0, 0.0), TextGlowMath.Shift([new GlowLayer(4, 1, null, double.NaN)]));

        // 最小 σ 在工作网格上至少留 2 个像素：贴着笔画那两层（σ 0.5）一律按原分辨率；
        // 灯管周围（σ 3.5）1 倍 DPI 下按原分辨率、2 倍 DPI 下按三分之一；墙上的漫光一律 1/4。
        Assert.Equal(1, TextGlowMath.DownsampleFor(ChorusNeon.OriginalTubeNear, 1));
        Assert.Equal(1, TextGlowMath.DownsampleFor(ChorusNeon.OriginalTubeNear, 2));
        Assert.Equal(1, TextGlowMath.DownsampleFor(ChorusNeon.OriginalTubeFar, 1));
        Assert.Equal(3, TextGlowMath.DownsampleFor(ChorusNeon.OriginalTubeFar, 2));
        Assert.Equal(4, TextGlowMath.DownsampleFor(ChorusNeon.OriginalWall, 1));
        Assert.Equal(4, TextGlowMath.DownsampleFor(ChorusNeon.OriginalWall, 2));
        Assert.Equal(2, TextGlowMath.DownsampleFor(ChorusNeon.TranslationTubeFar, 1));
        Assert.Equal(4, TextGlowMath.DownsampleFor(ChorusNeon.TranslationTubeFar, 2));
        Assert.Equal(4, TextGlowMath.DownsampleFor(ChorusNeon.TranslationWall, 1));
    }

    // ==================== 各层颜色不同 / 往下落（霓虹灯管） ====================

    /// <summary>
    /// CSS text-shadow 的规矩：**先列的在上面**。灯管的热芯（近乎白）列在最前，盖在外面那几层红光之上 ——
    /// 顺序反了的话字心是红的，灯管像是从外往里亮。两层都满 alpha、实心区中央：上面那层的颜色原样露出来。
    /// </summary>
    [Fact]
    public void 各层颜色不同时先列的在上面()
    {
        const int W = 200, H = 200;
        var pixels = Block(W, H, 20, 20, 180, 180);

        (int R, int G, int B, int A) Center(GlowBitmap glow)
        {
            var cx = (int)(100 - glow.Left);
            var cy = (int)(100 - glow.Top);
            var i = ((cy * glow.Width) + cx) * 4;
            return (glow.Pixels[i + 2], glow.Pixels[i + 1], glow.Pixels[i], glow.Pixels[i + 3]);
        }

        var whiteOnTop = TextGlowMath.Build(pixels, W, H, 1,
            [new GlowLayer(2, 1, 0xFFFFFF), new GlowLayer(2, 1, 0xFF0000)], 0x0000FF, downsample: 1);
        var redOnTop = TextGlowMath.Build(pixels, W, H, 1,
            [new GlowLayer(2, 1, 0xFF0000), new GlowLayer(2, 1, 0xFFFFFF)], 0x0000FF, downsample: 1);

        Assert.Equal((255, 255, 255, 255), Center(whiteOnTop));
        Assert.Equal((255, 0, 0, 255), Center(redOnTop));

        // 半透明的白盖在满的红上：over = 0.5·白 + 0.5·红 = (255, 127.5, 127.5)。
        var half = TextGlowMath.Build(pixels, W, H, 1,
            [new GlowLayer(2, 0.5, 0xFFFFFF), new GlowLayer(2, 1, 0xFF0000)], 0x0000FF, downsample: 1);
        var (r, g, b, a) = Center(half);
        Assert.Equal(255, a);
        Assert.Equal(255, r);
        Assert.InRange(g, 127, 128);
        Assert.InRange(b, 127, 128);

        // 没给自己颜色的层用 rgb 参数。
        var fallback = TextGlowMath.Build(pixels, W, H, 1,
            [new GlowLayer(2, 1), new GlowLayer(2, 1, 0xFF0000)], 0x0000FF, downsample: 1);
        Assert.Equal((0, 0, 255, 255), Center(fallback));
    }

    /// <summary>
    /// 颜色都一样、没有往下落时走老的那条路（逐位不变）；被迫走逐层盖的那条路时结果与它相同（只差浮点舍入 ±1）。
    /// 守的是两件事：老的位图一个字节都不许变；新的那条路在退化情形下与老的一致（合成式子没写错）。
    /// </summary>
    [Fact]
    public void 颜色都一样时两条路结果相同()
    {
        const int W = 160, H = 90;
        var pixels = Block(W, H, 30, 30, 130, 60);
        GlowLayer[] plain = [new GlowLayer(4, 1.0), new GlowLayer(12, 0.85), new GlowLayer(28, 0.6)];
        GlowLayer[] sameColor = [new GlowLayer(4, 1.0, 0xF0504F), new GlowLayer(12, 0.85, 0xF0504F), new GlowLayer(28, 0.6, 0xF0504F)];
        GlowLayer[] forced = [new GlowLayer(4, 1.0, null, 1e-9), new GlowLayer(12, 0.85), new GlowLayer(28, 0.6)];

        var reference = TextGlowMath.Build(pixels, W, H, 1, plain, 0xF0504F, downsample: 1);
        var explicitColor = TextGlowMath.Build(pixels, W, H, 1, sameColor, 0xF0504F, downsample: 1);
        Assert.Equal(reference.Pixels, explicitColor.Pixels);

        // 1e-9 的挪位让底边多扩出一行（向上取整），其余逐格对齐。
        var colored = TextGlowMath.Build(pixels, W, H, 1, forced, 0xF0504F, downsample: 1);
        Assert.Equal(reference.Width, colored.Width);
        Assert.Equal(reference.Height + 1, colored.Height);
        Assert.Equal(reference.Left, colored.Left);
        Assert.Equal(reference.Top, colored.Top);
        var worst = 0;
        for (var i = 0; i < reference.Pixels.Length; i++)
        {
            worst = Math.Max(worst, Math.Abs(reference.Pixels[i] - colored.Pixels[i]));
        }

        Assert.True(worst <= 1, $"两条路差了 {worst} 个色阶");

        // 两条路真的不是同一条：逐层盖那条的浮点舍入总有几格差 1。逐字节相同说明 reference 也走了新路（NeedsColorPath 恒为真）。
        Assert.True(worst >= 1, "两条路逐字节相同 —— 同色无偏移的层没走老路");

        // 老路的输出钉死：与 HEAD（2026-12-05 改合成之前）的 TextGlowMath 对同一份输入算出来的逐位相同。
        Assert.Equal("9FF8A061EF65D771982DCF4BC6A834B60248209701615C0CB03A0D56E6F0CBAD",
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(reference.Pixels)));
    }

    /// <summary>
    /// 老路（同色、不往下落）的每个颜色分量只由这一格的 alpha 决定：预乘之后 = min(A, round(c·A/255))。
    /// 逐层盖的那条路在一部分格子上打破这一点 —— 所以哪个调用方被改去走新路，这条就红（单色无偏移的译文外圈也在里面）。
    /// </summary>
    [Fact]
    public void 同色那条路的颜色分量只由alpha决定()
    {
        const int W = 160, H = 90;
        var pixels = Block(W, H, 30, 30, 130, 60);
        foreach (var layers in new[] { new GlowLayer[] { new(4, 1.0), new(12, 0.85), new(28, 0.6) }, ChorusNeon.TranslationTubeFar })
        {
            var g = TextGlowMath.Build(pixels, W, H, 1, layers, 0xF0504F, downsample: 1);
            Assert.False(g.IsEmpty);
            for (var i = 0; i < g.Width * g.Height; i++)
            {
                int a = g.Pixels[(i * 4) + 3];
                Assert.Equal(Math.Min(a, (int)Math.Round(0x4F * a / 255.0)), g.Pixels[i * 4]);
                Assert.Equal(Math.Min(a, (int)Math.Round(0x50 * a / 255.0)), g.Pixels[(i * 4) + 1]);
                Assert.Equal(Math.Min(a, (int)Math.Round(0xF0 * a / 255.0)), g.Pixels[(i * 4) + 2]);
            }
        }
    }

    /// <summary>
    /// 墙上的漫光略往下落（画布 <c>0 3px 40px</c> / <c>0 6px 80px</c>）：光心往下挪这么多、左右不动，
    /// 位图底边跟着多扩出去（不扩的话落下去的那一截被截成一道硬边）。
    /// </summary>
    [Fact]
    public void 往下落的层光心往下挪()
    {
        const int W = 300, H = 200;
        var pixels = Block(W, H, 100, 80, 200, 120);

        var still = TextGlowMath.Build(pixels, W, H, 1, [new GlowLayer(8, 1, 0xFF0000)], 0xFF0000, downsample: 1);
        var dropped = TextGlowMath.Build(pixels, W, H, 1, [new GlowLayer(8, 1, 0xFF0000, 6)], 0xFF0000, downsample: 1);

        (double Cx, double Cy, double Total) Moments(GlowBitmap g)
        {
            double sx = 0, sy = 0, total = 0;
            var cell = 1 / g.PixelsPerDip;
            for (var y = 0; y < g.Height; y++)
            {
                for (var x = 0; x < g.Width; x++)
                {
                    var a = g.Pixels[((y * g.Width) + x) * 4 + 3];
                    sx += a * (g.Left + ((x + 0.5) * cell));
                    sy += a * (g.Top + ((y + 0.5) * cell));
                    total += a;
                }
            }

            return (sx / total, sy / total, total);
        }

        var a = Moments(still);
        var b = Moments(dropped);
        Assert.InRange(b.Cx - a.Cx, -0.1, 0.1);
        Assert.InRange(b.Cy - a.Cy, 5.7, 6.3);
        Assert.InRange(b.Total / a.Total, 0.99, 1.01);   // 挪位不吃光

        Assert.Equal(still.Top, dropped.Top);
        Assert.Equal(still.Top + still.DipHeight + 6, dropped.Top + dropped.DipHeight, 6);

        // 半格的挪位按相邻两行插值，不是取整到一格。
        var half = TextGlowMath.Build(pixels, W, H, 1, [new GlowLayer(8, 1, 0xFF0000, 2.5)], 0xFF0000, downsample: 1);
        Assert.InRange(Moments(half).Cy - a.Cy, 2.3, 2.7);
    }

    [Fact]
    public void 整行平移按相邻两行插值()
    {
        const int W = 2, H = 6;
        var input = new float[W * H];
        input[2 * W] = 1;
        input[(2 * W) + 1] = 0.5f;
        var output = new float[W * H];

        TextGlowMath.ShiftRows(input, output, W, H, 0.5);
        Assert.Equal(0.5f, output[2 * W]);
        Assert.Equal(0.5f, output[3 * W]);
        Assert.Equal(0.25f, output[(3 * W) + 1]);
        Assert.Equal(1.5f, output.Sum(), 5);
        Assert.Equal(0.5f, output.Where((_, i) => i % 2 == 1).Sum(), 5);

        TextGlowMath.ShiftRows(input, output, W, H, -1);
        Assert.Equal(1f, output[1 * W]);
        Assert.Equal(0f, output[2 * W]);

        // 挪出去的那一头丢掉。
        TextGlowMath.ShiftRows(input, output, W, H, 10);
        Assert.All(output, v => Assert.Equal(0f, v));
    }

    /// <summary>
    /// 灯管那几层（热芯近乎白、外面是红）一起盖：预乘的颜色分量也不许超过 alpha，alpha 不许超过 255。
    /// 逐层盖的那条路是新写的，同色那条路的这条测试（<see cref="多层合成不超过一"/>）管不到它。
    /// </summary>
    [Fact]
    public void 灯管那几层合成不超过一()
    {
        const int W = 160, H = 80;
        var layers = ChorusNeon.OriginalTubeNear.Concat(ChorusNeon.OriginalTubeFar).Concat(ChorusNeon.OriginalWall).ToArray();
        var glow = TextGlowMath.Build(Block(W, H, 20, 20, 140, 60), W, H, 1, layers, ChorusNeon.Red, downsample: 1);

        var maxAlpha = 0;
        for (var i = 0; i < glow.Width * glow.Height; i++)
        {
            var a = glow.Pixels[(i * 4) + 3];
            maxAlpha = Math.Max(maxAlpha, a);
            Assert.True(glow.Pixels[i * 4] <= a && glow.Pixels[(i * 4) + 1] <= a && glow.Pixels[(i * 4) + 2] <= a);
        }

        Assert.Equal(255, maxAlpha);
    }
}
