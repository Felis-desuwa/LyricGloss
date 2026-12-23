namespace LyricGloss.Core.Rendering;

/// <summary>一个不带 alpha 的颜色。Core 里刻意不用 WPF 的 Color，保持这层可以被纯算法测试。</summary>
public readonly record struct Rgb(byte R, byte G, byte B)
{
    public static readonly Rgb Black = new(0, 0, 0);
    public static readonly Rgb White = new(255, 255, 255);

    public override string ToString() => $"#{R:X2}{G:X2}{B:X2}";
}

/// <summary>
/// 颜色的几个纯计算。
///
/// 从 <c>AdaptiveStyle</c> 挪出来的：叠加层判"该用白字还是黑字"用的是这套判据，
/// 歌词条给封面取色时判"这个背景上文字读不读得清"必须用**同一套**。
/// 各写一份的话，两个界面对"够不够清楚"会慢慢给出不同的答案，而没人会注意到是什么时候开始的。
/// </summary>
public static class ColorMath
{
    /// <summary>WCAG AA 正文对比度门槛。</summary>
    public const double MinContrastRatio = 4.5;

    /// <summary>WCAG 相对亮度。</summary>
    public static double RelativeLuminance(byte r, byte g, byte b)
    {
        static double Channel(byte value)
        {
            var v = value / 255.0;
            return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(r)) + (0.7152 * Channel(g)) + (0.0722 * Channel(b));
    }

    public static double RelativeLuminance(Rgb color) => RelativeLuminance(color.R, color.G, color.B);

    public static double ContrastRatio(double luminanceA, double luminanceB)
    {
        var (lighter, darker) = luminanceA > luminanceB ? (luminanceA, luminanceB) : (luminanceB, luminanceA);
        return (lighter + 0.05) / (darker + 0.05);
    }

    public static double ContrastRatio(Rgb a, Rgb b) =>
        ContrastRatio(RelativeLuminance(a), RelativeLuminance(b));

    /// <summary><paramref name="over"/> 以 <paramref name="alpha"/> 的不透明度盖在 <paramref name="under"/> 上。</summary>
    public static Rgb Blend(Rgb under, Rgb over, double alpha)
    {
        var a = Math.Clamp(alpha, 0, 1);
        return new Rgb(
            (byte)Math.Round((over.R * a) + (under.R * (1 - a))),
            (byte)Math.Round((over.G * a) + (under.G * (1 - a))),
            (byte)Math.Round((over.B * a) + (under.B * (1 - a))));
    }

    /// <summary>
    /// 把颜色往黑或往白推，直到相对亮度接近 <paramref name="targetLuminance"/>。
    ///
    /// 用来把封面的主色压成能当背景的浓度 —— 直接拿原色当背景，
    /// 亮封面上会白得刺眼、暗封面上会糊成一团，两种都读不清字。
    /// 混合而不是等比缩放各通道：缩放会让色相在极端处漂掉，混合保得住。
    /// </summary>
    public static Rgb TowardLuminance(Rgb color, double targetLuminance)
    {
        var current = RelativeLuminance(color);
        if (Math.Abs(current - targetLuminance) < 0.005) return color;

        var toward = current > targetLuminance ? Rgb.Black : Rgb.White;

        // 亮度对混合比例不是线性的，二分十几次就足够贴近，比解析求解好懂得多。
        double low = 0, high = 1;
        var result = color;
        for (var i = 0; i < 16; i++)
        {
            var mid = (low + high) / 2;
            result = Blend(color, toward, mid);
            var luminance = RelativeLuminance(result);

            if (current > targetLuminance)
            {
                if (luminance > targetLuminance) low = mid;
                else high = mid;
            }
            else
            {
                if (luminance < targetLuminance) low = mid;
                else high = mid;
            }
        }

        return result;
    }

    /// <summary>0（灰）到 1（纯色）。用 HSV 的定义：(max - min) / max。</summary>
    public static double Saturation(Rgb color)
    {
        var max = Math.Max(color.R, Math.Max(color.G, color.B));
        if (max == 0) return 0;

        var min = Math.Min(color.R, Math.Min(color.G, color.B));
        return (max - min) / (double)max;
    }

    /// <summary>色相，0–360 度。灰色返回 0。</summary>
    public static double Hue(Rgb color)
    {
        double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;

        if (delta < 1e-6) return 0;

        double hue;
        if (max == r) hue = 60 * (((g - b) / delta) % 6);
        else if (max == g) hue = 60 * (((b - r) / delta) + 2);
        else hue = 60 * (((r - g) / delta) + 4);

        return hue < 0 ? hue + 360 : hue;
    }

    /// <summary>两个色相之间的最短夹角，0–180。</summary>
    public static double HueDistance(double a, double b)
    {
        var diff = Math.Abs(a - b) % 360;
        return diff > 180 ? 360 - diff : diff;
    }
}
