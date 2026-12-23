using LyricGloss.Core.Interop;

namespace LyricGloss.Core.Lyrics;

/// <summary>
/// Apple Music 开始唱某一句的时刻：把每次换句夹出来的区间（<see cref="LineOnset"/>）按 TTML 里这一句的起点（p 的 begin）
/// 对到同一首歌的时间轴上取交集。副歌的灯管跟着逐字走时，这一句从这个时刻起算，而不是从出现在歌词条上的那一刻。
/// 纯状态，只在 UI 线程上用。
///
/// <para>
/// 依据（日志实测 2026-12-06，一首逐词计时的歌）：35 次换句里 Apple Music 换句的时刻全都落在「TTML begin + 同一个常量」上，
/// 各句的区间交出来只剩 23ms 宽（±12ms）；而单看一次换句，区间有 250–500ms 宽。所以几句之后，「这首歌的 0 毫秒在 Stopwatch 上的哪一刻」
/// 就夹得很紧，每一句的起点 = 那一刻 + 这一句的 begin。
/// </para>
///
/// <para>
/// 取交集的**上沿**：所有观测都说「这一刻 Apple Music 已经换过来了」，最早的那个仍然不早于真实的换句时刻 —— 只会晚，不会抢跑（硬约束 3 的精神；
/// 它也不决定显示哪一句，只定这一句的逐字从哪一刻算起）。
/// 这首歌的 0 毫秒在 Stopwatch 上的位置只在一直放着、没跳过时不变。所以下面几种从头来，只用这一次观测（上沿就是它自己的上沿，与原来一样晚或更早一点）：
/// 观测没有下沿（不是接着上一句唱下去的：刚打开歌词页、跳转过、隔了太久）、和已有的区间矛盾（暂停过、没报出来的跳转）、
/// 换了歌、调用方说暂停过或没出声（<see cref="Reset"/>）。
/// </para>
/// </summary>
public sealed class LineOnsetModel
{
    private string _fingerprint = string.Empty;

    // 「这首歌的 0 毫秒」在 Stopwatch 上的时刻落在 (_low, _high] 里。
    private double _low = double.NegativeInfinity;
    private double _high = double.PositiveInfinity;

    private LineOnset? _last;
    private long _lastBegin;
    private double _lastEstimate;

    /// <summary>上一次交出的区间有多宽（毫秒，诊断用；从头来之后是无穷大）。</summary>
    public double Width => _high - _low;

    /// <summary>暂停过、没出声、跳转过：这首歌的 0 毫秒挪了，之前夹出来的作废。</summary>
    public void Reset()
    {
        _low = double.NegativeInfinity;
        _high = double.PositiveInfinity;
        _last = null;
    }

    /// <summary>
    /// 第 <c>onset.Line</c> 句是哪一刻开始唱的（Stopwatch 毫秒），一定不晚于 <c>onset.LatestMs</c>。
    /// 同一份观测重复交进来（每一拍都带着）只算一次。
    /// </summary>
    /// <param name="lineBeginMs">TTML 里这一句的起点（毫秒，与逐字时刻的原点是同一个）；不知道是负数 —— 那就只用观测自己的上沿。</param>
    public double Estimate(string fingerprint, LineOnset onset, long lineBeginMs)
    {
        ArgumentNullException.ThrowIfNull(fingerprint);
        if (!string.Equals(fingerprint, _fingerprint, StringComparison.Ordinal))
        {
            _fingerprint = fingerprint;
            Reset();
        }

        if (lineBeginMs < 0) return onset.LatestMs;
        if (_last == onset && _lastBegin == lineBeginMs) return _lastEstimate;

        var low = onset.EarliestMs - lineBeginMs;
        var high = onset.LatestMs - lineBeginMs;
        if (!onset.HasEarliest || low >= _high || high <= _low)
        {
            _low = low;
            _high = high;
        }
        else
        {
            _low = Math.Max(_low, low);
            _high = Math.Min(_high, high);
        }

        _last = onset;
        _lastBegin = lineBeginMs;
        _lastEstimate = _high + lineBeginMs;
        return _lastEstimate;
    }
}
