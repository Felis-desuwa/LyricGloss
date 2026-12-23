using LyricGloss.Core.Audio;
using LyricGloss.Core.Translation;

namespace LyricGloss.Core.Lyrics;

/// <summary>
/// G0-3「可分性」攒下来的相似度：正例是「副歌行 vs 另一遍副歌里对应的那一行」，负例是「副歌行 vs 主歌行」。
/// 都按 Apple 的 songPart 分（银标准），只有数字。
///
/// **两种口径都报，主看「不移调」**：逐对各取 12 个移调里最像的那个会把负例抬得很高 ——
/// 大三 / 小三和弦加 12 个移调，任意两行总能对上（融合那边合成测试量过：逐行取最高时负例 P95 0.993、正例中位 0.994，
/// 见 ChorusFusion 里「按歌自标定」的注释）。转了调的副歌（日系榜单约 10%）在「不移调」口径下会被低估，
/// 所以「逐对取最好」也报，两个数一起看。
/// </summary>
public sealed class SeparabilitySample
{
    /// <summary>正例，每对取 12 个移调里最像的那个。</summary>
    public List<double> Positives { get; } = [];

    /// <summary>正例，不移调。</summary>
    public List<double> PositivesNoShift { get; } = [];

    /// <summary>正例里两行原文**不同**的那些（换了词的副歌）—— G0-3 要求必须包含它们。每对取最好的移调。</summary>
    public List<double> ChangedWords { get; } = [];

    /// <summary>同上，不移调。</summary>
    public List<double> ChangedWordsNoShift { get; } = [];

    /// <summary>负例，每对取 12 个移调里最像的那个。</summary>
    public List<double> Negatives { get; } = [];

    /// <summary>负例，不移调。</summary>
    public List<double> NegativesNoShift { get; } = [];

    /// <summary>贡献了至少一对的歌数。</summary>
    public int Songs { get; set; }

    public double Auc => StructureEval.Auc(Positives, Negatives);

    public double AucNoShift => StructureEval.Auc(PositivesNoShift, NegativesNoShift);

    public double AucChangedWords => StructureEval.Auc(ChangedWords, Negatives);

    public double AucChangedWordsNoShift => StructureEval.Auc(ChangedWordsNoShift, NegativesNoShift);
}

/// <summary>
/// 「边听边记住歌曲结构」的离线评估（<c>UiaProbe --chorus-eval</c> 的「和声轮廓」一节用）。纯函数，只处理数字；
/// 原文只拿来判「两行字一样不一样」，不输出。
///
/// 行段的切法与 <see cref="ChorusFusion"/> 的一致（起点 + 裁 100 ms、最长到一个中位行距、后面是长间奏的行不用），
/// 否则这里量出来的可分性和融合真正看到的不是同一个东西。
/// </summary>
public static class AudioChorusEvaluation
{
    /// <summary>
    /// 每行的帧范围 [From, From + Count)；不能用的行 Count = 0。一行的起点都没有时返回 null。
    /// </summary>
    public static (int From, int Count)[]? LineSegments(
        IReadOnlyList<long> startsMs, long durationMs, ChorusFusionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(startsMs);
        options ??= ChorusFusionOptions.Default;

        var n = startsMs.Count;
        var end = new long[n];
        var intervals = new List<double>();
        for (var i = 0; i < n; i++)
        {
            var next = i + 1 < n ? startsMs[i + 1] : durationMs > 0 ? durationMs : -1;
            end[i] = startsMs[i] >= 0 && next > startsMs[i] ? next : -1;
            if (i + 1 < n && end[i] > 0) intervals.Add(end[i] - startsMs[i]);
        }

        if (intervals.Count == 0) return null;
        var median = StructureEval.Percentile(intervals, 50);

        var result = new (int From, int Count)[n];
        for (var i = 0; i < n; i++)
        {
            if (end[i] < 0 || end[i] - startsMs[i] > options.MaxGapFactor * median) continue;

            var segmentEnd = Math.Min(end[i], startsMs[i] + (options.MaxSegmentFactor * median));
            var a = (int)Math.Ceiling((startsMs[i] + options.TrimMs) / (double)ChromaFeatures.FrameMs);
            var b = (int)Math.Ceiling((segmentEnd - options.TrimMs) / (double)ChromaFeatures.FrameMs);
            if (b - a < options.MinSegmentFrames) continue;
            result[i] = (a, b - a);
        }

        return result;
    }

    /// <summary>
    /// 一首歌的正例与负例加进 <paramref name="sample"/>。正例：Apple 标成 Chorus 的每两段之间，段内同一位置的行两两配对
    /// （两段不一样长时只配到短的那一段的长度）；负例：每一个副歌行对每一个主歌（Verse）行。
    /// 相似度就是融合用的那一个（<see cref="ChromaSimilarity.Compare"/>，DTW、带宽 ±10%）。
    /// </summary>
    /// <param name="startsMs">每行起点（毫秒，-1 = 不知道），已经换到和声轮廓的时间基准上。</param>
    public static void CollectSeparability(
        ChromaFeatures features, SongStructure gold, IReadOnlyList<string> lines, IReadOnlyList<long> startsMs,
        long durationMs, SeparabilitySample sample, ChorusFusionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(features);
        ArgumentNullException.ThrowIfNull(gold);
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(startsMs);
        ArgumentNullException.ThrowIfNull(sample);
        options ??= ChorusFusionOptions.Default;

        if (gold.LineCount != lines.Count || startsMs.Count != lines.Count) return;
        var segments = LineSegments(startsMs, durationMs, options);
        if (segments is null) return;

        var sequence = ChromaSequence.From(features, options.SmoothFrames);
        var perShift = new double[12];

        // 按段落分出每一遍副歌（段落号相同、标成 Chorus 的连续行）。
        var choruses = new List<List<int>>();
        for (var i = 0; i < gold.LineCount; i++)
        {
            if (gold.Parts[i] != SongPart.Chorus) continue;
            if (i > 0 && gold.Parts[i - 1] == SongPart.Chorus && gold.Sections[i - 1] == gold.Sections[i]) choruses[^1].Add(i);
            else choruses.Add([i]);
        }

        var verses = Enumerable.Range(0, gold.LineCount).Where(i => gold.Parts[i] == SongPart.Verse).ToList();
        var contributed = false;

        bool Compare(int a, int b, out double best, out double noShift)
        {
            best = noShift = double.NaN;
            if (segments[a].Count == 0 || segments[b].Count == 0) return false;
            var match = ChromaSimilarity.Compare(
                sequence, segments[a].From, segments[a].Count, segments[b].From, segments[b].Count, perShift, options.DtwBand);
            if (!match.Known) return false;
            best = match.Similarity;
            noShift = perShift[0];
            return true;
        }

        for (var x = 0; x < choruses.Count; x++)
        {
            for (var y = x + 1; y < choruses.Count; y++)
            {
                var length = Math.Min(choruses[x].Count, choruses[y].Count);
                for (var t = 0; t < length; t++)
                {
                    var a = choruses[x][t];
                    var b = choruses[y][t];
                    if (!Compare(a, b, out var best, out var zero)) continue;
                    sample.Positives.Add(best);
                    sample.PositivesNoShift.Add(zero);
                    if (!string.Equals(LyricText.Normalize(lines[a]), LyricText.Normalize(lines[b]), StringComparison.Ordinal))
                    {
                        sample.ChangedWords.Add(best);
                        sample.ChangedWordsNoShift.Add(zero);
                    }

                    contributed = true;
                }
            }
        }

        foreach (var chorus in choruses)
        {
            foreach (var a in chorus)
            {
                foreach (var v in verses)
                {
                    if (!Compare(a, v, out var best, out var zero)) continue;
                    sample.Negatives.Add(best);
                    sample.NegativesNoShift.Add(zero);
                    contributed = true;
                }
            }
        }

        if (contributed) sample.Songs++;
    }

    /// <summary>
    /// G1 的闸（synthesis.md §3 推荐 2）：至少 <paramref name="minSongs"/> 首；音频补的行里 Apple 标 Chorus 的占 ≥ 90%；
    /// 在文本已检出的歌上，Apple 副歌行的召回（绝对值）提高 ≥ 15 个点。三条同时成立。
    /// </summary>
    public static bool PassesG1(int songs, int augmentedTrue, int augmentedFalse, double textRecall, double combinedRecall, int minSongs = 15)
    {
        var augmented = augmentedTrue + augmentedFalse;
        return songs >= minSongs
               && augmented > 0
               && augmentedTrue / (double)augmented >= 0.9
               && combinedRecall - textRecall >= 0.15;
    }
}
