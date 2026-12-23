using System.Windows;
using System.Windows.Controls;
using LyricGloss.Overlay;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 译文缩排。
///
/// 歌词行之间的空档只有 32px 上下，而两行 18px 的译文要 53px —— 任何需要折行的句子
/// 在原来的实现里都会被省略号砍掉半句。这几条锁住"宁可小一号也要说完整"的取舍。
/// </summary>
public class OverlayFitTests
{
    private const double Base = 18.0;

    /// <summary>一行的空档高度：18px 字号下单行约 24px，给到 30 足够放一行、放不下两行。</summary>
    private const double OneLineBudget = 30;

    [Fact]
    public void 放得下就不动字号()
    {
        Assert.Equal(Base, Fit("短句", Base, width: 300, budget: OneLineBudget));
    }

    [Fact]
    public void 一行放不下时先缩到能排成一行()
    {
        // 12 个汉字在 18px 下约 216px，塞进 190px 的宽度必然折行；
        // 空档只够一行，正确解是缩到能单行排下，而不是排两行小字后截断。
        var fitted = Fit("这是一句稍微长一点的译文", Base, width: 190, budget: OneLineBudget);

        Assert.True(fitted < Base, $"应当缩小，实际 {fitted}");
        Assert.True(fitted >= Base * 0.7, $"不该缩过下限，实际 {fitted}");
        Assert.True(Height(fitted, "这是一句稍微长一点的译文", 190) <= OneLineBudget,
            "缩完之后必须真的放得下");
    }

    [Fact]
    public void 空档够两行时不必缩()
    {
        // 同一句话，空档给到两行的高度，就该原样保留字号，让它自然折行。
        Assert.Equal(Base, Fit("这是一句稍微长一点的译文", Base, width: 190, budget: 60));
    }

    [Fact]
    public void 怎么缩都放不下就停在下限()
    {
        // 极端长句 + 极窄空档：缩到下限即止，剩下的交给省略号，
        // 不能无限缩下去把字变成看不清的一团。
        var text = string.Concat(Enumerable.Repeat("很长的译文", 20));
        var fitted = Fit(text, Base, width: 120, budget: 20);

        Assert.Equal(Math.Max(11, Base * 0.7), fitted, precision: 3);
    }

    private static double Fit(string text, double baseSize, double width, double budget) =>
        Run(() =>
        {
            var block = NewBlock(text);
            return OverlayWindow.FitFontSize(block, baseSize, width, budget);
        });

    private static double Height(double fontSize, string text, double width) =>
        Run(() =>
        {
            var block = NewBlock(text);
            block.FontSize = fontSize;
            block.Measure(new Size(width, double.PositiveInfinity));
            return block.DesiredSize.Height;
        });

    /// <summary>和 OverlayWindow.xaml 里那个 TextBlock 保持一致：会换行、超出用省略号。</summary>
    private static TextBlock NewBlock(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        TextTrimming = TextTrimming.CharacterEllipsis,
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI"),
    };

    /// <summary>
    /// WPF 控件只能在 STA 线程上建。xunit 默认是 MTA。
    /// 走 <see cref="StaThread"/> 那把全进程的锁，不跟别的窗口测试同时碰 WPF（见那边的注释）。
    /// </summary>
    private static T Run<T>(Func<T> action) => StaThread.Call(action);
}
