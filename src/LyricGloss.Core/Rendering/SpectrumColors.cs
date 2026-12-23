namespace LyricGloss.Core.Rendering;

/// <summary>
/// 频谱的强调色：封面主色的色相，提到在这张卡片上看得清的亮度。
///
/// 旧的柱子直接用正文色压淡（白色 43%），在任何封面上都是一排灰白条 ——
/// 新样式要的是「跟着封面走的一道光」：蓝封面是冰蓝、橙封面是暖橙。
///
/// 不能直接拿渐变色用：<see cref="CoverColors.GradientFrom"/> 已经被压到当背景的浓度
/// （深色档亮度约 0.055），拿它画柱子等于在背景上画背景色。这里只借它的**色相**，
/// 饱和度夹在一个不刺眼的区间里，亮度按明暗档重新定。
/// </summary>
public static class SpectrumColors
{
    /// <summary>与 <c>CoverPalette</c> 判灰的门槛一致：它判成灰的封面，这里也不凭空造一个色相。</summary>
    private const double GraySaturation = 0.12;

    /// <summary>深色卡片上强调色的相对亮度。约 4.5:1 对比度，比正文暗一档 —— 它是气氛，不是信息。</summary>
    private const double DarkTarget = 0.42;

    /// <summary>浅色卡片上的。</summary>
    private const double LightTarget = 0.11;

    /// <summary>与背景至少这么多对比度，否则再推一档。3:1 是非文字图形的可辨认下限。</summary>
    private const double MinContrast = 3.0;

    public static Rgb Accent(CoverColors colors)
    {
        var from = colors.GradientFrom;
        var to = colors.GradientTo;
        var source = ColorMath.Saturation(from) >= ColorMath.Saturation(to) ? from : to;
        var saturation = ColorMath.Saturation(source);

        var target = colors.IsDark ? DarkTarget : LightTarget;

        var tint = saturation < GraySaturation
            ? Rgb.White
            : FromHsv(ColorMath.Hue(source), Math.Clamp(saturation, 0.35, 0.65), 1.0);

        var accent = ColorMath.TowardLuminance(tint, target);

        // 两端底色都要看得清。封面很亮而 IsDark 恰好卡在门槛上时，默认亮度可能不够。
        var background = colors.IsDark ? Brighter(from, to) : Darker(from, to);
        if (ColorMath.ContrastRatio(accent, background) < MinContrast)
        {
            accent = ColorMath.TowardLuminance(tint, colors.IsDark ? 0.62 : 0.04);
        }

        return accent;
    }

    private static Rgb Brighter(Rgb a, Rgb b) =>
        ColorMath.RelativeLuminance(a) >= ColorMath.RelativeLuminance(b) ? a : b;

    private static Rgb Darker(Rgb a, Rgb b) =>
        ColorMath.RelativeLuminance(a) <= ColorMath.RelativeLuminance(b) ? a : b;

    private static Rgb FromHsv(double hue, double saturation, double value)
    {
        var c = value * saturation;
        var x = c * (1 - Math.Abs(((hue / 60) % 2) - 1));
        var m = value - c;

        var (r, g, b) = hue switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };

        return new Rgb(
            (byte)Math.Round((r + m) * 255),
            (byte)Math.Round((g + m) * 255),
            (byte)Math.Round((b + m) * 255));
    }
}
