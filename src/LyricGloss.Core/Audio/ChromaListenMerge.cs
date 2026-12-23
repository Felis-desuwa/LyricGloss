using LyricGloss.Core.Lyrics;

namespace LyricGloss.Core.Audio;

/// <summary>新听完的一遍怎么并进库里那份。</summary>
public enum ListenMergeDecision
{
    /// <summary>库里没有，这一遍就是第一份。</summary>
    First,

    /// <summary>两遍对得上，对齐之后按帧合并（<see cref="ChromaFeatures.Merge"/>）。</summary>
    Merged,

    /// <summary>两遍对不上（或者库里那份坏了），换成这一遍，<see cref="ChromaFeatures.Listens"/> 从 1 重新数。</summary>
    Replaced,
}

/// <summary>合并的结论与这一次量到的两遍一致性（G0-2 的原始数据）。</summary>
public sealed record ListenMergeResult(ChromaFeatures Features, ListenMergeDecision Decision, ListenConsistency Consistency);

/// <summary>
/// 同一首歌听完第二遍时：先量两遍对不对得上（<see cref="StructureEval.Consistency"/>），再决定合并还是换掉。纯函数。
///
/// 「两遍对不对得上」本身就是 G0-2 要的那个数（偏移抖动 ≤ 0.2 s、对齐后逐帧余弦中位 ≥ 0.9），
/// 所以每次合并都顺手量一次、把数字存进库里那一行（<c>audio_features.consistency</c>），
/// <c>UiaProbe --chorus-eval</c> 直接读出来报分布 —— 不需要把上一遍的特征另存一份等人来比。
///
/// 对不上时换成新的一遍而不是留着旧的：两遍里总有一遍被别的声音污染了、或者两次的时间基准错开了，
/// 而谁对谁错这里看不出来。留旧的，一遍坏了的第一遍就永远锁在库里；换新的，下一遍对得上就接着合并。
/// </summary>
public static class ChromaListenMerge
{
    /// <summary>
    /// 对齐后逐帧余弦的中位数至少这么高才合并。**推断值，没量过**：比 G0 的判定门槛（0.9）松，
    /// 因为这里只决定「并还是换」，并错了的代价是一份稍糊的特征，换错了的代价是白听一遍。
    /// </summary>
    public const double MinMedianCosine = 0.7;

    /// <summary>
    /// 两遍之间最多挪几帧去对齐（2 秒）。更远就不是「时间基准偏了一点」，是别的问题（版本、跳转没切干净）。
    /// </summary>
    public const int MaxAlignFrames = 20;

    public static ListenMergeResult Merge(ChromaFeatures? stored, ChromaFeatures incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);

        incoming.Listens = Math.Max(1, incoming.Listens);
        if (stored is null) return new ListenMergeResult(incoming, ListenMergeDecision.First, ListenConsistency.Unknown);

        var consistency = StructureEval.Consistency(stored, incoming);
        if (!consistency.Known
            || consistency.MedianCosine < MinMedianCosine
            || Math.Abs(consistency.OffsetFrames) > MaxAlignFrames)
        {
            incoming.Listens = 1;
            return new ListenMergeResult(incoming, ListenMergeDecision.Replaced, consistency);
        }

        // 把新的一遍对到旧的上：b 的第 k + Offset 帧对 a 的第 k 帧（见 ListenConsistency）。
        var merged = ChromaFeatures.Merge(stored, incoming, -consistency.OffsetFrames);
        return new ListenMergeResult(merged, ListenMergeDecision.Merged, consistency);
    }
}
