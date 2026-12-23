namespace LyricGloss.Core.Audio;

/// <summary>
/// 频谱分析这一路：吃环回样本（<see cref="LoopbackHub"/> 交过来），对外只暴露一组 0–1 的柱子高度。
///
/// 它原来自己持有一路 <see cref="LoopbackCapture"/>。「边听边记住歌曲结构」也要同一路样本，
/// 而且叠加层模式、频谱关着时也要 —— 所以捕获挪到了 <see cref="LoopbackHub"/>，
/// 这里只剩分析。起停由控制器通过 hub 管，这里没有 Start / Stop。
///
/// 采样率要等设备真开起来才知道（蓝牙耳机与板载声卡常常不同），
/// 所以分析器是**拿到第一批样本时才建**的，中途换设备也会跟着重建 ——
/// 拿旧的频段边界去切新的谱，柱子会整体错位，而且只在换设备之后才发生。
/// </summary>
public sealed class SpectrumMonitor : IDisposable
{
    /// <summary>
    /// 默认柱子数量。28 根比 24 更像收音机上那排细条 —— 24 根在实机上看起来偏粗，
    /// 像一张柱状图而不是频谱。Legacy 与示波轮廓仍然用它；地平线 / 镜像 / 点阵按线的根数要（见 <see cref="Bands"/>）。
    /// </summary>
    public const int BandCount = SpectrumBands.DefaultBandCount;

    /// <summary>根数下限。再少就不是频谱了。</summary>
    public const int MinBands = 12;

    /// <summary>
    /// 根数上限。超宽窗口上按 7px 一根能要到三百多根，而 40–250Hz 那一段的 bin 就那么多，
    /// 再多也只是把同一个 bin 画成更多根台阶，白花 CPU。
    /// </summary>
    public const int MaxBands = 256;

    /// <summary>1024 点在 48kHz 下约 21ms，跟得上鼓点。Legacy 固定用它；压缩档按采样率挑，见 SpectrumAnalyzer.FftSizeFor。</summary>
    private const int DefaultFftSize = 1024;

    private float[] _empty = new float[BandCount];

    /// <summary>环形缓冲：重叠窗要的是「最近的 fftSize 个样本」，不是「攒够一整窗」。</summary>
    private float[] _ring = new float[DefaultFftSize];
    private float[] _frame = new float[DefaultFftSize];
    private int _fftSize = DefaultFftSize;
    private int _hop = DefaultFftSize;
    private int _ringWrite;
    private int _filled;
    private int _sinceFeed;
    private int _bands = BandCount;
    private readonly object _gate = new();

    private SpectrumAnalyzer? _analyzer;
    private SpectrumProfile _profile = SpectrumProfile.Focused;
    private int _sampleRate;
    private bool _disposed;

    /// <summary>
    /// 已经做过多少次变换。给 UI 判断"这一拍有没有新样本"用 ——
    /// 完全静音时 WASAPI 根本不投递数据包，柱子会僵在最后一帧上，看着像卡死了。
    /// </summary>
    public long FrameCount { get; private set; }

    /// <summary>
    /// 各频段当前高度，低频在前。没在跑时全是 0。
    ///
    /// 读它不加锁：这是给画面用的，撕裂一帧肉眼看不出来，
    /// 而为一个装饰性动画在音频线程与 UI 线程之间加锁并不划算。
    /// </summary>
    public IReadOnlyList<float> Values => _analyzer?.Values ?? _empty;

    /// <summary>
    /// 频率轴怎么切。随时可以改，下一批样本到来时按新的切法重建分析器 ——
    /// 和换设备重建是同一条路径，所以不会出现「一半柱子按旧边界、一半按新边界」。
    ///
    /// 默认是压缩后的那一档；只有 Legacy 样式要求回到最早的按八度均分。
    /// </summary>
    public SpectrumProfile Profile
    {
        get => _profile;
        set
        {
            lock (_gate)
            {
                if (_profile == value) return;
                _profile = value;
                Rebuild();
            }
        }
    }

    /// <summary>
    /// 要多少根。地平线 / 镜像 / 点阵按**线的根数**要 —— 一根线一个频段，不在几根之间插值
    /// （用户反馈「一根线对应一个频点」）。窗口一宽线就多，频段跟着多，FFT 也跟着加长（见
    /// <see cref="SpectrumAnalyzer.FftSizeFor"/>）。
    ///
    /// 随时可以改，下一批样本到来时重建，和换设备、换划分走同一条路径。
    /// 调用方要先把根数量化（见 <c>SpectrumView.BandsFor</c>），否则拖动窗口时每一像素都重建一次。
    /// </summary>
    public int Bands
    {
        get
        {
            lock (_gate) return _bands;
        }

        set
        {
            var clamped = Math.Clamp(value, MinBands, MaxBands);
            lock (_gate)
            {
                if (_bands == clamped) return;
                _bands = clamped;
                _empty = new float[clamped];
                Rebuild();
            }
        }
    }

    /// <summary>下一批样本到来时按新参数重建。调用方必须已经持有 <see cref="_gate"/>。</summary>
    private void Rebuild()
    {
        _analyzer = null;
        _filled = 0;
        _ringWrite = 0;
        _sinceFeed = 0;
    }

    /// <summary>
    /// 这一路不再收样本时调（暂停、关频谱、关歌词条）：清掉环形缓冲、让柱子从零开始。
    /// 不清的话下次接上时，第一帧会把几分钟前的尾巴和新样本拼成一窗。
    /// </summary>
    public void Reset()
    {
        lock (_gate)
        {
            _filled = 0;
            _ringWrite = 0;
            _sinceFeed = 0;
            _analyzer?.Reset();
        }
    }

    /// <summary>
    /// 没有新样本时让柱子落下去。由 UI 那边的定时器调 ——
    /// 静音时捕获线程根本不回调，柱子会僵在最后一帧上，看着像卡死了。
    /// </summary>
    public void Fade() => _analyzer?.Fade();

    /// <summary>
    /// **跑在捕获线程上。**
    ///
    /// span 的长度**就是**这一批的有效帧数，别再从别处去问"有多少帧"——
    /// 捕获那边的 <c>mono</c> 是只扩不缩的复用缓冲，尾部一直留着上一批的旧样本。
    /// 早先这里按整个数组长度取（<c>mono.Length</c>），于是每个包都把上一批的尾巴
    /// 一起灌进 FFT：<see cref="FrameCount"/> 走得比真实快、涨落关系失真（"动效很弱"），
    /// 而且静音包只清了前 frames 个、尾部旧样本照样有能量，暂停之后柱子落不下去。
    ///
    /// 公开是因为样本由 <see cref="LoopbackHub"/> 交过来；测试也从这里不接声卡直接喂 ——
    /// 这条链路错了不抛异常、不进日志，只是柱子跳得不对，没测就等于没人看着。
    /// </summary>
    public void OnSamples(ReadOnlySpan<float> mono, int sampleRate)
    {
        if (_disposed) return;

        lock (_gate)
        {
            if (_analyzer is null || _sampleRate != sampleRate)
            {
                _sampleRate = sampleRate;

                // FFT 长度跟着采样率、根数走（见 SpectrumAnalyzer.FftSizeFor），缓冲也要跟着换。
                _fftSize = SpectrumAnalyzer.FftSizeFor(sampleRate, _profile, _bands);
                _hop = SpectrumAnalyzer.HopFor(sampleRate, _profile, _bands);
                if (_ring.Length != _fftSize)
                {
                    _ring = new float[_fftSize];
                    _frame = new float[_fftSize];
                }

                _analyzer = new SpectrumAnalyzer(_bands, _fftSize, sampleRate, _profile, _hop);
                _filled = 0;
                _ringWrite = 0;
                _sinceFeed = 0;
            }

            // 一跳一帧，窗取「最近的 fftSize 个样本」。密集档的窗比一跳长（重叠），
            // 不重叠的话出帧间隔会跟着窗长变成四倍，柱子一卡一卡的。
            foreach (var sample in mono)
            {
                _ring[_ringWrite] = sample;
                _ringWrite = _ringWrite + 1 == _fftSize ? 0 : _ringWrite + 1;
                if (_filled < _fftSize) _filled++;
                _sinceFeed++;

                if (_sinceFeed < _hop || _filled < _fftSize) continue;

                var tail = _fftSize - _ringWrite;
                Array.Copy(_ring, _ringWrite, _frame, 0, tail);
                Array.Copy(_ring, 0, _frame, tail, _ringWrite);

                _analyzer.Feed(_frame);
                _sinceFeed = 0;
                FrameCount++;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Reset();
    }
}
