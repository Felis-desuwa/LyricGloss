using LyricGloss.Core.Interop;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 按了播放键之后先翻、等 Apple Music 的 SMTC 追上来（实测它当场执行、报状态晚 10 秒）。
/// 这里错了不报错，只会让歌词条的播放键翻来翻去，或者停在一个假状态上。
/// </summary>
public class PlaybackExpectationTests
{
    /// <summary>没按过播放键：SMTC 报什么就是什么。</summary>
    [Fact]
    public void 没在等时照单全收()
    {
        var e = new PlaybackExpectation();
        Assert.Equal(PlaybackVerdict.Accept, e.Judge(true, 0));
        Assert.Equal(PlaybackVerdict.Accept, e.Judge(false, 100));
    }

    /// <summary>
    /// 按了暂停，之后 10 秒里 SMTC 一直报「在放」（实测）：全都不采信，
    /// 否则每秒一次的轮询会把刚翻过去的播放键又翻回来。
    /// </summary>
    [Fact]
    public void 等待期间的旧状态不采信()
    {
        var e = new PlaybackExpectation();
        e.Expect(playing: false, nowMs: 1_000);

        for (var t = 1_000L; t < 11_000; t += 1_000)
        {
            Assert.Equal(PlaybackVerdict.Stale, e.Judge(true, t));
        }

        Assert.Equal(false, e.Expected);
    }

    /// <summary>它报出我们等的那个状态就算确认，记下晚了多久，之后不再拦。</summary>
    [Fact]
    public void 报出新状态就确认并记下等了多久()
    {
        var e = new PlaybackExpectation();
        e.Expect(playing: false, nowMs: 1_000);
        Assert.Equal(PlaybackVerdict.Stale, e.Judge(true, 5_000));

        Assert.Equal(PlaybackVerdict.Confirmed, e.Judge(false, 10_978));
        Assert.Equal(9_978, e.LastWaitMs);
        Assert.Null(e.Expected);

        // 确认之后用户在 Apple Music 里又点了播放：照它报的算，不再当成旧状态拦下。
        Assert.Equal(PlaybackVerdict.Accept, e.Judge(true, 12_000));
    }

    /// <summary>
    /// 等满 12 秒它还报旧状态：当命令没生效（Apple Music 接受了却没照做），退回按它报的算。
    /// 不设上限的话，界面会永远停在一个假状态上。
    /// </summary>
    [Fact]
    public void 等太久就当命令没生效()
    {
        var e = new PlaybackExpectation();
        e.Expect(playing: true, nowMs: 0);

        Assert.Equal(PlaybackVerdict.Stale, e.Judge(false, PlaybackExpectation.WindowMs - 1));
        Assert.Equal(PlaybackVerdict.Expired, e.Judge(false, PlaybackExpectation.WindowMs));
        Assert.Null(e.Expected);
        Assert.Equal(PlaybackVerdict.Accept, e.Judge(false, PlaybackExpectation.WindowMs + 1));
    }

    /// <summary>连按两下：以最后一下为准、重新计时（播放 → 暂停，等的是「暂停」）。</summary>
    [Fact]
    public void 连按两下以最后一下为准()
    {
        var e = new PlaybackExpectation();
        e.Expect(playing: true, nowMs: 0);
        e.Expect(playing: false, nowMs: 2_000);

        Assert.Equal(PlaybackVerdict.Stale, e.Judge(true, 13_000));
        Assert.Equal(PlaybackVerdict.Confirmed, e.Judge(false, 13_500));
        Assert.Equal(11_500, e.LastWaitMs);
    }

    [Fact]
    public void 换了会话就不再等()
    {
        var e = new PlaybackExpectation();
        e.Expect(playing: false, nowMs: 0);
        e.Clear();

        Assert.Equal(PlaybackVerdict.Accept, e.Judge(true, 100));
    }
}
