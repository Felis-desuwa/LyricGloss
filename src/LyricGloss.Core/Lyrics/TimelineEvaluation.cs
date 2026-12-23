namespace LyricGloss.Core.Lyrics;

/// <summary>一首拿来评估的歌：学到的偏移表 + 同一份指纹的段落结构（逐行起点）。只有毫秒。</summary>
public sealed record TimelineSample(IReadOnlyList<long> Learned, SongStructure Structure)
{
    public IReadOnlyList<long> Begins => Structure.Begins;

    public int LineCount => Structure.LineCount;

    /// <summary>每一行都学到了。</summary>
    public bool IsComplete => Learned.Count == LineCount && Learned.All(v => v >= 0);
}

/// <summary>
/// 学到的锚点相对 TTML 的残差（学到 − TTML − 本首中位数）。<b>负 = 学到的比 TTML 推出来的早</b> —— 推算时会提前换行的那一侧。
/// </summary>
public sealed record TimelineResidualStats(
    int Songs,
    int Pairs,
    double P50,
    double P75,
    double P90,
    int EarlyOutliers,
    int EarlyOutlierSongs,
    double MaxEarlyMs,
    int LateOutliers,
    int LateOutlierSongs,
    double MaxLateMs);

/// <summary>留一法回放的结果：TTML 补上的行与真实学到的比，<b>Early = 补上的比真实换行早</b>。</summary>
public sealed record TimelineReplayStats(
    int Songs,
    int Hidden,
    int Filled,
    int Excluded,
    int Compared,
    int Early,
    int EarlyOver300,
    int EarlyOver500,
    int EarlyOver1000,
    double EarlyP50,
    double EarlyP90,
    double EarlyMax,
    int SongsEarlyOver500,
    double LateP50,
    double LateP90)
{
    public double EarlyRate => Compared == 0 ? 0 : (double)Early / Compared;
}

/// <summary>
/// 离线时间轴的两把尺子（<c>UiaProbe --chorus-eval</c> 的「时间轴」一节用）。纯函数、只有数字。
///
/// <list type="bullet">
/// <item><see cref="Residuals"/>：学到的锚点里有多少离群（扣掉每首常量后差 3 秒以上），分早晚两侧数 ——
///       「学错的锚点永远改不掉」那条的尺子，改前改后各量一遍。</item>
/// <item><see cref="LeaveOneOut"/>：拿学全的歌假装只学到一部分（或一行没学），用其余歌标定的常量 + TTML 补，
///       看补上的行会不会比真实换行早、早多少 —— 「用 TTML 补时间轴」上线前的那道闸。</item>
/// </list>
/// 「真实」取的是本机学到的时刻，它本身也有错：真值里离群（同上，差 3 秒以上）的行不计，单独报个数。
/// </summary>
public static class TimelineEvaluation
{
    /// <summary>离群的门槛。与 <see cref="TimelineSynthesis.VetoEarlyMs"/> 同一个数。</summary>
    public const long OutlierMs = TimelineSynthesis.VetoEarlyMs;

    /// <summary>
    /// 残差统计。<paramref name="onlyBasis"/> 不为 null 时只数这些行（合成之后的表里只看学到的那些锚点）。
    /// 本首中位数按传进来的这份表算（≥ <see cref="TimelineSynthesis.MinSongPairs"/> 对才算这首）。
    /// </summary>
    public static TimelineResidualStats Residuals(
        IEnumerable<(IReadOnlyList<long> Table, IReadOnlyList<long> Begins, IReadOnlyList<AnchorBasis>? Basis)> songs,
        AnchorBasis? onlyBasis = null)
    {
        ArgumentNullException.ThrowIfNull(songs);

        var magnitudes = new List<double>();
        int songCount = 0, pairs = 0, early = 0, earlySongs = 0, late = 0, lateSongs = 0;
        double maxEarly = 0, maxLate = 0;

        foreach (var (table, begins, basis) in songs)
        {
            if (table.Count != begins.Count) continue;

            var diffs = new List<(int Index, long Diff)>();
            for (var i = 0; i < table.Count; i++)
            {
                if (table[i] < 0 || begins[i] <= 0) continue;
                if (onlyBasis is { } wanted && (basis is null || basis[i] != wanted)) continue;
                diffs.Add((i, table[i] - begins[i]));
            }

            if (diffs.Count < TimelineSynthesis.MinSongPairs) continue;

            var median = Median(diffs.Select(d => (double)d.Diff).ToList());
            songCount++;
            pairs += diffs.Count;

            bool songEarly = false, songLate = false;
            foreach (var (_, diff) in diffs)
            {
                var residual = diff - median;
                magnitudes.Add(Math.Abs(residual));
                if (residual < -OutlierMs)
                {
                    early++;
                    songEarly = true;
                    maxEarly = Math.Max(maxEarly, -residual);
                }
                else if (residual > OutlierMs)
                {
                    late++;
                    songLate = true;
                    maxLate = Math.Max(maxLate, residual);
                }
            }

            if (songEarly) earlySongs++;
            if (songLate) lateSongs++;
        }

        magnitudes.Sort();
        return new TimelineResidualStats(
            songCount, pairs,
            Quantile(magnitudes, 0.5), Quantile(magnitudes, 0.75), Quantile(magnitudes, 0.9),
            early, earlySongs, maxEarly, late, lateSongs, maxLate);
    }

    /// <summary>
    /// 留一法回放。对 <paramref name="tests"/> 里的每一首：用**其余所有歌**（<paramref name="pool"/> 去掉它自己）标定全局常量，
    /// 把学到的表按 <paramref name="keep"/> 藏掉一部分，交给 <see cref="TimelineSynthesis.Compose"/>（与运行时同一个函数），
    /// 再拿 TTML 补上的每一行跟真实学到的比。
    /// </summary>
    /// <param name="pool">标定池（每首按引用相等从池里排除自己）。</param>
    /// <param name="keep">藏法：给学全的表，返回「假装只学到这些」的表（藏掉的写 -1）。</param>
    public static TimelineReplayStats LeaveOneOut(
        IReadOnlyList<TimelineSample> pool,
        IEnumerable<TimelineSample> tests,
        Func<IReadOnlyList<long>, long[]> keep,
        long marginMs = TimelineSynthesis.MarginMs,
        double quantile = TimelineSynthesis.CalibrationQuantile)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(tests);
        ArgumentNullException.ThrowIfNull(keep);

        var earlyValues = new List<double>();
        var lateValues = new List<double>();
        int songs = 0, hidden = 0, filled = 0, excluded = 0, compared = 0, songsOver500 = 0;

        foreach (var test in tests)
        {
            if (!test.IsComplete) continue;

            var own = TimelineSynthesis.SongMedian(test.Learned, test.Begins);
            if (own is null) continue;

            var calibration = TimelineSynthesis.Calibrate(
                pool.Where(s => !ReferenceEquals(s, test)).Select(s => (s.Learned, s.Begins)), quantile);

            var visible = keep(test.Learned);
            var composed = TimelineSynthesis.Compose(visible, test.Structure, test.LineCount, calibration, marginMs);
            songs++;

            var over500 = false;
            for (var i = 0; i < test.LineCount; i++)
            {
                if (visible[i] >= 0) continue;
                hidden++;
                if (composed.Basis[i] != AnchorBasis.Ttml) continue;
                filled++;

                var truth = test.Learned[i];
                if (test.Begins[i] <= 0 || Math.Abs(truth - test.Begins[i] - own.Value) > OutlierMs)
                {
                    excluded++;
                    continue;
                }

                compared++;
                var diff = truth - composed.Offsets[i];
                if (diff > 0)
                {
                    earlyValues.Add(diff);
                    if (diff > 500) over500 = true;
                }
                else
                {
                    lateValues.Add(-diff);
                }
            }

            if (over500) songsOver500++;
        }

        earlyValues.Sort();
        lateValues.Sort();
        return new TimelineReplayStats(
            songs, hidden, filled, excluded, compared,
            earlyValues.Count,
            earlyValues.Count(v => v > 300),
            earlyValues.Count(v => v > 500),
            earlyValues.Count(v => v > 1000),
            Quantile(earlyValues, 0.5), Quantile(earlyValues, 0.9),
            earlyValues.Count == 0 ? 0 : earlyValues[^1],
            songsOver500,
            Quantile(lateValues, 0.5), Quantile(lateValues, 0.9));
    }

    /// <summary>藏法：一行都不留（只用 TTML）。</summary>
    public static long[] HideAll(IReadOnlyList<long> learned)
    {
        var result = new long[learned.Count];
        Array.Fill(result, -1L);
        return result;
    }

    /// <summary>藏法：只留开头 <paramref name="count"/> 行（只听了开头一段就切走）。</summary>
    public static Func<IReadOnlyList<long>, long[]> KeepFirst(int count) => learned =>
    {
        var result = HideAll(learned);
        for (var i = 0; i < Math.Min(count, learned.Count); i++) result[i] = learned[i];
        return result;
    };

    /// <summary>藏法：隔一行藏一行（补上的值要夹在两侧学到的锚点之间）。</summary>
    public static long[] KeepEven(IReadOnlyList<long> learned)
    {
        var result = HideAll(learned);
        for (var i = 0; i < learned.Count; i += 2) result[i] = learned[i];
        return result;
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        return Quantile(values, 0.5);
    }

    private static double Quantile(List<double> sorted, double q)
    {
        if (sorted.Count == 0) return double.NaN;
        if (sorted.Count == 1) return sorted[0];
        var position = (sorted.Count - 1) * q;
        var low = (int)Math.Floor(position);
        var high = Math.Min(low + 1, sorted.Count - 1);
        return sorted[low] + ((sorted[high] - sorted[low]) * (position - low));
    }
}
