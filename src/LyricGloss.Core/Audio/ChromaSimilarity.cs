namespace LyricGloss.Core.Audio;

/// <summary>
/// 拿来做比对的 10 Hz 序列：每帧 L2 归一（余弦 = 点积），可选一点时间平滑。
/// 从 <see cref="ChromaFeatures"/> 建一次，之后反复查。
/// </summary>
public sealed class ChromaSequence
{
    private readonly float[] _vectors;
    private readonly bool[] _covered;
    private readonly bool[] _silent;

    private ChromaSequence(float[] vectors, bool[] covered, bool[] silent)
    {
        _vectors = vectors;
        _covered = covered;
        _silent = silent;
    }

    public int Length => _covered.Length;

    public bool IsCovered(int index) => (uint)index < (uint)_covered.Length && _covered[index];

    /// <summary>覆盖了、但没有音级。</summary>
    public bool IsSilent(int index) => (uint)index < (uint)_silent.Length && _silent[index];

    /// <summary>L2 归一的 12 维向量；未覆盖或静音时全零。</summary>
    public ReadOnlySpan<float> this[int index] => _vectors.AsSpan(index * ChromaFeatures.Dims, ChromaFeatures.Dims);

    /// <summary>
    /// <paramref name="smoothFrames"/>：Hann 加权的时间平滑窗长（帧，奇数；1 = 不平滑）。
    ///
    /// 默认 3（300 ms，等效半宽约 100 ms）。原始 10 Hz 帧里有鼓点、辅音这类一两帧的瞬态，
    /// 轻微平滑让同一个和弦的相邻帧更像；再宽就开始把相邻两个和弦糊在一起 ——
    /// 一行歌词只有 2–6 秒，和弦往往一两秒一换。这个数要在 G0 的可分性（AUC）上调，现在是推断值。
    /// 静音帧不参与别人的平滑，自己仍是静音；未覆盖的帧同样不参与。
    /// </summary>
    public static ChromaSequence From(ChromaFeatures features, int smoothFrames = 3)
    {
        ArgumentNullException.ThrowIfNull(features);
        if (smoothFrames < 1) throw new ArgumentOutOfRangeException(nameof(smoothFrames));

        const int dims = ChromaFeatures.Dims;
        var n = features.FrameCount;
        var raw = new float[n * dims];
        var covered = new bool[n];
        var silent = new bool[n];
        var voiced = new bool[n];
        for (var k = 0; k < n; k++)
        {
            covered[k] = features.IsCovered(k);
            voiced[k] = features.TryGetL1(k, raw.AsSpan(k * dims, dims));
            silent[k] = covered[k] && !voiced[k];
        }

        var half = smoothFrames / 2;
        var weights = new double[(2 * half) + 1];
        for (var i = 0; i < weights.Length; i++)
        {
            var s = Math.Sin(Math.PI * (i + 1) / (weights.Length + 1));
            weights[i] = s * s;
        }

        var vectors = new float[n * dims];
        Span<double> acc = stackalloc double[dims];
        for (var k = 0; k < n; k++)
        {
            if (!voiced[k]) continue;
            acc.Clear();
            for (var w = -half; w <= half; w++)
            {
                var j = k + w;
                if (j < 0 || j >= n || !voiced[j]) continue;
                var weight = weights[w + half];
                for (var i = 0; i < dims; i++) acc[i] += weight * raw[(j * dims) + i];
            }

            var norm = 0.0;
            for (var i = 0; i < dims; i++) norm += acc[i] * acc[i];
            if (norm <= 0) continue;
            var inv = 1 / Math.Sqrt(norm);
            for (var i = 0; i < dims; i++) vectors[(k * dims) + i] = (float)(acc[i] * inv);
        }

        return new ChromaSequence(vectors, covered, silent);
    }
}

/// <summary>
/// 两段比对的结论。<see cref="Known"/> 为 false 时其余字段无意义 ——
/// 没听到的地方说"不知道"，不说"不像"。
/// </summary>
/// <param name="Similarity">12 个移调里最高的那个，[0, 1]。</param>
/// <param name="Shift">
/// 取到最高值的移调：第二段是第一段**升高** Shift 个半音（比的是 a[pc] 与 b[(pc + Shift) mod 12]）。
/// 平局取较小的 Shift，于是同调时恒为 0。
/// </param>
public readonly record struct SegmentMatch(bool Known, double Similarity, int Shift)
{
    public static readonly SegmentMatch Unknown = new(false, 0, 0);
}

/// <summary>
/// 转调不变的段相似度：对第二段做 12 种循环移位，各跑一遍带状 DTW，取最高。
///
/// 为什么要移调：日本周榜前 20 单曲里 10.3% 的副歌重复时转了调（Goto 2006 脚注），
/// RefraiD 关掉转调检测，RWC-Pop 判对的歌从 80 掉到 74。
///
/// DTW：局部代价 <c>1 - cos</c>（chroma 非负，余弦在 [0, 1]），步长 (1,0)/(0,1)/(1,1)、权重 1/1/2
/// （symmetric2），总代价除以 <c>n + m</c> —— 这样任何一条路径的权重和都正好是 n + m，
/// 结果落在 [0, 1]，相似度 = 1 − 归一化代价。带宽：路径离两段对角线（按两段长度比斜着走）
/// 最多 ±10% 的长段帧数。同一首歌同一副歌两次出现的行时长逐行相对误差中位只有 0.06
/// （本机 24 首 33 对），±10% 够；再宽就开始容许把一个和弦拉伸去对另一个和弦。
///
/// 静音帧：两边都静音算完全一致（代价 0），只有一边静音算完全不一致（代价 1）；没听到的帧代价 0.5。
/// </summary>
public static class ChromaSimilarity
{
    public const double DefaultBand = 0.10;

    /// <summary>一段里被覆盖的帧至少这么多，否则"不知道"。</summary>
    public const double DefaultMinCoverage = 0.9;

    /// <summary>被覆盖的帧里有音级的至少这么多，否则"不知道" —— 一段几乎全静音的比对说明不了任何事。</summary>
    public const double DefaultMinVoiced = 0.5;

    /// <summary>一段至少几帧（300 ms）。更短的段 DTW 退化成一两次余弦，太容易撞上。</summary>
    public const int MinFrames = 3;

    /// <summary>
    /// 比较 <c>[aStart, aStart + aLength)</c> 与 <c>[bStart, bStart + bLength)</c>。
    /// <paramref name="perShift"/> 不为空时（长度 ≥ 12）写入每个移调各自的相似度，
    /// 给"整块取同一个移调"用；不知道时全写 0。
    /// </summary>
    public static SegmentMatch Compare(
        ChromaSequence sequence,
        int aStart, int aLength,
        int bStart, int bLength,
        Span<double> perShift = default,
        double band = DefaultBand,
        double minCoverage = DefaultMinCoverage,
        double minVoiced = DefaultMinVoiced)
    {
        ArgumentNullException.ThrowIfNull(sequence);
        if (!perShift.IsEmpty)
        {
            if (perShift.Length < 12) throw new ArgumentException("至少 12 格", nameof(perShift));
            perShift[..12].Clear();
        }

        if (!Usable(sequence, aStart, aLength, minCoverage, minVoiced)
            || !Usable(sequence, bStart, bLength, minCoverage, minVoiced))
        {
            return SegmentMatch.Unknown;
        }

        var n = aLength;
        var m = bLength;
        var width = Math.Max(1, (int)Math.Ceiling(band * Math.Max(n, m)));
        var prev = new double[m];
        var curr = new double[m];

        var best = double.NegativeInfinity;
        var bestShift = 0;
        for (var s = 0; s < 12; s++)
        {
            var cost = Dtw(sequence, aStart, n, bStart, m, s, width, prev, curr);
            var similarity = Math.Clamp(1 - cost, 0, 1);
            if (!perShift.IsEmpty) perShift[s] = similarity;
            if (similarity > best)
            {
                best = similarity;
                bestShift = s;
            }
        }

        return new SegmentMatch(true, best, bestShift);
    }

    /// <summary>这一段能不能拿来比：够长、在序列里、覆盖够、有音级的帧够。</summary>
    public static bool Usable(ChromaSequence sequence, int start, int length, double minCoverage, double minVoiced)
    {
        if (length < MinFrames || start < 0 || start + length > sequence.Length) return false;

        var covered = 0;
        var voiced = 0;
        for (var k = start; k < start + length; k++)
        {
            if (!sequence.IsCovered(k)) continue;
            covered++;
            if (!sequence.IsSilent(k)) voiced++;
        }

        return covered >= minCoverage * length && covered > 0 && voiced >= minVoiced * covered;
    }

    private static double Dtw(
        ChromaSequence seq, int aStart, int n, int bStart, int m, int shift, int width,
        double[] prev, double[] curr)
    {
        var slope = n > 1 ? (m - 1) / (double)(n - 1) : 0;
        const double inf = double.PositiveInfinity;

        Array.Fill(prev, inf);
        for (var i = 0; i < n; i++)
        {
            Array.Fill(curr, inf);
            var center = i * slope;
            var lo = Math.Max(0, (int)Math.Ceiling(center - width));
            var hi = Math.Min(m - 1, (int)Math.Floor(center + width));
            for (var j = lo; j <= hi; j++)
            {
                var c = LocalCost(seq, aStart + i, bStart + j, shift);
                double d;
                if (i == 0 && j == 0)
                {
                    d = 2 * c;
                }
                else
                {
                    d = inf;
                    if (i > 0 && prev[j] < inf) d = prev[j] + c;
                    if (j > 0 && curr[j - 1] < inf) d = Math.Min(d, curr[j - 1] + c);
                    if (i > 0 && j > 0 && prev[j - 1] < inf) d = Math.Min(d, prev[j - 1] + (2 * c));
                }

                curr[j] = d;
            }

            (prev, curr) = (curr, prev);
        }

        var total = prev[m - 1];
        return double.IsFinite(total) ? total / (n + m) : 1;
    }

    private static double LocalCost(ChromaSequence seq, int a, int b, int shift)
    {
        // 没听到的帧（最多 10%，见 minCoverage）既不算像也不算不像：取中间值 0.5，
        // 否则一段里零星几个洞会系统性地压低相似度，而压低的幅度取决于洞落在哪 —— 与音乐无关。
        if (!seq.IsCovered(a) || !seq.IsCovered(b)) return 0.5;

        var sa = seq.IsSilent(a);
        var sb = seq.IsSilent(b);
        if (sa || sb) return sa && sb ? 0 : 1;

        var x = seq[a];
        var y = seq[b];
        double dot = 0;
        for (var i = 0; i < 12; i++)
        {
            var yi = i + shift;
            if (yi >= 12) yi -= 12;
            dot += x[i] * y[yi];
        }

        return 1 - Math.Clamp(dot, 0, 1);
    }
}
