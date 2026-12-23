using LyricGloss.Core.Audio;

namespace UiaProbe;

/// <summary>
/// <c>--spectrum-sim</c>：合成一段 120BPM 的鼓点，扫不同的窗长与根数，量「一根线一个频点」要付的代价。
///
/// 密集档要求每根柱子落在自己的 bin 上，而 bin 变细就要把窗开长，窗一长鼓点的起落就被抹平 ——
/// 这个取舍只能量，不能猜（docs/DEVELOPMENT.md：想再调参数，先量一遍）。输出四个数：
///
/// <list type="bullet">
///   <item><b>低频摆幅</b> 最后几拍里低频那几根的最高与最低之差。用户反馈「kick 之后这个几乎没动」说的就是它小。</item>
///   <item><b>起跳</b> 从鼓点落下到低频涨到本拍峰值九成，用了几帧（一帧 = 一跳，约 20ms）。</item>
///   <item><b>相邻差</b> 相邻两根平均差多少。相邻的线读同一个 bin 时它会塌下去 —— 那就是「一段段台阶」的直接度量。</item>
///   <item><b>抖动</b> 每根自己的标准差的中位数，整条谱「有多少东西在动」。</item>
/// </list>
///
/// <c>--spectrum-ab</c>：同一时刻起两路环回捕获，一路 28 根、一路按密集档，放着歌看真实音乐下的同一组数。
/// </summary>
internal static class SpectrumProbe
{
    private const int SampleRate = 48_000;


    public static void Sim()
    {
        Console.WriteLine("=== 频谱密集度（--spectrum-sim）===");
        Console.WriteLine("  合成信号：120BPM 底鼓（55Hz，120ms 衰减）+ 80Hz 贝斯 + 1kHz/2.5kHz 器乐 + 一点底噪");
        Console.WriteLine();
        Console.WriteLine("  根数   窗长     bin     一跳     低频摆幅   起跳   相邻差   低频相邻差   抖动     每帧");

        var configs = new[]
        {
            (Bands: 28, Fft: 1024),    // 现状
            (Bands: 148, Fft: 1024),   // 只加根数，不动窗长
            (Bands: 148, Fft: 2048),
            (Bands: 148, Fft: 4096),   // FineBinHz = 12Hz 时会选到的那一档
            (Bands: 148, Fft: 8192),
            (Bands: 92, Fft: 4096),    // 常用宽度（640px 的歌词栏）
        };

        foreach (var config in configs)
        {
            var hop = 1024;  // 约 21ms，与最早那一版的帧长一致
            Print(SampleRate, config.Bands, config.Fft, hop);
        }

        // 真正会选到的参数：不同采样率下 FftSizeFor / HopFor 给的那一组。这台机器的声卡是 88.2kHz。
        Console.WriteLine();
        Console.WriteLine("  真正会选到的参数（FftSizeFor / HopFor）：");
        Console.WriteLine("  采样率   根数   窗长     bin     一跳    窗长     低频摆幅   起跳   相邻差   低频相邻差   抖动     每帧");
        foreach (var rate in new[] { 48_000, 88_200 })
        {
            foreach (var bands in new[] { 28, 92, 148 })
            {
                var fft = SpectrumAnalyzer.FftSizeFor(rate, SpectrumProfile.Focused, bands);
                var hop = SpectrumAnalyzer.HopFor(rate, SpectrumProfile.Focused, bands);
                Console.Write($"  {rate,6}");
                Print(rate, bands, fft, hop, fft * 1000.0 / rate);
            }
        }

        Console.WriteLine();
    }

    private static void Print(int sampleRate, int bands, int fft, int hop, double windowMs = double.NaN)
    {
        var result = Run(bands, fft, hop, sampleRate);
        Console.WriteLine(
            $"  {bands,4}   {fft,5}   {sampleRate / (double)fft,5:0.0}Hz   "
            + $"{hop * 1000.0 / sampleRate,4:0}ms   "
            + (double.IsNaN(windowMs) ? string.Empty : $"{windowMs,4:0}ms   ")
            + $"{result.Swing,8:0.00}   {result.Attack,4:0.0}   "
            + $"{result.Spread,6:0.000}   {result.LowSpread,8:0.000}   {result.Jitter,6:0.000}   {result.FeedMs,5:0.00}ms");
    }

    private readonly record struct Result(double Swing, double Attack, double Spread, double LowSpread, double Jitter, double FeedMs);

    private static Result Run(int bands, int fftSize, int hop, int sampleRate)
    {
        ResetNoise();
        var analyzer = new SpectrumAnalyzer(bands, fftSize, sampleRate, SpectrumProfile.Focused, hop);
        var ring = new float[fftSize];
        var frame = new float[fftSize];
        var write = 0;
        var filled = 0;
        var since = 0;

        var beatSamples = sampleRate / 2;          // 120BPM
        var total = beatSamples * 12;
        var lowCount = Math.Max(2, bands / 12);    // 最低那一截（约 8%）

        // 每一帧记一次：低频高度、整条谱、这一帧落在哪一拍的第几个样本上。
        var lowSeries = new List<(double Low, int PosInBeat)>();
        var history = new List<float[]>();
        long feedTicks = 0;
        var feeds = 0;

        for (var i = 0; i < total; i++)
        {
            ring[write] = Sample(i, beatSamples, sampleRate);
            write = write + 1 == fftSize ? 0 : write + 1;
            if (filled < fftSize) filled++;
            since++;

            if (since < hop || filled < fftSize) continue;
            since = 0;

            var tail = fftSize - write;
            Array.Copy(ring, write, frame, 0, tail);
            Array.Copy(ring, 0, frame, tail, write);

            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            analyzer.Feed(frame);
            feedTicks += System.Diagnostics.Stopwatch.GetTimestamp() - started;
            feeds++;

            double low = 0;
            for (var b = 0; b < lowCount; b++) low = Math.Max(low, analyzer.Values[b]);
            lowSeries.Add((low, i % beatSamples));
            history.Add(analyzer.Values.ToArray());
        }

        // 最后四拍：摆幅与起跳。
        var framesPerBeat = beatSamples / hop;
        var fromIndex = Math.Max(0, lowSeries.Count - (framesPerBeat * 4));
        var peak = 0.0;
        var valley = 1.0;
        var attacks = new List<double>();

        for (var beat = 0; beat < 4; beat++)
        {
            var start = fromIndex + (beat * framesPerBeat);
            if (start + framesPerBeat > lowSeries.Count) break;

            var slice = lowSeries.GetRange(start, framesPerBeat);
            var beatPeak = slice.Max(s => s.Low);
            peak = Math.Max(peak, beatPeak);

            // 谷底只看后半拍（鼓点早就过去了）。
            valley = Math.Min(valley, slice.Skip(framesPerBeat / 2).Min(s => s.Low));

            var hit = slice.FindIndex(s => s.Low >= beatPeak * 0.9);
            if (hit >= 0) attacks.Add(hit);
        }

        // 相邻两根平均差多少（最后 40 帧）。相邻的线读同一个 bin 时这个数会塌下去 —— 那就是台阶。
        // 低频那一段单独再量一次：bin 不够用的就是那里。
        var diff = 0.0;
        var compared = 0;
        var lowDiff = 0.0;
        var lowCompared = 0;
        var lowEnd = Math.Max(2, bands / 3);
        foreach (var values in history.TakeLast(40))
        {
            for (var b = 1; b < values.Length; b++)
            {
                var delta = Math.Abs(values[b] - values[b - 1]);
                compared++;
                diff += delta;
                if (b >= lowEnd) continue;
                lowCompared++;
                lowDiff += delta;
            }
        }

        // 每根自己的标准差，取中位数。
        var deviations = new List<double>();
        for (var b = 0; b < bands; b++)
        {
            var series = history.TakeLast(200).Select(v => (double)v[b]).ToList();
            var mean = series.Average();
            deviations.Add(Math.Sqrt(series.Sum(x => (x - mean) * (x - mean)) / series.Count));
        }

        deviations.Sort();

        return new Result(
            peak - valley,
            attacks.Count == 0 ? double.NaN : attacks.Average(),
            compared == 0 ? 0 : diff / compared,
            lowCompared == 0 ? 0 : lowDiff / lowCompared,
            deviations[deviations.Count / 2],
            feeds == 0 ? 0 : feedTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / feeds);
    }

    // 粉红噪声（Paul Kellet 的近似）：每个 bin 都有能量，台阶才量得出来。固定种子，可重复。
    private static uint _seed = 12345;
    private static double _p0, _p1, _p2;

    private static double PinkNoise()
    {
        _seed = (_seed * 1664525) + 1013904223;
        var white = ((_seed >> 8) / (double)0x00FFFFFF) - 0.5;

        _p0 = (0.99765 * _p0) + (white * 0.0990460);
        _p1 = (0.96300 * _p1) + (white * 0.2965164);
        _p2 = (0.57000 * _p2) + (white * 1.0526913);
        return (_p0 + _p1 + _p2 + (white * 0.1848)) * 0.35;
    }

    private static void ResetNoise()
    {
        _seed = 12345;
        _p0 = _p1 = _p2 = 0;
    }

    private static float Sample(int index, int beatSamples, int sampleRate)
    {
        var t = index / (double)sampleRate;
        var inBeat = (index % beatSamples) / (double)sampleRate;

        // 底鼓：55Hz，40ms 衰减，带一点二次谐波。
        var envelope = Math.Exp(-inBeat / 0.04);
        var kick = envelope * ((0.9 * Math.Sin(2 * Math.PI * 55 * inBeat)) + (0.25 * Math.Sin(2 * Math.PI * 110 * inBeat)));

        // 贝斯：80Hz 基频 + 前三个谐波，一直在。
        var bass = (0.12 * Math.Sin(2 * Math.PI * 80 * t))
            + (0.06 * Math.Sin(2 * Math.PI * 160 * t))
            + (0.03 * Math.Sin(2 * Math.PI * 240 * t));

        // 器乐与人声区的几个音。
        var mid = (0.08 * Math.Sin(2 * Math.PI * 440 * t))
            + (0.06 * Math.Sin(2 * Math.PI * 1_000 * t))
            + (0.04 * Math.Sin(2 * Math.PI * 2_500 * t));

        return (float)(kick + bass + mid + (PinkNoise() * 0.5));
    }

    public static void Ab(int seconds)
    {
        Console.WriteLine("=== 两路环回捕获对比（--spectrum-ab）===");
        Console.WriteLine("  需要正在放歌。A = 28 根（现状），B = 148 根（密集档）。");

        using var a = new SpectrumMonitor { Bands = 28 };
        using var b = new SpectrumMonitor { Bands = 148 };

        // 一路捕获同时喂两个分析器：两边吃的是同一批样本，数字才有可比性。
        // 频谱那一路接 A，和声轮廓那一路借来接 B（这个探针不记和声轮廓）。
        using var hub = new LoopbackHub { Spectrum = a, Structure = (mono, rate, _) => b.OnSamples(mono, rate) };
        if (!hub.Ensure(true))
        {
            Console.WriteLine("  环回捕获起不来。");
            return;
        }

        var samplesA = new List<float[]>();
        var samplesB = new List<float[]>();
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            Thread.Sleep(30);
            samplesA.Add(a.Values.ToArray());
            samplesB.Add(b.Values.ToArray());
        }

        Report("A 28 根", samplesA, a.FrameCount, seconds);
        Report("B 148 根", samplesB, b.FrameCount, seconds);
        Console.WriteLine();
    }

    private static void Report(string name, List<float[]> history, long frames, int seconds)
    {
        if (history.Count == 0 || history[^1].Length == 0)
        {
            Console.WriteLine($"  {name}：一帧都没采到");
            return;
        }

        var bands = history[^1].Length;
        var deviations = new List<double>();
        for (var band = 0; band < bands; band++)
        {
            var series = history.Where(v => v.Length == bands).Select(v => (double)v[band]).ToList();
            if (series.Count == 0) continue;
            var mean = series.Average();
            deviations.Add(Math.Sqrt(series.Sum(x => (x - mean) * (x - mean)) / series.Count));
        }

        deviations.Sort();

        var duplicates = 0;
        var compared = 0;
        foreach (var values in history.Where(v => v.Length == bands))
        {
            for (var i = 1; i < values.Length; i++)
            {
                compared++;
                if (Math.Abs(values[i] - values[i - 1]) < 1e-6) duplicates++;
            }
        }

        var low = history.Where(v => v.Length == bands).Select(v => (double)v.Take(Math.Max(2, bands / 12)).Max()).ToList();

        Console.WriteLine($"  {name}：{frames} 帧（{frames / (double)seconds:0} 帧/秒）"
                          + $"，低频 {low.Min():0.00}–{low.Max():0.00}"
                          + $"，抖动中位数 {deviations[deviations.Count / 2]:0.000}"
                          + $"，相邻重复 {(compared == 0 ? 0 : duplicates / (double)compared):P0}");
    }
}
