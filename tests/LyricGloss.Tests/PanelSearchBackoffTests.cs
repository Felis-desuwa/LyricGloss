using LyricGloss.Core.Interop;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 找歌词面板的节流。
///
/// 错了不会报错：节流太松等于没做，Apple Music 切歌重建时我们照样一拍一次翻它整棵树；
/// 太紧（或者搜到之后忘了复位）则是打开歌词页之后要等好几秒才接上实时歌词，
/// 用户只会觉得「这个程序反应慢」。
/// </summary>
public class PanelSearchBackoffTests
{
    [Fact]
    public void 第一次启动时立刻就可以搜()
    {
        // 冷启动时没有理由等：用户打开程序就是想马上看到歌词。
        Assert.True(new PanelSearchBackoff().MayAttempt(0));
    }

    [Fact]
    public void 面板刚消失时先等半秒再搜()
    {
        var backoff = new PanelSearchBackoff();
        backoff.OnPanelLost(nowMs: 10_000);

        Assert.False(backoff.MayAttempt(10_000));
        Assert.False(backoff.MayAttempt(10_499));
        Assert.True(backoff.MayAttempt(10_500));
    }

    [Fact]
    public void 一直搜不到就逐次加倍直到上限()
    {
        var backoff = new PanelSearchBackoff();
        var now = 0L;
        var delays = new List<long>();

        for (var i = 0; i < 7; i++)
        {
            backoff.OnMissing(now);
            delays.Add(backoff.NotBeforeMs - now);
            now = backoff.NotBeforeMs;
        }

        Assert.Equal(new long[] { 500, 1000, 2000, 4000, 4000, 4000, 4000 }, delays);
    }

    [Fact]
    public void 搜到之后复位下次消失又从半秒开始()
    {
        // 忘了复位的话，听过几首歌之后每次切歌都要等满 4 秒才接回实时歌词。
        var backoff = new PanelSearchBackoff();
        for (var i = 0; i < 5; i++) backoff.OnMissing(0);

        backoff.OnFound();
        Assert.True(backoff.MayAttempt(0));

        backoff.OnMissing(1_000);
        Assert.Equal(1_500, backoff.NotBeforeMs);
    }

    [Fact]
    public void 显示没有歌词时一秒看一次不往上退避()
    {
        // 歌词页是开着的，只是这首没词。退避到 4 秒的话，切到下一首有词的歌时开头几句就没了。
        var backoff = new PanelSearchBackoff();
        var now = 0L;
        for (var i = 0; i < 6; i++)
        {
            backoff.OnUnavailable(now);
            Assert.Equal(now + PanelSearchBackoff.UnavailableRecheckMs, backoff.NotBeforeMs);
            now = backoff.NotBeforeMs;
        }

        // 提示没了（歌词页关了）：从这一秒往上接着退避，而不是回到半秒。
        backoff.OnMissing(now);
        Assert.Equal(now + 2 * PanelSearchBackoff.UnavailableRecheckMs, backoff.NotBeforeMs);
    }
}
