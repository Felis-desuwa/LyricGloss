using LyricGloss.Core.Audio;

namespace UiaProbe;

/// <summary>
/// 原型（只在探针里，没进程序）：按「底鼓长什么样」认，而不是按「某一段涨了多少」认。
///
/// 把 35Hz–6.5kHz 分成 10 段，每 2ms 记一次各段电平。每个时刻取一块「这一刻之后 0–20ms 里各段比之前多出多少 dB」
/// （10 段 × 5 个时刻），跟底鼓的样子比：底鼓是高一点的低频先响、往下滑（低的几段后响、留得住）、开头一下宽带的「嗒」；
/// 贝斯拨弦是几段一起起、不滑、没有嗒；人声是中频几段起、低频不动。
/// 没学到这首歌的底鼓之前用一份按常识写的通用样子；听到几下很像的（带嗒、低频涨得够）之后往这首歌自己的底鼓靠。
///
/// **结果（2026-09-24，<c>--kick-shape-sim</c>，当时 19 段）：不如上线的，没进程序。** 平均命中 75%（上线的 93%），误报合计每分钟 552 次（200），
/// 知道得晚 42ms（24ms）。输在贝斯拨弦：几段一起起的样子与那份通用样子的相似度够高（只有贝斯时每分钟 68 次）；
/// 底鼓被贝斯盖住时低频那几段涨不出来，又比不上（「底鼓比贝斯轻」24%）。多数场景里「带嗒」的门槛挡住了学习，学到的几乎总是那份通用样子。
/// 调相似度、投影、窗长、去掉减平均、不要嗒都只是在命中与误报之间挪。
/// </summary>
internal sealed class KickShapeDetector
{
    private static readonly double[] Edges = [35, 55, 80, 115, 165, 240, 500, 1000, 2000, 4000, 6500];
    public const int Bands = 10;
    private const double FrameSeconds = 0.002;
    private const int Ring = 256;
    private const double Floor = -120;

    private readonly KickShapeOptions _o;
    private readonly int _k;
    private readonly int _maxOffset;
    private readonly double[] _template;
    private readonly double[] _patch;
    private double _templateNorm;
    private double _templateMean;
    private double _templateCenteredNorm;

    private int _rate;
    private int _decimation = 1;
    private int _frameSteps = 1;
    private Biquad _aaA;
    private Biquad _aaB;
    private Biquad[] _filters = [];
    private readonly double[] _env = new double[Bands];
    private readonly double[] _alpha = new double[Bands];
    private readonly double[,] _levels = new double[Ring, Bands];
    private readonly double[] _score = new double[Ring];
    private int _decimated;
    private int _frameStep;
    private long _frames;
    private long _total;
    private long _lastReport = long.MinValue / 2;
    private double _warm;
    private int _learned;

    public KickShapeDetector(KickShapeOptions? options = null)
    {
        _o = options ?? new KickShapeOptions();
        _k = _o.OffsetFrames.Length;
        _maxOffset = _o.OffsetFrames[^1];
        _template = new double[Bands * _k];
        _patch = new double[Bands * _k];
        ResetTemplate();
    }

    /// <summary>学到过几下这首歌的底鼓。</summary>
    public int Learned => _learned;

    /// <summary>诊断：每一下报出时的 (帧, 相似度, 投影比)。</summary>
    public Action<long, double, double>? Trace { get; set; }

    public int Process(ReadOnlySpan<float> mono, int sampleRate, List<KickHit> output)
    {
        if (sampleRate <= 0 || mono.IsEmpty) return 0;
        if (sampleRate != _rate) Configure(sampleRate);

        var start = _total;
        var found = 0;
        foreach (var raw in mono)
        {
            _total++;
            var x = _aaB.Run(_aaA.Run(float.IsFinite(raw) ? raw : 0f));
            if (++_decimated < _decimation) continue;
            _decimated = 0;

            for (var b = 0; b < Bands; b++)
            {
                var i = b * 4;
                var y = _filters[i + 3].Run(_filters[i + 2].Run(_filters[i + 1].Run(_filters[i].Run(x))));
                _env[b] += ((y * y) - _env[b]) * _alpha[b];
            }

            if (++_frameStep < _frameSteps) continue;
            _frameStep = 0;
            var row = (int)(_frames % Ring);
            for (var b = 0; b < Bands; b++) _levels[row, b] = Math.Max(Floor, 10 * Math.Log10(_env[b] + 1e-14));
            _frames++;

            if (_warm < _o.WarmupSeconds)
            {
                _warm += FrameSeconds;
                _score[row] = double.NegativeInfinity;
                continue;
            }

            if (Evaluate(out var onsetFrame, out var strength))
            {
                // 帧 f 覆盖的输入样本到 (f + 1) · 每帧样本数 为止；起音记在这一帧的开头。
                var onsetSample = onsetFrame * (long)_frameSteps * _decimation;
                output.Add(new KickHit(onsetSample - start, strength));
                found++;
            }
        }

        return found;
    }

    public void Reset()
    {
        foreach (ref var f in _filters.AsSpan()) f.Clear();
        _aaA.Clear();
        _aaB.Clear();
        Array.Clear(_env);
        for (var r = 0; r < Ring; r++)
        {
            _score[r] = double.NegativeInfinity;
            for (var b = 0; b < Bands; b++) _levels[r, b] = Floor;
        }

        _decimated = 0;
        _frameStep = 0;
        _frames = 0;
        _warm = 0;
        _lastReport = long.MinValue / 2;
    }

    public void ResetTemplate()
    {
        for (var b = 0; b < Bands; b++)
        {
            for (var k = 0; k < _k; k++) _template[(b * _k) + k] = PriorAt(b, _o.OffsetFrames[k] * FrameSeconds * 1000);
        }

        _learned = 0;
        UpdateTemplateStats();
    }

    private void Configure(int sampleRate)
    {
        _rate = sampleRate;
        _decimation = Math.Max(1, (int)Math.Round(sampleRate / 16000.0));
        var fs = sampleRate / (double)_decimation;
        _frameSteps = Math.Max(1, (int)Math.Round(FrameSeconds * fs));

        // 抽取之前：四阶巴特沃斯低通，截止取内部采样率的 0.42。
        var cut = Math.Min(0.42 * fs, 0.45 * sampleRate);
        _aaA = Biquad.LowPass(sampleRate, cut, 0.5411961);
        _aaB = Biquad.LowPass(sampleRate, cut, 1.3065630);

        _filters = new Biquad[Bands * 4];
        for (var b = 0; b < Bands; b++)
        {
            var lo = Edges[b];
            var hi = Math.Min(Edges[b + 1], 0.45 * fs);
            _filters[(b * 4) + 0] = Biquad.HighPass(fs, lo, 0.5411961);
            _filters[(b * 4) + 1] = Biquad.HighPass(fs, lo, 1.3065630);
            _filters[(b * 4) + 2] = Biquad.LowPass(fs, hi, 0.5411961);
            _filters[(b * 4) + 3] = Biquad.LowPass(fs, hi, 1.3065630);

            // 包络的时间常数：低频段要长一点才压得住纹波（35Hz 的纹波在 70Hz），夹在 1.5–10ms。
            var tau = Math.Clamp(0.6 / lo, 0.0015, 0.010);
            _alpha[b] = 1 - Math.Exp(-1 / (fs * tau));
        }

        Reset();
    }

    private bool Evaluate(out long onsetFrame, out double strength)
    {
        onsetFrame = 0;
        strength = 0;
        var f = _frames - 1;
        var c = f - _maxOffset;
        if (c - _o.BeforeFrom < 0) return false;

        var (similarity, ratio, lowLevel) = Score(c);
        var ok = similarity >= _o.MinSimilarity && ratio >= _o.MinProjRatio && lowLevel >= _o.SilenceDb;
        _score[c % Ring] = ok ? ratio : double.NegativeInfinity;

        // 峰值：c − 半窗 那一帧要是前后半窗里最高的。
        var p = c - _o.PeakHalf;
        if (p - _o.PeakHalf < 0) return false;
        var s = _score[p % Ring];
        if (double.IsNegativeInfinity(s)) return false;
        for (var q = p - _o.PeakHalf; q <= p + _o.PeakHalf; q++)
        {
            if (q == p) continue;
            var other = _score[q % Ring];
            if (other > s || (q < p && other == s)) return false;
        }

        if ((p - _lastReport) * FrameSeconds < _o.MinGapSeconds) return false;
        _lastReport = p;
        onsetFrame = p;

        var (sim, r, _) = Score(p);
        Trace?.Invoke(p, sim, r);
        strength = Math.Clamp(0.3 + (0.7 * (r - _o.MinProjRatio) / Math.Max(0.05, 1 - _o.MinProjRatio)), 0.3, 1);
        if (_o.Learn) MaybeLearn(sim, r);
        return true;
    }

    /// <summary>候选帧 c：填好 <see cref="_patch"/>，返回 (相似度, 投影 ÷ 样子的模长, 低频段电平)。</summary>
    private (double Similarity, double Ratio, double LowLevel) Score(long c)
    {
        var sum = 0.0;
        var dot = 0.0;
        var low = Floor;
        for (var b = 0; b < Bands; b++)
        {
            var before = 0.0;
            var n = 0;
            for (var q = c - _o.BeforeFrom; q <= c - _o.BeforeTo; q++)
            {
                before += _levels[(int)(q % Ring), b];
                n++;
            }

            before /= n;
            for (var k = 0; k < _k; k++)
            {
                var level = _levels[(int)((c + _o.OffsetFrames[k]) % Ring), b];
                if (b <= 3) low = Math.Max(low, level);
                var d = Math.Clamp(level - before, _o.ClampLowDb, 40);
                _patch[(b * _k) + k] = d;
                sum += d;
                dot += d * _template[(b * _k) + k];
            }
        }

        var ratio = dot / (_templateNorm * _templateNorm);
        double similarity;
        if (_o.Centered)
        {
            var mean = sum / _patch.Length;
            var num = 0.0;
            var den = 0.0;
            for (var i = 0; i < _patch.Length; i++)
            {
                var a = _patch[i] - mean;
                num += a * (_template[i] - _templateMean);
                den += a * a;
            }

            similarity = den <= 1e-9 ? 0 : num / (Math.Sqrt(den) * _templateCenteredNorm);
        }
        else
        {
            var den = 0.0;
            foreach (var v in _patch) den += v * v;
            similarity = den <= 1e-9 ? 0 : dot / (Math.Sqrt(den) * _templateNorm);
        }

        return (similarity, ratio, low);
    }

    /// <summary>很像、带嗒、低频涨得够的那几下，拿来往这首歌自己的底鼓靠（<see cref="_patch"/> 此刻是报出那一帧的）。</summary>
    private void MaybeLearn(double similarity, double ratio)
    {
        if (similarity < _o.LearnSimilarity || ratio < _o.LearnRatio) return;
        if (_o.RequireClickToLearn)
        {
            // 嗒：最高两段在第一个时刻涨了至少这么多。
            var click = Math.Max(_patch[(8 * _k) + 0], _patch[(9 * _k) + 0]);
            var lowRise = 0.0;
            for (var b = 0; b <= 3; b++) lowRise = Math.Max(lowRise, _patch[(b * _k) + _k - 1]);
            if (click < _o.LearnClickDb || lowRise < _o.LearnLowDb) return;
        }

        var rate = _learned < 4 ? 0.35 : _o.LearnRate;
        for (var i = 0; i < _template.Length; i++) _template[i] += (_patch[i] - _template[i]) * rate;
        _learned++;
        UpdateTemplateStats();
    }

    private void UpdateTemplateStats()
    {
        var sq = 0.0;
        var sum = 0.0;
        foreach (var v in _template)
        {
            sq += v * v;
            sum += v;
        }

        _templateNorm = Math.Sqrt(sq);
        _templateMean = sum / _template.Length;
        var c = 0.0;
        foreach (var v in _template) c += (v - _templateMean) * (v - _templateMean);
        _templateCenteredNorm = Math.Max(1e-9, Math.Sqrt(c));
    }

    /// <summary>
    /// 通用的底鼓样子：起音后 <paramref name="ms"/> 毫秒时第 <paramref name="band"/> 段比之前多出多少 dB。
    /// 按常识写的（身子从 150Hz 上下往 50Hz 掉、开头一下宽带的嗒），不是照着合成信号拟合的。
    /// </summary>
    private static double PriorAt(int band, double ms)
    {
        double[] at = [2, 6, 10, 14, 20];
        double[][] table =
        [
            [3, 7, 10, 12, 14],    // 35–55
            [6, 11, 14, 15, 15],   // 55–80
            [9, 14, 15, 14, 12],   // 80–115
            [11, 13, 12, 10, 8],   // 115–165
            [8, 8, 6, 5, 3],       // 165–240
            [5, 4, 3, 2, 1],       // 240–500
            [3, 3, 2, 1, 0],       // 500–1k
            [4, 3, 1, 0, 0],       // 1–2k
            [6, 4, 1, 0, 0],       // 2–4k
            [6, 3, 0, 0, 0],       // 4–6.5k
        ];
        var row = table[band];
        if (ms <= at[0]) return row[0];
        for (var i = 1; i < at.Length; i++)
        {
            if (ms <= at[i]) return row[i - 1] + ((row[i] - row[i - 1]) * (ms - at[i - 1]) / (at[i] - at[i - 1]));
        }

        return row[^1];
    }

    private struct Biquad
    {
        private double _b0, _b1, _b2, _a1, _a2, _z1, _z2;

        public static Biquad LowPass(double fs, double f, double q)
        {
            var w = 2 * Math.PI * f / fs;
            var alpha = Math.Sin(w) / (2 * q);
            var cos = Math.Cos(w);
            var a0 = 1 + alpha;
            return new Biquad { _b0 = (1 - cos) / 2 / a0, _b1 = (1 - cos) / a0, _b2 = (1 - cos) / 2 / a0, _a1 = -2 * cos / a0, _a2 = (1 - alpha) / a0 };
        }

        public static Biquad HighPass(double fs, double f, double q)
        {
            var w = 2 * Math.PI * f / fs;
            var alpha = Math.Sin(w) / (2 * q);
            var cos = Math.Cos(w);
            var a0 = 1 + alpha;
            return new Biquad { _b0 = (1 + cos) / 2 / a0, _b1 = -(1 + cos) / a0, _b2 = (1 + cos) / 2 / a0, _a1 = -2 * cos / a0, _a2 = (1 - alpha) / a0 };
        }

        public double Run(double x)
        {
            var y = (_b0 * x) + _z1;
            _z1 = (_b1 * x) - (_a1 * y) + _z2;
            _z2 = (_b2 * x) - (_a2 * y);
            return y;
        }

        public void Clear()
        {
            _z1 = 0;
            _z2 = 0;
        }
    }
}

internal sealed record KickShapeOptions
{
    /// <summary>取起音后哪几帧（2ms 一帧）。</summary>
    public int[] OffsetFrames { get; init; } = [1, 3, 5, 7, 10];

    /// <summary>「之前」取候选帧前 BeforeFrom … BeforeTo 帧的平均。</summary>
    public int BeforeFrom { get; init; } = 7;

    public int BeforeTo { get; init; } = 2;

    public int PeakHalf { get; init; } = 3;

    /// <summary>相似度先各减平均（整块一起涨的不算像）。</summary>
    public bool Centered { get; init; } = true;

    public double MinSimilarity { get; init; } = 0.7;

    /// <summary>投影 ÷ 样子的模长平方：至少是一下典型底鼓的这么多。</summary>
    public double MinProjRatio { get; init; } = 0.35;

    public double ClampLowDb { get; init; } = -10;

    public double MinGapSeconds { get; init; } = 0.08;

    public double SilenceDb { get; init; } = -70;

    public double WarmupSeconds { get; init; } = 0.25;

    public bool Learn { get; init; } = true;

    public double LearnSimilarity { get; init; } = 0.8;

    public double LearnRatio { get; init; } = 0.6;

    public double LearnRate { get; init; } = 0.1;

    public bool RequireClickToLearn { get; init; } = true;

    public double LearnClickDb { get; init; } = 4;

    public double LearnLowDb { get; init; } = 6;
}
