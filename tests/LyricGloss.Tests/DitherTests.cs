using LyricGloss.Core.Rendering;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 抖动噪点。
///
/// 这一批钉的东西有个共同点：**错了不会当场报错，只会让人觉得「这个窗口哪里怪怪的」**。
/// 均值偏了就是整面背景被悄悄提亮或压暗；振幅大了就是一层看得见的沙；
/// 振幅小了就等于没做，条纹原样还在。三种都不会有任何异常。
/// </summary>
public class DitherTests
{
    /// <summary>
    /// WPF 的直通 alpha 混色：<c>结果 = a·叠加色 + (1-a)·底色</c>。
    ///
    /// **刻意手写一遍，不去调实现里的任何东西。** 抖动的正确性完全取决于
    /// 「这张图叠上去之后底色被推了多少」，而那是混色公式说了算的 ——
    /// 复用实现的算式就只是在验证它自己等于它自己。
    /// </summary>
    private static (double Mean, double Max, double Min) Perturbation(byte[] pattern, byte baseLevel)
    {
        double sum = 0, max = double.MinValue, min = double.MaxValue;
        var count = pattern.Length / 4;

        for (var i = 0; i < count; i++)
        {
            var tone = pattern[(i * 4) + 2];        // R；黑白噪点三个通道相同
            var alpha = pattern[(i * 4) + 3] / 255.0;
            var delta = alpha * (tone - baseLevel);

            sum += delta;
            if (delta > max) max = delta;
            if (delta < min) min = delta;
        }

        return (sum / count, max, min);
    }

    /// <summary>
    /// 均值必须压在零附近。
    ///
    /// 往亮和往暗**不是对称的**：很暗的底色上，一格 alpha 的白能抬起将近一个色阶，
    /// 一格 alpha 的黑只压得下零点几。两边用同一个振幅的话整面背景会被整体提亮，
    /// 而那比原来的条纹更难发现 —— 它不显眼，但一直在。
    /// </summary>
    [Theory]
    [InlineData(8)]      // 近乎全黑的封面
    [InlineData(23)]     // #17171A，默认渐变的暗端
    [InlineData(39)]     // #27272B，默认渐变的亮端
    [InlineData(96)]
    [InlineData(160)]
    [InlineData(232)]    // 很亮的封面
    public void 噪点不会把背景整体提亮或压暗(byte baseLevel)
    {
        var (mean, _, _) = Perturbation(DitherPattern.Create(baseLevel), baseLevel);

        Assert.True(Math.Abs(mean) <= 0.2, $"底色 {baseLevel}：均值偏了 {mean:F3} 个色阶");
    }

    /// <summary>
    /// 振幅要够打散一个色阶，又不能到看得见颗粒。
    ///
    /// 下界同样重要：算出来只有 0.2 个色阶的话，抖动一点作用都没有，
    /// 而代码看起来是"做了"的 —— 那种 bug 只有拿眼睛盯着渐变才发现得了。
    /// </summary>
    [Theory]
    [InlineData(8)]
    [InlineData(23)]
    [InlineData(39)]
    [InlineData(96)]
    [InlineData(160)]
    [InlineData(232)]
    public void 振幅够打散一阶又不到看得见颗粒(byte baseLevel)
    {
        var (_, max, min) = Perturbation(DitherPattern.Create(baseLevel), baseLevel);

        Assert.True(max >= 0.7, $"底色 {baseLevel}：往亮只推得动 {max:F2} 个色阶，不够打散一阶");
        Assert.True(-min >= 0.7, $"底色 {baseLevel}：往暗只推得动 {-min:F2} 个色阶，不够打散一阶");
        Assert.True(max <= 1.8, $"底色 {baseLevel}：往亮推了 {max:F2} 个色阶，会看见沙");
        Assert.True(-min <= 1.8, $"底色 {baseLevel}：往暗推了 {-min:F2} 个色阶，会看见沙");
    }

    /// <summary>
    /// 同一个底色永远给出同一张图。
    ///
    /// 每次重算换一批的话，切歌那 800ms 的配色过渡里整面背景会跟着沙沙动一下 ——
    /// 而配色过渡恰恰是这个窗口最招牌的一个观感。
    /// </summary>
    [Fact]
    public void 同一个底色每次都给出同一张图() =>
        Assert.Equal(DitherPattern.Create(39), DitherPattern.Create(39));

    [Fact]
    public void 噪点只有黑白两色()
    {
        // 带颜色的噪点会在背景上留下一层彩色的沙。三个通道必须逐字节相同。
        var pattern = DitherPattern.Create(39);

        Assert.Equal(DitherPattern.Size * DitherPattern.Size * 4, pattern.Length);

        for (var i = 0; i < pattern.Length; i += 4)
        {
            Assert.Equal(pattern[i], pattern[i + 1]);
            Assert.Equal(pattern[i], pattern[i + 2]);
            Assert.True(pattern[i] is 0 or 255, $"第 {i / 4} 个像素是 {pattern[i]}，不是纯黑或纯白");
        }
    }

    /// <summary>
    /// 纯黑与纯白底色上不许炸开。
    ///
    /// 那两个是「往一个方向根本推不动」的极端：余量为 0 时把需要的 alpha 一路算下去
    /// 会得到几百格，于是**能动的那一侧**会被推出十几个色阶，背景直接变成一片雪花。
    /// 这条边界不会在正常封面上出现，所以只能靠测试守。
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(255)]
    public void 纯黑与纯白底色上噪点不会炸开(byte baseLevel)
    {
        var (mean, max, min) = Perturbation(DitherPattern.Create(baseLevel), baseLevel);

        Assert.True(max <= 1.8, $"底色 {baseLevel}：往亮推了 {max:F2} 个色阶");
        Assert.True(-min <= 1.8, $"底色 {baseLevel}：往暗推了 {-min:F2} 个色阶");
        Assert.True(Math.Abs(mean) <= 1.0, $"底色 {baseLevel}：均值偏了 {mean:F3} 个色阶");
    }
}
