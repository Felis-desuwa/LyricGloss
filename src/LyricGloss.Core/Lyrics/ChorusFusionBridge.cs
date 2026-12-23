using LyricGloss.Core.Audio;

namespace LyricGloss.Core.Lyrics;

/// <summary><see cref="ChorusFusionBridge.Run"/> 的结论。<see cref="Skip"/> 非空时没跑融合（原因只写中文短语，不含歌词）。</summary>
/// <param name="AudioLines">音频补认的行（原文行号，长度 = 行数）。没补或没跑时全是 false。</param>
/// <param name="Combined">当前标记 ∪ 音频补认（原文行号）。只有真要显示时才用得上。</param>
public sealed record ChorusFusionOutcome(
    string Skip,
    ChorusFusionResult? Fusion,
    bool[] AudioLines,
    bool[] Combined)
{
    public int AugmentedLines => Fusion?.Diagnostics.AugmentedLines ?? 0;

    public int AugmentedSegments => Fusion?.Diagnostics.AugmentedSegments ?? 0;

    /// <summary>日志里写的原因：没跑时是 <see cref="Skip"/>，跑了是融合自己的原因码。</summary>
    public string Reason => Skip.Length > 0 ? Skip : Fusion?.Diagnostics.Reason.ToString() ?? string.Empty;
}

/// <summary>
/// 文本检测的结论 + 学到的时间轴 + 听过一遍记下的和声轮廓 → <see cref="ChorusFusion"/> → 换回原文行号。纯函数。
///
/// 为什么要一层转接：检测器在「压缩掉空行之后」的序列上工作（<see cref="ChorusMap.BlockOccurrences"/> 的下标是非空行下标），
/// 而时间轴、显示用的标记都按原文行号。融合整个在非空行上跑（空行没有歌词、没有时刻，放进去只会让
/// 「下一行起点」算错），跑完再按 <see cref="ChorusMap.NonBlankIndices"/> 换回去。
///
/// 种子只用**精确出现**：容错出现（块里有一行不同）已经被文本标上了，拿它当正例的话，
/// 那一行不同的歌词就成了「一定是同一段音乐」的证据 —— 多半是，但种子要的是「肯定是」。
/// </summary>
public static class ChorusFusionBridge
{
    /// <param name="detected"><see cref="ChorusDetector.Detect"/> 对这份原文的直接结果（带块的出现）。</param>
    /// <param name="currentMarks">此刻生效的标记（纯文本或段落吸附之后），原文行号。补认不会去碰已经标了的行。</param>
    /// <param name="offsetsMs">学到的时间轴（原文行号，-1 = 没观测到）。行数对不上当没有。</param>
    /// <param name="timelineShiftMs">
    /// 加到每一行起点上的常量，把时间轴换到和声轮廓的时间基准上。见 <see cref="TimelineShiftMs"/>。
    /// </param>
    public static ChorusFusionOutcome Run(
        ChorusMap detected,
        IReadOnlyList<bool> currentMarks,
        IReadOnlyList<long>? offsetsMs,
        ChromaFeatures? features,
        long durationMs,
        long timelineShiftMs = TimelineShiftMs,
        ChorusFusionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(detected);
        ArgumentNullException.ThrowIfNull(currentMarks);

        var lineCount = detected.LineCount;
        var none = new bool[lineCount];
        var current = new bool[lineCount];
        for (var i = 0; i < lineCount && i < currentMarks.Count; i++) current[i] = currentMarks[i];

        ChorusFusionOutcome Skipped(string why) => new(why, null, none, current);

        if (currentMarks.Count != lineCount) return Skipped("行数不符");
        if (!detected.IsFound) return Skipped("文本没检出");

        var index = detected.NonBlankIndices;
        if (index.Count == 0 || detected.BlockOccurrences.Count == 0) return Skipped("没有种子");
        if (offsetsMs is null || offsetsMs.Count != lineCount) return Skipped("没有时间轴");
        if (features is null || features.FrameCount == 0) return Skipped("没有和声轮廓");

        var n = index.Count;
        var marked = new bool[n];
        var starts = new long[n];
        for (var c = 0; c < n; c++)
        {
            var line = index[c];
            marked[c] = current[line];
            var t = offsetsMs[line];
            starts[c] = t >= 0 ? Math.Max(0, t + timelineShiftMs) : -1;
        }

        var exact = new List<ChorusOccurrence>();
        var partial = new List<ChorusPartialOccurrence>();
        foreach (var o in detected.BlockOccurrences)
        {
            switch (o.Kind)
            {
                case ChorusOccurrenceKind.Exact:
                    exact.Add(new ChorusOccurrence(o.Start, o.Length));
                    break;
                case ChorusOccurrenceKind.Partial:
                    partial.Add(new ChorusPartialOccurrence(o.Start, o.Length, o.OffsetInBlock));
                    break;
            }
        }

        var fusion = ChorusFusion.Augment(
            new ChorusFusionInput
            {
                LineCount = n,
                TextMarked = marked,
                ExactOccurrences = exact,
                PartialOccurrences = partial,
                LineStartMs = starts,
                DurationMs = durationMs,
                Features = features,
            },
            options);

        var audio = new bool[lineCount];
        var combined = (bool[])current.Clone();
        for (var c = 0; c < n; c++)
        {
            if (fusion.Lines[c] != ChorusLineSource.Audio) continue;
            audio[index[c]] = true;
            combined[index[c]] = true;
        }

        return new ChorusFusionOutcome(string.Empty, fusion, audio, combined);
    }

    /// <summary>
    /// 学到的时间轴 → 和声轮廓时间基准的常量偏移（毫秒）。**现在是 0，而且是没量过的 0。**
    ///
    /// 两者名义上都是「曲目第几毫秒」，但来路不同：时间轴是 <c>TimelineLearner</c> 拿
    /// <c>SmtcWatcher.GetPosition()</c>（Apple Music 最后一次上报的位置，阶梯状）扣掉观测滞后算的；
    /// 和声轮廓是按捕获到的样本数、以 SMTC 锚点为起点推的（见 <c>TrackFeatureRecorder</c>）。
    /// 实测 2026-09-22（<c>UiaProbe --chorus-eval</c>，41 首）：学到的时刻比 Apple TTML 的 begin
    /// 系统性早 1299 ms（每首中位数的中位；四分位 −1390 ~ −1216）。和声轮廓离 TTML 有多远还没数据。
    /// 偏移是整首一个常量时，副歌对副歌的比较两边一起挪、影响不大；影响的是每行的边界
    /// （行段里混进上一行的尾巴）。等 <c>--chorus-eval</c> 的音频那一节有了数据再定，别凭感觉填 1300。
    /// </summary>
    public const long TimelineShiftMs = 0;
}
