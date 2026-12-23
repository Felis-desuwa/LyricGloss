namespace LyricGloss.Core.Interop;

/// <summary>
/// Apple Music 开始唱第 <see cref="Line"/> 句的时刻落在 (<see cref="EarliestMs"/>, <see cref="LatestMs"/>] 里（<c>Stopwatch</c> 毫秒）。
///
/// 上沿一定有：认出这一句的那一拍（或更早那一拍上一句已经暗下去了），Apple Music 已经换过来了。
/// 下沿只在「接着上一句唱下去」时才有（上一句最后一次还亮着的那一拍，那时它还没换），否则是负无穷 ——
/// 刚打开歌词页、跳转过、隔了太久，这一句与上一句之间的时间关系不可信。
/// </summary>
public readonly record struct LineOnset(int Line, double EarliestMs, double LatestMs)
{
    /// <summary>有下沿 = 接着上一句唱下去的（见 <see cref="LineOnsetObserver"/>）。</summary>
    public bool HasEarliest => !double.IsNegativeInfinity(EarliestMs);
}

/// <summary>
/// 每次认出新的一句时，记下 Apple Music 换句落在哪个区间里（<see cref="LineOnset"/>）。纯状态，只在采集线程上用；
/// <see cref="HighlightDetector"/> 每拍调一次，时刻是那一拍 PrintWindow 前后的真实时刻，不是结果送到 UI 线程的时刻。
///
/// 为什么要它（日志实测 2026-12-06，一首逐词计时的歌，35 次换句）：副歌的灯管跟着逐字走，起点原来是「这一句出现在歌词条上的那一刻」，
/// 而像素认出新的一句比 Apple Music 换句晚 124–464ms、平均约 290ms（常态档 250ms 一拍；新的一句刚亮起来那一两百毫秒里
/// 上一句还是最深的）—— 用户说「逐字这个红色的有点慢」。这里只出观测，按 TTML 的起点把各句对到一条时间轴上是
/// <c>Lyrics.LineOnsetModel</c> 的事。
///
/// 同一份日志里的两条规律（对着那首的 TTML 量的）：
/// <list type="bullet">
///   <item>普通句间（空 1–2.5 秒）上一句一直保持唱满的样子，直到下一句开始那一刻才暗下去（深度 200 → 55–60），
///         所以「上一句暗下去了」= Apple Music 已经换句；那一拍新的一句往往还没比它深（2/3 的换句夹着这么一拍）。</item>
///   <item>长间奏（那首 15 秒）前，上一句在**自己唱完**时就暗了（Apple Music 换成了「•••」）—— 离下一句还远。
///         所以「暗下去」只在离认出新的一句不超过 <see cref="DropWindowMs"/>、离上一句最后亮着不超过 <see cref="MaxSpanMs"/> 时才算数。</item>
/// </list>
/// 错了的方向：下沿取早了、上沿取晚了只是区间松（逐字晚一点，滞后那一侧）；上沿取早了才会抢跑，
/// 而上沿只取「这一拍画面上已经换过来了」的拍子。
/// </summary>
public sealed class LineOnsetObserver
{
    /// <summary>上一句的深度掉到它这一句里最深时的这么多倍以下，算「暗下去了」。实测 200 → 55–60，逐行歌词 211 → 105。</summary>
    public const double DropRatio = 0.5;

    /// <summary>上一句最深要到过这么深才看它掉没掉（刚亮起来、一个字没填的一句深度 55–95，掉到中位数那点起伏说明不了什么）。</summary>
    public const double MinPeakForDrop = 100;

    /// <summary>上一句最后一次亮着到认出新的一句，超过这么久就不算「接着唱下去」（中间没在判高亮、长间奏）。正常换句是一两拍（≤ 500ms）。</summary>
    public const double MaxSpanMs = 1_000;

    /// <summary>「上一句暗下去」那一拍离认出新的一句不超过这么久才拿它当上沿（常态档一拍约 250ms）。</summary>
    public const double DropWindowMs = 400;

    /// <summary>
    /// 这里与歌词条的钟用同一个时基（<c>Stopwatch</c> 毫秒，跨线程可比；歌词条 <c>ChorusGlowLayer.Clock</c> 默认就调它）。
    /// </summary>
    public static double NowMs() => System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    private int _line = -1;
    private double _peak;
    private double _lastLitStartMs = double.NaN;
    private double _dropEndMs = double.NaN;
    private bool _jumped;
    private LineOnset? _current;

    /// <summary>换歌了 / 没歌词了：从头来。</summary>
    public void Reset()
    {
        _line = -1;
        _peak = 0;
        _lastLitStartMs = double.NaN;
        _dropEndMs = double.NaN;
        _jumped = false;
        _current = null;
    }

    /// <summary>
    /// 这一拍的结论。返回 <paramref name="accepted"/> 那一句的区间（同一句一直交同一份；判不出时是 null）。
    /// </summary>
    /// <param name="accepted">这一拍采信的行（-1 = 判不出）。</param>
    /// <param name="depthOf">某一行这一拍的墨色深度；没量（不在视区、指针压着）是 NaN。</param>
    /// <param name="afterJump">刚跳转过（急速档）：之后的换句与之前的不在同一条时间轴上。</param>
    /// <param name="startMs">这一拍 PrintWindow 之前的时刻。</param>
    /// <param name="endMs">这一拍 PrintWindow 返回的时刻（画面不会晚于它）。</param>
    public LineOnset? Observe(int accepted, Func<int, double> depthOf, bool afterJump, double startMs, double endMs)
    {
        ArgumentNullException.ThrowIfNull(depthOf);

        if (accepted >= 0 && accepted != _line) return Begin(accepted, depthOf, afterJump, startMs, endMs);

        // 同一句接着唱（或这一拍判不出）：跳过一次的话，下一次换句与这一句不在同一条时间轴上了。
        if (afterJump) _jumped = true;
        if (_line >= 0) Track(depthOf(_line), startMs, endMs);
        return accepted >= 0 ? _current : null;
    }

    private LineOnset Begin(int accepted, Func<int, double> depthOf, bool afterJump, double startMs, double endMs)
    {
        var sequential = !_jumped && !afterJump && _line >= 0 && accepted == _line + 1
                         && !double.IsNaN(_lastLitStartMs) && startMs - _lastLitStartMs <= MaxSpanMs;

        var latest = endMs;
        if (sequential && !double.IsNaN(_dropEndMs) && endMs - _dropEndMs <= DropWindowMs) latest = _dropEndMs;

        _current = new LineOnset(accepted, sequential ? _lastLitStartMs : double.NegativeInfinity, latest);
        _line = accepted;
        _peak = 0;
        _lastLitStartMs = double.NaN;
        _dropEndMs = double.NaN;

        // 这一拍本身已经是跳转之后的画面了：它的上沿在新的时间轴上，下一次换句可以接着它走。
        _jumped = false;
        Track(depthOf(accepted), startMs, endMs);
        return _current.Value;
    }

    private void Track(double depth, double startMs, double endMs)
    {
        if (double.IsNaN(depth)) return;
        if (depth > _peak) _peak = depth;

        if (_peak >= MinPeakForDrop && depth < _peak * DropRatio)
        {
            if (double.IsNaN(_dropEndMs)) _dropEndMs = endMs;
            return;
        }

        _dropEndMs = double.NaN;
        if (!_jumped) _lastLitStartMs = startMs;
    }
}
