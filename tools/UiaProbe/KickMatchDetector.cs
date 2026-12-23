using LyricGloss.Core.Audio;

namespace UiaProbe;

/// <summary>
/// 原型（只在探针里，没进程序）：记住这首歌的底鼓「长什么样」（波形），之后拿这段波形去对（匹配滤波）。
///
/// 流行、电子音乐里底鼓多半是同一个采样一遍遍放，每一下的波形几乎一样；贝斯是固定音高的长音、人声是一串谐波，
/// 和一下「从高往低滑」的底鼓波形对不上。能量检测只看「变响了多少」，底鼓被贝斯盖住时涨不出来；
/// 匹配滤波看的是「这里有没有这段波形」，盖住了照样对得上（贝斯与底鼓不相关，相加之后投影只多一点噪声）。
///
/// 老师：上线的 <see cref="KickDetector"/> 报出的几下（它在清楚的地方已经很准）。每一下在 ±8ms 里对齐之后平均进模板；
/// 前 3 下要互相像才算数。模板有了之后由匹配滤波来报，老师只继续教；老师连着几下都对不上模板（换歌了）就扔掉重学。
/// 模板没有之前照老师报。<see cref="KickMatchOptions.Hybrid"/>：老师一直照报，匹配只补老师漏掉的（拍上，或拍间特别像）。
///
/// **结果（2026-09-24）：没进程序。** 真歌（128 BPM 的四拍子歌，两次各 90 秒，<c>--kick-live</c>）上单独用：有动静的拍认出 91% / 92%（1.6kHz）、
/// 92% / 93%（宽带 16kHz），上线的 92% / 97%；「夹着漏」5 / 5、3 / 4，上线的 5 / 3。补漏（混合）：93% / 97%，「夹着漏」2 / 1。
/// 合成信号（<c>--kick-shape-sim</c>，21 段）上单独用平均命中 96%、误报合计每分钟 1186 次（上线的 91% / 309）——
/// 模板大半是底鼓后半截那段低频正弦，身子短的原声鼓、比贝斯还轻的底鼓那两段里它和同音高的贝斯对得上（每分钟 148 / 388 次）。
/// 补漏：平均 93–94%、误报 231–331。代价是这首歌放着时内存里一直留着一段 30ms 的底鼓平均波形 —— 那是声音本身，
/// 不是「几个电平数」，程序里的隐私说明（只算有没有底鼓、不存任何数）就不成立了，要上线得先问用户。
/// </summary>
internal sealed class KickMatchDetector
{
    private const int Ring = 2048;

    private readonly KickMatchOptions _o;
    private readonly KickDetector _teacher;
    private readonly List<KickHit> _teacherHits = [];
    private readonly Queue<long> _pendingLessons = new();

    private int _rate;
    private int _decimation = 1;
    private double _fs;
    private Biquad _aaA;
    private Biquad _aaB;
    private Biquad _hp;
    private Biquad _lpA;
    private Biquad _lpB;
    private int _decimated;
    private long _total;
    private long _n;
    private readonly float[] _x = new float[Ring];

    private int _length;
    private int _pre;
    private int _search;
    private int _peakHalf;
    private int _minGap;
    private double[] _template = [];
    private double _templateEnergy;
    private int _count;
    private double _typicalAmp;
    private int _misses;
    private double _energy;
    private readonly double[] _score = new double[Ring];
    private long _lastReport = long.MinValue / 2;
    private long _lastTeacher = long.MinValue / 2;

    public KickMatchDetector(KickMatchOptions? options = null)
    {
        _o = options ?? new KickMatchOptions();
        _teacher = new KickDetector(_o.Teacher);
    }

    /// <summary>学进模板的有几下。</summary>
    public int Learned => _count;

    /// <summary>模板扔掉重学过几次。</summary>
    public int Relearns { get; private set; }

    /// <summary>混合模式：老师漏了、匹配补上的（拍上 / 拍间）。</summary>
    public int OnBeatRescues { get; private set; }

    public int OffBeatRescues { get; private set; }

    public int Process(ReadOnlySpan<float> mono, int sampleRate, List<KickHit> output)
    {
        if (sampleRate <= 0 || mono.IsEmpty) return 0;
        if (sampleRate != _rate) Configure(sampleRate);

        var start = _total;
        _teacherHits.Clear();
        _teacher.Process(mono, sampleRate, _teacherHits);
        var found = 0;
        var teacherIndex = 0;

        foreach (var raw in mono)
        {
            _total++;
            var v = _aaB.Run(_aaA.Run(float.IsFinite(raw) ? raw : 0f));
            if (++_decimated < _decimation) continue;
            _decimated = 0;

            var y = _lpB.Run(_lpA.Run(_hp.Run(v)));
            var slot = (int)(_n % Ring);
            var leaving = _n >= _length ? _x[(int)((_n - _length) % Ring)] : 0f;
            _x[slot] = (float)y;
            _energy += (y * y) - (leaving * (double)leaving);
            if (_energy < 0) _energy = 0;
            _n++;

            // 老师这一批报的：起音换算到内部采样，先记下，等后面的样本到齐了再学。
            while (teacherIndex < _teacherHits.Count && start + _teacherHits[teacherIndex].Offset <= _total)
            {
                var onset = (start + _teacherHits[teacherIndex].Offset) / _decimation;
                _pendingLessons.Enqueue(onset);
                if (_count < _o.MinLearned || (_o.Hybrid && onset - _lastReport >= _minGap))
                {
                    // 模板还没有：照老师报。
                    output.Add(_teacherHits[teacherIndex]);
                    found++;
                    _lastReport = onset;
                }

                _lastTeacher = onset;
                teacherIndex++;
            }

            while (_pendingLessons.Count > 0 && _pendingLessons.Peek() - _pre + _length + _search < _n)
            {
                Learn(_pendingLessons.Dequeue());
            }

            if (_count >= _o.MinLearned && _n > _length && Match(out var onsetAt, out var strength))
            {
                output.Add(new KickHit((onsetAt * _decimation) - start, strength));
                found++;
            }
        }

        // 老师报在批尾之后的（理论上没有）也补上。
        for (; teacherIndex < _teacherHits.Count; teacherIndex++)
        {
            _pendingLessons.Enqueue((start + _teacherHits[teacherIndex].Offset) / _decimation);
            if (_count < _o.MinLearned || _o.Hybrid)
            {
                output.Add(_teacherHits[teacherIndex]);
                found++;
            }
        }

        return found;
    }

    public void Reset()
    {
        _teacher.Reset();
        _aaA.Clear();
        _aaB.Clear();
        _hp.Clear();
        _lpA.Clear();
        _lpB.Clear();
        Array.Clear(_x);
        Array.Fill(_score, double.NegativeInfinity);
        _pendingLessons.Clear();
        _energy = 0;
        _n = 0;
        _decimated = 0;
        _lastReport = long.MinValue / 2;
    }

    private void Configure(int sampleRate)
    {
        _rate = sampleRate;
        _decimation = Math.Max(1, (int)Math.Round(sampleRate / _o.InternalRate));
        _fs = sampleRate / (double)_decimation;
        var cut = Math.Min(0.4 * _fs, 0.45 * sampleRate);
        _aaA = Biquad.LowPass(sampleRate, cut, 0.5411961);
        _aaB = Biquad.LowPass(sampleRate, cut, 1.3065630);
        _hp = Biquad.HighPass(_fs, _o.LowCutHz, Math.Sqrt(0.5));
        var high = Math.Min(_o.HighCutHz, 0.4 * _fs);
        _lpA = Biquad.LowPass(_fs, high, 0.5411961);
        _lpB = Biquad.LowPass(_fs, high, 1.3065630);
        _length = Math.Max(8, (int)Math.Round(_o.TemplateSeconds * _fs));
        _pre = (int)Math.Round(_o.PreSeconds * _fs);
        _search = (int)Math.Round(_o.SearchSeconds * _fs);
        _peakHalf = Math.Max(1, (int)Math.Round(_o.PeakSeconds * _fs));
        _minGap = (int)Math.Round(_o.MinGapSeconds * _fs);
        _template = new double[_length];
        _templateEnergy = 0;
        _count = 0;
        _typicalAmp = 0;
        _misses = 0;
        Reset();
    }

    /// <summary>老师报的一下：在 ±search 里找与模板最像的对齐，像就平均进去。</summary>
    private void Learn(long onset)
    {
        var from = onset - _pre;
        if (from - _search < 0 || _n - (from - _search) > Ring - 4) return;

        if (_count == 0)
        {
            for (var i = 0; i < _length; i++) _template[i] = _x[(int)((from + i) % Ring)];
            _templateEnergy = Energy(_template);
            if (_templateEnergy <= 1e-12) return;
            _count = 1;
            _typicalAmp = 1;
            _misses = 0;
            return;
        }

        var best = double.NegativeInfinity;
        var bestShift = 0;
        for (var shift = -_search; shift <= _search; shift++)
        {
            var (ncc, _) = Correlate(from + shift);
            if (ncc > best)
            {
                best = ncc;
                bestShift = shift;
            }
        }

        var need = _count < _o.MinLearned ? _o.BootstrapNcc : _o.LearnNcc;
        if (best < need)
        {
            // 对不上：模板还没立住就换这一下重来；立住了就数连着几下对不上（换歌了）。
            if (_count < _o.MinLearned)
            {
                _count = 0;
                Learn(onset);
                return;
            }

            if (++_misses >= _o.RelearnAfterMisses)
            {
                _count = 0;
                Relearns++;
                Learn(onset);
            }

            return;
        }

        _misses = 0;
        var (_, amp) = Correlate(from + bestShift);
        var rate = _count < 8 ? 1.0 / (_count + 1) : _o.LearnRate;

        // 模板按「单位幅度」平均：先把这一下缩到模板的量级再平均，响的那几下不会把轻的淹掉。
        var scale = amp > 1e-9 ? 1 / amp : 1;
        for (var i = 0; i < _length; i++) _template[i] += ((_x[(int)((from + bestShift + i) % Ring)] * scale) - _template[i]) * rate;
        _templateEnergy = Energy(_template);
        _typicalAmp += (amp - _typicalAmp) * (_count < 8 ? 1.0 / (_count + 1) : 0.15);
        _count++;
    }

    /// <summary>从 <paramref name="from"/> 起的一段与模板：(归一化相关, 投影幅度 = 这段里有几倍模板)。</summary>
    private (double Ncc, double Amp) Correlate(long from)
    {
        var dot = 0.0;
        var energy = 0.0;
        for (var i = 0; i < _length; i++)
        {
            double v = _x[(int)((from + i) % Ring)];
            dot += v * _template[i];
            energy += v * v;
        }

        if (energy <= 1e-14 || _templateEnergy <= 1e-14) return (0, 0);
        return (dot / Math.Sqrt(energy * _templateEnergy), dot / _templateEnergy);
    }

    /// <summary>以刚进来的样本为窗尾对一次模板；峰值确认之后报。</summary>
    private bool Match(out long onset, out double strength)
    {
        onset = 0;
        strength = 0;
        var end = _n - 1;
        var from = end - _length + 1;
        var dot = 0.0;
        for (var i = 0; i < _length; i++) dot += _x[(int)((from + i) % Ring)] * _template[i];
        var ncc = _energy <= 1e-14 ? 0 : dot / Math.Sqrt(_energy * _templateEnergy);
        var amp = dot / _templateEnergy;
        var ok = ncc >= _o.MinNcc && amp >= _o.MinAmpRatio * _typicalAmp;
        _score[end % Ring] = ok ? ncc * Math.Sqrt(Math.Max(0, amp)) : double.NegativeInfinity;

        var p = end - _peakHalf;
        if (p < 0) return false;
        var s = _score[p % Ring];
        if (double.IsNegativeInfinity(s)) return false;
        for (var q = p - _peakHalf; q <= p + _peakHalf; q++)
        {
            if (q == p || q < 0) continue;
            var other = _score[q % Ring];
            if (other > s || (q < p && other == s)) return false;
        }

        var at = p - _length + 1 + _pre;
        if (at - _lastReport < _minGap) return false;
        if (_o.Hybrid)
        {
            var (nccAt, ampAt) = Correlate(p - _length + 1);
            var beat = _teacher.Grid.DistanceSeconds(at / _fs / BeatGrid.BinSeconds);
            var onBeat = beat <= _o.BeatWindowSeconds;
            if (!onBeat && (nccAt < _o.OffBeatNcc || ampAt < _o.OffBeatAmpRatio * _typicalAmp)) return false;
            if (onBeat) OnBeatRescues++;
            else OffBeatRescues++;
        }

        _lastReport = at;
        onset = at;

        var (_, a) = Correlate(p - _length + 1);
        strength = Math.Clamp(0.3 + (0.7 * a / Math.Max(1e-9, _typicalAmp)), 0.3, 1);
        return true;
    }

    private static double Energy(double[] v)
    {
        var e = 0.0;
        foreach (var x in v) e += x * x;
        return e;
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

internal sealed record KickMatchOptions
{
    public KickTuning? Teacher { get; init; }

    public double InternalRate { get; init; } = 4000;

    public double LowCutHz { get; init; } = 30;

    public double HighCutHz { get; init; } = 1600;

    /// <summary>模板多长：越长越认得准（对得上的样本越多），但要等它整段过去才知道。</summary>
    public double TemplateSeconds { get; init; } = 0.03;

    /// <summary>模板从老师报的起音之前多少开始（老师报的是过门限那一刻，真的起音还要早几毫秒）。</summary>
    public double PreSeconds { get; init; } = 0.006;

    public double SearchSeconds { get; init; } = 0.008;

    public double PeakSeconds { get; init; } = 0.003;

    public double MinGapSeconds { get; init; } = 0.08;

    public int MinLearned { get; init; } = 3;

    public double BootstrapNcc { get; init; } = 0.6;

    public double LearnNcc { get; init; } = 0.5;

    public double LearnRate { get; init; } = 0.1;

    public int RelearnAfterMisses { get; init; } = 4;

    public double MinNcc { get; init; } = 0.5;

    /// <summary>投影幅度至少是这首歌底鼓平常幅度的这么多。</summary>
    public double MinAmpRatio { get; init; } = 0.3;

    /// <summary>混合：上线那一路照报，匹配只补它漏的 —— 拍上（老师的拍子）按上面的门限，拍间要更像、更响。</summary>
    public bool Hybrid { get; init; }

    public double BeatWindowSeconds { get; init; } = 0.035;

    public double OffBeatNcc { get; init; } = 0.75;

    public double OffBeatAmpRatio { get; init; } = 0.5;
}
