using LyricGloss.Core.Interop;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// SMTC 时间轴的本地状态（<see cref="SmtcTimelineState"/>）：换歌那一瞬读回来的还是上一首的时间轴时，
/// 位置不采信、推算出来是 0、不报跳转。
///
/// 这一批错了都不报错：歌词条闪出一帧新歌靠后的一句（还带一次换行消散、副歌开始点灯），
/// 15–20ms 后自己退回去 —— 实测 2026-10-17 的日志里约 15 次换歌出现 3 次，没人会为了测试去盯着换歌那一瞬。
/// 违反的是「只滞后、不抢跑」，所以钉在这里。
/// </summary>
public class SmtcTimelineStateTests
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 17, 13, 54, 33, TimeSpan.Zero);

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private static DateTimeOffset At(double seconds) => T0 + S(seconds);

    /// <summary>
    /// 一首放着的歌：开头采一次、之后每 10 秒采一次，最后一次在 <paramref name="untilSeconds"/>。
    /// 时长 <paramref name="spanSeconds"/>（不在存疑期，读到就是）。
    /// </summary>
    private static SmtcTimelineState Playing(double spanSeconds, double untilSeconds)
    {
        var state = new SmtcTimelineState();
        Assert.False(state.Apply(S(0), S(spanSeconds), At(0), true, 1.0, resetBaseline: true));
        for (var t = 10.0; t <= untilSeconds; t += 10)
        {
            Assert.False(state.Apply(S(t), S(spanSeconds), At(t), true, 1.0, resetBaseline: false));
        }

        if (untilSeconds % 10 != 0)
        {
            Assert.False(state.Apply(S(untilSeconds), S(spanSeconds), At(untilSeconds), true, 1.0, resetBaseline: false));
        }

        Assert.Equal(S(spanSeconds), state.Duration);
        return state;
    }

    /// <summary>
    /// 日志里那一次（13:58:09.205）原样复现：上一首 216 秒放完，换到一首 263 秒的歌，
    /// 换歌那一刻读回来的位置是上一首的曲末（216s）、时长也是上一首的。
    ///
    /// 原来这个读数直接当成新基线：推算出来是 216 秒，新歌的档案在那儿是第 40 行 —— 闪出来的就是它。
    /// 现在：推算是 0（只会晚、不会早）、时钟没有锚点（和声轮廓不拿它开一段）；
    /// 20ms 后新歌真正的位置到了，照常采信，**而且不报跳转** —— 否则「216s → 0」会被当成一次跳转，
    /// 和声轮廓记录器把新歌的开头截掉一段（或者当成单曲循环）。
    /// </summary>
    [Fact]
    public void 换歌那一瞬读到上一首的曲末_推算是0也不报跳转()
    {
        var state = Playing(spanSeconds: 216, untilSeconds: 215.6);

        state.BeginTrackChange(previousTrackKnown: true, playing: true, rate: 1.0, At(216));
        Assert.False(state.Apply(S(215.6), S(216), At(216), true, 1.0, resetBaseline: true, fromTrackChange: true));

        Assert.True(state.PositionSuspect);
        Assert.Equal(TimeSpan.Zero, state.Estimate(At(216.01), true, 1.0));
        Assert.Equal(TimeSpan.Zero, state.Estimate(At(216.5), true, 1.0));
        Assert.Equal(default, state.SampledAt); // 发出去的 PlaybackClock 因此 HasAnchor = false
        Assert.Equal(TimeSpan.Zero, state.Duration);

        // 时间轴事件把新歌的位置带来了。
        var jumped = state.Apply(S(0.015), S(263), At(216.02), true, 1.0, resetBaseline: false);
        Assert.False(jumped);
        Assert.False(state.PositionSuspect);
        Assert.Equal(At(216.02), state.SampledAt);

        var estimate = state.Estimate(At(217.02), true, 1.0);
        Assert.InRange(estimate.TotalSeconds, 1.0, 1.03);

        // 之后照常判跳转（存疑结束不等于把跳转判定关了）。
        Assert.True(state.Apply(S(120), S(263), At(218), true, 1.0, resetBaseline: false));
    }

    /// <summary>
    /// 换歌那一刻新歌的时间轴已经在了（读到 0 附近、时长是新歌的）：当场采信，不多等。
    /// 这条护的是另一侧 —— 疑得太宽的话，每次换歌歌词条都要空 1.5 秒。
    /// </summary>
    [Fact]
    public void 换歌时读到的已经是新歌的位置_当场采信()
    {
        var state = Playing(spanSeconds: 216, untilSeconds: 100);

        state.BeginTrackChange(previousTrackKnown: true, playing: true, rate: 1.0, At(105));
        state.Apply(S(0.05), S(263), At(105), true, 1.0, resetBaseline: true, fromTrackChange: true);

        Assert.False(state.PositionSuspect);
        Assert.Equal(S(0.05), state.Position);
        Assert.InRange(state.Estimate(At(106), true, 1.0).TotalSeconds, 1.04, 1.06);
    }

    /// <summary>
    /// SMTC 的 Position 是 Apple Music 上一次**上报**的值，不会自己走：上一首最后一次上报之后过了好几秒才换歌，
    /// 读回来的位置和外推值差出好几秒（不连续），但它一个 tick 都没变 —— 照样是上一首的。
    /// 只看「连不连续」的话这一种漏过去，闪出来的就是上一首最后一次上报时的那个位置。
    /// </summary>
    [Fact]
    public void 位置一点没变也算上一首的()
    {
        var state = new SmtcTimelineState();
        // 时长报不出来（0），排除「时长还是上一首的」那一条，只剩位置本身。
        state.Apply(S(120), TimeSpan.Zero, At(0), true, 1.0, resetBaseline: true);

        state.BeginTrackChange(true, true, 1.0, At(5));
        state.Apply(S(120), TimeSpan.Zero, At(5), true, 1.0, resetBaseline: true, fromTrackChange: true);

        Assert.True(state.PositionSuspect);
        Assert.Equal(TimeSpan.Zero, state.Estimate(At(5.5), true, 1.0));
    }

    /// <summary>
    /// 上一首最后几次上报我们没收到（事件会丢，见 docs/DEVELOPMENT.md 的 SMTC 那几节），读回来的位置既不等于上次采的、
    /// 也和外推值差了 2 秒 —— 但时长还是上一首的那个：同一条时间轴。
    /// </summary>
    [Fact]
    public void 时长还是上一首的也算上一首的()
    {
        var state = Playing(spanSeconds: 216, untilSeconds: 100);

        state.BeginTrackChange(true, true, 1.0, At(130));
        state.Apply(S(128), S(216), At(130), true, 1.0, resetBaseline: true, fromTrackChange: true);

        Assert.True(state.PositionSuspect);
        Assert.Equal(TimeSpan.Zero, state.Estimate(At(130.2), true, 1.0));
    }

    /// <summary>
    /// 存疑期间又来一个读数，还是上一首那条（时间轴事件先于新歌的位置又来了一次、轮询顺带采了一次）：继续不采信。
    /// 「存疑之后下一次读数一律采信」的写法在这里会把上一首的曲末放进来。
    /// </summary>
    [Fact]
    public void 存疑期间再读到上一首的也不采信()
    {
        var state = Playing(spanSeconds: 216, untilSeconds: 215.6);

        state.BeginTrackChange(true, true, 1.0, At(216));
        state.Apply(S(215.6), S(216), At(216), true, 1.0, resetBaseline: true, fromTrackChange: true);
        state.Apply(S(215.6), S(216), At(216.3), true, 1.0, resetBaseline: true);

        Assert.True(state.PositionSuspect);
        Assert.Equal(TimeSpan.Zero, state.Estimate(At(216.4), true, 1.0));
    }

    /// <summary>
    /// 原来存疑期间的读数照样拿去凑「连读两次相同」：上一首的时间轴读了两次，上一首的时长就成了这一首的，
    /// 离线挑档案时一份好档案被判成「另一个版本」（docs/DEVELOPMENT.md 2026-08-30 那条）。现在上一首的读数不碰时长。
    /// </summary>
    [Fact]
    public void 存疑期间读到的上一首时长不拿去凑连读两次()
    {
        var state = Playing(spanSeconds: 216, untilSeconds: 215.6);

        state.BeginTrackChange(true, true, 1.0, At(216));
        state.Apply(S(215.6), S(216), At(216), true, 1.0, resetBaseline: true, fromTrackChange: true);
        state.Apply(S(215.6), S(216), At(216.2), true, 1.0, resetBaseline: false);
        state.Apply(S(215.6), S(216), At(216.4), true, 1.0, resetBaseline: false);
        Assert.Equal(TimeSpan.Zero, state.Duration);

        // 新歌的时间轴：连读两次相同才采信，与原来一样。
        state.Apply(S(0.1), S(263), At(216.5), true, 1.0, resetBaseline: false);
        Assert.Equal(TimeSpan.Zero, state.Duration);
        state.Apply(S(1.1), S(263), At(217.5), true, 1.0, resetBaseline: false);
        Assert.Equal(S(263), state.Duration);
        Assert.False(state.NeedsSettle);
    }

    /// <summary>
    /// 时间轴先于曲目事件换了过来（「曲目变化常常是被晚发现的」）：换歌时手上的锚点其实已经是新歌的，
    /// 读数和它接得上，被疑上 —— 这是有意的宁可多疑。但只疑到补采那一次（1.5 秒）：补采读到什么算什么。
    /// 没有这道上限的话，新歌这条真时间轴永远「和上一首接得上」，整首都推不出位置。
    /// </summary>
    [Fact]
    public void 疑错了最多晚到补采那一次()
    {
        var state = Playing(spanSeconds: 216, untilSeconds: 210);

        // 新歌的时间轴先到：位置回到 0，当时还挂着上一首，照原来的规矩报一次跳转。
        Assert.True(state.Apply(S(0.2), S(263), At(216), true, 1.0, resetBaseline: false));

        state.BeginTrackChange(true, true, 1.0, At(216.3));
        state.Apply(S(0.5), S(263), At(216.3), true, 1.0, resetBaseline: true, fromTrackChange: true);
        Assert.True(state.PositionSuspect);

        state.Apply(S(1.2), S(263), At(217.0), true, 1.0, resetBaseline: false);
        Assert.True(state.PositionSuspect);
        Assert.Equal(TimeSpan.Zero, state.Estimate(At(217.1), true, 1.0));

        // 补采：采信，时长也一并定下来。
        Assert.False(state.Apply(S(1.7), S(263), At(217.8), true, 1.0, resetBaseline: false, settle: true));
        Assert.False(state.PositionSuspect);
        Assert.Equal(S(263), state.Duration);
        Assert.InRange(state.Estimate(At(218.8), true, 1.0).TotalSeconds, 2.69, 2.71);
    }

    /// <summary>
    /// 补采那一次没采成（会话正在切换、读的时候抛了）：过了时限之后的任何一次读数都采信，
    /// 不能指望补采一定成功 —— 否则这首歌就一直卡在「不知道」上。
    /// </summary>
    [Fact]
    public void 补采没采成_过了时限的读数照样采信()
    {
        var state = Playing(spanSeconds: 216, untilSeconds: 210);
        state.Apply(S(0.2), S(263), At(216), true, 1.0, resetBaseline: false);

        state.BeginTrackChange(true, true, 1.0, At(216.3));
        state.Apply(S(0.5), S(263), At(216.3), true, 1.0, resetBaseline: true, fromTrackChange: true);
        Assert.True(state.PositionSuspect);

        state.Apply(S(2.2), S(263), At(218.0), true, 1.0, resetBaseline: false);
        Assert.False(state.PositionSuspect);
        Assert.Equal(S(2.2), state.Position);
    }

    /// <summary>
    /// 程序刚启动、Apple Music 刚挂上：手上那个锚点就是刚挂上时读的这条时间轴，没有「上一首」可以混淆，
    /// 曲目从空变成第一首时不疑 —— 疑了的话每次启动歌词条都要空 1.5 秒。
    /// </summary>
    [Fact]
    public void 刚挂上会话时从空曲目换到第一首不疑()
    {
        var state = new SmtcTimelineState();
        state.Apply(S(80), S(216), At(0), true, 1.0, resetBaseline: true);

        state.BeginTrackChange(previousTrackKnown: false, playing: true, rate: 1.0, At(0.05));
        state.Apply(S(80.05), S(216), At(0.05), true, 1.0, resetBaseline: true, fromTrackChange: true);

        Assert.False(state.PositionSuspect);
        Assert.InRange(state.Estimate(At(1.05), true, 1.0).TotalSeconds, 81.04, 81.06);
    }

    /// <summary>
    /// A → 空 → B：会话属性中间读成过一次空（会话重挂时会这样）。B 来的时候「上一首」是空的，
    /// 但 A 那条时间轴的疑还在 —— 照样拿 A 的去认，读到的还是 A 的就不采信。
    /// </summary>
    [Fact]
    public void 中间闪过一下空曲目_上一首的疑不丢()
    {
        var state = Playing(spanSeconds: 216, untilSeconds: 215.6);

        state.BeginTrackChange(true, true, 1.0, At(216));
        state.Apply(S(215.6), S(216), At(216), true, 1.0, resetBaseline: true, fromTrackChange: true);

        state.BeginTrackChange(previousTrackKnown: false, playing: true, rate: 1.0, At(216.1));
        state.Apply(S(215.6), S(216), At(216.1), true, 1.0, resetBaseline: true, fromTrackChange: true);

        Assert.True(state.PositionSuspect);
        Assert.Equal(TimeSpan.Zero, state.Estimate(At(216.2), true, 1.0));
    }

    /// <summary>
    /// 换歌时会话恰好不在（采不了样）：上一首的锚点也得当场作废 —— 这时发出去的那份播放时钟
    /// 不能带着上一首的位置配新曲目（和声轮廓记录器会拿它开一段）。
    /// </summary>
    [Fact]
    public void 换歌没采成样时上一首的锚点也作废()
    {
        var state = Playing(spanSeconds: 216, untilSeconds: 200);

        state.BeginTrackChange(true, true, 1.0, At(205));

        Assert.Equal(default, state.SampledAt);
        Assert.Equal(TimeSpan.Zero, state.Estimate(At(206), true, 1.0));
    }

    /// <summary>Apple Music 关掉：时长清零、不再等补采、没有锚点。</summary>
    [Fact]
    public void 会话没了全部作废()
    {
        var state = Playing(spanSeconds: 216, untilSeconds: 200);
        state.BeginTrackChange(true, true, 1.0, At(205));

        state.Detach();

        Assert.False(state.PositionSuspect);
        Assert.False(state.NeedsSettle);
        Assert.Equal(TimeSpan.Zero, state.Duration);
        Assert.Equal(default, state.SampledAt);
    }

    // ---- 拆出来之前就有的行为：搬家时逐条照搬，钉住 ----

    /// <summary>时长那一半与原来一样：换歌当场读到的不算，之后连读两次相同才采信。</summary>
    [Fact]
    public void 换歌之后时长连读两次相同才采信()
    {
        var state = new SmtcTimelineState();
        state.BeginTrackChange(previousTrackKnown: false, playing: true, rate: 1.0, At(0));
        state.Apply(S(0), S(263), At(0), true, 1.0, resetBaseline: true, fromTrackChange: true);
        Assert.Equal(TimeSpan.Zero, state.Duration);

        state.Apply(S(1), S(263), At(1), true, 1.0, resetBaseline: false);
        Assert.Equal(TimeSpan.Zero, state.Duration);
        Assert.True(state.NeedsSettle);

        state.Apply(S(2), S(263), At(2), true, 1.0, resetBaseline: false);
        Assert.Equal(S(263), state.Duration);
        Assert.False(state.NeedsSettle);
    }

    /// <summary>暂停时换的歌等不到第二次读数：补采那一次直接采信。</summary>
    [Fact]
    public void 补采直接采信时长()
    {
        var state = new SmtcTimelineState();
        state.BeginTrackChange(false, false, 1.0, At(0));
        state.Apply(S(0), S(263), At(0), false, 1.0, resetBaseline: true, fromTrackChange: true);

        state.Apply(S(0), S(263), At(1.5), false, 1.0, resetBaseline: false, settle: true);
        Assert.Equal(S(263), state.Duration);
    }

    /// <summary>
    /// 跳转判定与外推：偏差超过 1 秒才算跳转；暂停时不外推；不外推过曲尾。
    /// </summary>
    [Fact]
    public void 跳转判定与外推照旧()
    {
        var state = new SmtcTimelineState();
        state.Apply(S(10), S(100), At(0), true, 1.0, resetBaseline: true);

        Assert.False(state.Apply(S(15.5), S(100), At(5), true, 1.0, resetBaseline: false));
        Assert.True(state.Apply(S(60), S(100), At(6), true, 1.0, resetBaseline: false));

        Assert.Equal(S(60), state.Estimate(At(30), playing: false, rate: 1.0));
        Assert.Equal(S(100), state.Estimate(At(500), playing: true, rate: 1.0));
    }
}
