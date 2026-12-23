using LyricGloss.Core.Lyrics;
using LyricGloss.Overlay;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 歌词页开着、两句之间判不出高亮时，本机档案凭什么放开「停在刚唱过的那一句」。
///
/// 这里错了不报错：放早了，歌词条会抢在 Apple Music 高亮之前带着「≈」换到下一句（硬约束 3）；
/// 放了又收回，歌词条会从新的一句倒跳回旧的那句。两种都只在真机上、句间那零点几秒里看得见。
/// </summary>
public sealed class BarHoldReleaseTests
{
    private static Func<int, AnchorBasis> Basis(params AnchorBasis[] perLine) =>
        i => i >= 0 && i < perLine.Length ? perLine[i] : AnchorBasis.None;

    private const AnchorBasis L = AnchorBasis.Learned;
    private const AnchorBasis T = AnchorBasis.Ttml;
    private const AnchorBasis N = AnchorBasis.None;

    [Fact]
    public void 下一句只有TTML补的起点时不放开停留()
    {
        // 停在第 3 句；第 4 句没学到，是 TTML 补的。留一法回放里 TTML 补的起点 5.5% 比学到的早，
        // 拿它推翻实时停留就是在 Apple Music 高亮之前换行。加 TTML 之前这里是洞，同样不放。
        var basis = Basis(L, L, L, L, T, T);
        Assert.False(LyricsOverlayController.MovedPastHeld(4, TimelineConfidence.Anchored, held: 3, basis));
    }

    [Fact]
    public void 下一句是学到的起点时照常放开()
    {
        var basis = Basis(L, L, L, L, L, T);
        Assert.True(LyricsOverlayController.MovedPastHeld(4, TimelineConfidence.Anchored, held: 3, basis));
    }

    [Fact]
    public void 放开之后走进TTML补的下一句不会收回()
    {
        // 第 4 句学到、第 5 句 TTML 补：位置在第 4 句时放开了；走进第 5 句时若只看推算行自己那一端，
        // 判据变回 false，停留会重新接管、歌词条倒跳回第 3 句。
        var basis = Basis(L, L, L, L, L, T, T);
        Assert.True(LyricsOverlayController.MovedPastHeld(4, TimelineConfidence.Anchored, held: 3, basis));
        Assert.True(LyricsOverlayController.MovedPastHeld(5, TimelineConfidence.Anchored, held: 3, basis));
        Assert.True(LyricsOverlayController.MovedPastHeld(6, TimelineConfidence.Anchored, held: 3, basis));
    }

    [Fact]
    public void 隔着一句TTML补的之后遇到学到的起点才放开()
    {
        var basis = Basis(L, L, L, L, T, L);
        Assert.False(LyricsOverlayController.MovedPastHeld(4, TimelineConfidence.Anchored, held: 3, basis));
        Assert.True(LyricsOverlayController.MovedPastHeld(5, TimelineConfidence.Anchored, held: 3, basis));
    }

    [Fact]
    public void 不确定或没越过停住那句时不放开()
    {
        var basis = Basis(L, L, L, L, L, L);
        // Stale 的意思恰恰是「不知道走到哪了」，拿它否决实时观测没有道理。
        Assert.False(LyricsOverlayController.MovedPastHeld(4, TimelineConfidence.Stale, held: 3, basis));
        Assert.False(LyricsOverlayController.MovedPastHeld(4, TimelineConfidence.Unknown, held: 3, basis));
        Assert.False(LyricsOverlayController.MovedPastHeld(3, TimelineConfidence.Anchored, held: 3, basis));
        Assert.False(LyricsOverlayController.MovedPastHeld(2, TimelineConfidence.Anchored, held: 3, basis));
        // 没起点的行（N）同样不算。
        Assert.False(LyricsOverlayController.MovedPastHeld(4, TimelineConfidence.Anchored, held: 3, Basis(L, L, L, L, N)));
    }

    [Fact]
    public void 忘掉时间轴只认实时歌词页正在喂的那份指纹()
    {
        // 「显示译文」关着时 _hasLiveHost 不更新；学习器手上那份可能是关歌词页之前那首。
        // 只有它正是实时歌词页喂着的那份时，才算「正在放的这首」，否则删掉的是别的歌的时间轴。
        Assert.True(LyricsOverlayController.LearnerIsLive("FP-Y", "FP-Y"));
        Assert.False(LyricsOverlayController.LearnerIsLive("FP-Y", string.Empty));
        Assert.False(LyricsOverlayController.LearnerIsLive("FP-Y", "FP-X"));
        Assert.False(LyricsOverlayController.LearnerIsLive(string.Empty, string.Empty));
    }
}
