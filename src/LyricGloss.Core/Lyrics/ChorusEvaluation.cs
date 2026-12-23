namespace LyricGloss.Core.Lyrics;

/// <summary>
/// 一组歌上的副歌打分：行级 TP/FP/FN、检出首数、以及标记块与段落边界的对齐。只有数字。
///
/// 参照是 Apple TTML 的 <c>songPart=Chorus</c>（银标准）。它**不是**人工金标准：
/// 规格里 song part 是发行商 / 编码公司可以填的可选字段（Apple Video and Audio Asset Guide），
/// 没有证据说明是 Apple 编辑填的；本机就有一首 79 行的歌只在开头标了 Chorus、后面反复出现的段落全标成 Bridge。
/// 所以这把尺子量的是「和 Apple 的标注有多一致」，不是「对不对」。
/// </summary>
public sealed class ChorusScoreCard
{
    public int Songs { get; private set; }

    /// <summary>标了任何一行的歌数。</summary>
    public int Detected { get; private set; }

    public int TruePositives { get; private set; }

    public int FalsePositives { get; private set; }

    public int FalseNegatives { get; private set; }

    /// <summary>因为 <c>excludeOutro</c> 没计分的行数。</summary>
    public int Excluded { get; private set; }

    /// <summary>预测里连续标记块的个数。</summary>
    public int Segments { get; private set; }

    /// <summary>起点落在段落开头的块数。</summary>
    public int StartAligned { get; private set; }

    /// <summary>终点落在段落末尾的块数。</summary>
    public int EndAligned { get; private set; }

    /// <summary>两端都对齐的块数。</summary>
    public int BothAligned { get; private set; }

    public double Precision =>
        TruePositives + FalsePositives == 0 ? 0 : (double)TruePositives / (TruePositives + FalsePositives);

    public double Recall =>
        TruePositives + FalseNegatives == 0 ? 0 : (double)TruePositives / (TruePositives + FalseNegatives);

    public double F1 => Precision + Recall == 0 ? 0 : 2 * Precision * Recall / (Precision + Recall);

    /// <summary>两端都对齐的块占全部块的比例。没有块时是 0。</summary>
    public double BothAlignedRate => Segments == 0 ? 0 : (double)BothAligned / Segments;

    /// <summary>
    /// 计一首。<paramref name="excludeOutro"/> 为 true 时，Apple 标成 Outro 的行既不算对也不算错 ——
    /// 结尾反复唱副歌句是常态（探查里检测器的 35 行误报有 13 行是 Outro），算它错并不公平，算它对也不公平。
    /// 对齐统计不受它影响（那是块的形状，不是逐行对错）。
    /// </summary>
    public void Add(IReadOnlyList<bool> predicted, SongStructure gold, bool excludeOutro = false)
    {
        ArgumentNullException.ThrowIfNull(predicted);
        ArgumentNullException.ThrowIfNull(gold);
        if (predicted.Count != gold.LineCount) throw new ArgumentException("预测与参照的行数不一致");

        Songs++;
        var any = false;
        for (var i = 0; i < predicted.Count; i++)
        {
            var p = predicted[i];
            any |= p;

            var part = gold.Parts[i];
            if (excludeOutro && part == SongPart.Outro)
            {
                Excluded++;
                continue;
            }

            var g = part == SongPart.Chorus;
            if (p && g) TruePositives++;
            else if (p) FalsePositives++;
            else if (g) FalseNegatives++;
        }

        if (any) Detected++;

        var (segments, start, end, both) = ChorusEvaluation.Alignment(predicted, gold.Sections);
        Segments += segments;
        StartAligned += start;
        EndAligned += end;
        BothAligned += both;
    }
}

/// <summary>副歌评估的纯函数部分。运行器在 <c>UiaProbe --chorus-eval</c>（读档案副本与 Apple 缓存，只打印数字）。</summary>
public static class ChorusEvaluation
{
    /// <summary>一张表的逐行标记。</summary>
    public static bool[] Marks(ChorusMap map)
    {
        ArgumentNullException.ThrowIfNull(map);
        var marks = new bool[map.LineCount];
        for (var i = 0; i < marks.Length; i++) marks[i] = map.IsChorus(i);
        return marks;
    }

    /// <summary>
    /// 连续标记块与段落边界的对齐：块数、起点落在段首的、终点落在段尾的、两端都落在边界上的。
    /// 与探查脚本同一个判据：第 0 行永远是段首，最后一行永远是段尾。
    /// </summary>
    public static (int Segments, int StartAligned, int EndAligned, int BothAligned) Alignment(
        IReadOnlyList<bool> marks, IReadOnlyList<int> sections)
    {
        ArgumentNullException.ThrowIfNull(marks);
        ArgumentNullException.ThrowIfNull(sections);
        if (marks.Count != sections.Count) throw new ArgumentException("标记与分段的行数不一致");

        var n = marks.Count;
        int segments = 0, start = 0, end = 0, both = 0;
        var i = 0;
        while (i < n)
        {
            if (!marks[i])
            {
                i++;
                continue;
            }

            var j = i;
            while (j + 1 < n && marks[j + 1]) j++;

            var s = i == 0 || sections[i - 1] != sections[i];
            var e = j == n - 1 || sections[j + 1] != sections[j];
            segments++;
            if (s) start++;
            if (e) end++;
            if (s && e) both++;
            i = j + 1;
        }

        return (segments, start, end, both);
    }

    /// <summary>
    /// 段落吸附的上线闸（综合报告的 A5，按 16 首银标准重定基线）：**三条同时成立才上**。
    /// <list type="bullet">
    ///   <item>精确率不低于纯文本 —— 吸附是为了修边，不是为了换来更多的误亮；</item>
    ///   <item>召回不降；</item>
    ///   <item>两端都对齐的块占比变高，而且个数不少于纯文本 —— 只看占比的话，把块并掉几个也能「提高」它。</item>
    /// </list>
    /// 用严格口径（Outro 照常计分）判。
    /// </summary>
    public static bool PassesSnapGate(ChorusScoreCard textOnly, ChorusScoreCard snapped)
    {
        ArgumentNullException.ThrowIfNull(textOnly);
        ArgumentNullException.ThrowIfNull(snapped);

        return snapped.Precision >= textOnly.Precision
               && snapped.Recall >= textOnly.Recall
               && snapped.BothAlignedRate > textOnly.BothAlignedRate
               && snapped.BothAligned >= textOnly.BothAligned;
    }
}
