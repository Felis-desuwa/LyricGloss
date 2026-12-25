using System.Diagnostics;
using System.Runtime.InteropServices;
using LyricGloss.Core.Diagnostics;

namespace LyricGloss.Core.Audio;

/// <summary>
/// 拿到一批单声道样本时的回调。**跑在捕获线程上**，调用方不要在里面碰 UI。
///
/// 参数是 <see cref="ReadOnlySpan{T}"/> 而不是 <c>float[]</c>，这一点是刻意的：
/// 捕获那边用的是**复用缓冲**，它按见过的最大包扩容之后不再缩回去，每次只填前 frames 个。
/// 用数组传的话，"数组有多长"和"这一批有多少帧有效"就成了两件事，
/// 而回调那头拿 <c>mono.Length</c> 是再自然不过的写法 —— 于是每个包都会把上一批的尾巴
/// 一起灌进 FFT：平时是嚼陈旧数据（涨落关系失真，看起来"没有动感"），
/// 静音包更糟 —— 只清了前 frames 个，尾部旧样本照样有能量，柱子于是落不下去。
/// 换成 span 之后"长度"就是"有效帧数"，这个错在类型上就写不出来了。
///
/// span 指向的是那块复用缓冲，**出了回调就会被下一批覆盖**，不要存下来。
/// </summary>
public delegate void SampleCallback(ReadOnlySpan<float> mono, int sampleRate);

/// <summary>
/// WASAPI 环回捕获：读 Apple Music 正在放的声音，供频谱柱子、认底鼓、和声轮廓用。
///
/// **先按进程捕获，只听 Apple Music**（<c>AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK</c>，对准
/// <see cref="AppleMusicAudio.Find"/> 认出的出声进程 —— 不是 AppleMusic.exe，是 AMPLibraryAgent.exe，理由见那边）。
/// 原来一直读的是默认输出设备的端点环回 = **整个系统的混音**：Discord、浏览器、通知音一响，柱子跟着跳、封面跟着踩、
/// 和声轮廓被混脏（用户反馈「这个音量反馈的条为什么还会抓取其他软件的音量」）。
/// 原来这里的注释写的是「这是环回捕获的本质，不是可以绕开的实现细节」—— 对端点环回成立，但 Windows 早就有按进程的环回了。
///
/// **读不到时退回系统混音**（按进程捕获要 Windows 10 build 20348 / Windows 11；找不到 Apple Music 出声的进程；激活失败），
/// 日志写明是哪一种，功能照常。连续 <see cref="ProcessFailureLimit"/> 次起不来就这次运行里不再试。
/// 捕获期间对准的进程退出、改由包里别的进程出声、或者原来没找到后来找到了，线程自己退出，<see cref="LoopbackHub.Ensure"/>
/// 下一拍按新的对象重开（<see cref="LoopbackTargetWatch"/>）。
///
/// 按进程捕获有三处与端点环回不一样，都是实测（2026-11-21，见 <see cref="LoopbackDropTracker"/>）：
/// <list type="bullet">
///   <item>拿不到混音格式（<c>GetMixFormat</c> 回 E_NOTIMPL），要自己给：48 kHz 32 位浮点双声道，由音频引擎转换
///         （<c>AUTOCONVERTPCM</c>）。好处是不再跟着声卡的 88.2 / 384 kHz 走，和声轮廓的抽取器省一大截。</item>
///   <item>只留四五十毫秒的样本，丢了不打标记：事件驱动、线程提到 Highest，按 QPC 自己量丢了多少。</item>
///   <item>对准的进程没在出声时照样每秒给 48000 帧的 0（不是不给包），样本数这只钟不会停。</item>
/// </list>
///
/// 拿到的样本有三个用处，**都不落盘声音、不出进程、不进日志**：
/// 一是频谱柱子的幅度，每一帧算完就被下一帧覆盖；二是「边听边记住歌曲结构」的和声轮廓
/// （<see cref="ChromaExtractor"/>：10 Hz 的 12 个音级能量，只存这个派生特征，从中恢复不出声音或歌词）；
/// 三是认底鼓（<see cref="KickDetector"/>，算完即丢）。
/// 它确实是在读音频，所以几件事各有自己的开关和说明，而不是藏在一个默认打开的开关后面。
/// 谁需要它、什么时候开，由 <see cref="LoopbackHub"/> 统一管。
///
/// 拿不到设备（没有声卡、被独占模式占着、格式不是浮点）时安静地返回 false，
/// 调用方据此不显示柱子 —— 一个功能不可用不该让歌词条起不来。
/// </summary>
public sealed class LoopbackCapture : IDisposable
{
    private const int DataFlowRender = 0;
    private const int RoleConsole = 0;
    private const int ShareModeShared = 0;
    private const int StreamFlagsLoopback = 0x0002_0000;
    private const int StreamFlagsEventCallback = 0x0004_0000;
    private const int StreamFlagsAutoConvertPcm = unchecked((int)0x8000_0000);
    private const int StreamFlagsSrcDefaultQuality = 0x0800_0000;
    private const int ClsCtxAll = 23;
    private const uint BufferFlagsSilent = 0x2;

    /// <summary>AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY：这一包之前有样本丢了（捕获线程被拖住超过缓冲时长）。</summary>
    private const uint BufferFlagsDiscontinuity = 0x1;

    private const short FormatIeeeFloat = 3;
    private const short FormatExtensible = unchecked((short)0xFFFE);

    /// <summary>缓冲时长（100 纳秒单位）。200ms 足够吸收调度抖动，又不至于让柱子明显滞后。按进程捕获时这个数不起作用（见类注释）。</summary>
    private const long BufferDuration = 2_000_000;

    /// <summary>按进程捕获时自己给的格式。48 kHz 是频谱、认底鼓、和声轮廓都量过的采样率。</summary>
    internal const int ProcessSampleRate = 48_000;

    private const int ProcessChannels = 2;

    /// <summary>按进程捕获连续起不来这么多次，这次运行里就不再试（老系统上每次开捕获都失败一次、记一行没有意义）。</summary>
    internal const int ProcessFailureLimit = 3;

    /// <summary>
    /// 按进程捕获的虚拟设备路径（<c>VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK</c>）。
    /// </summary>
    private const string ProcessLoopbackDevice = "VAD\\Process_Loopback";

    private static readonly Guid AudioClientIid = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid CaptureClientIid = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00AA00389B71");

    private readonly SampleCallback _onSamples;
    private readonly Func<LoopbackTarget> _findTarget;
    private readonly object _gate = new();

    private Thread? _thread;
    private CancellationTokenSource? _stop;
    private volatile bool _active;
    private bool _disposed;
    private long _discontinuities;
    private long _silentSince = -1;
    private int _processFailures;
    private readonly LoopbackCrashes _crashes = new();
    private bool _processGivenUp;
    private LoopbackTarget _target = LoopbackTarget.SystemMix("还没开始");

    /// <param name="onSamples">
    /// 拿到一批单声道样本时回调，见 <see cref="SampleCallback"/>。
    /// **跑在捕获线程上**，调用方不要在里面碰 UI。第二个参数是采样率。
    /// </param>
    public LoopbackCapture(SampleCallback onSamples)
        : this(onSamples, AppleMusicAudio.Find)
    {
    }

    /// <param name="findTarget">每次开捕获时对准谁；测试换成固定的（比如测试进程自己）。</param>
    internal LoopbackCapture(SampleCallback onSamples, Func<LoopbackTarget> findTarget)
    {
        _onSamples = onSamples;
        _findTarget = findTarget;
    }

    /// <summary>捕获线程是不是真的跑起来了（而不只是已经启动）。</summary>
    public bool IsRunning => _active;

    /// <summary>
    /// 试过一次但起不来（没有输出设备、被独占模式占着、混音格式不是浮点）。
    ///
    /// 失败发生在捕获线程里，而 <see cref="Start"/> 早就返回 true 了 ——
    /// 不留这个标记的话，上层看到没在跑就会每一拍重试一次，
    /// 变成一秒钟几次地反复建线程、开 COM、失败。
    /// </summary>
    public bool Failed { get; private set; }

    /// <summary>最近一次开起来的捕获对准的是谁（诊断与测试用）。</summary>
    public LoopbackTarget Target
    {
        get
        {
            lock (_gate) return _target;
        }
    }

    /// <summary>
    /// 样本流断过几次：每次（重新）起线程算一次，WASAPI 报「这一包之前丢了样本」也算一次，
    /// 按进程捕获时按 QPC 量出来丢够了（<see cref="LoopbackDropTracker.FlagMs"/>）也算一次。
    ///
    /// 频谱不在乎（丢几毫秒柱子看不出来），和声轮廓在乎：它按「第几个样本」推算曲目位置，
    /// 中间悄悄丢掉 300ms，后面每一帧都会落到错开 3 帧的位置上。消费方在回调里比一比这个数有没有变。
    /// </summary>
    public long Discontinuities => Interlocked.Read(ref _discontinuities);

    /// <summary>
    /// 按进程捕获时，对准的进程从哪一刻起连续全是 0（<see cref="Environment.TickCount64"/> 的毫秒）；
    /// -1 = 在出声，或者不知道（读的是系统混音、捕获没在跑）。
    ///
    /// 就是本来就在算的「这一批是不是全 0」（<see cref="HasSound"/>，原来只拿来记日志、决定换不换捕获对象），不读别的。
    /// 歌词条的副歌逐字拿它在「从 Apple Music 外面暂停、SMTC 晚 10 秒才报」时停表（ChorusGlowLayer.HoldForSilence）。
    /// </summary>
    public long SilentSince => Interlocked.Read(ref _silentSince);

    /// <summary>启动捕获。已经在跑、或者设备不可用时返回 false。</summary>
    public bool Start()
    {
        lock (_gate)
        {
            if (_disposed || _thread is not null) return false;

            // 每次启动一个独立的令牌。共用一个 bool 标志的话，
            // Stop() 之后紧接着 Start() 会把它重置成 false，旧线程就再也退不出去了。
            _stop?.Dispose();
            _stop = new CancellationTokenSource();
            var token = _stop.Token;

            _thread = new Thread(() => Run(token), 256 * 1024)
            {
                IsBackground = true,
                Name = "LyricGloss.Loopback",
                Priority = ThreadPriority.BelowNormal,
            };

            // COM 要求：这条线程全程只跟 WASAPI 打交道，MTA 最省事。
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
            return true;
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _thread = null;
            _stop?.Cancel();
        }

        // 不 Join：捕获线程最长在一个 10–20ms 的等待里，等它是白等；
        // 而且 Stop 会从 UI 线程调，卡在这里就是卡界面。
    }

    private void Run(CancellationToken token)
    {
        Opened? opened = null;
        Process? targetProcess = null;
        LoopbackDropTracker? drops = null;
        var started = false;
        var startedAt = Environment.TickCount64;

        try
        {
            var target = ChooseTarget(out var canRetarget);

            if (target.IsProcess)
            {
                opened = OpenProcessLoopback(target, out var why);
                if (opened is null)
                {
                    _processFailures++;
                    _processGivenUp = _processFailures >= ProcessFailureLimit;
                    Log.Write($"[频谱] 按进程捕获起不来（{target}）：{why}，这次读整个系统的混音"
                              + (_processGivenUp ? $"；连续 {ProcessFailureLimit} 次了，这次运行里不再试" : string.Empty));
                    target = LoopbackTarget.SystemMix("按进程捕获起不来");
                    canRetarget = false;
                }
                else
                {
                    _processFailures = 0;
                }
            }

            opened ??= OpenEndpointLoopback();
            if (opened is null) return;

            if (opened.Client.Start() != 0)
            {
                Log.Write("[频谱] 启动捕获失败，柱子不显示");
                return;
            }

            started = true;
            _active = true;
            Interlocked.Increment(ref _discontinuities);
            lock (_gate) _target = target;
            Log.Write($"[频谱] 环回捕获已启动 {opened.SampleRate}Hz {opened.Channels}ch，"
                      + (target.IsProcess ? $"只听 Apple Music（{target}）" : target.ToString()));

            if (target.IsProcess)
            {
                // 按进程捕获只留四五十毫秒（见 LoopbackDropTracker）：BelowNormal 的线程在游戏、编译占满 CPU 时
                // 一被拖住就丢样本。这条线程每秒只花一两毫秒（频谱 FFT + 抽取 + 认底鼓），提上去不抢别人。
                Thread.CurrentThread.Priority = ThreadPriority.Highest;
                drops = new LoopbackDropTracker();
                targetProcess = TryGetProcess(target.Pid);
            }

            var watch = new LoopbackTargetWatch(target, canRetarget, Environment.TickCount64);
            Pump(opened, token, watch, drops, targetProcess);
        }
        catch (Exception ex) when (!UnhandledErrorPolicy.IsFatal(ex))
        {
            // 这条线程上漏出去一个，没的是整个进程，而这里最坏只该是柱子不动。原来按类型列名单，
            // 漏掉的（空引用、越界、Win32Exception……）照样带走程序。真正致命的不拦。
            Log.WriteDeduped("[频谱]", $"捕获异常：{ExceptionDigest.Describe(ex)}");

            // 起来之后才出错的，Ensure 下一拍会重开；一开就错的话是每拍建一次线程、开一次 COM、记一行。
            if (started && !token.IsCancellationRequested && _crashes.GiveUpAfter(Environment.TickCount64 - startedAt))
            {
                Failed = true;
                Log.Write($"[频谱] 连着 {LoopbackCrashes.Limit} 次一开就出错，这次运行里不再捕获");
            }
        }
        finally
        {
            _active = false;
            if (!started) Failed = true;

            // 不在听了：「静了多久」不再知道（停在最后一次的值上的话，副歌逐字会以为 Apple Music 一直没出声）。
            Interlocked.Exchange(ref _silentSince, -1);

            // **线程自己退出时必须把引用清掉。**
            //
            // Pump 里任何一个 HRESULT 非零就 return（换输出设备、设备被回收、
            // 独占模式抢走，都会这样），此时 Stop() 并没被调过，_thread 还指着这条
            // 已经死掉的线程 —— 于是 Start() 永远看到"已经在跑"而拒绝重启，
            // 柱子就再也不出现了，直到下一次暂停/播放把它 Stop 掉。
            // 换捕获对象（LoopbackTargetWatch）也靠这一条：线程退出，Ensure 下一拍重开。
            lock (_gate)
            {
                if (ReferenceEquals(_thread, Thread.CurrentThread)) _thread = null;
            }

            // 从这里往下是收尾，同样不许漏：上面那个 catch 管不到 finally 里抛的。
            if (started && opened is not null)
            {
                try
                {
                    opened.Client.Stop();
                }
                catch (Exception ex) when (!UnhandledErrorPolicy.IsFatal(ex))
                {
                    // 设备已经拔了。
                }
            }

            if (drops is { Gaps: > 0 })
            {
                Log.Write($"[频谱] 按进程捕获 这段 {(Environment.TickCount64 - startedAt) / 1000} 秒丢样本 {drops.Gaps} 次共 {drops.LostMs:F0}ms");
            }

            Guarded.Run("放掉环回捕获", () =>
            {
                targetProcess?.Dispose();
                opened?.Dispose();
            });
        }
    }

    /// <summary>这一次对准谁。按进程捕获已经判成用不了时直接系统混音，不再枚举会话。</summary>
    private LoopbackTarget ChooseTarget(out bool canRetarget)
    {
        if (_processGivenUp)
        {
            canRetarget = false;
            return LoopbackTarget.SystemMix($"按进程捕获连续 {ProcessFailureLimit} 次起不来，这次运行里不再试");
        }

        canRetarget = true;
        return _findTarget();
    }

    private static Process? TryGetProcess(int pid)
    {
        try
        {
            return Process.GetProcessById(pid);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool HasExited(Process? process)
    {
        if (process is null) return false;

        try
        {
            return process.HasExited;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    // ==================== 打开 ====================

    /// <summary>一路开好的捕获：要一起放掉的 COM 对象、格式内存与事件。</summary>
    private sealed class Opened : IDisposable
    {
        public required IAudioClient Client { get; init; }
        public required IAudioCaptureClient Capture { get; init; }
        public required int Channels { get; init; }
        public required int SampleRate { get; init; }

        /// <summary>事件驱动时的唤醒事件；端点环回是轮询，为 null。</summary>
        public AutoResetEvent? Wake { get; init; }

        public object? Enumerator { get; init; }
        public object? Device { get; init; }
        public nint Format { get; init; }

        /// <summary>true = 格式是自己 AllocHGlobal 的（按进程捕获）；false = GetMixFormat 给的（CoTaskMem）。</summary>
        public bool OwnedFormat { get; init; }

        public void Dispose()
        {
            if (Format != 0)
            {
                if (OwnedFormat) Marshal.FreeHGlobal(Format);
                else Marshal.FreeCoTaskMem(Format);
            }

            Release(Capture);
            Release(Client);
            Release(Device);
            Release(Enumerator);
            Wake?.Dispose();
        }
    }

    /// <summary>按进程捕获。开不起来返回 null、<paramref name="why"/> 写明卡在哪一步（给日志，只有 HRESULT）。</summary>
    private static Opened? OpenProcessLoopback(LoopbackTarget target, out string why)
    {
        IAudioClient? client = null;
        nint format = 0;
        AutoResetEvent? wake = null;

        try
        {
            client = ActivateProcessLoopback(target.Pid, out why);
            if (client is null) return null;

            format = Marshal.AllocHGlobal(Marshal.SizeOf<WaveFormatEx>());
            Marshal.StructureToPtr(
                new WaveFormatEx
                {
                    FormatTag = FormatIeeeFloat,
                    Channels = ProcessChannels,
                    SamplesPerSec = ProcessSampleRate,
                    BitsPerSample = 32,
                    BlockAlign = ProcessChannels * 4,
                    AvgBytesPerSec = ProcessSampleRate * ProcessChannels * 4,
                    Size = 0,
                },
                format,
                false);

            var hr = client.Initialize(
                ShareModeShared,
                StreamFlagsLoopback | StreamFlagsEventCallback | StreamFlagsAutoConvertPcm | StreamFlagsSrcDefaultQuality,
                BufferDuration, 0, format, 0);
            if (hr != 0)
            {
                why = $"Initialize 0x{hr:X8}";
                return null;
            }

            wake = new AutoResetEvent(false);
            hr = client.SetEventHandle(wake.SafeWaitHandle.DangerousGetHandle());
            if (hr != 0)
            {
                why = $"SetEventHandle 0x{hr:X8}";
                return null;
            }

            var captureIid = CaptureClientIid;
            hr = client.GetService(ref captureIid, out var captureObject);
            if (hr != 0 || captureObject is not IAudioCaptureClient capture)
            {
                why = $"GetService 0x{hr:X8}";
                return null;
            }

            var opened = new Opened
            {
                Client = client,
                Capture = capture,
                Channels = ProcessChannels,
                SampleRate = ProcessSampleRate,
                Wake = wake,
                Format = format,
                OwnedFormat = true,
            };

            client = null;
            format = 0;
            wake = null;
            why = string.Empty;
            return opened;
        }
        finally
        {
            // 走到 return opened 时这三个都已经置空、归 Opened 管；中途失败才在这里放。
            if (format != 0) Marshal.FreeHGlobal(format);
            Release(client);
            wake?.Dispose();
        }
    }

    /// <summary>
    /// 激活一个对准 <paramref name="pid"/>（连同它的子进程）的按进程环回客户端。
    /// 异步激活、在这里等它回来（最多 <c>3 秒</c>；实测 0–10ms）。
    /// </summary>
    private static IAudioClient? ActivateProcessLoopback(int pid, out string why)
    {
        var parameters = new ActivationParams
        {
            ActivationType = 1,          // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
            TargetProcessId = (uint)pid,
            ProcessLoopbackMode = 0,     // PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
        };

        var size = Marshal.SizeOf<ActivationParams>();
        var paramsPointer = Marshal.AllocHGlobal(size);
        var variantPointer = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariantBlob>());
        var completed = false;

        try
        {
            Marshal.StructureToPtr(parameters, paramsPointer, false);
            Marshal.StructureToPtr(
                new PropVariantBlob { VarType = 65 /* VT_BLOB */, BlobSize = (uint)size, BlobData = paramsPointer },
                variantPointer,
                false);

            var handler = new ActivationHandler();
            var iid = AudioClientIid;
            ActivateAudioInterfaceAsync(ProcessLoopbackDevice, ref iid, variantPointer, handler, out var operation);

            if (!handler.Done.Wait(3000))
            {
                why = "激活 3 秒没回来";
                return null;
            }

            completed = true;
            operation.GetActivateResult(out var hr, out var instance);
            Release(operation);
            if (hr != 0 || instance is not IAudioClient client)
            {
                why = $"激活 0x{hr:X8}";
                return null;
            }

            why = string.Empty;
            return client;
        }
        catch (Exception ex) when (ex is COMException or EntryPointNotFoundException or DllNotFoundException
                                       or InvalidCastException or ArgumentException)
        {
            // 老系统上 ActivateAudioInterfaceAsync 认不得这个虚拟设备，会在这里抛。
            completed = true;
            why = $"{ex.GetType().Name} 0x{ex.HResult:X8}";
            return null;
        }
        finally
        {
            // 等超时的那一次不放：异步激活还可能在读这两块内存（几十个字节，宁可漏）。
            if (completed)
            {
                Marshal.FreeHGlobal(variantPointer);
                Marshal.FreeHGlobal(paramsPointer);
            }
        }
    }

    /// <summary>默认输出设备的端点环回（整个系统的混音）。开不起来记一行日志、返回 null。</summary>
    private static Opened? OpenEndpointLoopback()
    {
        object? enumeratorObject = null;
        IMMDevice? device = null;
        IAudioClient? client = null;
        nint formatPointer = 0;

        try
        {
            enumeratorObject = Activator.CreateInstance(
                Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"))!);

            if (enumeratorObject is not IMMDeviceEnumerator enumerator)
            {
                Log.Write("[频谱] 拿不到设备枚举器，柱子不显示");
                return null;
            }

            if (enumerator.GetDefaultAudioEndpoint(DataFlowRender, RoleConsole, out device) != 0
                || device is null)
            {
                Log.Write("[频谱] 没有默认输出设备，柱子不显示");
                return null;
            }

            var iid = AudioClientIid;
            if (device.Activate(ref iid, ClsCtxAll, 0, out var clientObject) != 0
                || clientObject is not IAudioClient audioClient)
            {
                Log.Write("[频谱] 打不开音频客户端，柱子不显示");
                return null;
            }

            client = audioClient;

            if (client.GetMixFormat(out formatPointer) != 0 || formatPointer == 0)
            {
                Log.Write("[频谱] 取不到混音格式，柱子不显示");
                return null;
            }

            var format = Marshal.PtrToStructure<WaveFormatEx>(formatPointer);
            if (!IsFloat(format, formatPointer))
            {
                // 共享模式下几乎总是 32 位浮点。真遇到别的就老实放弃 ——
                // 猜着解码只会得到一堆噪声，柱子会疯跳。
                Log.Write($"[频谱] 混音格式不是浮点（tag={format.FormatTag} bits={format.BitsPerSample}），柱子不显示");
                return null;
            }

            var hr = client.Initialize(
                ShareModeShared, StreamFlagsLoopback, BufferDuration, 0, formatPointer, 0);

            if (hr != 0)
            {
                Log.Write($"[频谱] 初始化环回捕获失败 0x{hr:X8}，柱子不显示");
                return null;
            }

            var captureIid = CaptureClientIid;
            if (client.GetService(ref captureIid, out var captureObject) != 0
                || captureObject is not IAudioCaptureClient captureClient)
            {
                Log.Write("[频谱] 拿不到捕获接口，柱子不显示");
                return null;
            }

            var opened = new Opened
            {
                Client = client,
                Capture = captureClient,
                Channels = format.Channels,
                SampleRate = format.SamplesPerSec,
                Enumerator = enumeratorObject,
                Device = device,
                Format = formatPointer,
                OwnedFormat = false,
            };

            client = null;
            device = null;
            enumeratorObject = null;
            formatPointer = 0;
            return opened;
        }
        finally
        {
            if (formatPointer != 0) Marshal.FreeCoTaskMem(formatPointer);
            Release(client);
            Release(device);
            Release(enumeratorObject);
        }
    }

    // ==================== 读 ====================

    private void Pump(Opened opened, CancellationToken token, LoopbackTargetWatch watch,
        LoopbackDropTracker? drops, Process? targetProcess)
    {
        var silence = drops is null ? null : new LoopbackSilenceLog();
        var capture = opened.Capture;
        var channels = opened.Channels;
        var sampleRate = opened.SampleRate;
        if (channels <= 0) return;

        var mono = new float[4096];

        while (!token.IsCancellationRequested)
        {
            var retarget = watch.Check(Environment.TickCount64, () => HasExited(targetProcess), _findTarget);
            if (retarget is not null)
            {
                Log.Write($"[频谱] 换捕获对象：{retarget}，重开");
                return;
            }

            if (capture.GetNextPacketSize(out var packet) != 0) return;

            if (packet == 0)
            {
                // 没有新数据。轮询时 10ms 是个折中：再短就是空转烧 CPU，再长柱子会明显迟钝。
                // 按进程捕获是事件驱动的，事件一来就醒；等 20ms 是为了照样按时去问 watch。
                if (opened.Wake is { } wake) wake.WaitOne(20);
                else Thread.Sleep(10);
                continue;
            }

            while (packet != 0 && !token.IsCancellationRequested)
            {
                if (capture.GetBuffer(out var data, out var frames, out var flags, out _, out var qpc) != 0) return;

                if (frames > 0)
                {
                    // 只扩不缩：包大小在一次会话里波动得厉害，跟着缩会一直重新分配。
                    // 代价是缓冲尾部留着上一批的旧样本 —— 所以下面**只把前 frames 个交出去**，
                    // 把整个数组递给回调曾经让静音时柱子落不下去（见 SampleCallback 的注释）。
                    if (mono.Length < frames) mono = new float[frames];

                    // 先记再回调：回调里读到的就是「这一包之前断没断过」。
                    if ((flags & BufferFlagsDiscontinuity) != 0) Interlocked.Increment(ref _discontinuities);
                    if (drops is not null && drops.OnPacket(qpc, frames, sampleRate)) Interlocked.Increment(ref _discontinuities);

                    var sound = false;
                    if ((flags & BufferFlagsSilent) != 0 || data == 0)
                    {
                        Array.Clear(mono, 0, (int)frames);
                    }
                    else
                    {
                        Downmix(data, mono, (int)frames, channels);
                        sound = drops is not null && HasSound(mono.AsSpan(0, (int)frames));
                    }

                    // 只在按进程捕获时看：系统混音里有没有声音说明不了 Apple Music 出没出声。
                    if (silence is not null)
                    {
                        var now = Environment.TickCount64;
                        if (sound) watch.Heard(now);
                        if (silence.OnBatch(sound, now) is { } notice) Log.Write("[频谱] " + notice);
                        Interlocked.Exchange(ref _silentSince, silence.SilentSince);
                    }

                    _onSamples(mono.AsSpan(0, (int)frames), sampleRate);
                }

                if (capture.ReleaseBuffer(frames) != 0) return;
                if (capture.GetNextPacketSize(out packet) != 0) return;
            }
        }
    }

    /// <summary>
    /// 有没有不是 0 的样本。按进程捕获时对准的进程不出声，给的是**真正的 0**（实测 3 秒 RMS −∞，不打静音标记），
    /// 所以按 0 判，不设门限 —— 设了门限的话很轻的段落（渐弱、前奏）会被当成「这个进程没在出声」。
    /// </summary>
    internal static bool HasSound(ReadOnlySpan<float> mono)
    {
        foreach (var sample in mono)
        {
            if (sample != 0f) return true;
        }

        return false;
    }

    /// <summary>多声道混成单声道。频谱不关心声像，取平均即可。</summary>
    private static unsafe void Downmix(nint source, float[] destination, int frames, int channels)
    {
        var samples = (float*)source;
        var scale = 1f / channels;

        for (var frame = 0; frame < frames; frame++)
        {
            var sum = 0f;
            var offset = frame * channels;
            for (var channel = 0; channel < channels; channel++)
            {
                sum += samples[offset + channel];
            }

            destination[frame] = sum * scale;
        }
    }

    private static bool IsFloat(WaveFormatEx format, nint pointer)
    {
        if (format.BitsPerSample != 32) return false;
        if (format.FormatTag == FormatIeeeFloat) return true;
        if (format.FormatTag != FormatExtensible) return false;

        // WAVEFORMATEXTENSIBLE：WAVEFORMATEX(18) + WORD(2) + DWORD(4) 之后才是 SubFormat。
        var subFormat = Marshal.PtrToStructure<Guid>(pointer + 24);
        return subFormat == SubtypeIeeeFloat;
    }

    private static void Release(object? instance)
    {
        if (instance is null || !Marshal.IsComObject(instance)) return;

        try
        {
            Marshal.ReleaseComObject(instance);
        }
        catch (ArgumentException)
        {
            // 已经被释放过。
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();

        lock (_gate)
        {
            _stop?.Dispose();
            _stop = null;
        }
    }

    // ==================== COM ====================

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public short FormatTag;
        public short Channels;
        public int SamplesPerSec;
        public int AvgBytesPerSec;
        public short BlockAlign;
        public short BitsPerSample;
        public short Size;
    }

    /// <summary>AUDIOCLIENT_ACTIVATION_PARAMS：类型 + AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS（目标 PID、包含 / 排除子进程）。12 字节。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct ActivationParams
    {
        public int ActivationType;
        public uint TargetProcessId;
        public int ProcessLoopbackMode;
    }

    /// <summary>
    /// 只装一个 VT_BLOB 的 PROPVARIANT。x64 上整个是 24 字节：vt 与三个保留字共 8 字节，
    /// BLOB 的 cbSize 在偏移 8、pBlobData 在偏移 16（中间 4 字节对齐空位）。
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    internal struct PropVariantBlob
    {
        [FieldOffset(0)] public ushort VarType;
        [FieldOffset(8)] public uint BlobSize;
        [FieldOffset(16)] public nint BlobData;
    }

    /// <summary>
    /// 异步激活的完成回调。系统在它自己的工作线程上调，所以要是 agile 的（实现 IAgileObject），
    /// 否则会被编组回调用方的套间 —— 捕获线程是 MTA、不抽消息，编组过去就是一直等不回来。
    /// </summary>
    [ComVisible(true)]
    private sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEventSlim Done = new(false);

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation) => Done.Set();
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
    private static extern void ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath, ref Guid riid, nint activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler, out IActivateAudioInterfaceAsyncOperation operation);

    [ComImport]
    [Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
    }

    [ComImport]
    [Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        void GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object? activatedInterface);
    }

    [ComImport]
    [Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject
    {
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out nint devices);

        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? device);

        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice? device);

        [PreserveSig] int RegisterEndpointNotificationCallback(nint client);

        [PreserveSig] int UnregisterEndpointNotificationCallback(nint client);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(
            ref Guid iid, int clsCtx, nint activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object instance);

        [PreserveSig] int OpenPropertyStore(int access, out nint store);

        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);

        [PreserveSig] int GetState(out int state);
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig]
        int Initialize(
            int shareMode, int streamFlags, long bufferDuration, long periodicity,
            nint format, nint audioSessionGuid);

        [PreserveSig] int GetBufferSize(out uint frames);

        [PreserveSig] int GetStreamLatency(out long latency);

        [PreserveSig] int GetCurrentPadding(out uint padding);

        [PreserveSig] int IsFormatSupported(int shareMode, nint format, out nint closestMatch);

        [PreserveSig] int GetMixFormat(out nint format);

        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);

        [PreserveSig] int Start();

        [PreserveSig] int Stop();

        [PreserveSig] int Reset();

        [PreserveSig] int SetEventHandle(nint handle);

        [PreserveSig]
        int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    }

    [ComImport]
    [Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig]
        int GetBuffer(
            out nint data, out uint frames, out uint flags,
            out long devicePosition, out long qpcPosition);

        [PreserveSig] int ReleaseBuffer(uint frames);

        [PreserveSig] int GetNextPacketSize(out uint frames);
    }
}
