namespace LyricGloss.Core.Audio;

/// <summary>
/// 一帧样本 → 若干条频段的高度（0–1），从低频到高频。
///
/// 这是歌词条上那排跳动柱子的全部算法。刻意做成纯函数式的一个类：
/// 喂样本、读高度，不碰音频设备、不碰 UI，于是"柱子该跳成什么样"能被直接测到，
/// 而不必先接一块声卡。
/// </summary>
public sealed class SpectrumAnalyzer
{
    /// <summary>
    /// 频段下限，也是高频补偿的基准。
    ///
    /// 40Hz：再往下是听不见也看不出的低频，柱子会被鼓点常年顶满。
    /// 上限与怎么切见 <see cref="SpectrumBands"/>。
    /// </summary>
    private const double MinHz = SpectrumBands.MinHz;

    /// <summary>
    /// 相对**当前参考电平**的动态范围。0dB = 此刻最响的那一段。
    ///
    /// 早先用的是绝对区间（-70 到 -12dB），那在压得很狠的现代母带上会整条谱一起撞顶：
    /// 每根柱子都贴着上限，看起来齐刷刷一排、毫无起伏 —— 用户说的"没有动感"就是这个。
    /// 改成相对之后，安静的歌和吵的歌都能用满整个高度。
    /// </summary>
    private const double RangeDb = 42;

    /// <summary>
    /// 参考电平的回落速度。慢一点，免得一个鼓点过去整条谱的标尺就跟着塌下来 ——
    /// 那会让柱子在鼓点之间反而变高，看着很怪。
    /// </summary>
    private const double ReferenceDecay = 0.994;

    /// <summary>参考电平的下限。没有它，静音时参考会一路衰到 0，然后底噪被放大成满格。</summary>
    private const double MinReference = 1e-4;

    /// <summary>
    /// 曲线。&gt;1 会把低处压得更低，谷更深、峰更突出。
    /// 线性映射看起来永远是"一片中等高度在轻微晃"。
    /// </summary>
    private const double Gamma = 1.35;

    /// <summary>
    /// 高频补偿，每倍频程多少 dB。
    ///
    /// 音乐的能量天然随频率滚降（大约 -6dB/oct），不补的话右半边永远趴在底下，
    /// 只有最左边几根在动 —— 那不是"频谱"，那是个低音表。
    /// </summary>
    private const double TiltDbPerOctave = 4.5;

    /// <summary>
    /// 起落速度。涨得快、落得慢 —— 这是收音机上那种柱子的手感来源：
    /// 两边一样快会显得神经质，落得太慢又会糊成一片不动的墙。
    /// 早先落得太慢（0.13），柱子在鼓点之间来不及回落，整条看起来是"抖"而不是"跳"。
    /// </summary>
    private const double Attack = 0.62;
    private const double Decay = 0.22;

    // ---------- 压缩档（新样式）的动态 ----------
    //
    // 实测 2026-09-18（88.2kHz 声卡，真实音乐 8 秒，每 30ms 采一次）：旧算法下 28 根柱子
    // 全部挤在 0.4–0.75 之间，每根的标准差只有 0.11 左右；低频那几根均值 0.39–0.51、最高 0.7–0.8，
    // 高频均值反而 0.72 常年顶着。用户反馈「少了点动感，kick 之后这个几乎没动」。三个原因：
    //
    // 1. 88.2kHz 下 1024 点一个 bin 就是 86Hz，底鼓的基频（50–60Hz）落在第一个 bin 下面，
    //    大半能量根本没进来。→ FFT 长度按采样率走，见 FftSizeFor。
    // 2. +4.5dB/oct 的高频补偿到 9kHz 累计抬了 35dB，高频比底鼓还响，成了整条的标尺。→ 3dB/oct。
    // 3. 42dB 的全局相对量程对一条十几像素高的柱子太宽：底鼓一下涨 10–12dB，只折成两三个像素。
    //    → 每根按自己最近的起伏范围归一化（下面这一组），再按它离最响那一根有多远压一下封顶。

    /// <summary>压缩档的高频补偿。粉红噪声每倍频程掉 3dB，补 3dB 正好拉平。</summary>
    private const double FocusedTiltDbPerOctave = 3.0;

    /// <summary>一根柱子的量程至少这么宽。窄了的话底噪那一两 dB 的抖动会被放大成满格乱跳。</summary>
    private const double MinSpanDb = 12;

    /// <summary>量程最多这么宽。静音之后下沿被拖到很低，恢复播放时靠它兜住，不至于整条一下顶满。</summary>
    private const double MaxSpanDb = 30;

    /// <summary>上沿（最近的峰）回落的时间常数。一两拍之内落不下去，下一个鼓点才又能顶到头。</summary>
    private const double CeilingTauSeconds = 1.0;

    /// <summary>下沿往上跟的时间常数：慢，两拍之间的谷才留得住。</summary>
    private const double FloorRiseTauSeconds = 1.5;

    /// <summary>下沿往下跟的时间常数：快，安静段一来量程马上张开。</summary>
    private const double FloorFallTauSeconds = 0.25;

    /// <summary>全局最响那一根的回落时间常数。</summary>
    private const double GlobalTauSeconds = 3.0;

    /// <summary>
    /// 一根柱子最近的峰比全局最响那根低这么多 dB 时，它的封顶降到 <see cref="MinPresence"/>。
    /// 没有这一条的话每根都归一化到满格，整条谱会变成一排一样高的柱子，看不出哪一段在响。
    /// </summary>
    private const double PresenceRangeDb = 30;

    private const double MinPresence = 0.3;

    /// <summary>全局低于这个电平当静音：什么都不画，别把底噪归一化成满格。</summary>
    private const double NoiseGateDb = -85;

    private const double SilenceDb = -120;

    private const double FocusedGamma = 1.2;

    private readonly int _fftSize;
    private readonly double[] _window;
    private readonly double[] _real;
    private readonly double[] _imag;
    private readonly int[] _bandStart;
    private readonly int[] _bandEnd;
    private readonly double[] _bandGain;
    private readonly double[] _scratch;
    private readonly float[] _values;
    private readonly double[] _ceilingDb;
    private readonly double[] _floorDb;
    private readonly double _frameSeconds;

    private double _reference = MinReference;
    private double _globalDb = SilenceDb;
    private bool _primed;

    /// <param name="bandCount">柱子数量。</param>
    /// <param name="fftSize">必须是 2 的幂。1024 在 48kHz 下约 21ms，够跟上鼓点。</param>
    /// <param name="sampleRate">采样率。</param>
    /// <param name="profile">频率轴怎么切、高度怎么算。默认是最早那一版。</param>
    /// <param name="hopSize">
    /// 两帧之间隔多少个样本（重叠窗）。0 或与 <paramref name="fftSize"/> 相同表示不重叠。
    ///
    /// **涨落的时间常数按它算，不按窗长算。** 窗开长是为了频率分辨率（一根线一个频点），
    /// 出帧的间隔仍然是一跳一帧 —— 把 20ms 的跳步当成 85ms 的帧长，起落会慢四倍。
    /// </param>
    public SpectrumAnalyzer(
        int bandCount, int fftSize, int sampleRate,
        SpectrumProfile profile = SpectrumProfile.Legacy,
        int hopSize = 0)
    {
        if (bandCount <= 0) throw new ArgumentOutOfRangeException(nameof(bandCount));
        if (fftSize <= 1 || (fftSize & (fftSize - 1)) != 0)
        {
            throw new ArgumentException("FFT 长度必须是 2 的幂", nameof(fftSize));
        }

        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));

        _fftSize = fftSize;
        _window = Fft.HannWindow(fftSize);
        _real = new double[fftSize];
        _imag = new double[fftSize];
        _values = new float[bandCount];

        _bandStart = new int[bandCount];
        _bandEnd = new int[bandCount];
        _bandGain = new double[bandCount];
        _scratch = new double[bandCount];
        _ceilingDb = new double[bandCount];
        _floorDb = new double[bandCount];
        _frameSeconds = (hopSize > 0 ? Math.Min(hopSize, fftSize) : fftSize) / (double)sampleRate;
        Profile = profile;
        BuildBands(bandCount, fftSize, sampleRate, profile);
    }

    public SpectrumProfile Profile { get; }

    /// <summary>28 根那一档的目标 bin 宽度。88.2kHz 下 1024 点一个 bin 是 86Hz，底鼓基频掉在第一个 bin 下面。</summary>
    public const double CoarseBinHz = 50;

    /// <summary>
    /// 根数很多时的目标 bin 宽度。
    ///
    /// 「一根线对应一个频点」要求每根柱子至少落在自己的 bin 上，而线一密，低频那几十根就挤在
    /// 40–250Hz 里：150 根时最低那几根宽不到 2Hz，真要分开得开到 32768 点（0.7 秒的窗），
    /// 那时候一个鼓点要过小半秒才涨起来，动感全没了。12Hz 是折中：250Hz 以上每根都有自己的 bin，
    /// 更低的那几根仍会几根共用一个 —— 那是 FFT 分辨率，不是划分的问题。
    /// </summary>
    public const double FineBinHz = 12;

    /// <summary>出帧的间隔（秒）。窗可以更长（重叠），但帧率保持不变。</summary>
    public const double HopSeconds = 0.02;

    /// <summary>
    /// 这个采样率、这么多根柱子下用多长的 FFT。
    ///
    /// Legacy 固定 1024 —— 它承诺的是和原来一模一样。压缩档按根数在
    /// <see cref="CoarseBinHz"/>–<see cref="FineBinHz"/> 之间选目标 bin 宽度：根数越多，
    /// 每根覆盖的频率越窄，bin 就得跟着变细，否则相邻几根读的是同一个 bin、画出来是一段段台阶。
    /// 窗长因此会超过一帧的时长，出帧间隔由 <see cref="HopFor"/> 管（重叠窗）。
    /// </summary>
    public static int FftSizeFor(
        int sampleRate, SpectrumProfile profile, int bandCount = SpectrumBands.DefaultBandCount)
    {
        if (profile == SpectrumProfile.Legacy || sampleRate <= 0) return 1024;

        var target = Math.Clamp(
            CoarseBinHz * SpectrumBands.DefaultBandCount / Math.Max(1, bandCount), FineBinHz, CoarseBinHz);

        var size = 512;
        while (size < sampleRate / target && size < 16_384) size *= 2;
        return size;
    }

    /// <summary>
    /// 两帧之间隔多少个样本。压缩档固定 <see cref="HopSeconds"/>（约 20ms，与最早那一版的帧长一致），
    /// 窗再长也照这个节奏出帧；Legacy 不重叠。
    /// </summary>
    public static int HopFor(
        int sampleRate, SpectrumProfile profile, int bandCount = SpectrumBands.DefaultBandCount)
    {
        var fft = FftSizeFor(sampleRate, profile, bandCount);
        if (profile == SpectrumProfile.Legacy || sampleRate <= 0) return fft;

        var size = 512;
        while (size < sampleRate * HopSeconds && size < fft) size *= 2;
        return Math.Min(size, fft);
    }

    public int Count => _values.Length;

    /// <summary>各频段当前的高度，0–1。低频在前。</summary>
    public IReadOnlyList<float> Values => _values;

    /// <summary>
    /// 喂一帧单声道样本。长度不足 <c>fftSize</c> 时补零；多了只取前 <c>fftSize</c> 个。
    /// </summary>
    public void Feed(ReadOnlySpan<float> mono)
    {
        var take = Math.Min(mono.Length, _fftSize);

        for (var i = 0; i < take; i++)
        {
            _real[i] = mono[i] * _window[i];
            _imag[i] = 0;
        }

        for (var i = take; i < _fftSize; i++)
        {
            _real[i] = 0;
            _imag[i] = 0;
        }

        Fft.Transform(_real, _imag);

        double frameMax = 0;

        for (var band = 0; band < _values.Length; band++)
        {
            var start = _bandStart[band];
            var end = _bandEnd[band];

            // 段内取峰值而不是均值：均值会把一个尖锐的音符摊平，
            // 柱子看起来对不上耳朵听到的重音。
            double peak = 0;
            for (var bin = start; bin <= end; bin++)
            {
                var magnitude = Math.Sqrt((_real[bin] * _real[bin]) + (_imag[bin] * _imag[bin]));
                if (magnitude > peak) peak = magnitude;
            }

            // 归一化：FFT 的幅度随长度线性增长，除掉之后才与音量对得上。
            // 再乘上高频补偿，否则右半边永远趴着。
            peak = peak * 2 / _fftSize * _bandGain[band];

            _scratch[band] = peak;
            if (peak > frameMax) frameMax = peak;
        }

        if (Profile == SpectrumProfile.Focused)
        {
            NormalizeFocused();
            return;
        }

        // 参考电平跟着当前响度走：涨立刻跟上，落得很慢。
        // 这样安静的歌和吵的歌都能用满整个高度，而不是一个贴底、一个撞顶。
        _reference = Math.Max(frameMax, _reference * ReferenceDecay);
        if (_reference < MinReference) _reference = MinReference;

        for (var band = 0; band < _values.Length; band++)
        {
            var relative = _scratch[band] / _reference;
            var db = relative <= 1e-9 ? -RangeDb : 20 * Math.Log10(relative);

            var level = Math.Clamp((db + RangeDb) / RangeDb, 0, 1);

            // 伽马把低处压得更低：谷更深、峰更突出。
            // 线性映射看起来永远是"一片中等高度在轻微晃"。
            Apply(band, (float)Math.Pow(level, Gamma));
        }
    }

    /// <summary>
    /// 压缩档：每根柱子按自己最近的起伏范围归一化（常量上面那段注释说了为什么）。
    ///
    /// 上沿 = 这一根最近的峰（立刻跟上、约 1 秒落回），下沿 = 最近的谷（往下快、往上慢），
    /// 量程夹在 12–30dB。于是底鼓一来低频那几根能顶到头、两拍之间又落下去 ——
    /// 用的是它自己的起伏，而不是拿全谱最响的那一段当尺子。
    /// 最后按「离全局最响那一根有多远」压一下封顶，整条谱的形状（哪一段在响）才留得住。
    /// </summary>
    private void NormalizeFocused()
    {
        var ceilingFall = 1 - Math.Exp(-_frameSeconds / CeilingTauSeconds);
        var floorRise = 1 - Math.Exp(-_frameSeconds / FloorRiseTauSeconds);
        var floorFall = 1 - Math.Exp(-_frameSeconds / FloorFallTauSeconds);
        var globalFall = 1 - Math.Exp(-_frameSeconds / GlobalTauSeconds);

        var frameMaxDb = SilenceDb;
        for (var band = 0; band < _values.Length; band++)
        {
            var magnitude = _scratch[band];
            var db = magnitude > 1e-9 ? Math.Max(SilenceDb, 20 * Math.Log10(magnitude)) : SilenceDb;
            _scratch[band] = db;
            if (db > frameMaxDb) frameMaxDb = db;
        }

        _globalDb = frameMaxDb > _globalDb ? frameMaxDb : _globalDb + ((frameMaxDb - _globalDb) * globalFall);

        if (frameMaxDb < NoiseGateDb)
        {
            // 静音：柱子按平时的速度落下去。上下沿不动，免得恢复播放时从一个被拖坏的量程起步。
            for (var band = 0; band < _values.Length; band++) Apply(band, 0);
            return;
        }

        for (var band = 0; band < _values.Length; band++)
        {
            var db = _scratch[band];

            if (!_primed)
            {
                _ceilingDb[band] = db;
                _floorDb[band] = db - MinSpanDb;
            }

            var ceiling = _ceilingDb[band];
            ceiling = db > ceiling ? db : ceiling + ((db - ceiling) * ceilingFall);
            _ceilingDb[band] = ceiling;

            var floor = _floorDb[band];
            floor += (db - floor) * (db < floor ? floorFall : floorRise);
            _floorDb[band] = floor;

            var bottom = Math.Clamp(floor, ceiling - MaxSpanDb, ceiling - MinSpanDb);
            var local = Math.Clamp((db - bottom) / (ceiling - bottom), 0, 1);

            var presence = Math.Clamp((ceiling - (_globalDb - PresenceRangeDb)) / PresenceRangeDb, 0, 1);
            var cap = MinPresence + ((1 - MinPresence) * presence);

            Apply(band, (float)(Math.Pow(local, FocusedGamma) * cap));
        }

        _primed = true;
    }

    /// <summary>
    /// 没有新样本时（暂停、静音）让柱子自己落下去，而不是僵在最后那一帧上。
    /// </summary>
    public void Fade()
    {
        for (var band = 0; band < _values.Length; band++)
        {
            Apply(band, 0);
        }
    }

    public void Reset()
    {
        Array.Clear(_values);
        _reference = MinReference;
        _globalDb = SilenceDb;
        _primed = false;
    }

    private void Apply(int band, float target)
    {
        var current = _values[band];
        var rate = target > current ? Attack : Decay;
        _values[band] = (float)(current + ((target - current) * rate));
    }

    /// <summary>
    /// 按对数间隔切频段（两种切法都是对数的，只是分段不同，见 <see cref="SpectrumBands"/>）。
    ///
    /// 线性切的话，前几根柱子会挤在 0–200Hz（那里几乎没有能量差别），
    /// 而人耳听到的整个中高频全被压进最后一根里 —— 看起来就是"只有最后一根在动"。
    /// </summary>
    private void BuildBands(int bandCount, int fftSize, int sampleRate, SpectrumProfile profile)
    {
        var nyquistBin = fftSize / 2;
        var hzPerBin = sampleRate / (double)fftSize;

        var edges = SpectrumBands.Edges(profile, bandCount, sampleRate / 2.0);
        var tilt = profile == SpectrumProfile.Focused ? FocusedTiltDbPerOctave : TiltDbPerOctave;

        var previousEnd = 0;
        for (var band = 0; band < bandCount; band++)
        {
            var lowHz = edges[band];
            var highHz = edges[band + 1];

            var start = (int)Math.Floor(lowHz / hzPerBin);
            var end = (int)Math.Ceiling(highHz / hzPerBin);

            // 低频那几段落在同一个 bin 里是常态（分辨率不够），
            // 至少给一个 bin，并且保证段与段不倒挂。
            start = Math.Clamp(start, 1, nyquistBin - 1);
            end = Math.Clamp(end, start, nyquistBin - 1);
            if (start < previousEnd) start = Math.Min(previousEnd, end);

            _bandStart[band] = start;
            _bandEnd[band] = end;
            previousEnd = end;

            // 以最低那一段为基准，每上升一个倍频程补 TiltDbPerOctave。
            var octaves = Math.Log2(Math.Max(lowHz, MinHz) / MinHz);
            _bandGain[band] = Math.Pow(10, tilt * octaves / 20);
        }
    }
}
