namespace LyricGloss.Core.Audio;

/// <summary>
/// 边听边估拍子，给认底鼓（<see cref="KickDetector"/>）一个「此刻离最近的拍点多远」。
///
/// 起因是真机实测（2026-09-23，用户放着一首 130 BPM 的四拍子歌，<c>UiaProbe --kick-live</c>）：那首歌的贝斯把 35–130Hz
/// 塞得很满，拍上的底鼓在这一段只比 20ms 前涨 4–9dB，拍与拍之间贝斯、人声的起音也常涨 4–6dB ——
/// 拍上被拦下的涨幅中位 5.7dB，不在拍上的中位 4.7dB，一个门限怎么定都分不开（用户反馈「四四拍的隔了几排就漏一下，
/// 有时还和人声混了」）。拍子是分得开的：底鼓几乎总落在拍点上，贝斯、人声的起音大多不在。所以拍点附近门限放低、
/// 拍与拍之间抬高 —— **仍然要真听到一下才报，拍子只决定门槛高低**，不会凭拍子在没有声音的地方凭空报一下。
///
/// 吃的只是底鼓段每 10ms 的「涨幅」（一个数），存最近 6 秒（600 个数），从中恢复不出任何声音。
/// 做法：每 0.25 秒对这 6 秒做一次自相关（70–180 BPM，乘一个以 120 BPM 为中心的宽先验挑倍频），抛物线插值到半格以内；
/// 再按这个拍长把最近 4 秒折叠起来找相位。认出一下落在拍点附近时把相位往它那边拉一点（<see cref="Nudge"/>），两次重估之间不漂。
///
/// **「锁住了」怎么判是量出来的**（两次真机记录，每段 6 秒，与把同一批起音的时刻随机打乱之后比）：
/// 「峰值 ÷ 各拍长的平均」分不开 —— 真实 1.8–5.8、打乱之后 2.0–4.8，稀疏的起音随便怎么排自相关都是尖的，第一版拿它（≥ 1.35）当判据，
/// 等于锁在噪声上。「峰值 ÷ 零延迟」（有多大比例的起音能量是周期性的）分得开：拍子清楚的那一段 0.24–0.43、打乱之后最高 0.23。
/// 所以判据是它 ≥ <see cref="LockConfidence"/>，外加最近几次估出来的拍长稳定。另一段（底鼓埋在贝斯里的那段）真实 0.14–0.21，
/// 与打乱之后分不开 —— 那一段连事后看完整段都认不出拍子，这里就不锁、退回不看拍子的那一套。
///
/// **试过、没留下的：锁住之后几秒内不轻易放手（迟滞）。** 2026-09-24 第三次真机记录里漏的几拍，诊断表上「离拍点」那列是空的，
/// 当时以为是这里掉了锁；其实那一列在「最近没有严格的底鼓证据」时也是空的，第四次记录直接数这里的 <see cref="Locked"/>：
/// 90 秒里一直锁着。漏拍是证据断了（见 <see cref="KickTuning.EvidenceRiseDb"/>），不是这里。迟滞本身还有代价：
/// 这里的锁判据偏松，随机的稀疏起音（测试里那种，200 个种子各 30 秒）也有 6.2% 的时间锁在噪声上，按时间留 4 秒涨到 28.5%，
/// 按「原拍长上的可信度 ≥ 0.22 才留」也有 10%。真机上没见过这里掉锁之前，别再加。
/// </summary>
public sealed class BeatGrid
{
    /// <summary>一格多长（秒）。</summary>
    public const double BinSeconds = 0.01;

    private const int Capacity = 600;
    private const int MinFilled = 300;
    private const int UpdateEvery = 25;
    private const double MinBpm = 70;
    private const double MaxBpm = 180;

    /// <summary>自相关峰值 ÷ 零延迟（起音能量里周期性的那一份）至少这么多才算锁住了拍子。</summary>
    public const double LockConfidence = 0.25;

    /// <summary>最近这么多次估出来的拍长，最大减最小不超过 <see cref="StablePeriodBins"/> 格才算稳。</summary>
    private const int StableEstimates = 4;

    private const double StablePeriodBins = 1.5;

    private readonly double[] _bins = new double[Capacity];
    private readonly double[] _scratch = new double[Capacity];
    private readonly double[] _recentPeriods = new double[StableEstimates];
    private int _estimates;
    private long _count;
    private double _period;
    private double _anchor;

    /// <summary>已经推进了多少格（从开始数）。</summary>
    public long Bins => _count;

    /// <summary>拍长（格）。没锁住时是 0。</summary>
    public double PeriodBins => Locked ? _period : 0;

    /// <summary>锁得多稳：自相关峰值 ÷ 零延迟。</summary>
    public double Confidence { get; private set; }

    public bool Locked => Confidence >= LockConfidence && _period > 0 && Stable;

    private bool Stable
    {
        get
        {
            if (_estimates < StableEstimates) return false;
            var min = double.PositiveInfinity;
            var max = double.NegativeInfinity;
            foreach (var p in _recentPeriods)
            {
                min = Math.Min(min, p);
                max = Math.Max(max, p);
            }

            return max - min <= StablePeriodBins;
        }
    }

    /// <summary>每格一次：这 10ms 里底鼓段涨得最多的那一下（已经减掉底噪那几个 dB、不小于 0）。</summary>
    public void Push(double onset)
    {
        _bins[_count % Capacity] = double.IsFinite(onset) ? Math.Max(0, onset) : 0;
        _count++;
        if (_count % UpdateEvery == 0) Estimate();
    }

    /// <summary>
    /// <paramref name="position"/>（格，可以带小数）离最近的拍点多远（秒）。没锁住时是正无穷。
    /// </summary>
    public double DistanceSeconds(double position)
    {
        if (!Locked) return double.PositiveInfinity;
        var phase = (position - _anchor) % _period;
        if (phase < 0) phase += _period;
        return Math.Min(phase, _period - phase) * BinSeconds;
    }

    /// <summary>认出一下落在拍点附近：把相位往它那边拉四分之一，两次重估之间跟住速度的细小变化。</summary>
    public void Nudge(double position)
    {
        if (!Locked) return;
        var phase = (position - _anchor) % _period;
        if (phase < 0) phase += _period;
        var error = phase <= _period / 2 ? phase : phase - _period;
        _anchor += 0.25 * error;
    }

    public void Reset()
    {
        Array.Clear(_bins);
        _count = 0;
        _period = 0;
        _anchor = 0;
        _estimates = 0;
        Confidence = 0;
    }

    private void Estimate()
    {
        var n = (int)Math.Min(_count, Capacity);
        if (n < MinFilled)
        {
            Confidence = 0;
            return;
        }

        // 按时间先后摊平（_scratch[0] 最早）。
        var start = _count - n;
        for (var i = 0; i < n; i++) _scratch[i] = _bins[(start + i) % Capacity];

        var minLag = (int)Math.Floor(60 / MaxBpm / BinSeconds);
        var maxLag = (int)Math.Ceiling(60 / MinBpm / BinSeconds);
        Span<double> ac = stackalloc double[maxLag + 2];
        var sum = 0.0;
        var bestScore = 0.0;
        var best = 0;
        for (var lag = minLag - 1; lag <= maxLag + 1; lag++)
        {
            var c = 0.0;
            for (var i = lag; i < n; i++) c += _scratch[i] * _scratch[i - lag];
            c /= n - lag;
            ac[lag] = c;
            if (lag < minLag || lag > maxLag) continue;
            sum += c;

            // 以 120 BPM 为中心的宽先验（对数域上一个倍频的标准差约 0.9）：同一首歌 65 与 130 BPM 都有峰时偏向常见的那个。
            var octaves = Math.Log2(lag * BinSeconds / 0.5);
            var score = c * Math.Exp(-0.5 * (octaves / 0.9) * (octaves / 0.9));
            if (score > bestScore)
            {
                bestScore = score;
                best = lag;
            }
        }

        var zero = 0.0;
        for (var i = 0; i < n; i++) zero += _scratch[i] * _scratch[i];
        zero /= n;
        if (best == 0 || sum <= 0 || zero <= 0)
        {
            Confidence = 0;
            return;
        }

        Confidence = ac[best] / zero;

        // 抛物线插值到小数格：10ms 一格，整数拍长在 4 秒里会漂出去半拍。
        var a = ac[best - 1];
        var b = ac[best];
        var c2 = ac[best + 1];
        var denominator = a - (2 * b) + c2;
        var offset = denominator < 0 ? Math.Clamp(0.5 * (a - c2) / denominator, -0.5, 0.5) : 0;
        _period = best + offset;
        _recentPeriods[_estimates % StableEstimates] = _period;
        _estimates++;

        // 相位：把最近 4 秒按拍长折叠，每个候选相位取它各拍点 ±1 格里的最大值加起来。
        var span = Math.Min(n, 400);
        var bestPhase = 0;
        var bestFold = -1.0;
        for (var phase = 0; phase < (int)Math.Ceiling(_period); phase++)
        {
            var fold = 0.0;
            for (double pos = n - 1 - phase; pos >= n - span; pos -= _period)
            {
                var i = (int)Math.Round(pos);
                var v = _scratch[Math.Clamp(i, 0, n - 1)];
                if (i - 1 >= 0) v = Math.Max(v, _scratch[i - 1]);
                if (i + 1 < n) v = Math.Max(v, _scratch[i + 1]);
                fold += v;
            }

            if (fold > bestFold)
            {
                bestFold = fold;
                bestPhase = phase;
            }
        }

        // 最近的那个拍点在第 (_count - 1 - bestPhase) 格（格的中心取 +0.5）。
        _anchor = _count - 1 - bestPhase + 0.5;
    }
}
