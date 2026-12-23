using System.IO;
using LyricGloss.Bar;
using LyricGloss.Core.Audio;
using LyricGloss.Overlay;
using LyricGloss.Settings;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 歌词条右上角的「×」：只在本次运行里收起。
///
/// 原来它就是托盘那个「显示译文」总开关：提示写「隐藏歌词条」，实际把 enabled=false 落了盘 ——
/// 重启之后歌词条照样不出来、也没有任何提示；托管藏着的 Apple Music 被还成最小化；环回捕获以总开关为前提，
/// 「边听边记住歌曲结构」跟着一起停。用户的 settings.json 里就是 enabled=false，日志里查不出是谁关的。
/// 这些都不报错，只会让人觉得「程序坏了」。
/// </summary>
public class BarSessionTests
{
    [Fact]
    public void 点叉只在本次运行里收起_总开关不动_重启之后照常显示()
    {
        var settings = TestSettings.Create();
        settings.Enabled = true;
        settings.Save();
        var session = new BarSession(settings);

        session.Hide("歌词条×");

        Assert.True(session.Hidden);
        Assert.True(settings.Enabled);
        Assert.False(LyricsOverlayController.BarShouldShow(
            settings.Enabled, session.Hidden, autoHideWhenPaused: true, playing: true, hasTrack: true));

        // 收着 = 没有歌词条：频谱与认底鼓不要（不为看不见的东西读系统音频），
        // 结构学习不看歌词条、照学（原来总开关一关它就停了）。
        var hidden = LyricsOverlayController.LoopbackDemandFor(settings.Enabled, barMode: true, session.Hidden,
            playing: true, barSpectrum: true, learnStructure: true, barMotion: true);
        Assert.False(hidden.Spectrum);
        Assert.False(hidden.Kicks);
        Assert.True(hidden.Structure);

        // 对照：同样的条件、没收着时三路都要 —— 否则上面三条可能只是别的条件恒真恒假。
        var shown = LyricsOverlayController.LoopbackDemandFor(settings.Enabled, barMode: true, hiddenForSession: false,
            playing: true, barSpectrum: true, learnStructure: true, barMotion: true);
        Assert.True(shown.Spectrum);
        Assert.True(shown.Kicks);
        Assert.True(shown.Structure);

        // 「重启」：盘上的总开关仍是开的，新的一次运行里歌词条没收着、照常露出来。
        var restarted = TestSettings.Reload(settings);
        Assert.True(restarted.Enabled);
        var next = new BarSession(restarted);
        Assert.False(next.Hidden);
        Assert.True(LyricsOverlayController.BarShouldShow(
            restarted.Enabled, next.Hidden, restarted.BarAutoHideWhenPaused, playing: true, hasTrack: true));
    }

    [Fact]
    public void 第一次点叉才提示去哪叫回_而且记在盘上()
    {
        // 「×」之后歌词条去了哪、怎么叫回来，第一次点的人不知道；说过一次就别每次都说。
        var settings = TestSettings.Create();
        var session = new BarSession(settings);

        Assert.Equal(BarHideResult.HiddenFirstTime, session.Hide("歌词条×"));
        Assert.Equal(BarHideResult.AlreadyHidden, session.Hide("歌词条×"));

        Assert.True(session.Show("托盘"));
        Assert.Equal(BarHideResult.Hidden, session.Hide("歌词条×"));

        var restarted = TestSettings.Reload(settings);
        Assert.True(restarted.BarCloseNoticeAcknowledged);
        Assert.Equal(BarHideResult.Hidden, new BarSession(restarted).Hide("歌词条×"));
    }

    [Fact]
    public void 叫回之后歌词条照常显示_没收着时叫回是空操作()
    {
        var settings = TestSettings.Create();
        var session = new BarSession(settings);

        Assert.False(session.Show("托盘"));

        session.Hide("歌词条×");
        Assert.True(session.Show("托盘"));
        Assert.False(session.Hidden);
        Assert.True(LyricsOverlayController.BarShouldShow(
            enabled: true, session.Hidden, autoHideWhenPaused: false, playing: false, hasTrack: false));
    }

    [Fact]
    public void 收着的歌词条不管放没放歌都不露出来()
    {
        Assert.False(LyricsOverlayController.BarShouldShow(
            enabled: true, hiddenForSession: true, autoHideWhenPaused: false, playing: true, hasTrack: true));
        Assert.False(LyricsOverlayController.BarShouldShow(
            enabled: true, hiddenForSession: true, autoHideWhenPaused: true, playing: true, hasTrack: true));

        // 对照：总开关与暂停自动隐藏照旧。
        Assert.False(LyricsOverlayController.BarShouldShow(
            enabled: false, hiddenForSession: false, autoHideWhenPaused: false, playing: true, hasTrack: true));
        Assert.False(LyricsOverlayController.BarShouldShow(
            enabled: true, hiddenForSession: false, autoHideWhenPaused: true, playing: false, hasTrack: true));
        Assert.True(LyricsOverlayController.BarShouldShow(
            enabled: true, hiddenForSession: false, autoHideWhenPaused: true, playing: true, hasTrack: true));
    }

    [Fact]
    public void 测试进程里的配置文件不是用户真实那份()
    {
        // 「藏起 Apple Music」「点叉」的测试都会 Save。真实的 settings.json 里存着用户此刻是不是藏着
        // Apple Music、原位在哪 —— 测试写进去就是给他造一个找不回来的窗口。TestSetup 把它指到临时目录。
        var real = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LyricGloss", "settings.json");

        Assert.NotEqual(Path.GetFullPath(real), Path.GetFullPath(AppSettings.FilePath), StringComparer.OrdinalIgnoreCase);
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), Path.GetFullPath(AppSettings.FilePath), StringComparison.OrdinalIgnoreCase);
    }
}
