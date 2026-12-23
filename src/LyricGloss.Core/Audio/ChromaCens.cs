namespace LyricGloss.Core.Audio;

/// <summary>
/// 一段 CENS 序列（Chroma Energy Normalized Statistics）。每帧 12 维、L2 归一；
/// 第 j 帧的中心在 10 Hz 原始帧 <c>j × Downsample</c> 上。
/// </summary>
public sealed class CensSequence
{
    private readonly float[] _vectors;
    private readonly bool[] _valid;

    internal CensSequence(float[] vectors, bool[] valid, int smoothFrames, int downsample)
    {
        _vectors = vectors;
        _valid = valid;
        SmoothFrames = smoothFrames;
        Downsample = downsample;
    }

    public int Length => _valid.Length;

    public int SmoothFrames { get; }

    public int Downsample { get; }

    /// <summary>帧率（Hz）。CENS(41, 10) 是 1 Hz。</summary>
    public double FrameRateHz => ChromaFeatures.FrameRateHz / (double)Downsample;

    /// <summary>这一帧的平滑窗里覆盖得够、而且不全是静音。无效帧的向量是全零。</summary>
    public bool IsValid(int index) => (uint)index < (uint)_valid.Length && _valid[index];

    public ReadOnlySpan<float> this[int index] => _vectors.AsSpan(index * ChromaFeatures.Dims, ChromaFeatures.Dims);
}

/// <summary>
/// 从 10 Hz 原始 chroma 现算 CENS。
///
/// **只存原始 chroma、CENS 用时现算**：CENS 由原始 chroma 便宜地派生出来（FMP C7S2），
/// 平滑窗与降采样还要在 G0/G1 里调 —— 存成 CENS 的话每调一次参数就要所有人把歌重听一遍。
///
/// 步骤（FMP / librosa <c>chroma_cens</c> 的口径）：L1 归一 → 按能量占比 0.4 / 0.2 / 0.1 / 0.05 量化成
/// 4/3/2/1/0 → 每个音级沿时间做 Hann 加权平均 → 每 <c>downsample</c> 帧取一帧 → L2 归一。
/// 量化这一步本身就是对数式的压缩，而且把占比低于 5% 的分量直接清零 —— 抗噪、抗力度与音色差别，
/// 所以 CENS 对增益天然不敏感（测试 <c>CENS对增益不敏感</c>）。
///
/// 未覆盖的帧不参与平均（不是当成零）；平滑窗里被覆盖的权重不到 <c>minCoverage</c> 的输出帧记为无效。
/// </summary>
public static class ChromaCens
{
    /// <summary>经典配置 CENS(41, 10)：10 Hz 输入、4.1 s 窗、1 Hz 输出。</summary>
    public const int DefaultSmoothFrames = 41;

    public const int DefaultDownsample = 10;

    /// <summary>量化台阶（L1 占比）。</summary>
    public static ReadOnlySpan<float> Thresholds => [0.4f, 0.2f, 0.1f, 0.05f];

    /// <summary>一个 L1 占比 → 0–4 的量化级。</summary>
    public static int QuantizeLevel(float share)
    {
        if (share >= 0.4f) return 4;
        if (share >= 0.2f) return 3;
        if (share >= 0.1f) return 2;
        if (share >= 0.05f) return 1;
        return 0;
    }

    public static CensSequence Compute(
        ChromaFeatures features,
        int smoothFrames = DefaultSmoothFrames,
        int downsample = DefaultDownsample,
        double minCoverage = 0.5)
    {
        ArgumentNullException.ThrowIfNull(features);
        if (smoothFrames < 1) throw new ArgumentOutOfRangeException(nameof(smoothFrames));
        if (downsample < 1) throw new ArgumentOutOfRangeException(nameof(downsample));

        const int dims = ChromaFeatures.Dims;
        var n = features.FrameCount;

        // 1–2. L1 → 量化。未覆盖的帧记下来，不参与平均。
        var quantized = new float[n * dims];
        var covered = new bool[n];
        Span<float> l1 = stackalloc float[dims];
        for (var k = 0; k < n; k++)
        {
            covered[k] = features.IsCovered(k);
            if (!features.TryGetL1(k, l1)) continue;
            for (var i = 0; i < dims; i++) quantized[(k * dims) + i] = QuantizeLevel(l1[i]);
        }

        // 3. Hann 窗（去掉两端的零点，和 librosa 的 get_window('hann', w + 2)[1:-1] 一致）。
        var weights = new double[smoothFrames];
        var totalWeight = 0.0;
        for (var i = 0; i < smoothFrames; i++)
        {
            var s = Math.Sin(Math.PI * (i + 1) / (smoothFrames + 1));
            weights[i] = s * s;
            totalWeight += weights[i];
        }

        var half = (smoothFrames - 1) / 2;
        var outCount = n == 0 ? 0 : ((n - 1) / downsample) + 1;
        var vectors = new float[outCount * dims];
        var valid = new bool[outCount];
        Span<double> acc = stackalloc double[dims];

        for (var j = 0; j < outCount; j++)
        {
            var center = j * downsample;
            acc.Clear();
            var coveredWeight = 0.0;
            for (var w = 0; w < smoothFrames; w++)
            {
                var k = center - half + w;
                if (k < 0 || k >= n || !covered[k]) continue;
                coveredWeight += weights[w];
                for (var i = 0; i < dims; i++) acc[i] += weights[w] * quantized[(k * dims) + i];
            }

            if (coveredWeight < minCoverage * totalWeight) continue;

            // 4–5. L2 归一。全零（整窗都是静音）没有方向，记为无效而不是编一个均匀向量。
            var norm = 0.0;
            for (var i = 0; i < dims; i++) norm += acc[i] * acc[i];
            if (norm <= 0) continue;

            var inv = 1 / Math.Sqrt(norm);
            for (var i = 0; i < dims; i++) vectors[(j * dims) + i] = (float)(acc[i] * inv);
            valid[j] = true;
        }

        return new CensSequence(vectors, valid, smoothFrames, downsample);
    }
}
