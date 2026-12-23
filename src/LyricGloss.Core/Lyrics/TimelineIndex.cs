namespace LyricGloss.Core.Lyrics;

/// <summary>反查结果有多可信。界面上要据此决定标不标「≈」。</summary>
public enum TimelineConfidence
{
    /// <summary>不知道现在唱到哪：早于第一个锚点、锚点过期、或者根本没有可用的时间轴。</summary>
    Unknown,

    /// <summary>
    /// 位置落在两个**相邻**锚点之间，两端都有起点 —— 学到的（实际观测过），或者 Apple TTML 给这一行标的起点
    /// （<see cref="TimelineSynthesis"/>，开关可关；往晚的一侧多留了余量）。
    /// 两种都不是在锚点之间插值：每一行的起点都是这一行自己的时刻。
    /// </summary>
    Anchored,

    /// <summary>
    /// 落在某个锚点之后，但下一个观测到的锚点隔着若干**没观测过**的行。
    /// 真实的高亮行可能已经往前走了，只是不知道走到哪 —— 所以停在原地。
    /// </summary>
    Stale,
}

/// <summary>行号 + 可信度。<c>Index</c> 为 -1 表示此刻不该显示任何行。</summary>
public readonly record struct TimelineLookup(int Index, TimelineConfidence Confidence)
{
    public static readonly TimelineLookup None = new(-1, TimelineConfidence.Unknown);

    public bool HasLine => Index >= 0;
}

/// <summary>
/// 按播放时间反查行号。**这是整个程序里唯一一处"由时间推断当前是第几行"的地方。**
///
/// README 的第三条硬约束是「禁止预测性切换」，<see cref="TimelineLearner"/> 的类文档也写死了
/// "它没有、也不会有『给定时间推算此刻该显示第几行』的方法"。那两条**继续成立**：
/// 学习器一个方法都没加，这里读的是从 SQLite 取回来的偏移表，不是学习器的活状态。
///
/// <see cref="Build"/> 因此声明为 <c>internal</c>：Core 与 WPF 是两个程序集，
/// 渲染层在**编译期**就构造不出一个 TimelineIndex，只能拿到 Core 内部从档案里造好的实例。
/// 光"把反查挪进一个新类"是不够的 —— 那样别人照样能写
/// <c>TimelineIndex.Build(learner.BuildSnapshot())</c>，把这条约束绕回去。
///
/// 例外的边界：只在歌词条模式、且实时链路给不出高亮行时才走这里，界面上带「≈」标记。
/// 叠加层模式一行都碰不到它。
/// </summary>
public sealed class TimelineIndex
{
    /// <summary>可用的最低锚点数。一两个点连"这首歌大概什么节奏"都推不出来。</summary>
    private const int MinAnchors = 2;

    /// <summary>锚点过期上限的下界与上界。用中位行距推出来，但不许离谱。</summary>
    private static readonly TimeSpan MinStaleLimit = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan MaxStaleLimit = TimeSpan.FromSeconds(45);

    private readonly int[] _lines;
    private readonly long[] _times;

    private TimelineIndex(int[] lines, long[] times, int lineCount)
    {
        _lines = lines;
        _times = times;
        LineCount = lineCount;

        FirstAnchor = TimeSpan.FromMilliseconds(times[0]);
        LastAnchor = TimeSpan.FromMilliseconds(times[^1]);
        MedianLineGap = ComputeMedianLineGap(lines, times);

        var limit = MedianLineGap * 3;
        StaleLimit = limit < MinStaleLimit ? MinStaleLimit
            : limit > MaxStaleLimit ? MaxStaleLimit
            : limit;
    }

    public int LineCount { get; }

    public int AnchorCount => _lines.Length;

    /// <summary>有锚点的行占全部行的比例。太稀的表离线播起来会一段一段地卡住。</summary>
    public double Coverage => LineCount == 0 ? 0 : (double)AnchorCount / LineCount;

    public TimeSpan FirstAnchor { get; }

    public TimeSpan LastAnchor { get; }

    /// <summary>相邻锚点之间**每行**的时间差中位数。用来推 <see cref="StaleLimit"/>。</summary>
    public TimeSpan MedianLineGap { get; }

    /// <summary>
    /// 停在同一个锚点上超过这么久就判定为"不知道"。
    ///
    /// 挡的是"只听过前 30 秒就切走"留下的残档：那种表只有开头几个锚点，
    /// 到了第 3 分钟仍然会返回第 4 行 —— 一个笃定的、完全错误的答案。
    /// 阈值由这首歌自己的行距推出来，不是拍的魔数。
    /// </summary>
    public TimeSpan StaleLimit { get; }

    /// <summary>
    /// 从偏移表造一个索引。造不出来返回 null，调用方据此判定"这首歌离线时没法用"。
    /// </summary>
    /// <param name="offsetsMs">每行的起始毫秒，-1 表示未观测。</param>
    /// <param name="lineCount">
    /// 歌词行数。与 <paramref name="offsetsMs"/> 长度不符时**整份拒绝** ——
    /// 长度不同说明这份时间轴属于另一个版本的歌词（实测主窗口 58 行 vs 迷你播放器 57 行），
    /// 硬用会让每一行都错位，而且前几行看起来还是对的。
    /// </param>
    internal static TimelineIndex? Build(IReadOnlyList<long>? offsetsMs, int lineCount)
    {
        if (offsetsMs is null || lineCount <= 0 || offsetsMs.Count != lineCount) return null;

        // 再过一遍非递减过滤。写入端已经做过，但库里可能是任何东西 ——
        // 旧版本写的、用户手改的、迁移半途中断的。倒挂的锚点会让二分查出来的行号来回跳。
        var filtered = TimelineOffsets.KeepLongestNonDecreasing(offsetsMs);

        var count = 0;
        foreach (var value in filtered)
        {
            if (value >= 0) count++;
        }

        if (count < MinAnchors) return null;

        var lines = new int[count];
        var times = new long[count];
        var at = 0;
        for (var i = 0; i < filtered.Length; i++)
        {
            if (filtered[i] < 0) continue;
            lines[at] = i;
            times[at] = filtered[i];
            at++;
        }

        return new TimelineIndex(lines, times, lineCount);
    }

    /// <summary>
    /// 查此刻该显示第几行。纯函数、无状态，可从任意线程调用。
    ///
    /// 四条边界都是刻意的，每一条都有一个对应的测试：
    /// <list type="bullet">
    /// <item>位置早于第一个锚点 → 不显示。前奏可能有二十秒，这时候显示第 0 行就是纯预测。</item>
    /// <item>落在两个相邻锚点之间 → <see cref="TimelineConfidence.Anchored"/>，两端都观测过。</item>
    /// <item>中间隔着没观测过的行 → <see cref="TimelineConfidence.Stale"/>，**停在前一个锚点**。
    ///       刻意不插值：插出来的换行时刻是凭空捏造的，而且它的误差方向是"提前"——
    ///       提前跳到下一行正是硬约束要挡的那一侧。宁可滞后，不可抢跑。</item>
    /// <item>停在最后一个锚点太久 → 不显示，见 <see cref="StaleLimit"/>。</item>
    /// </list>
    /// </summary>
    public TimelineLookup Locate(TimeSpan position)
    {
        var ms = (long)position.TotalMilliseconds;
        if (ms < _times[0]) return TimelineLookup.None;

        var at = FindLastAtOrBefore(ms);
        var line = _lines[at];

        // 最后一个锚点之后：如果它就是最后一行，那"停在这儿"是正确的；
        // 否则说明这份档案只覆盖了前面一段，超时就得承认不知道。
        if (at == _lines.Length - 1)
        {
            if (line == LineCount - 1) return new TimelineLookup(line, TimelineConfidence.Anchored);
            return ms - _times[at] > StaleLimit.TotalMilliseconds
                ? TimelineLookup.None
                : new TimelineLookup(line, TimelineConfidence.Stale);
        }

        // 下一个锚点紧挨着 → 这一段是被完整观测过的，回放它不算推算。
        if (_lines[at + 1] == line + 1) return new TimelineLookup(line, TimelineConfidence.Anchored);

        // 中间有洞。停在洞口，并且超时就放弃。
        return ms - _times[at] > StaleLimit.TotalMilliseconds
            ? TimelineLookup.None
            : new TimelineLookup(line, TimelineConfidence.Stale);
    }

    /// <summary>最后一个 <c>_times[i] &lt;= ms</c> 的下标。调用前已保证 <c>ms &gt;= _times[0]</c>。</summary>
    private int FindLastAtOrBefore(long ms)
    {
        var low = 0;
        var high = _times.Length - 1;

        while (low < high)
        {
            var mid = low + ((high - low + 1) / 2);
            if (_times[mid] <= ms) low = mid;
            else high = mid - 1;
        }

        return low;
    }

    /// <summary>
    /// 按"每行"归一化，而不是直接取相邻锚点的时间差：
    /// 锚点之间可能隔着好几行没观测到，那种间隔天然更大，直接取中位数会把阈值抬得虚高。
    /// </summary>
    private static TimeSpan ComputeMedianLineGap(int[] lines, long[] times)
    {
        var gaps = new List<double>(lines.Length);
        for (var i = 1; i < lines.Length; i++)
        {
            var lineSpan = lines[i] - lines[i - 1];
            if (lineSpan <= 0) continue;
            gaps.Add((times[i] - times[i - 1]) / (double)lineSpan);
        }

        if (gaps.Count == 0) return MinStaleLimit;

        gaps.Sort();
        var median = gaps.Count % 2 == 1
            ? gaps[gaps.Count / 2]
            : (gaps[(gaps.Count / 2) - 1] + gaps[gaps.Count / 2]) / 2;

        return TimeSpan.FromMilliseconds(Math.Max(1, median));
    }
}
