using LyricGloss.Overlay;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 歌词条两句之间停在刚唱过的那一句。
///
/// 实测 2026-09-18：Apple Music 在句间把高亮淡掉，叠加层那 1.2 秒宽限一过，
/// 歌词条就掉回曲目卡、显示歌名，下一句一开唱又跳回来 —— 用户反馈「很影响观感」。
/// 反方向的错同样看不出来：放得太晚，跳转之后会挂着一句早就无关的旧词。
/// </summary>
public class BarLineHoldTests
{
    private static bool Never(int _) => false;

    [Fact]
    public void 句间判不出高亮时停在刚唱过的那一句()
    {
        var hold = new BarLineHold();
        Assert.Equal(11, hold.Resolve(11, "A", 30, Never));

        // 句间空档可以很长（间奏），不设时限 —— 只要歌词页一直开着，停住就是对的。
        for (var i = 0; i < 100; i++)
        {
            Assert.Equal(11, hold.Resolve(-1, "A", 30, Never));
        }

        Assert.Equal(12, hold.Resolve(12, "A", 30, Never));
    }

    [Fact]
    public void 还没确认过任何一句时什么都不停()
    {
        // 前奏：不能凭空造出一句来。
        Assert.Equal(-1, new BarLineHold().Resolve(-1, "A", 30, Never));
    }

    [Fact]
    public void 换了一份歌词就放手()
    {
        // 换歌、换版本（主窗口 58 行 / 迷你播放器 57 行）：行号之间没有可比性。
        var hold = new BarLineHold();
        hold.Resolve(11, "A", 30, Never);

        Assert.Equal(-1, hold.Resolve(-1, "B", 30, Never));
    }

    [Fact]
    public void 行号越界就放手()
    {
        var hold = new BarLineHold();
        hold.Resolve(29, "A", 30, Never);

        Assert.Equal(-1, hold.Resolve(-1, "A", 20, Never));
    }

    [Fact]
    public void 档案确定已经唱过去了就放手()
    {
        // 歌词页被手动滚走、高亮一直判不出：推算比一句冻住的旧词更接近真相。
        var hold = new BarLineHold();
        hold.Resolve(11, "A", 30, Never);

        var asked = -1;
        Assert.Equal(-1, hold.Resolve(-1, "A", 30, held =>
        {
            asked = held;
            return true;
        }));

        // 问的必须是停住的那一行，不是 -1。
        Assert.Equal(11, asked);
    }

    [Fact]
    public void 跳转之后不再沿用()
    {
        // 往回拖进度条到前奏：上一句已经无关了，沿用它就是显示一句还没唱到的词。
        var hold = new BarLineHold();
        hold.Resolve(20, "A", 30, Never);
        hold.Clear();

        Assert.Equal(-1, hold.Resolve(-1, "A", 30, Never));
    }

    [Fact]
    public void 判出新的一行时不去查档案()
    {
        // 查档案要算位置、可能还要读库，判得出的时候没有理由付这个代价。
        var hold = new BarLineHold();
        hold.Resolve(3, "A", 30, _ => throw new InvalidOperationException("不该问"));
    }
}
