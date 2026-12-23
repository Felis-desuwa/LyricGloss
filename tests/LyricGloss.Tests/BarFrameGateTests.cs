using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Overlay;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 歌词条的出帧判重。
///
/// 错了不报错，只会让窗口挂着一句**别的歌**的歌词：判重跟"上次算出来的"比而不是跟
/// "窗口上画着的"比，藏着期间算过的帧在重新露出来时会被当成"已经画过"跳掉。
/// 实测 2026-09-18，封面是新歌、歌词是关掉之前那首，一直挂到下一次换歌。
/// </summary>
public class BarFrameGateTests
{
    private static readonly TrackInfo Song = new("Tokyo", "Shunji Fujii & EVO+", "Ad:House 14");

    private static LyricFrame Line(string text, int index) => new(
        Song, text, string.Empty, index, LyricSourceKind.Live, TimelineConfidence.Anchored, IsPlaying: true);

    private static LyricFrame TrackOnly() => new(
        Song, string.Empty, string.Empty, -1, LyricSourceKind.None, TimelineConfidence.Unknown,
        IsPlaying: true, Notice: "这首还没听过");

    [Fact]
    public void 内容没变就不重画()
    {
        var gate = new BarFrameGate();
        Assert.True(gate.Admit(Line("a", 0), visible: true));
        Assert.False(gate.Admit(Line("a", 0), visible: true));
        Assert.True(gate.Admit(Line("b", 1), visible: true));
    }

    [Fact]
    public void 藏着时算过的帧重新露出来时一定要画()
    {
        var gate = new BarFrameGate();
        Assert.True(gate.Admit(Line("上一首的第一句", 0), visible: true));

        // 关掉「显示译文」期间切歌：照样出帧，但不画。
        Assert.False(gate.Admit(TrackOnly(), visible: false));

        // 重新打开，第一帧恰好与藏着时的最后一帧相同 —— 窗口上还是上一首那句，必须画。
        Assert.True(gate.Admit(TrackOnly(), visible: true));
        Assert.False(gate.Admit(TrackOnly(), visible: true));
    }

    [Fact]
    public void 换窗口或切歌之后第一帧无论如何都画()
    {
        // 新窗口上什么都没画过；即便这一帧恰好就是 Idle 也不能跳。
        var gate = new BarFrameGate();
        Assert.True(gate.Admit(LyricFrame.Idle, visible: true));

        gate.Reset();
        Assert.True(gate.Admit(LyricFrame.Idle, visible: true));
    }

    /// <summary>
    /// 只差副歌标记的两帧也要重画：用户在设置里切副歌红光、同一行号换了指纹，
    /// 文字一个字没变，判重却挡住的话，光要等到下一句才亮 / 才灭。
    /// 这条同时钉住「IsChorus 是值类型字段、参与记录相等」—— 换成数组会每拍都判成变了。
    /// </summary>
    [Fact]
    public void 只差副歌标记也要重画()
    {
        var gate = new BarFrameGate();
        var verse = Line("a", 3);
        var chorus = verse with { IsChorus = true };

        Assert.True(gate.Admit(verse, visible: true));
        Assert.True(gate.Admit(chorus, visible: true));
        Assert.False(gate.Admit(chorus with { }, visible: true));
        Assert.True(gate.Admit(verse, visible: true));
    }

    [Fact]
    public void 去掉歌词时副歌标记一起清掉()
    {
        var chorus = Line("a", 3) with { IsChorus = true };
        Assert.False(chorus.WithoutLyric().IsChorus);
        Assert.False(LyricFrame.Idle.IsChorus);
    }

    [Fact]
    public void 藏着时也记下最后一帧给别处判来源()
    {
        // RefreshBarIfOffline 靠它判断"现在是不是实时来源"。
        var gate = new BarFrameGate();
        gate.Admit(Line("a", 0), visible: false);
        Assert.Equal(LyricSourceKind.Live, gate.Last.Source);
    }
}
