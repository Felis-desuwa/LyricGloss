using System.Numerics;
using System.Runtime.InteropServices;

namespace LyricGloss.Core.Audio;

/// <summary>
/// 任意整数采样率 → 16 kHz 的多相 FIR 重采样器（抗混叠抽取），流式、每批不分配。
///
/// **为什么一定要滤波再抽取。** 16 kHz 的奈奎斯特是 8 kHz，而环回混音里 8–20 kHz 满是镲片与齿音。
/// 直接隔几个取一个，f 处的能量会折到 <c>16000 - f</c>：12.48 kHz 的一个音落在 3520 Hz，
/// 正好是 A7 —— chroma 上凭空多出一个 A。测试 <c>抽取器挡住高于八千赫的混叠</c> 用的就是这个频率。
///
/// **设计**（Kaiser 窗 sinc，连续时间原型按输入采样点取值）：
/// <list type="bullet">
/// <item>通带到 7.0 kHz、阻带从 8.0 kHz 起（截止 7.5 kHz，过渡带 1 kHz），阻带衰减按 80 dB 设计（β = 7.857）。
///   8 kHz 以上的一切都在阻带里，所以没有任何能量能折回 0–8 kHz。代价是 MIDI 117–119（7.04–7.9 kHz）
///   落在过渡带里被压低 —— 那三个半音在真实音乐里几乎只有镲片与泛音，丢掉它们对 chroma 无关紧要，
///   换来的是阻带之外干干净净。</item>
/// <item>抽头数按 Kaiser 公式 <c>N-1 = (A-8) / (2.285·Δω)</c>：44.1 kHz 224 抽头，48 kHz 248，
///   88.2 kHz 448，96 kHz 488（按 8 路 SIMD 补零后的数）。</item>
/// <item>实测（2026-09-22，单音电平相对 1 kHz，四种采样率一致到 ±1 dB）：6–7 kHz 0.0 dB、7.5 kHz −6.0 dB、
///   7.9 kHz −44 dB；8.5 kHz −93～−95 dB、9 kHz −90 dB、12.48 kHz −97～−101 dB、15 kHz −105 dB。
///   阻带实际 ≥ 89.5 dB，比设计的 80 dB 更好。只抽取这一步每秒音频耗时 0.22（48 kHz）～0.46 ms（88.2 kHz），Release。</item>
/// <item>输出第 n 个样本落在输入时刻 <c>n·R/16000</c>；用精确的有理数步进（g = gcd(R, 16000)，
///   相位数 P = 16000/g：44.1 kHz 160 相、88.2 kHz 80 相、48/96 kHz 1 相），永不漂移。
///   相位数超过 <see cref="MaxPhases"/> 的怪采样率退化为把相位量化到 1/1024 个输入样本，
///   引入的时间抖动不到 11 µs（96 kHz 下），对 100 ms 一帧的 chroma 不可见。</item>
/// <item>核按输出时刻**居中**取样，所以输出与输入之间没有群延迟：第 n 个输出就是输入时刻 n·R/16000 的值。
///   代价是要等 H 个"未来"样本才能出这个点（44.1 kHz 下约 2.5 ms），对 10 Hz 的特征毫无影响。</item>
/// <item>每一相的系数单独归一到直流增益 1，否则相位之间的微小增益差会变成一个 R/P 周期的调制。</item>
/// </list>
///
/// 内环是一段连续输入与一行系数的点积，用 <see cref="Vector{T}"/> 做；输入历史用"双写"环形缓冲，
/// 任意一段窗口在内存里都是连续的，不用拆两截。
/// </summary>
internal sealed class ChromaDecimator
{
    public const int OutputRate = 16_000;

    /// <summary>通带上沿。7.0 kHz ≈ MIDI 116.9。</summary>
    public const double PassbandHz = 7_000;

    /// <summary>阻带下沿，正好是 16 kHz 的奈奎斯特：一丝能量也不许折回来。</summary>
    public const double StopbandHz = 8_000;

    public const double StopbandAttenuationDb = 80;

    /// <summary>相位表的上限。常见采样率最多 160 相；更怪的采样率量化相位，见类注释。</summary>
    public const int MaxPhases = 1_024;

    /// <summary>一次 <see cref="Process"/> 最多吃多少个输入样本。</summary>
    public const int MaxInputPerCall = 4_096;

    private readonly int _step;      // a = R / g
    private readonly int _phases;    // P = 16000 / g
    private readonly int _rows;      // 系数表的行数（= P，或量化后的 MaxPhases）
    private readonly int _half;      // H
    private readonly int _padded;    // 每行长度（补零到 SIMD 宽度的整数倍）
    private readonly float[] _coef;
    private readonly float[] _ring;  // 长度 2B，双写
    private readonly int _ringSize;  // B

    private long _written;           // 已写入的输入样本数
    private int _writePos;           // = _written % B，逐个递增维护：每个样本做一次 long 取模在 88.2 kHz 下是可见的开销
    private long _base;              // 当前输出点的整数部分 i
    private int _phase;              // 当前输出点的相位 φ ∈ [0, P)

    public ChromaDecimator(int sampleRate)
    {
        if (sampleRate < 8_000 || sampleRate > 768_000)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "采样率超出范围");
        }

        SampleRate = sampleRate;
        var g = Gcd(sampleRate, OutputRate);
        _step = sampleRate / g;
        _phases = OutputRate / g;
        _rows = Math.Min(_phases, MaxPhases);

        // 升采样（R < 16 kHz）时截止频率跟着输入的奈奎斯特降下来；常规的 44.1–96 kHz 走的都是 7.5 kHz。
        var transition = StopbandHz - PassbandHz;
        var cutoff = Math.Min((PassbandHz + StopbandHz) / 2, (sampleRate / 2.0) - (transition / 2));
        var nu = cutoff / sampleRate;                         // 每个输入样本多少周
        var deltaOmega = 2 * Math.PI * transition / sampleRate;
        var taps = (int)Math.Ceiling((StopbandAttenuationDb - 8) / (2.285 * deltaOmega)) + 1;
        _half = Math.Max(2, (taps + 1) / 2);
        var length = 2 * _half;
        var lanes = Vector<float>.Count;
        _padded = (length + lanes - 1) / lanes * lanes;

        var beta = 0.1102 * (StopbandAttenuationDb - 8.7);
        var i0Beta = BesselI0(beta);
        _coef = new float[_rows * _padded];
        var row = new double[length];

        for (var r = 0; r < _rows; r++)
        {
            var frac = r / (double)_rows;
            var sum = 0.0;
            for (var j = 0; j < length; j++)
            {
                // 第 j 个抽头对应输入样本 i - H + 1 + j，离输出时刻 i + frac 的距离：
                var u = j - _half + 1 - frac;
                var x = u / _half;
                var w = Math.Abs(x) >= 1 ? 0 : BesselI0(beta * Math.Sqrt(1 - (x * x))) / i0Beta;
                var arg = 2 * nu * u;
                var sinc = Math.Abs(arg) < 1e-12 ? 1 : Math.Sin(Math.PI * arg) / (Math.PI * arg);
                row[j] = 2 * nu * sinc * w;
                sum += row[j];
            }

            var offset = (r * _padded) + (_padded - length);
            for (var j = 0; j < length; j++) _coef[offset + j] = (float)(row[j] / sum);
        }

        _ringSize = _padded + MaxInputPerCall;
        _ring = new float[2 * _ringSize];
    }

    public int SampleRate { get; }

    /// <summary>每行多少个抽头（含补零）。</summary>
    public int Taps => _padded;

    /// <summary>出一个点要等多少个"未来"输入样本。</summary>
    public int LookaheadSamples => _half;

    /// <summary>一次 <see cref="Process"/> 最多出多少个点。</summary>
    public int MaxOutputPerCall => (int)((long)MaxInputPerCall * OutputRate / SampleRate) + 2;

    /// <summary>已经出了多少个 16 kHz 样本。第 n 个对应输入时刻 <c>n·R/16000</c>。</summary>
    public long OutputCount { get; private set; }

    /// <summary>
    /// 喂一批输入，写出这批凑得出的所有输出点，返回写了几个。
    /// <paramref name="input"/> 不超过 <see cref="MaxInputPerCall"/>，<paramref name="output"/>
    /// 不少于 <see cref="MaxOutputPerCall"/>。
    /// </summary>
    public int Process(ReadOnlySpan<float> input, Span<float> output)
    {
        if (input.Length > MaxInputPerCall) throw new ArgumentException("一次喂得太多", nameof(input));

        var ringArray = _ring;
        var size = _ringSize;
        var pos = _writePos;
        foreach (var x in input)
        {
            // 非有限值（驱动偶发的 NaN）当 0：一个 NaN 进了 FIR，会把接下来 H 个输出全部污染。
            var v = float.IsFinite(x) ? x : 0f;
            ringArray[pos] = v;
            ringArray[pos + size] = v;
            if (++pos == size) pos = 0;
        }

        _writePos = pos;
        _written += input.Length;
        var lastPos = pos == 0 ? size - 1 : pos - 1;

        var produced = 0;
        var coef = _coef.AsSpan();
        var ring = _ring.AsSpan();
        while (produced < output.Length)
        {
            var baseIndex = _base;
            int row;
            if (_rows == _phases)
            {
                row = _phase;
            }
            else
            {
                // 量化相位：四舍五入到最近的一行，进位时整数部分跟着进一。
                row = (int)((((long)_phase * _rows) + (_phases / 2)) / _phases);
                if (row >= _rows)
                {
                    row = 0;
                    baseIndex++;
                }
            }

            var end = baseIndex + _half;
            if (end > _written - 1) break;

            var endPos = lastPos - (int)(_written - 1 - end);
            if (endPos < 0) endPos += size;
            endPos += size;
            var window = ring.Slice(endPos - _padded + 1, _padded);
            output[produced++] = Dot(window, coef.Slice(row * _padded, _padded));

            OutputCount++;
            _base += _step / _phases;
            _phase += _step % _phases;
            if (_phase >= _phases)
            {
                _phase -= _phases;
                _base++;
            }
        }

        return produced;
    }

    /// <summary>清掉历史，从头开始（输入第 0 个样本之前当作全零）。</summary>
    public void Reset()
    {
        Array.Clear(_ring);
        _written = 0;
        _writePos = 0;
        _base = 0;
        _phase = 0;
        OutputCount = 0;
    }

    private static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var va = MemoryMarshal.Cast<float, Vector<float>>(a);
        var vb = MemoryMarshal.Cast<float, Vector<float>>(b)[..va.Length];
        var acc0 = Vector<float>.Zero;
        var acc1 = Vector<float>.Zero;
        var i = 0;
        for (; i + 1 < va.Length; i += 2)
        {
            acc0 += va[i] * vb[i];
            acc1 += va[i + 1] * vb[i + 1];
        }

        if (i < va.Length) acc0 += va[i] * vb[i];
        return Vector.Sum(acc0 + acc1);
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0) (a, b) = (b, a % b);
        return a;
    }

    /// <summary>第一类零阶修正贝塞尔函数，级数展开。β ≤ 10 时 30 项以内收敛到双精度。</summary>
    private static double BesselI0(double x)
    {
        var sum = 1.0;
        var term = 1.0;
        var half = x / 2;
        for (var k = 1; k < 64; k++)
        {
            term *= half / k;
            var t2 = term * term;
            sum += t2;
            if (t2 < sum * 1e-17) break;
        }

        return sum;
    }
}
