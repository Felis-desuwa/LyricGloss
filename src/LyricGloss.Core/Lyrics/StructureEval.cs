using LyricGloss.Core.Audio;

namespace LyricGloss.Core.Lyrics;

/// <summary>
/// 行级混淆计数。可以相加（多首歌按行微平均）。
/// </summary>
public readonly record struct LineScore(int TruePositives, int FalsePositives, int FalseNegatives, int TrueNegatives)
{
    /// <summary>TP / (TP + FP)；一行都没标时是 NaN（不是 1 也不是 0 —— 那两个数都会悄悄拉偏平均）。</summary>
    public double Precision => TruePositives + FalsePositives == 0
        ? double.NaN
        : TruePositives / (double)(TruePositives + FalsePositives);

    /// <summary>TP / (TP + FN)；真值里一行副歌都没有时是 NaN。</summary>
    public double Recall => TruePositives + FalseNegatives == 0
        ? double.NaN
        : TruePositives / (double)(TruePositives + FalseNegatives);

    /// <summary>2PR / (P + R)；P、R 任一为 NaN 时是 NaN，两者都为 0 时是 0。</summary>
    public double F1
    {
        get
        {
            var p = Precision;
            var r = Recall;
            if (double.IsNaN(p) || double.IsNaN(r)) return double.NaN;
            return p + r == 0 ? 0 : 2 * p * r / (p + r);
        }
    }

    public static LineScore operator +(LineScore a, LineScore b) => new(
        a.TruePositives + b.TruePositives,
        a.FalsePositives + b.FalsePositives,
        a.FalseNegatives + b.FalseNegatives,
        a.TrueNegatives + b.TrueNegatives);
}

/// <summary>
/// 同一首歌两次收听的特征一致性。<see cref="Known"/> 为 false 时（重叠太少）其余字段无意义。
/// </summary>
/// <param name="OffsetFrames">
/// 第二次收听比第一次晚几帧：b 的第 k + Offset 帧对 a 的第 k 帧。
/// 要把 b 并进 a 就用 <c>ChromaFeatures.Merge(a, b, -OffsetFrames)</c>。
/// </param>
/// <param name="PeakMeanCosine">最佳偏移下逐帧余弦的均值（互相关峰值）。</param>
/// <param name="MedianCosine">最佳偏移下逐帧余弦的中位数。G0 的门槛是 ≥ 0.9。</param>
/// <param name="OverlapFrames">最佳偏移下两边都有音级的帧数。</param>
/// <param name="WindowCount">分窗求偏移时有效的窗数。</param>
/// <param name="OffsetSpreadFrames">
/// 各窗各自求出的最佳偏移，最大减最小（帧）。G0 的门槛是抖动 ≤ 0.2 s = 2 帧；
/// 只有一个有效窗时是 0。
/// </param>
public readonly record struct ListenConsistency(
    bool Known,
    int OffsetFrames,
    double PeakMeanCosine,
    double MedianCosine,
    int OverlapFrames,
    int WindowCount,
    int OffsetSpreadFrames)
{
    public static readonly ListenConsistency Unknown = new(false, 0, 0, 0, 0, 0, 0);

    public int OffsetMs => OffsetFrames * ChromaFeatures.FrameMs;
}

/// <summary>
/// 结构评估用的几个小工具：AUC、行级 P/R/F、两次收听的一致性、分位数。
///
/// 放进 Core 而不是只放探针里：G0/G1 的门槛（AUC ≥ 0.85、精确率 ≥ 90%、两次收听余弦中位 ≥ 0.9、
/// 偏移抖动 ≤ 0.2 s）要在探针、离线评估与测试三处算出**同一个数**，各写一份迟早会分叉。
/// 全部只处理数字，不碰歌词。
/// </summary>
public static class StructureEval
{
    /// <summary>
    /// ROC 曲线下面积 = Mann–Whitney U / (n⁺·n⁻)：随机取一个正例、一个负例，正例得分更高的概率，
    /// 平局算半个。用平均秩处理平局 —— 相似度量化之后大量相等，不处理平局 AUC 会系统性偏高或偏低，
    /// 偏向哪边取决于排序的稳定性。任一组为空返回 NaN。
    /// </summary>
    public static double Auc(IReadOnlyList<double> positives, IReadOnlyList<double> negatives)
    {
        ArgumentNullException.ThrowIfNull(positives);
        ArgumentNullException.ThrowIfNull(negatives);
        var np = positives.Count;
        var nn = negatives.Count;
        if (np == 0 || nn == 0) return double.NaN;

        var all = new (double Value, bool Positive)[np + nn];
        for (var i = 0; i < np; i++) all[i] = (positives[i], true);
        for (var i = 0; i < nn; i++) all[np + i] = (negatives[i], false);
        Array.Sort(all, static (x, y) => x.Value.CompareTo(y.Value));

        var rankSum = 0.0;
        var i0 = 0;
        while (i0 < all.Length)
        {
            var i1 = i0;
            while (i1 + 1 < all.Length && all[i1 + 1].Value.CompareTo(all[i0].Value) == 0) i1++;

            var averageRank = ((i0 + 1) + (i1 + 1)) / 2.0;   // 秩从 1 起
            for (var k = i0; k <= i1; k++)
            {
                if (all[k].Positive) rankSum += averageRank;
            }

            i0 = i1 + 1;
        }

        var u = rankSum - (np * (np + 1) / 2.0);
        return u / ((double)np * nn);
    }

    /// <summary>逐行比较预测与真值。两者长度必须相同。</summary>
    public static LineScore ScoreLines(IReadOnlyList<bool> predicted, IReadOnlyList<bool> truth)
    {
        ArgumentNullException.ThrowIfNull(predicted);
        ArgumentNullException.ThrowIfNull(truth);
        if (predicted.Count != truth.Count) throw new ArgumentException("预测与真值的行数不同");

        int tp = 0, fp = 0, fn = 0, tn = 0;
        for (var i = 0; i < truth.Count; i++)
        {
            switch (predicted[i], truth[i])
            {
                case (true, true): tp++; break;
                case (true, false): fp++; break;
                case (false, true): fn++; break;
                default: tn++; break;
            }
        }

        return new LineScore(tp, fp, fn, tn);
    }

    /// <summary>
    /// 两次收听的一致性（G0 第 2 项）：在 ±<paramref name="maxLagFrames"/> 内找让逐帧余弦均值最大的偏移
    /// （归一化互相关），再报那个偏移下余弦的中位数；另外把 a 切成 <paramref name="windowFrames"/> 一窗、
    /// 每窗单独求偏移，报偏移的极差 —— SMTC 外推的位置如果中途漂了，整体偏移看不出来，分窗能看出来。
    ///
    /// 只用两边都有音级的帧。平局取绝对值更小的偏移（再平取更小的数），保证同样的输入给出同样的结论。
    /// </summary>
    public static ListenConsistency Consistency(
        ChromaFeatures a,
        ChromaFeatures b,
        int maxLagFrames = 50,
        int windowFrames = 200,
        int minOverlapFrames = 100)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        if (maxLagFrames < 0) throw new ArgumentOutOfRangeException(nameof(maxLagFrames));

        var va = ToL2(a);
        var vb = ToL2(b);

        var (lag, mean, overlap) = BestLag(va, vb, 0, a.FrameCount, maxLagFrames, minOverlapFrames);
        if (overlap == 0) return ListenConsistency.Unknown;

        var cosines = new List<double>(overlap);
        for (var k = 0; k < a.FrameCount; k++)
        {
            var kb = k + lag;
            if (va[k] is null || kb < 0 || kb >= vb.Length || vb[kb] is null) continue;
            cosines.Add(Dot(va[k]!, vb[kb]!));
        }

        var median = Percentile(cosines, 50);

        var windowLags = new List<int>();
        if (windowFrames > 0)
        {
            for (var start = 0; start < a.FrameCount; start += windowFrames)
            {
                var end = Math.Min(a.FrameCount, start + windowFrames);
                var (wl, _, wo) = BestLag(va, vb, start, end, maxLagFrames, Math.Max(1, windowFrames / 2));
                if (wo > 0) windowLags.Add(wl);
            }
        }

        var spread = windowLags.Count == 0 ? 0 : windowLags.Max() - windowLags.Min();
        return new ListenConsistency(true, lag, mean, median, overlap, windowLags.Count, spread);
    }

    /// <summary>
    /// 线性插值分位数（R 的 type 7 / numpy 默认）。<paramref name="percent"/> 取 0–100。空集返回 NaN。
    /// 不改动输入。
    /// </summary>
    public static double Percentile(IReadOnlyList<double> values, double percent)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0) return double.NaN;

        var sorted = values.ToArray();
        Array.Sort(sorted);
        var position = Math.Clamp(percent, 0, 100) / 100 * (sorted.Length - 1);
        var lo = (int)Math.Floor(position);
        var hi = Math.Min(sorted.Length - 1, lo + 1);
        var frac = position - lo;
        return sorted[lo] + ((sorted[hi] - sorted[lo]) * frac);
    }

    private static (int Lag, double Mean, int Overlap) BestLag(
        float[]?[] va, float[]?[] vb, int start, int end, int maxLag, int minOverlap)
    {
        var bestLag = 0;
        var bestMean = double.NegativeInfinity;
        var bestOverlap = 0;

        for (var lag = -maxLag; lag <= maxLag; lag++)
        {
            var sum = 0.0;
            var count = 0;
            for (var k = start; k < end; k++)
            {
                var kb = k + lag;
                if (va[k] is null || kb < 0 || kb >= vb.Length || vb[kb] is null) continue;
                sum += Dot(va[k]!, vb[kb]!);
                count++;
            }

            if (count < minOverlap || count == 0) continue;

            var mean = sum / count;
            var better = mean > bestMean
                || (mean == bestMean && (Math.Abs(lag) < Math.Abs(bestLag)
                    || (Math.Abs(lag) == Math.Abs(bestLag) && lag < bestLag)));
            if (!better) continue;

            bestMean = mean;
            bestLag = lag;
            bestOverlap = count;
        }

        return bestOverlap == 0 ? (0, 0, 0) : (bestLag, bestMean, bestOverlap);
    }

    private static float[]?[] ToL2(ChromaFeatures f)
    {
        var result = new float[]?[f.FrameCount];
        Span<float> l1 = stackalloc float[ChromaFeatures.Dims];
        for (var k = 0; k < f.FrameCount; k++)
        {
            if (!f.TryGetL1(k, l1)) continue;
            var norm = 0.0;
            foreach (var v in l1) norm += v * v;
            if (norm <= 0) continue;
            var inv = (float)(1 / Math.Sqrt(norm));
            var v2 = new float[ChromaFeatures.Dims];
            for (var i = 0; i < v2.Length; i++) v2[i] = l1[i] * inv;
            result[k] = v2;
        }

        return result;
    }

    private static double Dot(float[] x, float[] y)
    {
        var d = 0.0;
        for (var i = 0; i < x.Length; i++) d += x[i] * y[i];
        return d;
    }
}
