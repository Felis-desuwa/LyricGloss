using LyricGloss.Core.Rendering;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 一句字按哪个方向排（<see cref="TextDirection"/>）与从右到左的滚动（<see cref="MarqueeMath.HiddenLeft"/>）。
/// 判错了不报错：字形照样对，只是句末的句号跑到句首那一头、放不下时露的是后半句。
/// 句子都是自己写的占位句，不是任何歌的歌词。
/// </summary>
public class TextDirectionTests
{
    [Theory]
    [InlineData("שלום לך, חבר טוב.")]                   // 希伯来
    [InlineData("السلام عليكم، يا صديقي!")]            // 阿拉伯
    [InlineData("پنجره را باز کن")]                     // 波斯
    [InlineData("ܫܠܡܐ")]                                // 叙利亚
    [InlineData("ދިވެހި")]                              // 它拿
    [InlineData("ߒߞߏ")]                                 // 恩科
    [InlineData("\uD83A\uDD00\uD83A\uDD23")]             // 阿德拉姆（基本平面之外，一个字两个 UTF-16 单元）
    [InlineData("\u08A0\u08A1")]                         // 阿拉伯扩展 A
    [InlineData("\uFB2A\uFB4B")]                         // 希伯来表现形式
    [InlineData("\uFE8D\uFEDF")]                         // 阿拉伯表现形式 B
    [InlineData("\uFDFA")]                               // 阿拉伯表现形式 A 里的一整个词
    [InlineData("123 (…) — שלום hello")]                 // 数字、标点、空白都不定方向
    [InlineData("٣ مرات")]                               // 阿拉伯数字本身也不定，后面的字母定
    [InlineData("♪ \uD83C\uDFB5 مرحبا")]                // 音符、表情
    [InlineData("\u2068hello\u2069 שלום")]               // 隔离符里的英文不算
    [InlineData("\u2068a \u2067b\u2069 c\u2069 שלום")]   // 套着的隔离符：配对的那个才算完
    [InlineData("\u2069שלום")]                           // 没有开头的结束符什么都不是
    [InlineData("\u2067abc\nשלום")]                      // 没配上对的到这一段为止
    [InlineData("\u200F… hello")]                        // RLM 就是拿来定方向的
    [InlineData("\uD800שלום")]                           // 半个代理对：当没看见
    public void 从右到左(string text) => Assert.True(TextDirection.IsRightToLeft(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("123, 4.5 — (!)")]
    [InlineData("٣٤٥")]                                  // 只有阿拉伯数字：没有强方向
    [InlineData("We light the whole sky")]
    [InlineData("我都让门廊的灯亮着")]
    [InlineData("窓の外で揺れている")]
    [InlineData("조용히 기다렸어")]
    [InlineData("Свет на крыльце")]
    [InlineData("สวัสดี")]
    [InlineData("hello שלום")]                           // 第一个强方向字符说了算，不看多数
    [InlineData("（你好）مرحبا")]
    [InlineData("\u2067שלום\u2069 hello")]               // 隔离符里的希伯来语不算
    [InlineData("\u2067שלום")]                           // 没配上对：一直到段落末尾都在里面
    [InlineData("\u200Eשלום")]                           // LRM
    [InlineData("५ \uD83A\uDD00")]                       // 天城文数字是强方向（从左到右）
    public void 从左到右(string? text) => Assert.False(TextDirection.IsRightToLeft(text));

    /// <summary>变音符跟着字母走，自己不定方向 —— 打头是个孤零零的元音符时看后面的字母。</summary>
    [Fact]
    public void 变音符不定方向()
    {
        Assert.True(TextDirection.IsRightToLeft("\u05B8ש"));
        Assert.False(TextDirection.IsRightToLeft("\u064Ea"));
        Assert.False(TextDirection.IsRightToLeft("\u05B8 123"));
    }

    [Fact]
    public void 从右到左先露右端_走着露出左边()
    {
        Assert.Equal(300, MarqueeMath.HiddenLeft(300, 0, rightToLeft: true));
        Assert.Equal(180, MarqueeMath.HiddenLeft(300, 120, rightToLeft: true));
        Assert.Equal(0, MarqueeMath.HiddenLeft(300, 300, rightToLeft: true));
        Assert.Equal(0, MarqueeMath.HiddenLeft(300, 999, rightToLeft: true));
        Assert.Equal(300, MarqueeMath.HiddenLeft(300, double.NaN, rightToLeft: true));

        // 放得下就哪边都没遮。
        Assert.Equal(0, MarqueeMath.HiddenLeft(0, 0, rightToLeft: true));
        Assert.Equal(0, MarqueeMath.HiddenLeft(0.4, 0, rightToLeft: true));

        // 从左到右就是走过的量，一个数都不变。
        foreach (var offset in new[] { 0, 0.3, 120, 300, 999 }) Assert.Equal(offset, MarqueeMath.HiddenLeft(300, offset, rightToLeft: false));
    }

    /// <summary>同样走了这么多，从右到左的渐隐与光的边界正好是从左到右那一套的镜像。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(150)]
    [InlineData(292)]
    [InlineData(300)]
    public void 渐隐与光的边界整个镜像(double offset)
    {
        const double Width = 560, Overflow = 300, Reach = 39;
        var hidden = MarqueeMath.HiddenLeft(Overflow, offset, rightToLeft: true);

        var (left, right) = MarqueeMath.Fades(Overflow, offset);
        Assert.Equal((right, left), MarqueeMath.Fades(Overflow, hidden));

        var a = MarqueeMath.GlowWindow(Width, Overflow, offset, Reach);
        var b = MarqueeMath.GlowWindow(Width, Overflow, hidden, Reach);
        Assert.Equal((Width - a.Right, Width - a.Left, a.FadeRight, a.FadeLeft), b);
    }
}
