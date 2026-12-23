namespace LyricGloss.Core.Rendering;

/// <summary>
/// 辉光的一层，照 CSS <c>text-shadow: 0 {OffsetYDip}px {BlurDip}px rgba({Rgb}, {Alpha})</c> 的写法描述：
/// 模糊是高斯，σ = 模糊半径 / 2（CSS 规范的定义）。单位是 DIP（设计稿上的 CSS px）。
/// </summary>
/// <param name="Rgb">这一层的颜色（0xRRGGBB）。null = 用 <see cref="TextGlowMath.Build"/> 传进来的那个颜色。</param>
/// <param name="OffsetYDip">往下挪多少（DIP，可以是负的）。霓虹灯管后面墙上的漫光略往下落。</param>
public readonly record struct GlowLayer(double BlurDip, double Alpha, uint? Rgb = null, double OffsetYDip = 0)
{
    public double Sigma => BlurDip / 2;
}

/// <summary>
/// 一张做好的辉光：预乘 alpha 的 BGRA（<c>Pbgra32</c>），以及它该贴在哪。
/// </summary>
/// <param name="Left">位图左上角相对输入快照左上角的横向偏移（DIP），通常是负的（往外扩了一圈）。</param>
/// <param name="Top">同上，纵向。</param>
/// <param name="PixelsPerDip">位图每 DIP 几个像素 = DPI 缩放 / 降采样倍数。显示尺寸 = 像素尺寸 / 它。</param>
public sealed record GlowBitmap(byte[] Pixels, int Width, int Height, double Left, double Top, double PixelsPerDip)
{
    public static readonly GlowBitmap Empty = new([], 0, 0, 0, 0, 1);

    public bool IsEmpty => Width <= 0 || Height <= 0;

    public double DipWidth => Width / PixelsPerDip;

    public double DipHeight => Height / PixelsPerDip;
}

/// <summary>
/// 副歌霓虹灯管的光的像素活：从一张文字快照的 alpha 做出贴着字形的辉光位图。纯函数，WPF 那一层只管贴图。
/// 用哪几层、什么颜色在 <see cref="ChorusNeon"/>。
///
/// <para>
/// **为什么预先算成位图，而不是给文字挂 <c>BlurEffect</c> / <c>DropShadowEffect</c>。**
/// 歌词条的非亚克力档是分层窗口，每一帧整面表面都要经 <c>UpdateLayeredWindow</c> 提交，
/// Effect 每帧的模糊代价都会算进去（频谱的镜像辉光也因此是垫一圈淡胶囊，见 docs/DEVELOPMENT.md）；
/// Effect 还会让整棵子树退出 ClearType，歌词明显发糊；挂在真 TextBlock 或它的祖先上时
/// 又会被 MaxHeight 的布局裁剪切成矩形。算一次、贴成图，之后淡入淡出只是改 Opacity，每帧零模糊。
/// </para>
///
/// <para>
/// 模糊是三次盒式模糊逼近高斯（中心极限），行列分离、滑动和，每像素 O(1)。
/// 盒子用「扩展盒」（两端各带一格小数权重）而不是整数宽度：整数宽度的三盒在小 σ 上方差差出 8–17%
/// （σ=4px 时 [7,7,9] 的方差是 14.7 而不是 16），扩展盒把每一遍的方差精确落在 σ²/3 上。
/// 外圈光晕（σ 14–24 DIP）在四分之一分辨率上算再放大 —— 那么宽的高斯里没有高频，
/// 全分辨率算只是白白多出 16 倍的活。
/// </para>
/// </summary>
public static class TextGlowMath
{
    /// <summary>光的颜色 #F0504F。与「≈」的朱红 #C8402C 是两件事，见 docs/DEVELOPMENT.md「副歌检测与发光」。</summary>
    public const uint GlowRgb = ChorusNeon.Red;

    /// <summary>
    /// 高斯在 3σ 之外的尾巴：半平面阶跃在 3σ 处只剩 1 − Φ(3) ≈ 0.00135，乘 255 不到半个色阶，
    /// 量化之后就是 0。位图往外扩这么远就够了，再扩只是白算。
    /// </summary>
    public const double ReachSigmas = 3;

    /// <summary>输入 alpha 低于这个（0–255）不算墨迹，只用来定包围盒。抗锯齿最淡那一圈不影响观感。</summary>
    private const byte InkThreshold = 1;

    /// <summary>这一组层往外要扩多远（DIP）= 最大 σ 的 3 倍，向上取整。往下 / 往上挪的那一截另算，见 <see cref="Shift"/>。</summary>
    public static double Reach(IReadOnlyList<GlowLayer> layers)
    {
        var sigma = 0.0;
        foreach (var layer in layers)
        {
            if (double.IsFinite(layer.Sigma)) sigma = Math.Max(sigma, layer.Sigma);
        }

        return Math.Ceiling(ReachSigmas * sigma);
    }

    /// <summary>这一组层最多往上、往下各挪了多远（DIP，都 ≥ 0）。</summary>
    public static (double Up, double Down) Shift(IReadOnlyList<GlowLayer> layers)
    {
        double up = 0, down = 0;
        foreach (var layer in layers)
        {
            var offset = double.IsFinite(layer.OffsetYDip) ? layer.OffsetYDip : 0;
            if (offset > 0) down = Math.Max(down, offset);
            else up = Math.Max(up, -offset);
        }

        return (up, down);
    }

    /// <summary>
    /// 这一组层该在几分之一的分辨率上算：最小 σ 在工作网格上至少留 2 个像素，上限 4
    /// （σ 24 DIP 在 2 倍 DPI 下算到 12 像素，足够平滑）。
    ///
    /// 霓虹灯管（<see cref="ChorusNeon"/>，2026-12-05）分三组各算各的，2 倍 DPI 下：贴字那组（σ 0.5 DIP）全分辨率、
    /// 外圈（最小 σ 3.5）三分之一、墙上的漫光（σ 20）四分之一 —— 细的那组不能跟着宽的降，所以拆成三组。
    /// 六组（原文 / 译文各三组）串行 13–14ms，调用方并行算（<c>ChorusGlowLayer.Generate</c>）。
    ///
    /// 原来「灯丝」那版的贴字那圈（σ 2 DIP）在 2 倍 DPI 下按半分辨率算。试过全分辨率：离屏与不发光的那张逐像素比
    /// 颜色偏移，字边 0–3px 53.0 vs 53.3、6–12px 21.0 vs 21.5，看不出差别，生成耗时却翻倍
    /// （Release，900 宽堆叠档一句满宽的歌词 10.8ms → 5.6ms）。
    /// </summary>
    public static int DownsampleFor(IReadOnlyList<GlowLayer> layers, double dpiScale)
    {
        var scale = SafeScale(dpiScale);
        var sigma = double.MaxValue;
        foreach (var layer in layers)
        {
            if (double.IsFinite(layer.Sigma) && layer.Sigma > 0) sigma = Math.Min(sigma, layer.Sigma);
        }

        if (sigma == double.MaxValue) return 1;
        return Math.Clamp((int)Math.Floor(sigma * scale / 2), 1, 4);
    }

    /// <summary>
    /// 做一张辉光。
    /// </summary>
    /// <param name="pbgra">文字快照，逐行、每像素 4 字节 BGRA，预乘 alpha。只读它的 alpha。</param>
    /// <param name="dpiScale">快照的像素 / DIP 比例。NaN、0、负数一律当 1。</param>
    /// <param name="layers">
    /// 要叠的层，按 CSS text-shadow 的规矩 over 合成：**先列的在上面**。全同一个颜色时 a = 1 − Π(1 − αₖ·Bₖ)、
    /// 颜色就是那个颜色（原来那条路，逐位不变）；各层颜色不同（霓虹灯管的热芯近乎白、外面是红）时逐层往上盖。
    /// </param>
    /// <param name="rgb">颜色（0xRRGGBB）：没给自己颜色的层用它。</param>
    /// <param name="downsample">在几分之一的分辨率上算，见 <see cref="DownsampleFor"/>。</param>
    /// <param name="visible">
    /// 快照里真正看得见的那块（DIP，相对快照左上角）。范围外的墨迹不发光 ——
    /// 并排档里长句被歌词区裁掉的那半截文字 RenderTargetBitmap 照样拍得到（它不带祖先的裁剪），
    /// 不挡的话光会亮在一段看不见的字周围。null = 整张都看得见。
    /// </param>
    public static GlowBitmap Build(
        ReadOnlySpan<byte> pbgra, int width, int height, double dpiScale,
        IReadOnlyList<GlowLayer> layers, uint rgb, int downsample,
        (double Left, double Top, double Right, double Bottom)? visible = null)
    {
        if (width <= 0 || height <= 0 || layers.Count == 0) return GlowBitmap.Empty;
        if (pbgra.Length < (long)width * height * 4) return GlowBitmap.Empty;

        var scale = SafeScale(dpiScale);
        var factor = Math.Clamp(downsample, 1, 16);

        // 看得见的那块，换成快照像素坐标。
        int visLeft = 0, visTop = 0, visRight = width, visBottom = height;
        if (visible is { } v)
        {
            if (!double.IsFinite(v.Left) || !double.IsFinite(v.Top)
                || !double.IsFinite(v.Right) || !double.IsFinite(v.Bottom))
            {
                return GlowBitmap.Empty;
            }

            visLeft = Math.Clamp((int)Math.Floor(v.Left * scale), 0, width);
            visTop = Math.Clamp((int)Math.Floor(v.Top * scale), 0, height);
            visRight = Math.Clamp((int)Math.Ceiling(v.Right * scale), 0, width);
            visBottom = Math.Clamp((int)Math.Ceiling(v.Bottom * scale), 0, height);
        }

        // 墨迹包围盒。堆叠档的 TextBlock 是整列宽，不裁的话大半面积是空白 —— 白算。
        int inkLeft = int.MaxValue, inkTop = int.MaxValue, inkRight = -1, inkBottom = -1;
        for (var y = visTop; y < visBottom; y++)
        {
            var row = y * width * 4;
            for (var x = visLeft; x < visRight; x++)
            {
                if (pbgra[row + (x * 4) + 3] < InkThreshold) continue;
                if (x < inkLeft) inkLeft = x;
                if (x > inkRight) inkRight = x;
                if (y < inkTop) inkTop = y;
                if (y > inkBottom) inkBottom = y;
            }
        }

        if (inkRight < 0) return GlowBitmap.Empty;

        // 工作网格：包围盒往外扩 3σ_max，按 factor 降采样。原点对齐到 factor 的整数倍，
        // 这样同一段文字换个位置算出来的格子相位不变（不会因为一个像素的偏移糊得不一样）。
        var reachPx = (int)Math.Ceiling(Reach(layers) * scale);
        var (shiftUp, shiftDown) = Shift(layers);
        var upPx = (int)Math.Ceiling(shiftUp * scale);
        var downPx = (int)Math.Ceiling(shiftDown * scale);
        var originX = FloorTo(inkLeft - reachPx, factor);
        var originY = FloorTo(inkTop - reachPx - upPx, factor);
        var endX = inkRight + 1 + reachPx;
        var endY = inkBottom + 1 + reachPx + downPx;
        var gridWidth = (endX - originX + factor - 1) / factor;
        var gridHeight = (endY - originY + factor - 1) / factor;

        // 防一手异常尺寸：一圈光不值得几千万像素。
        if ((long)gridWidth * gridHeight > 16_000_000) return GlowBitmap.Empty;

        // 降采样：每格取 factor×factor 个像素 alpha 的平均。
        var source = new float[gridWidth * gridHeight];
        var norm = 1f / (255f * factor * factor);
        for (var y = Math.Max(inkTop, visTop); y <= Math.Min(inkBottom, visBottom - 1); y++)
        {
            var gy = (y - originY) / factor;
            var row = y * width * 4;
            for (var x = Math.Max(inkLeft, visLeft); x <= Math.Min(inkRight, visRight - 1); x++)
            {
                var alpha = pbgra[row + (x * 4) + 3];
                if (alpha == 0) continue;
                source[(gy * gridWidth) + ((x - originX) / factor)] += alpha * norm;
            }
        }

        if (NeedsColorPath(layers, rgb))
        {
            return new GlowBitmap(
                ComposeColored(source, gridWidth, gridHeight, layers, rgb, scale / factor),
                gridWidth, gridHeight, originX / scale, originY / scale, scale / factor);
        }

        // 各层分别模糊，按 over 合成：transparency 累乘 (1 − αₖ·Bₖ)。
        var transparency = new float[source.Length];
        Array.Fill(transparency, 1f);
        var work = new float[source.Length];

        foreach (var layer in layers)
        {
            var alpha = double.IsFinite(layer.Alpha) ? Math.Clamp(layer.Alpha, 0, 1) : 0;
            if (alpha <= 0) continue;

            Array.Copy(source, work, source.Length);
            var sigma = double.IsFinite(layer.Sigma) ? Math.Max(0, layer.Sigma) * scale / factor : 0;
            GaussianApprox(work, gridWidth, gridHeight, sigma);

            for (var i = 0; i < work.Length; i++)
            {
                var b = Math.Clamp(work[i], 0f, 1f);
                transparency[i] *= 1f - ((float)alpha * b);
            }
        }

        var pixels = new byte[gridWidth * gridHeight * 4];
        var red = (rgb >> 16) & 0xFF;
        var green = (rgb >> 8) & 0xFF;
        var blue = rgb & 0xFF;
        for (var i = 0; i < transparency.Length; i++)
        {
            var a = 1f - transparency[i];
            if (a <= 0) continue;

            var a255 = (int)Math.Round(Math.Clamp(a, 0f, 1f) * 255f);
            if (a255 == 0) continue;

            // 预乘：颜色分量乘 alpha，并且永远不超过 alpha（否则 WPF 合成时会溢出发白）。
            pixels[(i * 4) + 0] = (byte)Math.Min(a255, (int)Math.Round(blue * a255 / 255.0));
            pixels[(i * 4) + 1] = (byte)Math.Min(a255, (int)Math.Round(green * a255 / 255.0));
            pixels[(i * 4) + 2] = (byte)Math.Min(a255, (int)Math.Round(red * a255 / 255.0));
            pixels[(i * 4) + 3] = (byte)a255;
        }

        return new GlowBitmap(
            pixels, gridWidth, gridHeight,
            originX / scale, originY / scale,
            scale / factor);
    }

    /// <summary>有没有哪一层带着自己的颜色或者挪了位置 —— 有的话走逐层往上盖的那条路。</summary>
    private static bool NeedsColorPath(IReadOnlyList<GlowLayer> layers, uint rgb)
    {
        foreach (var layer in layers)
        {
            if (layer.Rgb is { } own && own != rgb) return true;
            if (double.IsFinite(layer.OffsetYDip) && layer.OffsetYDip != 0) return true;
        }

        return false;
    }

    /// <summary>
    /// 各层颜色不同（或挪了位置）时的合成：从**最后**一层（最底下）往上，每一层按 over 盖上去 ——
    /// 预乘颜色 P = cₖ·aₖ + P·(1 − aₖ)，alpha 同理。全是同一个颜色时它与上面那条路的结果相同（差在浮点舍入），
    /// 只是那条路更省，而且已有的位图逐位不变。
    /// </summary>
    /// <param name="cellsPerDip">工作网格每 DIP 几格（DPI 缩放 / 降采样倍数）：把挪位换成格数。</param>
    private static byte[] ComposeColored(
        float[] source, int width, int height, IReadOnlyList<GlowLayer> layers, uint rgb, double cellsPerDip)
    {
        var red = new float[source.Length];
        var green = new float[source.Length];
        var blue = new float[source.Length];
        var alpha = new float[source.Length];
        var work = new float[source.Length];
        var shifted = new float[source.Length];

        for (var k = layers.Count - 1; k >= 0; k--)
        {
            var layer = layers[k];
            var a = double.IsFinite(layer.Alpha) ? (float)Math.Clamp(layer.Alpha, 0, 1) : 0f;
            if (a <= 0) continue;

            Array.Copy(source, work, source.Length);
            var sigma = double.IsFinite(layer.Sigma) ? Math.Max(0, layer.Sigma) * cellsPerDip : 0;
            GaussianApprox(work, width, height, sigma);

            var offset = double.IsFinite(layer.OffsetYDip) ? layer.OffsetYDip * cellsPerDip : 0;
            var plane = work;
            if (offset != 0)
            {
                ShiftRows(work, shifted, width, height, offset);
                plane = shifted;
            }

            var color = layer.Rgb ?? rgb;
            var r = ((color >> 16) & 0xFF) / 255f;
            var g = ((color >> 8) & 0xFF) / 255f;
            var b = (color & 0xFF) / 255f;

            for (var i = 0; i < plane.Length; i++)
            {
                var ai = a * Math.Clamp(plane[i], 0f, 1f);
                if (ai <= 0) continue;
                var keep = 1f - ai;
                red[i] = (r * ai) + (red[i] * keep);
                green[i] = (g * ai) + (green[i] * keep);
                blue[i] = (b * ai) + (blue[i] * keep);
                alpha[i] = ai + (alpha[i] * keep);
            }
        }

        var pixels = new byte[source.Length * 4];
        for (var i = 0; i < alpha.Length; i++)
        {
            var a255 = (int)Math.Round(Math.Clamp(alpha[i], 0f, 1f) * 255f);
            if (a255 == 0) continue;

            // 预乘：颜色分量永远不超过 alpha（否则 WPF 合成时会溢出发白）。
            pixels[(i * 4) + 0] = (byte)Math.Min(a255, (int)Math.Round(Math.Clamp(blue[i], 0f, 1f) * 255f));
            pixels[(i * 4) + 1] = (byte)Math.Min(a255, (int)Math.Round(Math.Clamp(green[i], 0f, 1f) * 255f));
            pixels[(i * 4) + 2] = (byte)Math.Min(a255, (int)Math.Round(Math.Clamp(red[i], 0f, 1f) * 255f));
            pixels[(i * 4) + 3] = (byte)a255;
        }

        return pixels;
    }

    /// <summary>
    /// 整张往下挪 <paramref name="cells"/> 格（可以是小数、可以是负的 = 往上）：相邻两行线性插值。
    /// 挪出去的那一头丢掉，空出来的那一头补 0 —— 调用方已经按挪的距离把网格扩出去了。
    /// </summary>
    public static void ShiftRows(float[] input, float[] output, int width, int height, double cells)
    {
        var whole = (int)Math.Floor(cells);
        var fraction = (float)(cells - whole);
        for (var y = 0; y < height; y++)
        {
            // 输出第 y 行 = 输入第 y − cells 行 = (1 − f)·第 y − whole 行 + f·第 y − whole − 1 行。
            var upper = y - whole - 1;
            var lower = y - whole;
            var row = y * width;
            for (var x = 0; x < width; x++)
            {
                var v = 0f;
                if (lower >= 0 && lower < height) v += (1 - fraction) * input[(lower * width) + x];
                if (fraction > 0 && upper >= 0 && upper < height) v += fraction * input[(upper * width) + x];
                output[row + x] = v;
            }
        }
    }

    /// <summary>
    /// 三遍扩展盒式模糊，先横后竖。每一遍的方差都是 σ²/3，三遍加起来就是 σ²。
    /// 边界外当 0（调用方已经往外扩了 3σ，尾巴不会被截）。
    /// </summary>
    public static void GaussianApprox(float[] data, int width, int height, double sigma)
    {
        if (!(sigma > 0) || !double.IsFinite(sigma) || width <= 0 || height <= 0) return;

        var (radius, fraction) = ExtendedBox(sigma * sigma / 3);
        var pad = radius + 1;
        var size = Math.Max(width, height) + (2 * pad);
        var a = new float[size];
        var b = new float[size];

        // 每一行 / 每一列取出来一次、在缓冲里连做三遍、写回一次。第一版是「三遍各扫一次整张图」，
        // 竖向那三遍每遍都要跨行跳着读写（一行 1500 个 float），2 倍 DPI 下一句满宽的歌词
        // 光这一项就占了生成耗时的大头。
        for (var y = 0; y < height; y++) BoxLine3(data, y * width, 1, width, radius, fraction, pad, a, b);
        for (var x = 0; x < width; x++) BoxLine3(data, x, width, height, radius, fraction, pad, a, b);
    }

    /// <summary>
    /// 方差恰好是 <paramref name="variance"/> 的扩展盒：中间 2r+1 格权重 1，两端各一格权重 α ∈ [0, 1)。
    ///
    /// 纯整数盒的方差是 r(r+1)/3，只能取离散的几个值；两端加一格小数权重，
    /// 方差 = [r(r+1)(2r+1)/3 + 2α(r+1)²] / (2r+1+2α)，对 α 解出来就能落在任意目标上。
    /// </summary>
    public static (int Radius, double Fraction) ExtendedBox(double variance)
    {
        if (!(variance > 0) || !double.IsFinite(variance)) return (0, 0);

        var radius = (int)Math.Floor((Math.Sqrt(1 + (12 * variance)) - 1) / 2);

        // 浮点误差可能让 r 差一格：按定义修正到 r(r+1)/3 ≤ v < (r+1)(r+2)/3。
        while (radius > 0 && radius * (radius + 1) / 3.0 > variance) radius--;
        while ((radius + 1) * (radius + 2) / 3.0 <= variance) radius++;

        var r = (double)radius;
        var fraction = (2 * r + 1) * ((r * (r + 1) / 3) - variance) / (2 * (variance - ((r + 1) * (r + 1))));
        return (radius, Math.Clamp(fraction, 0, 1));
    }

    /// <summary>
    /// 一条线（行或列）上连做三遍扩展盒。缓冲两头各垫 radius+1 个 0，于是每一遍都是
    /// 「线外当 0」（与边界外不存东西等价），滑动和里也不必判越界。全 0 的线直接跳过 ——
    /// 文字上下那几十行在横向那一轮里本来就是空的。
    /// </summary>
    private static void BoxLine3(
        float[] data, int offset, int stride, int count, int radius, double fraction, int pad, float[] a, float[] b)
    {
        var any = false;
        for (var i = 0; i < count; i++)
        {
            var v = data[offset + (i * stride)];
            a[pad + i] = v;
            any |= v != 0;
        }

        if (!any) return;

        Array.Clear(a, 0, pad);
        Array.Clear(a, pad + count, pad);
        Array.Clear(b, 0, pad);
        Array.Clear(b, pad + count, pad);

        var weight = 1.0 / ((2 * radius) + 1 + (2 * fraction));
        for (var pass = 0; pass < 3; pass++)
        {
            // 窗口 [i−r, i+r] 的和，滑动着维护；两端那一格按 fraction 加权。
            double sum = 0;
            for (var k = pad - radius; k <= pad + radius; k++) sum += a[k];

            for (var i = 0; i < count; i++)
            {
                var c = pad + i;
                b[c] = (float)((sum + (fraction * (a[c - radius - 1] + a[c + radius + 1]))) * weight);
                sum += a[c + radius + 1] - a[c - radius];
            }

            (a, b) = (b, a);
        }

        for (var i = 0; i < count; i++) data[offset + (i * stride)] = a[pad + i];
    }

    private static int FloorTo(int value, int step)
    {
        var q = Math.DivRem(value, step, out var rem);
        return (rem < 0 ? q - 1 : q) * step;
    }

    /// <summary>NaN、0、负数、无穷一律当 1 —— <c>Math.Clamp</c> 对 NaN 原样返回，见 docs/DEVELOPMENT.md。</summary>
    private static double SafeScale(double dpiScale) =>
        dpiScale > 0 && double.IsFinite(dpiScale) ? dpiScale : 1.0;
}
