namespace LyricGloss.Core.Audio;

/// <summary>
/// 单声道浮点 PCM（任意采样率）→ 10 Hz 的 12 维音级特征（chroma）+ 每帧电平。流式，每批样本不分配。
///
/// 这是「听一遍、记住结构」的第一步：副歌第二遍换了词，旋律与和声却基本不变 ——
/// 文本看不见，chroma 看得见。现有的频谱柱子不能拿来用：它按频段比例切、每根按自己最近的峰谷归一，
/// 为了"每根都跳起来"毁掉了"第 60 秒和第 150 秒是不是同一段音乐"的可比性。
///
/// 流水线（参数取自 Goto 2006 的 RefraiD：16 kHz、4096 点、130 Hz–8 kHz，帧移改成 1600 点 = 10 Hz）：
/// <list type="number">
/// <item>抗混叠抽取到 16 kHz（<see cref="ChromaDecimator"/>）。</item>
/// <item>4096 点汉宁窗（256 ms，bin 宽 3.9 Hz），帧移 1600 点。开头垫 2048 个零，
///   于是第 k 帧的窗中心正好落在 16 kHz 下第 k·1600 个样本 = 输入第 k·R/10 个样本。</item>
/// <item>谱峰 → 音级（见 <see cref="AccumulatePeaks"/>）：只收 MIDI 48–119 的峰，二次插值细化频率，
///   按 4/3 个半音宽的 cos² 窗分给最近的音（HPCP，Gómez 2006 的做法）。</item>
/// <item>先除以最大值、再 <c>ln(1 + γ·x) / ln(1 + γ)</c> 压缩（γ = <see cref="LogGamma"/>），存成字节。
///   先除最大值是为了让压缩的形状与播放音量无关（Sound Check、音量滑块都在混音之前生效）。</item>
/// </list>
///
/// 线程：一个实例只给一条线程用（捕获线程）。采样率变了就新建一个 —— 相位表与抽头数都跟着采样率走。
///
/// **耗时**（实测 2026-09-22，Release、这台机器、10 ms 一批、和弦 + 噪声）：每秒音频 1.01 ms（48 kHz）、
/// 1.03 ms（44.1 kHz）、1.15～1.21 ms（88.2 kHz）、1.15 ms（96 kHz），单核的约 0.1%，G0 的门槛是 &lt; 2 ms。
/// 其中 FFT 0.41 ms、抽取 0.22～0.46 ms，其余是加窗、谱峰与压缩。刚启动、JIT 还在第 0 层时约 2.1 ms，
/// 几秒后分层编译追上来就回到上面的数。预热之后每批样本分配 0 字节（测试 <c>每批样本不分配内存</c>）。
/// </summary>
public sealed class ChromaExtractor
{
    public const int PitchClasses = 12;

    /// <summary>分析采样率。</summary>
    public const int AnalysisRate = ChromaDecimator.OutputRate;

    /// <summary>窗长。16 kHz 下 256 ms、bin 宽 3.9 Hz：130 Hz 处一个半音约 7.8 Hz，刚好两个 bin。</summary>
    public const int WindowSize = 4_096;

    /// <summary>帧移。16 kHz / 1600 = 10 Hz，和特征容器的帧率是同一个数。</summary>
    public const int HopSize = 1_600;

    public const int FrameRateHz = AnalysisRate / HopSize;

    /// <summary>
    /// 最低收的音：MIDI 48 = C3 ≈ 130.8 Hz。再往下是贝斯与底鼓 ——
    /// 半音只有两个 bin 宽、主瓣就把相邻音糊在一起，而且能量大得会把整帧的归一化拽走。
    /// </summary>
    public const int MinMidi = 48;

    /// <summary>最高收的音：MIDI 119 = B8 ≈ 7.9 kHz。117–119 落在抽取器的过渡带里，被压低，见 <see cref="ChromaDecimator"/>。</summary>
    public const int MaxMidi = 119;

    /// <summary>
    /// 静音门（dB，相对满幅 1.0 的 RMS）。低于它这一帧标静音、不出 chroma。
    ///
    /// -70 dB 是推断值，要在 G0 探针里量：Apple Music 的音量滑块作用在混音之前，
    /// 音量拉到很低时真实音乐也可能落到 -50 dB 上下；-70 dB 留出 20 dB 余量，
    /// 同时挡住抽取器 80 dB 阻带漏过来的残渣（-6 dB 的高频音漏进来不到 -86 dB）。
    /// </summary>
    public const double SilenceGateDb = -70;

    /// <summary>
    /// 对数压缩的 γ。不取大值：下游的 CENS 本身就是按 0.4/0.2/0.1/0.05 的对数台阶量化的，
    /// 这里压得太狠（γ = 100 时 -20 dB 的分量就被抬到 0.15）会让 12 维趋于平坦、失去区分度；
    /// γ = 10 只把 -20 dB 抬到 0.04、-10 dB 抬到 0.29，主要作用是别让人声的一个长音独占整帧。
    /// </summary>
    public const float LogGamma = 10f;

    /// <summary>
    /// 谱峰分给音的 cos² 窗全宽（半音）。HPCP 的取值：正好在音上的峰全归它，
    /// 偏 50 音分的峰两边各分 15%，偏 2/3 个半音以上不分 —— 允许 A = 432–445 这类调音偏差。
    /// </summary>
    private const double WeightWindowSemitones = 4.0 / 3.0;

    private static readonly double BinHz = AnalysisRate / (double)WindowSize;

    private readonly ChromaDecimator _decimator;
    private readonly float[] _decimated;
    private readonly float[] _ring = new float[2 * WindowSize];   // 双写，最近 4096 个样本连续
    private readonly double[] _window = Fft.HannWindow(WindowSize);
    private readonly double _windowPower;
    private readonly double[] _real = new double[WindowSize];
    private readonly double[] _imag = new double[WindowSize];
    private readonly double[] _power = new double[(WindowSize / 2) + 1];
    private readonly float[] _chroma = new float[PitchClasses];
    private readonly int _binLo;
    private readonly int _binHi;

    private int _ringPos;            // 分析环形缓冲的写位置 = 最老那个样本的位置
    private int _untilFrame;         // 再写几个样本就凑够下一帧
    private long _frameIndex;

    /// <param name="sampleRate">输入采样率，8 kHz–768 kHz（超出范围抛 <see cref="ArgumentOutOfRangeException"/>）。</param>
    public ChromaExtractor(int sampleRate)
    {
        _decimator = new ChromaDecimator(sampleRate);
        _decimated = new float[_decimator.MaxOutputPerCall];

        var sum = 0.0;
        foreach (var w in _window) sum += w * w;
        _windowPower = sum;

        // 峰的位置要在 [MIN-2/3, MAX+2/3] 半音之内才可能分到音上；插值会把峰挪最多半个 bin，所以两端各放宽一格。
        _binLo = Math.Max(1, (int)Math.Floor(MidiToHz(MinMidi - (WeightWindowSemitones / 2)) / BinHz) - 1);
        _binHi = Math.Min((WindowSize / 2) - 1, (int)Math.Ceiling(MidiToHz(MaxMidi + (WeightWindowSemitones / 2)) / BinHz) + 1);

        Reset();
    }

    public int SampleRate => _decimator.SampleRate;

    /// <summary>自构造或 <see cref="Reset"/> 以来吃掉了多少个输入样本。</summary>
    public long InputSamples { get; private set; }

    /// <summary>自构造或 <see cref="Reset"/> 以来出了多少帧。</summary>
    public long FramesEmitted => _frameIndex;

    /// <summary>
    /// 喂一批样本。凑够一帧就同步回调一次 <paramref name="onFrame"/>（一批可能出零帧或好几帧）。
    /// 不分配：把 <paramref name="onFrame"/> 缓存成字段再传，别每次现写一个捕获变量的 lambda。
    /// </summary>
    public void Process(ReadOnlySpan<float> mono, ChromaFrameHandler onFrame)
    {
        ArgumentNullException.ThrowIfNull(onFrame);

        while (!mono.IsEmpty)
        {
            var take = Math.Min(mono.Length, ChromaDecimator.MaxInputPerCall);
            var produced = _decimator.Process(mono[..take], _decimated);
            InputSamples += take;
            mono = mono[take..];

            // 第 k 帧的窗是分析缓冲里 [k·1600, k·1600 + 4096)；垫了 2048 个零，中心就在 16 kHz 下第 k·1600 个样本。
            // 按"到下一帧还差几个样本"整段拷进环形缓冲，不逐个样本判断 —— 逐个判断在 88.2 kHz 下占到总耗时的一成。
            var decimated = _decimated.AsSpan(0, produced);
            while (!decimated.IsEmpty)
            {
                var n = Math.Min(decimated.Length, _untilFrame);
                Write(decimated[..n]);
                decimated = decimated[n..];
                _untilFrame -= n;
                if (_untilFrame == 0)
                {
                    EmitFrame(onFrame);
                    _untilFrame = HopSize;
                }
            }
        }
    }

    /// <summary>
    /// 清空全部状态，下一批样本当作第 0 个样本。跳转、暂停后续播、换歌时调 ——
    /// 否则一帧的窗会把跳转前后两段不相邻的音乐拼在一起。
    /// </summary>
    public void Reset()
    {
        _decimator.Reset();
        Array.Clear(_ring);
        _ringPos = 0;
        _frameIndex = 0;
        InputSamples = 0;

        // 开头垫半窗的零：第 0 帧就以第 0 个样本为中心，跳转之后不用白等 128 ms 才出第一帧。
        // 缓冲刚清成全零，垫零只需把写位置挪过去。
        _ringPos = WindowSize / 2;
        _untilFrame = WindowSize / 2;
    }

    /// <summary>一次性提取整段（测试与离线探针用；会分配结果列表）。</summary>
    public static List<ChromaFrame> ExtractAll(ReadOnlySpan<float> mono, int sampleRate)
    {
        var extractor = new ChromaExtractor(sampleRate);
        var frames = new List<ChromaFrame>((int)(mono.Length / (sampleRate / (double)FrameRateHz)) + 2);
        extractor.Process(mono, (in ChromaFrame f) => frames.Add(f));
        return frames;
    }

    /// <summary>MIDI 音号 → 频率（A4 = 69 = 440 Hz）。</summary>
    public static double MidiToHz(double midi) => 440.0 * Math.Pow(2, (midi - 69) / 12.0);

    /// <summary>写进双写环形缓冲：每个样本同时落在 pos 与 pos + N，最近 N 个样本从写位置起总是连续的。</summary>
    private void Write(ReadOnlySpan<float> samples)
    {
        while (!samples.IsEmpty)
        {
            var n = Math.Min(samples.Length, WindowSize - _ringPos);
            samples[..n].CopyTo(_ring.AsSpan(_ringPos, n));
            samples[..n].CopyTo(_ring.AsSpan(_ringPos + WindowSize, n));
            _ringPos = (_ringPos + n) % WindowSize;
            samples = samples[n..];
        }
    }

    private void EmitFrame(ChromaFrameHandler onFrame)
    {
        // 最近 4096 个样本在双写缓冲里连续：从写位置开始数 N 个。
        var start = _ringPos;
        var energy = 0.0;
        for (var i = 0; i < WindowSize; i++)
        {
            var x = _ring[start + i] * _window[i];
            _real[i] = x;
            _imag[i] = 0;
            energy += x * x;
        }

        var rms = Math.Sqrt(energy / _windowPower);
        var db = rms > 0 ? 20 * Math.Log10(rms) : -200;
        var loudness = (byte)Math.Clamp((int)Math.Round((db + 127.5) * 2), 0, 255);

        var chroma = default(ChromaBytes);
        var silent = true;
        if (db >= SilenceGateDb)
        {
            Fft.Transform(_real, _imag);
            for (var k = _binLo - 1; k <= _binHi + 1; k++)
            {
                _power[k] = (_real[k] * _real[k]) + (_imag[k] * _imag[k]);
            }

            silent = !AccumulatePeaks(_chroma);
            if (!silent)
            {
                Compress(_chroma);
                ChromaMath.ToBytes(_chroma, chroma);
                silent = IsAllZero(chroma);
            }
        }

        var center = (long)Math.Round(_frameIndex * (double)HopSize * SampleRate / AnalysisRate);
        var frame = new ChromaFrame(_frameIndex, center, chroma, loudness, silent);
        _frameIndex++;
        onFrame(in frame);
    }

    /// <summary>
    /// 谱峰 → 12 个音级的能量。返回 false 表示范围内一个峰都没有。
    ///
    /// **线性 bin 与对数音高的分辨率问题**：130 Hz 处一个半音只有约 7.8 Hz = 2 个 bin，而汉宁窗主瓣
    /// 半宽就是 2 个 bin。按"每个 bin 归最近的音"去累加，一个纯音 C3 的主瓣会把约三成能量摊到 B 与 C#
    /// 上 —— 低音区的 chroma 被系统性抹平。这里改成只取谱峰：对峰与两侧的对数功率做二次插值，
    /// 把峰的频率细化到零点几个 bin，峰的功率整个分给它细化后的音高。旁瓣（-31 dB）也会成峰，
    /// 但经过对数压缩后不到 1/255，量化掉了。
    /// </summary>
    private bool AccumulatePeaks(Span<float> chroma)
    {
        chroma.Clear();
        var any = false;
        var halfWidth = WeightWindowSemitones / 2;

        for (var k = _binLo; k <= _binHi; k++)
        {
            var p = _power[k];
            if (p <= 0 || p <= _power[k - 1] || p < _power[k + 1]) continue;

            var a = Math.Log(Math.Max(_power[k - 1], 1e-30));
            var b = Math.Log(p);
            var c = Math.Log(Math.Max(_power[k + 1], 1e-30));
            var denom = a - (2 * b) + c;
            var delta = denom < 0 ? 0.5 * (a - c) / denom : 0;
            delta = Math.Clamp(delta, -0.5, 0.5);
            var peakPower = Math.Exp(b - (0.25 * (a - c) * delta));
            var hz = (k + delta) * BinHz;
            if (hz <= 0) continue;

            var pitch = 69 + (12 * Math.Log2(hz / 440.0));
            var lo = Math.Max(MinMidi, (int)Math.Ceiling(pitch - halfWidth));
            var hi = Math.Min(MaxMidi, (int)Math.Floor(pitch + halfWidth));
            for (var n = lo; n <= hi; n++)
            {
                var d = (pitch - n) / halfWidth;          // -1..1
                var w = Math.Cos(Math.PI / 2 * d);
                w *= w;
                if (w <= 0) continue;
                chroma[n % PitchClasses] += (float)(w * peakPower);
                any = true;
            }
        }

        return any;
    }

    private static void Compress(Span<float> chroma)
    {
        var max = 0f;
        foreach (var v in chroma) max = Math.Max(max, v);
        if (!(max > 0)) return;

        var norm = 1f / MathF.Log(1 + LogGamma);
        for (var i = 0; i < chroma.Length; i++)
        {
            chroma[i] = MathF.Log(1 + (LogGamma * chroma[i] / max)) * norm;
        }
    }

    private static bool IsAllZero(ReadOnlySpan<byte> chroma)
    {
        foreach (var b in chroma)
        {
            if (b != 0) return false;
        }

        return true;
    }
}
