using LyricGloss.Core.Rendering;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 放不下时滚动（「读完停住」，设计稿「歌词条 · 放不下时滚动」A，选定）的节奏。
/// 期望值按画布上的数手写：句首停 1 秒、每秒 45 DIP、走到句尾停住、被遮住的一侧渐隐 20。
/// 不照抄实现里的式子 —— 拿实现算期望值的测试，实现错了它照样绿。
/// </summary>
public class MarqueeMathTests
{
    [Fact]
    public void 参数与画布一致()
    {
        Assert.Equal(1.0, MarqueeMath.LeadSeconds);
        Assert.Equal(45, MarqueeMath.Speed);
        Assert.Equal(20, MarqueeMath.Fade);
    }

    /// <summary>放得下（或者只差零点几 DIP 的取整误差）就一点都不动，也不渐隐、不要帧。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(0.4)]
    [InlineData(-30)]
    [InlineData(double.NaN)]
    public void 放得下就不动(double overflow)
    {
        Assert.False(MarqueeMath.Scrolls(overflow));
        Assert.Equal(0, MarqueeMath.Offset(overflow, 10));
        Assert.False(MarqueeMath.Moving(overflow, 0));
        Assert.Equal((0d, 0d), MarqueeMath.Fades(overflow, 0));
    }

    [Fact]
    public void 句首先停一秒再走()
    {
        Assert.Equal(0, MarqueeMath.Offset(100, 0));
        Assert.Equal(0, MarqueeMath.Offset(100, 0.99));
        Assert.Equal(0, MarqueeMath.Offset(100, 1.0));
        Assert.Equal(45, MarqueeMath.Offset(100, 2.0), 9);
        Assert.Equal(22.5, MarqueeMath.Offset(100, 1.5), 9);

        // 停着的这一秒也算「在动」：要帧，不然定时器停了就再也走不起来。
        Assert.True(MarqueeMath.Moving(100, 0.5));
    }

    /// <summary>
    /// 走到句尾就停在那儿：不回头、不循环、不再要帧。挪的量永远不超过放不下的那一截 ——
    /// 超了就是把句尾拖进这一行的中间、右边空出一块。
    /// </summary>
    [Fact]
    public void 匀速走到句尾就停住不回头()
    {
        // 100 DIP 要走 100/45 ≈ 2.222 秒，加上句首那 1 秒。
        Assert.Equal(100, MarqueeMath.Offset(100, 3.3), 9);
        Assert.Equal(100, MarqueeMath.Offset(100, 60), 9);
        Assert.Equal(100, MarqueeMath.Offset(100, 3600), 9);

        Assert.True(MarqueeMath.Moving(100, 3.2));
        Assert.False(MarqueeMath.Moving(100, 3.23));
        Assert.False(MarqueeMath.Moving(100, 60));

        var previous = 0.0;
        for (var t = 0.0; t < 10; t += 0.03)
        {
            var offset = MarqueeMath.Offset(100, t);
            Assert.True(offset >= previous, $"{t:F2} 秒时往回走了：{previous:F2} → {offset:F2}");
            Assert.True(offset <= 100);
            previous = offset;
        }
    }

    /// <summary>
    /// 只在那一侧真有字被遮住时才渐隐：没开始走时左边是句首、一点不隐；走到头时右边是句尾、一点不隐。
    /// 宽度随遮住的量长到 20 为止，开始走那一下不会突然冒出一截渐隐。
    /// </summary>
    [Fact]
    public void 渐隐只在被遮住的那一侧()
    {
        Assert.Equal((0d, 20d), MarqueeMath.Fades(100, 0));
        Assert.Equal((10d, 20d), MarqueeMath.Fades(100, 10));
        Assert.Equal((20d, 20d), MarqueeMath.Fades(100, 50));
        Assert.Equal((20d, 5d), MarqueeMath.Fades(100, 95));
        Assert.Equal((20d, 0d), MarqueeMath.Fades(100, 100));

        // 放不下的只有一点点：两边加起来也不超过那一点。
        Assert.Equal((0d, 8d), MarqueeMath.Fades(8, 0));
    }

    /// <summary>
    /// 副歌光照整句算、跟着字平移；被遮住的字周围不该亮，所以光在被遮住的那一侧收到行边、跟字一起渐隐。
    /// 没有字被遮住的那一侧照旧往外晕开整圈（72）。收进来是随遮住的量连续的：开始走的那一刻不会整截切掉。
    /// </summary>
    [Fact]
    public void 光在被遮住的那一侧收到行边()
    {
        const double Width = 300, Overflow = 100, Reach = 72;

        // 还没走：左边整圈光晕露着；右边有字被遮住，收到行边、渐隐 20。
        Assert.Equal((-72d, 300d, 0d, 20d), MarqueeMath.GlowWindow(Width, Overflow, 0, Reach));

        // 走了 20：左边遮住了 20，光晕往里收了 20；右边还遮着 80（比整圈光晕宽），仍收在行边。
        Assert.Equal((-52d, 300d, 20d, 20d), MarqueeMath.GlowWindow(Width, Overflow, 20, Reach));

        // 走了 50：右边只剩 50 被遮住，那一侧的光晕往外放回来 22。
        Assert.Equal((-22d, 322d, 20d, 20d), MarqueeMath.GlowWindow(Width, Overflow, 50, Reach));

        // 走到头：左边收到行边，右边是句尾、整圈光晕露出来。
        Assert.Equal((0d, 372d, 20d, 0d), MarqueeMath.GlowWindow(Width, Overflow, 100, Reach));

        // 不滚的行：整圈光晕原样，不挂遮罩。
        Assert.Equal((-72d, 372d, 0d, 0d), MarqueeMath.GlowWindow(Width, 0, 0, Reach));
    }
}
