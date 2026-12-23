namespace LyricGloss.Core.Rendering;

/// <summary>
/// 歌词条的一整套配色，全部从专辑封面推出来。
///
/// 渐变的两端 + 文字的三档明暗，都在这里一次算好并**保证过对比度**，
/// 渲染层只负责把它们变成画刷。判据放在能被纯算法测到的地方，
/// 而不是散在 XAML 触发器里等着某天有人调错一个 Opacity。
/// </summary>
public sealed record CoverColors(
    Rgb GradientFrom,
    Rgb GradientTo,
    Rgb Text,
    Rgb TextSecondary,
    bool IsDark)
{
    /// <summary>拿不到封面、或者封面是灰的时候用这一套。深色中性，不带任何色偏。</summary>
    public static readonly CoverColors Neutral = new(
        new Rgb(0x27, 0x27, 0x2B),
        new Rgb(0x17, 0x17, 0x1A),
        Rgb.White,
        new Rgb(0xB4, 0xB4, 0xBA),
        IsDark: true);
}

/// <summary>
/// 从专辑封面像素里取主色。
///
/// Apple Music 的 Now Playing 就是这么做的：背景是封面主色的柔和渐变，文字明暗跟着翻。
/// 「往 AM 那个风格靠」这句话在实现上落到的就是这一个文件。
///
/// 全程只吃 BGRA 字节，不碰任何图像解码器，也不碰 WPF —— 这样它能被合成像素直接测到。
/// 解码在渲染层做一次（那边本来就要出一个 BitmapSource 去显示封面），不重复解。
/// </summary>
public static class CoverPalette
{
    /// <summary>采样上限。48x48 足够统计主色，再多只是白烧 CPU：切歌才算一次，但别在 UI 线程上拖一拍。</summary>
    private const int SampleSide = 48;

    /// <summary>每通道压到 4 位 → 4096 个桶。再细就会把同一片色块拆散，主色反而选不出来。</summary>
    private const int BucketBits = 4;

    /// <summary>低于这个饱和度就认为封面本身是灰的，退回中性色而不是从噪声里挑一个假主色。</summary>
    private const double GrayThreshold = 0.12;

    /// <summary>副色与主色至少要差这么多度色相，否则渐变看起来就是一块纯色。</summary>
    private const double MinHueSpread = 25;

    /// <summary>背景目标亮度。深色封面压到很暗，浅色封面提到很亮 —— 两头都是为了让文字站得住。</summary>
    private const double DarkTarget = 0.055;
    private const double LightTarget = 0.80;

    /// <summary>
    /// 取色。<paramref name="bgra"/> 是 BGRA32，长度至少 <c>stride * height</c>。
    /// 像素不够、或者封面是灰的，返回 <see cref="CoverColors.Neutral"/>。
    /// </summary>
    public static CoverColors Extract(ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        if (width <= 0 || height <= 0 || stride < width * 4) return CoverColors.Neutral;
        if (bgra.Length < stride * (height - 1) + (width * 4)) return CoverColors.Neutral;

        var buckets = new Dictionary<int, Bucket>(512);

        var stepX = Math.Max(1, width / SampleSide);
        var stepY = Math.Max(1, height / SampleSide);

        for (var y = 0; y < height; y += stepY)
        {
            var row = y * stride;
            for (var x = 0; x < width; x += stepX)
            {
                var at = row + (x * 4);
                var b = bgra[at];
                var g = bgra[at + 1];
                var r = bgra[at + 2];
                var alpha = bgra[at + 3];

                // 全透明的像素不是封面的一部分（有些封面带圆角 alpha）。
                if (alpha < 32) continue;

                var key = (r >> (8 - BucketBits) << (BucketBits * 2))
                          | (g >> (8 - BucketBits) << BucketBits)
                          | (b >> (8 - BucketBits));

                buckets.TryGetValue(key, out var bucket);
                buckets[key] = bucket.Add(r, g, b);
            }
        }

        if (buckets.Count == 0) return CoverColors.Neutral;

        // 得分并列时按桶键排，保证同一张封面每次算出同一套颜色。
        // 少了这道 ThenBy，主色会取决于 Dictionary 的枚举顺序 ——
        // 那种"偶尔换一个色"的飘忽是最难查的一类问题。
        var scored = buckets
            .Select(entry => (Color: entry.Value.Average(), Score: Score(entry.Value), Key: entry.Key))
            .OrderByDescending(entry => entry.Score)
            .ThenBy(entry => entry.Key)
            .Select(entry => (entry.Color, entry.Score))
            .ToArray();

        var primary = scored[0].Color;
        if (ColorMath.Saturation(primary) < GrayThreshold) return CoverColors.Neutral;

        var secondary = PickSecondary(scored, primary);
        return Compose(primary, secondary);
    }

    /// <summary>
    /// 桶的得分 = 出现次数 × 饱和度权重 × 明度权重。
    ///
    /// 只按出现次数选，主色永远是背景那一大片近黑或近白；
    /// 只按饱和度选，会挑中一颗只有几个像素的高饱和噪点。两个都要。
    /// </summary>
    private static double Score(Bucket bucket)
    {
        var color = bucket.Average();
        var saturation = ColorMath.Saturation(color);
        var luminance = ColorMath.RelativeLuminance(color);

        // 越靠近中间调越容易成为"这张封面的颜色"；两个极端不清零，
        // 因为纯黑或纯白封面确实存在，清零会让它们直接掉进中性兜底。
        var brightness = 0.25 + (0.75 * (1 - Math.Abs(luminance - 0.45) * 2));
        if (brightness < 0.1) brightness = 0.1;

        return bucket.Count * (0.30 + (0.70 * saturation)) * brightness;
    }

    /// <summary>
    /// 副色：得分最高、且色相与主色拉得开的那一个。
    /// 找不到（单色封面）就把主色自己扭一下，渐变仍然成立，只是更含蓄。
    /// </summary>
    private static Rgb PickSecondary((Rgb Color, double Score)[] scored, Rgb primary)
    {
        var primaryHue = ColorMath.Hue(primary);

        foreach (var entry in scored)
        {
            if (ColorMath.Saturation(entry.Color) < GrayThreshold) continue;
            if (ColorMath.HueDistance(ColorMath.Hue(entry.Color), primaryHue) < MinHueSpread) continue;
            return entry.Color;
        }

        return primary;
    }

    /// <summary>
    /// Windows 亚克力的基色。
    ///
    /// 亚克力 = 背后的画面做高斯模糊 + 一层不低的着色。着色那一层强度足够高，
    /// 使得"背后是什么"对最终亮度的影响有限，所以拿基色当对比度计算的基准是站得住的。
    /// 这两个值取自 Windows 11 的 AcrylicBackgroundFillColorDefault。
    ///
    /// 但仍要承认：亚克力是半透的，极端情况下（背后一整片纯白或纯黑）实际对比度会偏离这里的估算。
    /// 所以下面给文字色留的余量比封面渐变那条路径更大。
    /// </summary>
    private static readonly Rgb AcrylicDarkBase = new(0x20, 0x20, 0x20);
    private static readonly Rgb AcrylicLightBase = new(0xF3, 0xF3, 0xF3);

    /// <summary>
    /// 封面色洒在亚克力上的浓度。
    ///
    /// 浓了会把玻璃质感盖掉，那就不如直接用纯色；淡了则完全看不出这是哪张专辑。
    /// 0.14 是"能认出是这张专辑、但一眼仍是玻璃"的位置。
    /// </summary>
    public const double AcrylicTintAlpha = 0.14;

    /// <summary>
    /// 亚克力模式下的配色。
    ///
    /// 与封面渐变那条路径**判据不同**：那边的背景是自己画的、完全可控，
    /// 所以文字明暗跟着封面走；这边的背景是系统玻璃，跟着**系统主题**走才对。
    /// 封面只以一层很淡的着色参与。
    /// </summary>
    /// <param name="cover">从封面算出来的那一套，这里只取它的主色当着色。</param>
    /// <param name="systemDark">系统当前是不是深色主题。</param>
    public static CoverColors ForAcrylic(CoverColors cover, bool systemDark)
    {
        ArgumentNullException.ThrowIfNull(cover);

        var basis = systemDark ? AcrylicDarkBase : AcrylicLightBase;

        // 灰色封面退回中性时不要再洒色，否则会凭空给玻璃染上一层说不清的颜色。
        var tint = ReferenceEquals(cover, CoverColors.Neutral) || cover == CoverColors.Neutral
            ? basis
            : cover.GradientFrom;

        var effective = ColorMath.Blend(basis, tint, AcrylicTintAlpha);

        var text = systemDark ? Rgb.White : new Rgb(0x14, 0x14, 0x17);
        for (var i = 0; i < 6; i++)
        {
            if (ColorMath.ContrastRatio(text, effective) >= ColorMath.MinContrastRatio) break;
            text = ColorMath.Blend(text, systemDark ? Rgb.White : Rgb.Black, 0.25);
        }

        var secondary = ColorMath.Blend(text, effective, 0.34);
        if (ColorMath.ContrastRatio(secondary, effective) < 3.0)
        {
            secondary = ColorMath.Blend(text, effective, 0.18);
        }

        // GradientFrom/To 在这里是**降级用的纯色**：DwmSetWindowAttribute 失败
        // （Win10、或者 22H2 之前的 Win11）时，窗口就画这个颜色，而不是留一片空白。
        return new CoverColors(effective, effective, text, secondary, systemDark);
    }

    private static CoverColors Compose(Rgb primary, Rgb secondary)
    {
        // 跟着封面自己的明暗走 —— 这正是 Apple Music 的观感：
        // 暗专辑给暗底，亮专辑给亮底，而不是永远一个固定的深色板。
        var isDark = ColorMath.RelativeLuminance(primary) < 0.42;
        var target = isDark ? DarkTarget : LightTarget;

        var from = ColorMath.TowardLuminance(primary, target);

        // 渐变的另一端稍微再深/再浅一点，形成方向感。差得太多会显得脏。
        var toTarget = isDark ? Math.Max(0.01, target * 0.45) : Math.Min(0.95, target + 0.09);
        var to = ColorMath.TowardLuminance(secondary, toTarget);

        var text = isDark ? Rgb.White : new Rgb(0x14, 0x14, 0x17);

        // 对比度不达标就把背景继续往极端推。宁可背景更浓，也不要用户读不出歌词 ——
        // 这个程序存在的全部理由就是让人看清那一行字。
        for (var i = 0; i < 6; i++)
        {
            if (ColorMath.ContrastRatio(text, from) >= ColorMath.MinContrastRatio
                && ColorMath.ContrastRatio(text, to) >= ColorMath.MinContrastRatio)
            {
                break;
            }

            from = ColorMath.Blend(from, isDark ? Rgb.Black : Rgb.White, 0.18);
            to = ColorMath.Blend(to, isDark ? Rgb.Black : Rgb.White, 0.18);
        }

        // 次要文字（艺人、专辑）压一档，但仍要能读 —— 3:1 是 WCAG 对大字号的下限。
        var secondaryText = ColorMath.Blend(text, from, 0.32);
        if (ColorMath.ContrastRatio(secondaryText, from) < 3.0)
        {
            secondaryText = ColorMath.Blend(text, from, 0.18);
        }

        return new CoverColors(from, to, text, secondaryText, isDark);
    }

    private readonly record struct Bucket(int Count, long SumR, long SumG, long SumB)
    {
        public Bucket Add(byte r, byte g, byte b) =>
            new(Count + 1, SumR + r, SumG + g, SumB + b);

        public Rgb Average() => Count == 0
            ? Rgb.Black
            : new Rgb((byte)(SumR / Count), (byte)(SumG / Count), (byte)(SumB / Count));
    }
}
