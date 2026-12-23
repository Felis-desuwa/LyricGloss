using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Lyrics;

namespace LyricGloss.Core.Interop;

/// <summary>一次采集的结果。宿主为 null 表示没有合格宿主，译文应当隐藏。</summary>
public sealed record CaptureResult(LyricHost? Host, LyricSnapshot Snapshot)
{
    public static readonly CaptureResult Hidden = new(null, LyricSnapshot.Empty);
    public bool ShouldDisplay => Host is not null && Snapshot.CurrentIndex >= 0;

    /// <summary>
    /// 没有宿主、而某个窗口的歌词页上 Apple Music 写着「此歌曲的歌词不可用」时，就是那句话。
    /// 见 <see cref="LyricHost.UnavailableNotice"/>。
    /// </summary>
    public string NoLyricsNotice { get; init; } = string.Empty;

    /// <summary>那句话是什么时候亲眼确认的（<c>Environment.TickCount64</c>）。见 <see cref="LyricHost.UnavailableObservedMs"/>。</summary>
    public long NoLyricsObservedMs { get; init; }
}

/// <summary>
/// 采集调度器：在专用 MTA 线程上驱动仲裁与采集，并按需在三档节奏间切换。
///
/// 节奏分档的意义：
/// - 空闲档（1s）  没有合格宿主时只做轻量巡检，几乎不耗 CPU；
/// - 常态档（200ms）歌词页开着时的兜底节奏，UIA 事件是主要驱动力；
/// - 急速档（30ms） 用户跳转后的短暂窗口期，保证"立刻跟上"。
///
/// 急速触发源：歌词面板内的鼠标点击、SMTC 位置跳变。任一命中都调用 <see cref="RequestRapidCapture"/>。
///
/// **曾经还有第三个：UIA 的 BoundingRectangle / StructureChanged 事件订阅。已经删掉了。**
/// `AddAutomationPropertyChangedEventHandler(panel, TreeScope.Subtree, …)` 与配套的 Remove
/// 实测每次稳定耗时 **6.0 秒**（6002 / 6010 / 6021 / 6040 / 6056ms —— 这么整齐说明它是在等超时，
/// 不是真在干活）。每换一次宿主要付两遍，切到迷你播放器时译文因此消失六秒。
/// 而它能提前的那点响应，鼠标钩子与 SMTC 已经全覆盖，剩下的靠 200ms 兜底轮询也在 200ms 内跟上。
/// 想加回来之前，先用 tools/UiaProbe 量一遍它在你机器上的真实耗时。
/// </summary>
public sealed class UiaCaptureScheduler : IDisposable
{
    private static readonly TimeSpan IdleInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan NormalInterval = TimeSpan.FromMilliseconds(200);
    /// <summary>
    /// 急速档间隔。实测单次采集约 22ms（托管 UIA 遍历约 112 个节点的地板，压不下去），
    /// 30ms 间隔会吃掉 3/4 个核心。50ms 下占用约 44%，且只持续不到 1 秒。
    ///
    /// 响应上限 = 50ms 轮询 + 22ms 采集 ≈ 72ms，仍远低于人眼"瞬时"的 100ms 阈值，
    /// 所以这里换来的 CPU 节省是白赚的。
    /// </summary>
    private static readonly TimeSpan RapidInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// 一拍超过这个耗时就记一条分段计时。
    /// 常态档 200ms 一拍，单次采集实测 22ms —— 超过 500ms 说明有人在阻塞，
    /// 而阻塞点只可能是那几个跨进程调用之一，记下来才知道是哪个。
    /// </summary>
    private static readonly long SlowTickMs = 500;

    /// <summary>
    /// 拍间隔告警的宽容度：超过"上一拍实际用的间隔 × 1.5 + 200ms"才算异常。
    ///
    /// 早先这里写死 900ms，而没有宿主时空闲档本来就是 1 秒一拍，于是日志被这条无意义的
    /// 告警刷满。必须跟当拍真正用的那个档位比，才谈得上"慢"。
    /// 余量既要盖住本拍自身的采集耗时，也要盖住 WaitOne 的调度抖动。
    /// </summary>
    private const double LateTickFactor = 1.5;

    private const double LateTickSlackMs = 200;

    /// <summary>急速档最长持续时间。检测到高亮行变化会提前退出。</summary>
    private static readonly TimeSpan RapidWindow = TimeSpan.FromMilliseconds(800);

    /// <summary>
    /// 拖动窗口期间，两次**真实**采集之间的最小间隔。
    ///
    /// 之间的每一拍都只做纯算术平移，零跨进程调用。这个间隔不能太小 ——
    /// 拖动时 Apple Music 自己也在忙着重绘，PrintWindow 又要占用它的 UI 线程；
    /// 也不能太大，否则拖动过程中歌词推进了却看不到。300ms 是两者的折中。
    /// </summary>
    private static readonly TimeSpan MoveCaptureInterval = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// 最后一次窗口移动之后，仍按"移动中"处理的时长。
    /// 拖动过程中 EVENT_OBJECT_LOCATIONCHANGE 不是匀速到达的，中间的空档不该被当成拖动结束。
    /// </summary>
    private static readonly TimeSpan MoveSettleWindow = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// 刚失去宿主之后仍按常态档巡检的时长。
    ///
    /// "没有宿主"多数时候是过渡态 —— 主窗口切迷你播放器、歌词页开合，
    /// 下一个宿主一两百毫秒内就会出现。这几秒里掉到 1 秒一拍，用户就要多等一拍
    /// 才看到译文回来。真正长期没宿主（Apple Music 关着）时才值得省这点电。
    /// </summary>
    private static readonly TimeSpan HostGraceWindow = TimeSpan.FromSeconds(3);

    private readonly HostArbiter _arbiter;
    private readonly AutoResetEvent _wake = new(false);

    /// <summary>登记了一次重新枚举（<see cref="InvalidateHosts"/>）。只让采集线程重算要睡到哪一刻，不直接开一拍。</summary>
    private readonly AutoResetEvent _rediscover = new(false);

    /// <summary><see cref="WaitForNextTick"/> 用：下标 0 是 <see cref="_wake"/>，1 是 <see cref="_rediscover"/>。</summary>
    private readonly WaitHandle[] _waitHandles;

    private readonly CancellationTokenSource _cts = new();

    private Thread? _thread;

    // ---- 上一次真实采集的结果，供"移动中只平移"的快路径复用 ----
    private LyricHost? _lastHost;
    private LyricSnapshot? _lastSnapshot;
    private Win32.RECT _lastWindowRect;
    private DateTime _lastFullCaptureAt = DateTime.MinValue;

    /// <summary>最后一次收到"宿主窗口移动了"的时刻（UTC ticks），0 表示从未。</summary>
    private long _lastMoveTicks;

    private long _rapidUntilTicks;
    private volatile bool _disposed;

    public UiaCaptureScheduler(HostArbiter arbiter)
    {
        _arbiter = arbiter;
        _waitHandles = [_wake, _rediscover];
    }

    /// <summary>
    /// 「后台托管」时替用户点开歌词页的那一半。UI 线程上的托管器负责 Activate / Deactivate，
    /// 真正的点击在这条采集线程上做 —— 那是一次跨进程 UIA 调用，不能放在 UI 线程上。
    /// </summary>
    public LyricsPageKeeper LyricsPage { get; } = new();

    /// <summary>
    /// 歌词条上那颗「喜爱」星的请求与结果。UI 线程只置请求、唤醒；点星与读星（UIA + PrintWindow）在这条采集线程上做。
    /// </summary>
    public AppleMusicFavoriteChannel Favorite { get; } = new();

    /// <summary>读星用的整窗位图，只在采集线程上碰。</summary>
    private System.Drawing.Bitmap? _favoriteScratch;

    /// <summary>托管器刚接管时调：唤醒采集线程，别等空闲档那一秒。</summary>
    public void Wake() => _wake.Set();

    /// <summary>每次采集后触发（在采集线程上）。订阅方负责 marshal 回 UI 线程。</summary>
    public event Action<CaptureResult>? Captured;

    public void Start()
    {
        if (_thread is not null) return;

        _thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = "LyricGloss.UiaCapture",
        };
        // UIA 跨进程调用在 MTA 下不经过 STA 消息泵，延迟明显更低。
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    /// <summary>
    /// 请求进入急速采集档并立即唤醒采集线程。
    /// 线程安全，可从 UIA 事件线程、鼠标钩子线程、SMTC 事件线程直接调用。
    /// </summary>
    public void RequestRapidCapture()
    {
        if (_disposed) return;
        var until = DateTime.UtcNow.Add(RapidWindow).Ticks;
        // 只延长、不缩短急速窗口。
        var current = Interlocked.Read(ref _rapidUntilTicks);
        while (until > current)
        {
            var prior = Interlocked.CompareExchange(ref _rapidUntilTicks, until, current);
            if (prior == current) break;
            current = prior;
        }

        _wake.Set();
    }

    /// <summary>
    /// 宿主窗口被移动了（<c>EVENT_OBJECT_LOCATIONCHANGE</c>）。
    ///
    /// **刻意不进急速档。** 拖动期间这个事件会持续不断地到达，进急速档就等于
    /// 按 50ms 对着 Apple Music 做全量 UIA 遍历 + PrintWindow，而 PrintWindow 是在
    /// 它自己的 UI 线程上渲染的 —— 实测会把迷你播放器拖出短暂假死。
    /// 拖动时歌词内容不变，只有坐标变，所以这里只标记一下并唤醒，
    /// 由采集循环走纯算术的平移快路径。
    /// </summary>
    public void RequestReposition()
    {
        if (_disposed) return;

        Interlocked.Exchange(ref _lastMoveTicks, DateTime.UtcNow.Ticks);
        _wake.Set();
    }

    /// <summary>
    /// 宿主窗口列表可能已变（Apple Music 的窗口显隐/销毁/最小化/到前台），登记一次重新枚举。
    ///
    /// **只登记、不直接多跑一拍。** 原来每来一个事件就清掉枚举闸再叫醒采集线程，一个事件一拍；
    /// 钩子又没按进程过滤，桌面上一阵窗口动静就是每秒上百拍（见 <see cref="WindowEventFilter"/>）。
    /// 现在登记之后由采集线程自己算「隔够 250ms 的那一刻」再醒（<see cref="WaitForNextTick"/>）：
    /// 事件再密，因它多出来的拍最多每秒四次。已经登记着的再来多少次都不必再叫。
    /// </summary>
    public void InvalidateHosts()
    {
        if (_disposed) return;
        if (_arbiter.InvalidateDiscovery()) _rediscover.Set();
    }

    private void Loop()
    {
        var token = _cts.Token;
        var lastCurrentIndex = int.MinValue;
        var lastFingerprint = string.Empty;
        var lastHostSeen = DateTime.MinValue;
        var lastLoopAt = DateTime.MinValue;
        var lastInterval = NormalInterval;

        while (!token.IsCancellationRequested)
        {
            TimeSpan interval;

            try
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();

                // 这一拍距上一拍隔了多久。基准是上一拍**实际用的**那个档位（空闲/常态/急速三档差 20 倍，
                // 拿固定毫秒数比毫无意义）。慢拍那条量的是拍内耗时，这条量的是拍与拍之间的间隔，
                // 两者互补：只有这条报警时，说明线程是在 WaitOne 上被系统拖住的（休眠唤醒、调度饥饿），
                // 而不是某个跨进程调用慢。
                var loopNow = DateTime.UtcNow;
                if (lastLoopAt != DateTime.MinValue)
                {
                    var idle = (loopNow - lastLoopAt).TotalMilliseconds;
                    var budget = lastInterval.TotalMilliseconds * LateTickFactor + LateTickSlackMs;
                    if (idle >= budget)
                    {
                        Log.Write($"[采集] 拍晚到 {idle:0}ms，档位 {lastInterval.TotalMilliseconds:0}ms");
                    }
                }

                lastLoopAt = loopNow;

                var host = _arbiter.Tick();
                KeepLyricsPageOpen(host);
                ServeFavorite();
                var arbitrateMs = clock.ElapsedMilliseconds;

                // 急速档只在跳转触发后才开着，用它当"刚跳过"的信号最直接。
                var afterJump = IsRapidActive();

                var result = Capture(host, afterJump, out var translated);

                if (clock.ElapsedMilliseconds >= SlowTickMs)
                {
                    // 带上宿主种类：没有宿主时后面几个数全是 0，慢只可能慢在仲裁的窗口枚举与面板搜索上，
                    // 不写出来就分不清这一拍到底是在等谁。
                    Log.Write(
                        $"[采集] 慢拍 {clock.ElapsedMilliseconds}ms（{host?.Kind.ToString() ?? "无宿主"}）："
                        + $"仲裁 {arbitrateMs} "
                        + $"合格性 {host?.LastEligibilityMs ?? 0} "
                        + $"UIA {host?.LastUiaMs ?? 0} 像素 {host?.LastPixelMs ?? 0}");
                }

                var changed = !translated
                              && (result.Snapshot.CurrentIndex != lastCurrentIndex
                                  || result.Snapshot.DocFingerprint != lastFingerprint);

                lastCurrentIndex = result.Snapshot.CurrentIndex;
                lastFingerprint = result.Snapshot.DocFingerprint;

                // 高亮行已经跟上了，急速档的使命完成，立刻回落省电。
                if (changed) Interlocked.Exchange(ref _rapidUntilTicks, 0);

                Captured?.Invoke(result);

                if (host is not null) lastHostSeen = DateTime.UtcNow;

                interval = host switch
                {
                    // 移动中靠 LOCATIONCHANGE 事件唤醒，不需要短间隔轮询 ——
                    // 平移快路径本身几乎不花时间，等事件比空转划算。
                    not null when IsMoving() => NormalInterval,
                    not null when IsRapidActive() => RapidInterval,
                    not null => NormalInterval,
                    // 刚断的这几秒按常态档盯着，等接班的窗口出现。
                    _ when DateTime.UtcNow - lastHostSeen < HostGraceWindow => NormalInterval,
                    _ => IdleInterval,
                };
            }
            catch (Exception ex)
            {
                // 这个线程一旦退出，就再没有人通知界面隐藏译文，
                // 最后一帧会永久冻结在屏幕上 —— 那比任何单次采集失败都糟糕。
                // 所以这里兜住**全部**异常：记录、通知上层隐藏、继续下一轮。
                if (!UiaLyricsReader.IsTransientUiaFailure(ex))
                {
                    Log.Write($"[采集] 未预期的异常，已兜住并继续：{ex.GetType().Name} {ex.Message}");
                }

                try
                {
                    Captured?.Invoke(CaptureResult.Hidden);
                }
                catch (Exception inner)
                {
                    Log.Write($"[采集] 通知隐藏时再次异常：{inner.GetType().Name}");
                }

                interval = NormalInterval;
            }

            // 排了「喜爱」的读取：这一拍等到它该读的时候为止（空闲档一秒一拍，点完星等确认不该等满一秒）。
            if (Favorite.UntilNextRead(Environment.TickCount64) is { } untilRead && untilRead < interval)
            {
                interval = untilRead;
            }

            // 用可唤醒的等待而不是 Sleep：触发源到达时无需等满一个周期。
            // 被提前唤醒时下一拍会"早到"，只会让上面的晚到判定更宽松，不会误报。
            lastInterval = interval;
            WaitForNextTick(interval);
        }
    }

    /// <summary>
    /// 睡到下一拍：满 <paramref name="interval"/>，或被急速 / 平移 / 托管 / 退出叫醒（<see cref="_wake"/>），
    /// 或登记着的重新枚举到了能做的时候。
    ///
    /// 登记（<see cref="_rediscover"/>）**不直接开一拍**：醒来只重算一下要睡到哪一刻，隔够 250ms 再开。
    /// 这样窗口事件再密，因它多出来的拍也只有枚举闸放行的那几次。
    /// </summary>
    private void WaitForNextTick(TimeSpan interval)
    {
        // 截止时刻按单调钟算：系统时间被往回校一下，墙钟算出来的截止时刻就往后挪了同样多。
        var deadline = System.Diagnostics.Stopwatch.GetTimestamp()
                       + (interval.Ticks * System.Diagnostics.Stopwatch.Frequency / TimeSpan.TicksPerSecond);

        while (true)
        {
            var remaining = System.Diagnostics.Stopwatch.GetElapsedTime(
                System.Diagnostics.Stopwatch.GetTimestamp(), deadline);
            if (_arbiter.PendingDiscoveryDueIn(DateTimeOffset.UtcNow) is { } due && due < remaining)
            {
                remaining = due;
            }

            if (remaining <= TimeSpan.Zero) return;

            // 0 = _wake：立刻开一拍。超时或 1（又登记了一次重新枚举）：回去重算，没到点就接着睡。
            //
            // **只有真到点了才开拍。** 第一版按毫秒截断去等、超时就开拍、剩下不足 1ms 也开拍：
            // 截短的等待早醒几百微秒，那一拍枚举闸还不放行、登记还挂着，下一轮剩下的不足 1ms 又开一拍 ——
            // 在闸开之前原地空转，测试里 2.5 秒跑了 13437 拍。现在毫秒数向上取整，超时也回去重算（系统计时器的粒度
            // 也可能让等待早醒），开拍只在算出来剩下的 ≤ 0 时。
            var ms = (int)Math.Ceiling(remaining.TotalMilliseconds);
            if (WaitHandle.WaitAny(_waitHandles, ms) == 0) return;
        }
    }

    private bool IsRapidActive() => DateTime.UtcNow.Ticks < Interlocked.Read(ref _rapidUntilTicks);

    /// <summary>宿主窗口正在被拖动/缩放（最近一次移动事件还在收敛窗口内）。</summary>
    private bool IsMoving()
    {
        var ticks = Interlocked.Read(ref _lastMoveTicks);
        return ticks != 0 && DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc) < MoveSettleWindow;
    }

    /// <summary>
    /// 取这一拍的结果。多数时候是一次真实采集；宿主正在被拖动时走平移快路径。
    /// </summary>
    /// <param name="translated">
    /// true 表示这一帧是平移出来的、不是新采的。调用方据此**不要**把它当成"内容变化"，
    /// 否则拖动会一直重置急速档，还会让时间轴学到一堆假的观测。
    /// </param>
    private CaptureResult Capture(LyricHost? host, bool afterJump, out bool translated)
    {
        translated = false;

        if (host is null)
        {
            _lastHost = null;
            _lastSnapshot = null;

            var silent = SilentHost();
            return silent is null
                ? CaptureResult.Hidden
                : CaptureResult.Hidden with
                {
                    NoLyricsNotice = silent.UnavailableNotice,
                    NoLyricsObservedMs = silent.UnavailableObservedMs,
                };
        }

        if (TryTranslate(host, out var moved))
        {
            translated = true;
            return moved;
        }

        var snapshot = host.Capture(afterJump);

        _lastHost = host;
        _lastSnapshot = snapshot.HasLyrics ? snapshot : null;
        _lastFullCaptureAt = DateTime.UtcNow;
        Win32.GetWindowRect(host.Hwnd, out _lastWindowRect);

        return new CaptureResult(host, snapshot);
    }

    /// <summary>
    /// 拖动期间用纯算术顶替一次真实采集。任何一条不满足就老老实实去采。
    ///
    /// 条件卡得很死是有意的：这条快路径产出的矩形是**推算**的，不是观测的。
    /// 只有"同一个宿主、同一份快照、窗口尺寸没变、只是整体挪了位置"这一种情形下，
    /// 推算才与观测严格等价 —— 窗口一旦缩放，面板内部会重新布局，行与行的相对位置全变，
    /// 那时候再平移就是在编造坐标了。
    /// </summary>
    private bool TryTranslate(LyricHost host, out CaptureResult result)
    {
        result = CaptureResult.Hidden;

        if (!IsMoving()) return false;
        if (!ReferenceEquals(host, _lastHost) || _lastSnapshot is null) return false;

        // 隔一会儿仍要真采一次，否则拖动期间歌词推进了也看不出来。
        if (DateTime.UtcNow - _lastFullCaptureAt >= MoveCaptureInterval) return false;

        if (!Win32.GetWindowRect(host.Hwnd, out var now)) return false;

        var width = now.Right - now.Left;
        var height = now.Bottom - now.Top;
        if (width != _lastWindowRect.Right - _lastWindowRect.Left
            || height != _lastWindowRect.Bottom - _lastWindowRect.Top)
        {
            // 尺寸变了 —— 这是缩放不是平移，面板内部要重新布局，只能真采。
            return false;
        }

        var dx = now.Left - _lastWindowRect.Left;
        var dy = now.Top - _lastWindowRect.Top;
        if (dx == 0 && dy == 0) return false;

        var moved = _lastSnapshot.Translate(dx, dy);

        _lastSnapshot = moved;
        _lastWindowRect = now;

        result = new CaptureResult(host, moved);
        return true;
    }

    /// <summary>
    /// 托管中且没有实时歌词：沿固定路径找到歌词按钮，关着就点开。见 <see cref="LyricsPageKeeper"/>。
    /// </summary>
    /// <summary>歌词页开着、但 Apple Music 说这首没有歌词的那个窗口。主窗口优先。</summary>
    private LyricHost? SilentHost()
    {
        LyricHost? found = null;
        foreach (var candidate in _arbiter.Hosts)
        {
            if (candidate.UnavailableNotice.Length == 0) continue;
            if (candidate.Kind == HostKind.MainWindow) return candidate;
            found ??= candidate;
        }

        return found;
    }

    private void KeepLyricsPageOpen(LyricHost? host)
    {
        // 歌词页开着、只是这首没有歌词：什么都不用点。不算上它的话，每首没词的歌都要白点三次按钮。
        if (!LyricsPage.TryBegin(host is not null || SilentHost() is not null, Environment.TickCount64)) return;

        var main = _arbiter.Hosts.FirstOrDefault(h => h.Kind == HostKind.MainWindow);
        if (main is null)
        {
            Log.Write("[托管] 找不到 Apple Music 主窗口，这次不点歌词页");
            return;
        }

        if (Win32.IsHungAppWindow(main.Hwnd))
        {
            Log.Write("[托管] Apple Music 没有响应，这次不点歌词页");
            return;
        }

        var before = Win32.GetForegroundWindow();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var outcome = LyricsPageOpener.EnsureOpen(main.Window, out var visited);
        Log.Write($"[托管] 歌词页：{outcome}（沿路径 {visited} 个节点，{clock.ElapsedMilliseconds}ms）");

        if (outcome == LyricsPageOpener.Outcome.Opened)
        {
            LyricsPage.RaiseOpened(before, main.Hwnd);
            main.SearchPanelNow();
            _arbiter.InvalidateDiscovery();
            RequestRapidCapture();
        }
    }

    /// <summary>
    /// 「喜爱」星：有点击请求就点，有到期的读取就读。见 <see cref="AppleMusicFavorite"/>。
    /// 纯附加功能，异常全在这里兜住 —— 漏出去会被外层当成一次采集失败，把译文藏一拍。
    /// </summary>
    private void ServeFavorite()
    {
        var now = Environment.TickCount64;
        var toggle = Favorite.TakeToggle(now);
        var read = !toggle && Favorite.TakeRead(now);
        if (!toggle && !read) return;

        try
        {
            var main = _arbiter.Hosts.FirstOrDefault(h => h.Kind == HostKind.MainWindow);
            if (main is null || Win32.IsHungAppWindow(main.Hwnd))
            {
                var why = main is null ? "找不到 Apple Music 主窗口" : "Apple Music 没有响应";
                if (toggle) Favorite.RaiseToggled(AppleMusicFavorite.InvokeOutcome.NotFound, 0, 0, 0);
                else Favorite.RaiseRead(new FavoriteReading(FavoriteState.Unknown, string.Empty, why, 0));
                return;
            }

            if (toggle)
            {
                // 点之前记下前台：Invoke 会顺带授予 Apple Music 切到前台的权限，还前台要在 UI 线程上做。
                var before = Win32.GetForegroundWindow();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var outcome = AppleMusicFavorite.Invoke(main.Window, out _);
                Favorite.RaiseToggled(outcome, before, main.Hwnd, clock.ElapsedMilliseconds);

                // 这一拍不读（它还没重画）。确认的读取由 UI 那边按结果排。
                return;
            }

            Favorite.RaiseRead(AppleMusicFavorite.Read(main.Hwnd, main.Window, ref _favoriteScratch));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.WriteDeduped("[喜爱]", $"{(toggle ? "点星" : "读星")}时异常，已兜住：{ex.GetType().Name}");
            if (toggle) Favorite.RaiseToggled(AppleMusicFavorite.InvokeOutcome.Failed, 0, 0, 0);
            else Favorite.RaiseRead(new FavoriteReading(FavoriteState.Unknown, string.Empty, "读星时异常", 0));
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _cts.Cancel();
        _wake.Set();
        _thread?.Join(TimeSpan.FromSeconds(2));

        _cts.Dispose();
        _wake.Dispose();
        _rediscover.Dispose();
    }
}
