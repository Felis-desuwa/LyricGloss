using LyricGloss.Core.Diagnostics;

namespace LyricGloss.Core.Audio;

/// <summary>
/// 和声轮廓那一路的回调。**跑在捕获线程上**，不许阻塞、不许碰 UI。
/// <paramref name="discontinuity"/> 为 true 表示这一批之前样本流断过（刚起线程、或者 WASAPI 报丢了样本）——
/// 按样本数推算曲目位置的一方必须在这里断开重来。
/// </summary>
public delegate void LoopbackTap(ReadOnlySpan<float> mono, int sampleRate, bool discontinuity);

/// <summary>
/// 这一拍谁要环回捕获。纯函数，控制器每拍算一次（<see cref="Decide"/>）。
///
/// 三个消费方的条件**不一样，不能合成一个布尔**：
/// <list type="bullet">
///   <item>频谱柱子只画在歌词条上：歌词条模式 + 总开关 + 频谱开关 + 正在播放；</item>
///   <item>「边听边记住歌曲结构」两种显示形态都要：总开关 + 学习开关 + 正在播放 ——
///         叠加层模式下听过的歌，换到歌词条时一样该认得出换了词的副歌；</item>
///   <item>认底鼓（<see cref="KickFeed"/>：封面跟着底鼓往下踩、副歌的霓虹灯管跟着底鼓涌亮）只在歌词条上：
///         歌词条模式 + 总开关 + 动效开关**或**副歌光开关（而且系统没关「动画效果」—— 关了封面不动、灯管不颤，
///         没理由听）+ 正在播放。频谱关着时它照样要：这两样跟底鼓都不靠频谱。</item>
/// </list>
/// 捕获只在**至少一方**要的时候开。「没在放歌就没有理由读系统音频」这一条对三方同样成立。
/// </summary>
public readonly record struct LoopbackDemand(bool Spectrum, bool Structure, bool Kicks = false)
{
    public bool Any => Spectrum || Structure || Kicks;

    /// <param name="barMotion">
    /// 歌词条上有东西要跟底鼓动（「跟着音乐的动效」或副歌光开着），而且系统没关「动画效果」。
    /// 见 <c>LyricsOverlayController.WantsKicks</c>。
    /// </param>
    public static LoopbackDemand Decide(
        bool enabled, bool playing, bool barMode, bool barSpectrum, bool learnStructure, bool barMotion = false) =>
        new(
            Spectrum: barMode && enabled && barSpectrum && playing,
            Structure: enabled && learnStructure && playing,
            Kicks: barMode && enabled && barMotion && playing);
}

/// <summary>
/// 一路环回捕获，分给三个消费方：频谱柱子（<see cref="SpectrumMonitor"/>）、和声轮廓（<see cref="LoopbackTap"/>）、
/// 认底鼓（<see cref="KickFeed"/>）。
///
/// 为什么不让几边各开一路：WASAPI 环回每开一路就是一条线程、一次 COM 初始化、一份混音拷贝；
/// 两路之间的起停时序还会各走各的 —— 频谱关了、结构学习还开着的时候，谁该停谁不该停，
/// 分开管就是两处状态要对齐。这里只有一个 <see cref="Ensure"/>。
///
/// 各消费方的引用在捕获线程上**每批读一次**（volatile），UI 线程随时可以换掉或置空：
/// 置空之后的下一批就不再交给它，不需要停捕获。
/// </summary>
public sealed class LoopbackHub : IDisposable
{
    private readonly LoopbackCapture _capture;
    private volatile SpectrumMonitor? _spectrum;
    private volatile LoopbackTap? _structure;
    private volatile KickFeed? _kicks;
    private readonly LoopbackRoute _spectrumRoute = new("[频谱]", "频谱");
    private readonly LoopbackRoute _structureRoute = new("[副歌]", "和声轮廓");
    private readonly LoopbackRoute _kicksRoute = new("[歌词条]", "认底鼓");
    private long _seenDiscontinuities;
    private bool _disposed;

    public LoopbackHub() => _capture = new LoopbackCapture(OnSamples);

    /// <summary>捕获线程真的在跑。它会在设备出问题时自己变回 false。</summary>
    public bool IsRunning => _capture.IsRunning;

    /// <summary>试过一次但起不来。原因（没有输出设备、被独占、格式不是浮点）不会在一次会话里自己变好，不再重试。</summary>
    public bool Failed => _capture.Failed;

    /// <summary>
    /// Apple Music 出声的那个进程此刻已经连续静了多久（毫秒）；-1 = 在出声，或者不知道（读的是系统混音、捕获没在跑）。
    /// 任何线程都能调（只读一个数）。见 <see cref="LoopbackCapture.SilentSince"/>。
    /// </summary>
    public long AppleMusicSilentForMs() => SilentFor(_capture.SilentSince, Environment.TickCount64);

    internal static long SilentFor(long silentSince, long nowMs) =>
        silentSince < 0 ? -1 : Math.Max(0, nowMs - silentSince);

    /// <summary>频谱那一路。null = 这一路不要样本。</summary>
    public SpectrumMonitor? Spectrum
    {
        get => _spectrum;
        set
        {
            _spectrumRoute.Attach(value);
            _spectrum = value;
        }
    }

    /// <summary>和声轮廓那一路。null = 这一路不要样本。</summary>
    public LoopbackTap? Structure
    {
        get => _structure;
        set
        {
            _structureRoute.Attach(value);
            _structure = value;
        }
    }

    /// <summary>认底鼓那一路。null = 这一路不要样本。</summary>
    public KickFeed? Kicks
    {
        get => _kicks;
        set
        {
            _kicksRoute.Attach(value);
            _kicks = value;
        }
    }

    /// <summary>
    /// 要 / 不要捕获。要的时候返回「捕获可用」（线程在跑或正在起；起不来过一次就一直是 false），
    /// 不要的时候停掉并返回 false。每拍都可以调：已经在跑就什么都不做。
    ///
    /// 线程自己死掉（换输出设备、设备被回收）而没失败标记时，这里会把它重新拉起来 ——
    /// 和原来 <c>SyncSpectrum</c> 每拍重试的行为一样。
    /// </summary>
    public bool Ensure(bool want)
    {
        if (_disposed) return false;

        if (!want)
        {
            _capture.Stop();
            return false;
        }

        if (_capture.Failed) return false;
        if (!_capture.IsRunning) _capture.Start();
        return !_capture.Failed;
    }

    public void Stop() => _capture.Stop();

    /// <summary>
    /// **跑在捕获线程上。** 声明成 internal 是为了让测试不接声卡也能喂样本进来。
    /// </summary>
    internal void OnSamples(ReadOnlySpan<float> mono, int sampleRate)
    {
        if (_disposed) return;

        var seen = _capture.Discontinuities;
        var broken = seen != _seenDiscontinuities;
        _seenDiscontinuities = seen;

        // 三路各包各的：哪一路出错都不许连累捕获线程（它一退出，另外两路跟着断，那一遍和声轮廓也白录了），
        // 也不许连累另外两路。一直出错的那一路由 LoopbackRoute 停掉。

        // 认底鼓排最前：它要的是快（封面要踩在鼓点上），频谱那一路在高采样率下一批要做好几次长 FFT。
        if (_kicks is { } kicks && _kicksRoute.Open)
        {
            try
            {
                kicks.OnSamples(mono, sampleRate, broken);
                _kicksRoute.Fine();
            }
            catch (Exception ex) when (!UnhandledErrorPolicy.IsFatal(ex))
            {
                _kicksRoute.Failed(ex);
            }
        }

        if (_spectrum is { } spectrum && _spectrumRoute.Open)
        {
            try
            {
                spectrum.OnSamples(mono, sampleRate);
                _spectrumRoute.Fine();
            }
            catch (Exception ex) when (!UnhandledErrorPolicy.IsFatal(ex))
            {
                _spectrumRoute.Failed(ex);
            }
        }

        if (_structure is { } structure && _structureRoute.Open)
        {
            try
            {
                structure(mono, sampleRate, broken);
                _structureRoute.Fine();
            }
            catch (Exception ex) when (!UnhandledErrorPolicy.IsFatal(ex))
            {
                _structureRoute.Failed(ex);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _spectrum = null;
        _structure = null;
        _kicks = null;
        _capture.Dispose();
    }
}
