using System.Windows;
using System.Windows.Media;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Rendering;
using LyricGloss.Settings;
// WinForms 的隐式 using 会引入 System.Drawing.Color，这里明确用 WPF 的
using Color = System.Windows.Media.Color;
using Colors = System.Windows.Media.Colors;
using ColorConverter = System.Windows.Media.ColorConverter;

namespace LyricGloss.Overlay;

/// <summary>一次渲染所需的全部样式参数，全部是物理像素 / 已解析的画刷。</summary>
public sealed record OverlayStyle(
    double FontSize,
    Color TextColor,
    Color BackgroundColor,
    double BackgroundOpacity,
    double CornerRadius,
    bool NeedsStroke,
    double AvailableHeight);

/// <summary>
/// 自适应样式计算 —— 需求里"美观和可读性相互协调下自适应"的落点。
///
/// 三个自适应维度：
/// 1. 字号跟随高亮行的实际行高与行间空档，在窄的迷你播放器里自动变小；
/// 2. 文字明暗跟随背景亮度，保证对比度达到 WCAG AA（4.5:1）；
/// 3. 底色浓度跟随背景的杂乱程度 —— 背景干净就淡一点别碍眼，背景花就浓一点保证读得清。
/// </summary>
public static class AdaptiveStyle
{
    private const double MinFontSize = 14;
    private const double MaxFontSize = 24;

    /// <summary>
    /// 译文字号相对高亮行行高的比例。
    /// 实测 Apple Music 的歌词是 28px 行高配 21.6px 字号（比例 0.77）；
    /// 译文取 0.65 得到约 18px —— 比原文小一档形成主次，但不至于看不清。
    /// 早先用 0.52 只有 14.6px，实际使用中明显偏小。
    /// </summary>
    private const double FontSizeRatio = 0.65;

    /// <summary>WCAG AA 正文对比度门槛。与歌词条的封面取色共用同一个值。</summary>
    private const double MinContrastRatio = ColorMath.MinContrastRatio;

    public static OverlayStyle Compute(
        AppSettings settings,
        LyricSnapshot snapshot,
        Color? sampledBackground)
    {
        var current = snapshot.CurrentLine;
        var available = ComputeAvailableHeight(snapshot, settings);

        if (!settings.Adaptive)
        {
            var manualText = ParseColor(settings.TextColor, Colors.White);
            return new OverlayStyle(
                settings.FontSize,
                manualText,
                ParseColor(settings.BackgroundColor, Colors.Black),
                settings.BackgroundOpacity,
                settings.CornerRadius,
                NeedsStroke: settings.TextOutline,
                available);
        }

        // --- 字号 ---
        var lineHeight = current?.Rect.Height ?? 28;
        var fontSize = Math.Clamp(lineHeight * FontSizeRatio, MinFontSize, MaxFontSize);

        // 按"单行译文要放得下"来约束，而不是按 MaxLines 平分空档 ——
        // 绝大多数译文只有一行，按两行平分会把字号压掉一半，得不偿失。
        // 少数需要折行的长句会略微超出空档，那正是 OverflowLimit 允许的范围。
        var maxByGap = available * 0.62;
        if (maxByGap > 0) fontSize = Math.Clamp(Math.Min(fontSize, maxByGap), MinFontSize, MaxFontSize);

        // --- 配色 ---
        // 采样失败时的兜底。歌词页背景实测是浅色（亮度约 247），
        // 早先默认成深色导致选了白字，白底白字完全看不见。
        var background = sampledBackground ?? Color.FromRgb(235, 235, 238);
        var backgroundLuminance = RelativeLuminance(background);

        // 亮背景配深字，暗背景配浅字。
        var text = backgroundLuminance > 0.45
            ? Color.FromRgb(16, 16, 18)
            : Color.FromRgb(255, 255, 255);

        // 半透明底叠加后的实际背景色决定最终对比度。
        var plateColor = backgroundLuminance > 0.45 ? Colors.White : Colors.Black;
        var opacity = ComputeBackdropOpacity(backgroundLuminance);
        var effective = Blend(background, plateColor, opacity);
        var contrast = ContrastRatio(text, effective);

        // 对比度不够就加浓底色，仍不够则上描边。
        // 用户手动要求描边就无条件加；自适应只在对比度不够时补。
        var needsStroke = settings.TextOutline;
        if (contrast < MinContrastRatio)
        {
            opacity = Math.Min(0.62, opacity + 0.2);
            effective = Blend(background, plateColor, opacity);
            if (ContrastRatio(text, effective) < MinContrastRatio) needsStroke = true;
        }

        return new OverlayStyle(fontSize, text, plateColor, opacity, settings.CornerRadius, needsStroke, available);
    }

    /// <summary>
    /// 译文可用的垂直空间 = 高亮行底部到下一行顶部的空档 + 允许遮住下一行的溢出额度。
    /// 找不到下一行（高亮行是可见区最后一行）时用面板下边界兜底。
    /// </summary>
    private static double ComputeAvailableHeight(LyricSnapshot snapshot, AppSettings settings)
    {
        var current = snapshot.CurrentLine;
        if (current is null || !current.IsVisible) return 0;

        var nextTop = double.NaN;
        for (var i = current.Index + 1; i < snapshot.Lines.Count; i++)
        {
            var line = snapshot.Lines[i];
            if (!line.IsVisible) continue;
            nextTop = line.Rect.Top;
            break;
        }

        var limit = double.IsNaN(nextTop) ? snapshot.PanelRect.Bottom : nextTop + settings.OverflowLimit;
        return Math.Max(0, limit - current.Rect.Bottom - settings.Gap);
    }

    /// <summary>背景越接近中间调（最容易和文字糊在一起）底色越浓。</summary>
    private static double ComputeBackdropOpacity(double luminance)
    {
        var distanceFromExtreme = 1 - Math.Abs(luminance - 0.5) * 2;
        return 0.15 + (0.30 * distanceFromExtreme);
    }

    // 下面三个只是把 WPF 的 Color 转成 Core 里那套不依赖 UI 的表示再转调。
    // 真正的算法在 LyricGloss.Core.Rendering.ColorMath —— 歌词条的封面取色用的是同一份，
    // 两处对"够不够清楚"必须永远给出同一个答案。

    private static Rgb ToRgb(Color color) => new(color.R, color.G, color.B);

    private static Color Blend(Color under, Color over, double overAlpha)
    {
        var blended = ColorMath.Blend(ToRgb(under), ToRgb(over), overAlpha);
        return Color.FromRgb(blended.R, blended.G, blended.B);
    }

    internal static double RelativeLuminance(Color color) => ColorMath.RelativeLuminance(ToRgb(color));

    internal static double ContrastRatio(Color a, Color b) => ColorMath.ContrastRatio(ToRgb(a), ToRgb(b));

    public static Color ParseColor(string value, Color fallback)
    {
        try
        {
            return (Color)ColorConverter.ConvertFromString(value);
        }
        catch (Exception ex) when (ex is FormatException or NotSupportedException or InvalidOperationException)
        {
            return fallback;
        }
    }
}
