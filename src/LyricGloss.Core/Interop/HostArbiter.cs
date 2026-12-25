using System.Diagnostics;
using System.Windows.Automation;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Lyrics;

namespace LyricGloss.Core.Interop;

/// <summary>
/// 决定"译文显示在哪个窗口上"。
///
/// 规则是**先入为主**：谁先打开歌词页谁拿显示权，另一个窗口即使也打开了歌词页也不抢；
/// 只有当前持有者失格（歌词页关闭 / 窗口最小化 / 窗口销毁）时，才立刻移交给另一个合格宿主。
/// 任何时刻至多一个宿主持有显示权 —— 译文永远只出现在一个地方。
/// </summary>
public sealed class HostArbiter : IDisposable
{
    /// <summary>
    /// 什么时候重新枚举窗口：每 2 秒、没有宿主时每拍、外部事件登记时 —— 两次之间至少隔 250ms。
    /// 外部事件只登记、不再把上次枚举的时刻清掉，那道 250ms 的闸对它才真的生效。见 <see cref="DiscoveryGate"/>。
    /// </summary>
    private readonly DiscoveryGate _gate = new();

    /// <summary>给 WinEvent 回调用的那份窗口快照，见 <see cref="Windows"/>。</summary>
    private AppleMusicWindowSet _windows = AppleMusicWindowSet.Empty;

    /// <summary>
    /// "无宿主"状态不变时的补写间隔。只在内容变化时写会看不出时间在走，
    /// 而排查移交延迟恰恰需要知道"这个原因已经挂了几秒"。
    /// </summary>
    private static readonly TimeSpan NoHostHeartbeat = TimeSpan.FromSeconds(5);

    private readonly LyricSelectors _selectors;
    private readonly List<LyricHost> _hosts = [];
    private int _processId;

    /// <summary>
    /// 已从 <see cref="_hosts"/> 摘掉、但仍被 <see cref="ActiveHost"/> 引用的现任宿主。
    ///
    /// 不能在 <see cref="Discover"/> 里就地释放并把 ActiveHost 置空：那样 <see cref="Tick"/>
    /// 取到的 previous 直接就是 null，"现任失格"日志与 <see cref="ActiveHostChanged"/> 全被跳过
    /// （实测切迷你播放器时日志里一条 [仲裁] 都没有，就是这么丢的）。
    /// 推迟到本轮仲裁得出结论之后再释放，这条路径才能和其它失格路径走同一个出口。
    /// </summary>
    private LyricHost? _retiredActive;

    // "无宿主"日志的去重状态：内容一样就不重复写，只按心跳补时间。
    private string _lastNoHostState = string.Empty;
    private DateTimeOffset _noHostSince;
    private DateTimeOffset _lastNoHostLogAt;

    public HostArbiter(LyricSelectors selectors) => _selectors = selectors;

    /// <summary>当前持有显示权的宿主，null 表示应当隐藏译文。</summary>
    public LyricHost? ActiveHost { get; private set; }

    public IReadOnlyList<LyricHost> Hosts => _hosts;

    /// <summary>宿主发生移交（含移交为 null）时触发，参数为新的宿主。</summary>
    public event Action<LyricHost?>? ActiveHostChanged;

    /// <summary>
    /// Apple Music 的进程号与此刻认得的窗口（现任宿主、已知宿主）。**任何线程都能读**：
    /// WinEvent 回调在 UI 线程上拿它筛掉别的程序的窗口事件（<see cref="WindowEventFilter"/>）。
    /// 每拍仲裁完在采集线程上换整份（变了才换）。
    /// </summary>
    public AppleMusicWindowSet Windows => Volatile.Read(ref _windows);

    /// <summary>
    /// 外部事件（窗口显隐/销毁/最小化/前台）登记一次重新枚举：下一拍只要隔够 250ms 就枚举，免去等待轮询间隔。
    /// 返回 true 表示这是新登记的（此前没有待办）—— 调用方只在这时需要叫醒采集线程。
    /// </summary>
    public bool InvalidateDiscovery() => _gate.Invalidate();

    /// <summary>有登记了、还没做的重新枚举时，还要等多久才能做；没有时为 null。只在采集线程上调。</summary>
    public TimeSpan? PendingDiscoveryDueIn(DateTimeOffset now) => _gate.PendingDueIn(now);

    /// <summary>
    /// 执行一次仲裁。返回当前应当显示译文的宿主，null 表示隐藏。
    /// 这个方法只做仲裁，不采集歌词行 —— 采集由调用方对返回的宿主单独发起。
    /// </summary>
    public LyricHost? Tick()
    {
        var host = Arbitrate();
        PublishWindows();
        return host;
    }

    private LyricHost? Arbitrate()
    {
        var now = DateTimeOffset.UtcNow;
        if (_gate.ShouldDiscover(now, noHosts: _hosts.Count == 0))
        {
            _gate.Discovering(now);
            Discover();
        }

        var previous = ActiveHost;

        // 规则 1：现任仍合格 → 保持不变。这就是"先入为主"。
        if (previous is not null && previous.RefreshEligibility())
        {
            ReinstateRetiredActive(previous);
            _lastNoHostState = string.Empty;
            return previous;
        }

        if (previous is not null)
        {
            Log.Write($"[仲裁] 现任 {previous.Kind} 失格：{previous.IneligibleReason}");
        }

        // 现任刚刚失格 —— 接班的那个窗口很可能是这一刻才出现的（主窗口 → 迷你播放器
        // 就是这样），它还不在列表里。这时候必须立刻重新枚举，不能等定时那一轮：
        // 等待期间译文是断的，用户直接就看见了。
        if (previous is not null && _gate.MayDiscoverNow(now))
        {
            var clock = Stopwatch.StartNew();
            _gate.Discovering(now);
            Discover();
            Log.Write($"[仲裁] 失格后重新枚举，{clock.ElapsedMilliseconds}ms，得到 {_hosts.Count} 个窗口");
        }

        // 规则 2/3：现任失格 → 移交给任一合格宿主；都不合格则置空。
        var successor = PickSuccessor(previous);
        SetActiveHost(successor, previous is null ? "此前无宿主" : $"{previous.Kind} 失格");

        // 退休的现任已经不可能再被引用，这时才真正释放。
        if (_retiredActive is not null && !ReferenceEquals(_retiredActive, ActiveHost))
        {
            _retiredActive.Dispose();
            _retiredActive = null;
        }

        if (successor is null) LogNoHostState(now);
        else _lastNoHostState = string.Empty;

        return successor;
    }

    /// <summary>
    /// 仲裁完把「认得哪些 Apple Music 窗口」换成新的一份给 WinEvent 回调用。没变就不换（每拍都会调，平时零分配）。
    /// 已退休、还没释放的现任也算已知窗口：它的 DESTROY 可能正在路上。
    /// </summary>
    private void PublishWindows()
    {
        var current = _windows;
        var active = ActiveHost?.Hwnd ?? 0;
        var retired = _retiredActive is not null && !ReferenceEquals(_retiredActive, ActiveHost) ? 1 : 0;

        if (current.ProcessId == (uint)_processId && current.ActiveHost == active
            && current.Hosts.Count == _hosts.Count + retired)
        {
            var same = true;
            for (var i = 0; i < _hosts.Count && same; i++) same = current.Hosts[i] == _hosts[i].Hwnd;
            if (same && retired == 1) same = current.Hosts[^1] == _retiredActive!.Hwnd;
            if (same) return;
        }

        var hosts = new nint[_hosts.Count + retired];
        for (var i = 0; i < _hosts.Count; i++) hosts[i] = _hosts[i].Hwnd;
        if (retired == 1) hosts[^1] = _retiredActive!.Hwnd;

        Volatile.Write(ref _windows, new AppleMusicWindowSet((uint)_processId, active, hosts));
    }

    /// <summary>
    /// 唯一允许改写 <see cref="ActiveHost"/> 的出口：记日志 + 触发 <see cref="ActiveHostChanged"/>。
    ///
    /// 以前 <see cref="Discover"/> 直接赋值、<see cref="Clear"/> 触发事件、<see cref="Tick"/> 又各写一份日志，
    /// 三条路径行为不一致，"窗口消失"那条还完全静默。收拢到这里之后，任何一次移交都必然留痕。
    /// </summary>
    private void SetActiveHost(LyricHost? next, string reason)
    {
        if (ReferenceEquals(ActiveHost, next)) return;

        Log.Write(
            $"[仲裁] 移交 {ActiveHost?.Kind.ToString() ?? "无"} → {next?.Kind.ToString() ?? "无"}"
            + $"（{reason}）｜当前窗口：{DescribeHosts()}");

        ActiveHost = next;
        ActiveHostChanged?.Invoke(next);
    }

    /// <summary>
    /// 现任被 <see cref="Discover"/> 摘出列表、但紧接着的合格性检查又说它还活着 ——
    /// 顶层窗口枚举不是强一致的，偶尔会漏报一次。把它放回列表，
    /// 否则下一轮枚举会为同一个 hwnd 再造一个宿主对象，凭空多出一份高亮判定器与快照。
    /// </summary>
    private void ReinstateRetiredActive(LyricHost active)
    {
        if (!ReferenceEquals(_retiredActive, active)) return;

        var duplicate = _hosts.FindIndex(h => h.Hwnd == active.Hwnd);
        if (duplicate >= 0)
        {
            // 同一个 hwnd 已经被重新发现成新对象。留住现任（它带着高亮判定的历史状态），丢掉新的。
            _hosts[duplicate].Dispose();
            _hosts[duplicate] = active;
        }
        else
        {
            _hosts.Add(active);
        }

        _retiredActive = null;
    }

    /// <summary>
    /// 仲裁结果为"无宿主"时，把每个已知窗口此刻的状态写出来。
    ///
    /// 这是定位"切到迷你播放器后译文要等好几秒"的关键证据：能直接看出这几秒里
    /// 接班窗口究竟是"还没被枚举到"、还是"在场但一直找不到歌词面板"。
    /// 200ms 一拍逐条写会刷屏，所以只在内容变化时写全量，内容不变则按心跳补一条带持续时长的短行。
    /// </summary>
    private void LogNoHostState(DateTimeOffset now)
    {
        var state = DescribeHosts();
        if (!string.Equals(state, _lastNoHostState, StringComparison.Ordinal))
        {
            _lastNoHostState = state;
            _noHostSince = now;
            _lastNoHostLogAt = now;
            Log.Write($"[仲裁] 无宿主：{state}｜{DescribeSearchCost()}");
            return;
        }

        if (now - _lastNoHostLogAt < NoHostHeartbeat) return;

        _lastNoHostLogAt = now;
        Log.Write(
            $"[仲裁] 无宿主：同上，已持续 {(now - _noHostSince).TotalSeconds:0}s｜{DescribeSearchCost()}");
    }

    /// <summary>
    /// Apple Music 的界面线程是不是卡住了。先看已知的宿主窗口，没有就看主窗口。
    /// 全程只读内核状态（<c>IsHungAppWindow</c>），不给它发任何消息。
    /// </summary>
    private bool AppleMusicLooksHung()
    {
        foreach (var host in _hosts)
        {
            if (Win32.IsWindow(host.Hwnd) && Win32.IsHungAppWindow(host.Hwnd)) return true;
        }

        try
        {
            using var process = Process.GetProcessById(_processId);
            var hwnd = process.MainWindowHandle;
            return hwnd != 0 && Win32.IsHungAppWindow(hwnd);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // 进程刚好没了。交给后面的逻辑去发现。
            return false;
        }
    }

    /// <summary>
    /// 本拍各窗口找歌词面板的耗时。刻意不并进 <see cref="DescribeHosts"/> 那串状态里 ——
    /// 毫秒数每拍都在变，混进去就没法再用"内容没变"来抑制刷屏了。
    /// </summary>
    private string DescribeSearchCost() =>
        _hosts.Count == 0
            ? "面板搜索 —"
            : "面板搜索 " + string.Join("/", _hosts.Select(h => $"{h.LastPanelSearchMs}ms"));

    /// <summary>
    /// 挑选继任者。优先前台窗口所属宿主，其次主窗口，最后任意合格宿主 ——
    /// 只在冷启动或移交时用得上，稳定运行期永远走不到这里。
    /// </summary>
    private LyricHost? PickSuccessor(LyricHost? excluded)
    {
        var eligible = new List<LyricHost>(_hosts.Count);
        foreach (var host in _hosts)
        {
            if (ReferenceEquals(host, excluded)) continue;
            if (host.RefreshEligibility()) eligible.Add(host);
        }

        if (eligible.Count == 0) return null;
        if (eligible.Count == 1) return eligible[0];

        var foreground = Win32.GetForegroundWindow();
        foreach (var host in eligible)
        {
            if (host.Hwnd == foreground) return host;
        }

        foreach (var host in eligible)
        {
            if (host.Kind == HostKind.MainWindow) return host;
        }

        return eligible[0];
    }

    /// <summary>每个已知窗口此刻的状态，用于看清移交为什么快不起来。</summary>
    private string DescribeHosts()
    {
        if (_hosts.Count == 0) return "（无）";

        return string.Join("，", _hosts.Select(h =>
            $"{h.Kind}[{(h.IsWindowUsable ? "可用" : "不可用")}/{(h.IsEligible ? "合格" : "不合格")}"
            + (h.IneligibleReason.Length > 0 ? $":{h.IneligibleReason}" : string.Empty) + "]"));
    }

    /// <summary>枚举 Apple Music 进程的顶层窗口，增量维护宿主列表。</summary>
    private void Discover()
    {
        try
        {
            if (_processId == 0 || !IsProcessAlive(_processId))
            {
                _processId = FindAppleMusicProcessId();
                if (_processId == 0)
                {
                    Clear();
                    return;
                }

                PanelPathStore.Shared.OnAppleMusicRestarted();
            }

            // 同 LyricHost.RefreshEligibility：卡死时不发 UIA。这一句 FindAll 会去问
            // Apple Music 的提供者，2026-09-12 那次就是它一等 98 秒。
            // 宿主列表原样保留，缓过来之后照常接班。
            if (AppleMusicLooksHung())
            {
                Log.WriteDeduped("[仲裁]", "Apple Music 没有响应，暂停对它的 UIA 调用");
                return;
            }

            var windows = AutomationElement.RootElement.FindAll(
                TreeScope.Children,
                new PropertyCondition(AutomationElement.ProcessIdProperty, _processId));

            var seen = new HashSet<nint>();
            for (var i = 0; i < windows.Count; i++)
            {
                var element = windows[i];
                nint hwnd;
                string title;
                try
                {
                    hwnd = element.Current.NativeWindowHandle;
                    title = element.Current.Name ?? string.Empty;
                }
                catch (Exception ex) when (UiaLyricsReader.IsTransientUiaFailure(ex))
                {
                    continue;
                }

                if (hwnd == 0) continue;
                seen.Add(hwnd);
                if (_hosts.Any(h => h.Hwnd == hwnd)) continue;

                var kind = _selectors.MainWindowTitles.Contains(title, StringComparer.Ordinal)
                    ? HostKind.MainWindow
                    : HostKind.MiniPlayer;

                _hosts.Add(new LyricHost(hwnd, element, kind, title, _selectors));
            }

            // 清掉已经消失的窗口（销毁，或被隐藏而退出 UIA 顶层树 —— 主窗口切迷你播放器就是后者）。
            for (var i = _hosts.Count - 1; i >= 0; i--)
            {
                if (seen.Contains(_hosts[i].Hwnd) && Win32.IsWindow(_hosts[i].Hwnd)) continue;

                var gone = _hosts[i];
                _hosts.RemoveAt(i);

                if (ReferenceEquals(gone, ActiveHost))
                {
                    // 这里绝不能就地置空 ActiveHost：Tick 正等着用 previous 走"失格 → 移交"的统一出口。
                    // 同一轮 Tick 内 Discover 可能跑两次，退休名额只有一个，旧的先释放（它必然已不是现任）。
                    if (!ReferenceEquals(_retiredActive, gone)) _retiredActive?.Dispose();
                    _retiredActive = gone;
                }
                else
                {
                    gone.Dispose();
                }
            }
        }
        catch (Exception ex) when (UiaLyricsReader.IsTransientUiaFailure(ex))
        {
            // 保留现有宿主列表，下个周期再试。
        }
    }

    private int FindAppleMusicProcessId()
    {
        try
        {
            var processes = Process.GetProcessesByName(_selectors.ProcessName);
            try
            {
                // 取有主窗口的那个；Apple Music 另有 AMPLibraryAgent 等无窗口辅助进程。
                foreach (var p in processes)
                {
                    if (p.MainWindowHandle != 0) return p.Id;
                }

                return processes.Length > 0 ? processes[0].Id : 0;
            }
            finally
            {
                foreach (var p in processes) p.Dispose();
            }
        }
        catch (InvalidOperationException)
        {
            return 0;
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        foreach (var host in _hosts) host.Dispose();
        _hosts.Clear();
        if (_retiredActive is not null && !ReferenceEquals(_retiredActive, ActiveHost)) _retiredActive.Dispose();
        _retiredActive = null;
        ActiveHost = null;
        Volatile.Write(ref _windows, AppleMusicWindowSet.Empty);
    }

    /// <summary>Apple Music 已经不在了：丢掉全部宿主。</summary>
    private void Clear()
    {
        // 先宣告移交再释放对象：反过来的话 ActiveHostChanged 的订阅方会摸到已释放的宿主。
        // 顺序之外还有一点 —— 这条路径过去自己触发事件而 Discover 那条不触发，
        // 两边现在都走 SetActiveHost，行为才一致。
        SetActiveHost(null, "Apple Music 进程已退出");

        foreach (var host in _hosts) host.Dispose();
        _hosts.Clear();
        _retiredActive?.Dispose();
        _retiredActive = null;
    }
}
