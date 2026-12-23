using System.Windows.Threading;
using LyricGloss.Bar;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Interop;
using LyricGloss.Settings;

namespace LyricGloss;

/// <summary>
/// 后台托管 Apple Music：让歌词页在用户看不见的地方一直开着，歌词条于是一直是实时的。
///
/// 起因是用户问「能不能不需要用户开启歌词页」。Apple Music 的歌词文本只在歌词页正在渲染时
/// 才出现在 UIA 树上（最小化之后一行都不剩），树上又没有时刻、SMTC 也拖不动进度 ——
/// 绕不开歌词页，只能让它在后台开着。三件事，实测都在 <c>UiaProbe --custody</c> 里：
///
/// <list type="number">
///   <item><b>拦下最小化。</b>用户点最小化 → 改成还原到屏幕外（<see cref="AppleMusicParker.ParkFromMinimize"/>）。
///         用户看到的就是「最小化了」，任务栏图标还在。</item>
///   <item><b>替用户点开歌词页。</b>最小化会让 Apple Music 自己把歌词页关掉，
///         所以藏好之后由采集线程沿固定路径点一下歌词按钮（<see cref="LyricsPageKeeper"/>）。</item>
///   <item><b>用户要回来时立刻还回去。</b>点任务栏图标、Alt+Tab —— Apple Music 被激活的那一刻
///         （<c>EVENT_SYSTEM_FOREGROUND</c>）挪回原位、原尺寸。</item>
/// </list>
///
/// 挪窗口的动作全在 <see cref="AppleMusicParker"/> 里，这里只决定**什么时候**挪 ——
/// 那边的垫子（先落盘、退出还原、启动还原、待还原）对托管藏起来的窗口同样生效。
///
/// 前两件只在「设置开着 + 歌词条模式 + 显示译文开着 + 歌词条没被「×」收起」时做。关掉任何一样都会把窗口还给用户，
/// 而且是**还成最小化**：它是被用户最小化的，我们只是借用了一下。
///
/// <para>
/// **第三件不看托管开关**：用户手动「藏起来」的窗口（托盘 / 歌词条上的眼睛）被激活时同样要还 ——
/// 原来它挂在托管开关下面（默认关），默认配置下藏起来之后点任务栏只得到一个看不见、却抢着键盘输入的前台窗口。
/// 同一个钩子还管「待还原」（<see cref="AppleMusicParker.TryFinishPendingRestore"/>）：本程序退出时 Apple Music 已经关了，
/// 它下次启动落在屏幕外，被激活的那一刻拉回来。钩子本来就一直装着（<see cref="Start"/> 不看开关）。
/// </para>
///
/// <para>
/// **歌词条被「×」收起期间（<see cref="BarSession"/>），Apple Music 不待在屏幕外**：歌词条看不见、
/// Apple Music 也看不见，用户手上就一个窗口都没有了。收起的那一刻托管藏着的还成最小化、手动藏的挪回原位；
/// 收着的这段时间里不拦最小化、不替用户点歌词页；叫回歌词条之后照常接管（Apple Music 那时若在任务栏里，当场接管）。
/// </para>
///
/// <para>
/// **切到迷你播放器时 Apple Music 自己会把主窗口最小化**（实测 2026-09-18 21:58:22）。
/// 那一下不能拦 —— 拦了就是把主窗口从迷你播放器模式里硬拽出来。所以最小化事件到了先不动，
/// 等 <see cref="TakeOverDelay"/> 看迷你播放器有没有出来；出来了就不接管（迷你播放器的歌词
/// 本来就是实时来源）。认窗口一律按标题（与仲裁同一份 <c>LyricSelectors</c>，见 <see cref="IAppleMusicDesktop"/>），
/// 不用 <c>Process.MainWindowHandle</c> —— 迷你播放器模式下它返回的是迷你播放器。
/// </para>
/// </summary>
internal sealed class AppleMusicCustodian : IDisposable
{
    /// <summary>藏着时至少这么大。窄了 Apple Music 换布局、歌词不在侧栏里，见 WindowParking.CustodySize。</summary>
    private const int MinParkedWidth = 1000;
    private const int MinParkedHeight = 640;

    /// <summary>最小化之后等多久再判断是不是切去了迷你播放器。</summary>
    private static readonly TimeSpan TakeOverDelay = TimeSpan.FromMilliseconds(350);

    /// <summary>激活事件到了之后等多久再确认它真的是前台（瞬时的激活不算用户要用它）。</summary>
    private static readonly TimeSpan ForegroundConfirmDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// 接管、手动藏起、替用户点歌词按钮、或者歌词条上点了「喜爱」之后这么久之内，Apple Music 的激活事件不算数。
    /// 实测：UIA 切歌词开关时它会冒一次 FOREGROUND，托管器当成用户点了任务栏，刚藏好就挪回来了；
    /// 点「喜爱」（Invoke）同样会把它切到前台（2026-09-29）。手动藏起那一下没量过，是照接管那一条补的：
    /// 「被激活就还原」不再只给托管用，藏完紧跟着的一次激活（托盘菜单收起时前台还回去之类）不该把它挪回来。
    /// </summary>
    internal const long SelfInflictedMs = 1500;

    private readonly AppSettings _settings;
    private readonly IAppleMusicDesktop _desktop;
    private readonly AppleMusicParker _parker;
    private readonly BarSession _barSession;
    private readonly LyricsPageKeeper _keeper;
    private readonly AppleMusicFavoriteChannel _favorite;
    private readonly Action _wakeCapture;
    private readonly Action _hiddenChanged;
    private readonly Func<long> _clock;
    private readonly DispatcherTimer _takeOverTimer;
    private readonly DispatcherTimer _foregroundTimer;
    private long _takenOverAtMs = long.MinValue / 2;

    // 必须持有委托的强引用：系统回调直接指向这个 thunk，被 GC 回收就会崩。
    private readonly Win32.WinEventProc _proc;

    private nint _minimizeHook;
    private nint _foregroundHook;

    /// <summary>
    /// 这次藏起来是因为拦下了最小化（而不是用户点了「藏起来」）。还给用户时要还成最小化。
    /// </summary>
    private bool _parkedFromMinimize;

    private bool _disposed;

    public AppleMusicCustodian(
        AppSettings settings, IAppleMusicDesktop desktop, AppleMusicParker parker, BarSession barSession,
        LyricsPageKeeper keeper, AppleMusicFavoriteChannel favorite, Action wakeCapture, Action hiddenChanged,
        Func<long>? clock = null)
    {
        _settings = settings;
        _desktop = desktop;
        _parker = parker;
        _barSession = barSession;
        _favorite = favorite;
        _keeper = keeper;
        _wakeCapture = wakeCapture;
        _hiddenChanged = hiddenChanged;
        _clock = clock ?? (() => Environment.TickCount64);
        _proc = OnWinEvent;

        _takeOverTimer = new DispatcherTimer { Interval = TakeOverDelay };
        _takeOverTimer.Tick += (_, _) =>
        {
            _takeOverTimer.Stop();
            TryTakeOver("最小化");
        };

        // 采集线程点完歌词按钮之后，回到 UI 线程上把焦点还回去。见 GiveFocusBack。
        _keeper.Opened += (before, appleMusic) =>
            _takeOverTimer.Dispatcher.BeginInvoke(() => GiveFocusBack(before, appleMusic));

        _foregroundTimer = new DispatcherTimer { Interval = ForegroundConfirmDelay };
        _foregroundTimer.Tick += (_, _) =>
        {
            _foregroundTimer.Stop();
            ConfirmActivation();
        };
    }

    /// <summary>托管（拦最小化、替用户开歌词页）此刻该不该做。被激活就还原不看这个。</summary>
    internal bool CustodyActive =>
        _settings.AppleMusicCustody && _settings.Enabled && _settings.DisplayMode == DisplayMode.Bar
        && !_barSession.Hidden;

    public void Start()
    {
        if (_minimizeHook != 0) return;

        // 两个钩子各管一个事件，而不是一个钩子挂 FOREGROUND..MINIMIZESTART 那一整段 ——
        // 那一段里有菜单、拖动、对话框等十几种事件，全系统的都会回调到 UI 线程上来。
        _minimizeHook = Win32.SetWinEventHook(
            Win32.EVENT_SYSTEM_MINIMIZESTART, Win32.EVENT_SYSTEM_MINIMIZESTART,
            0, _proc, 0, 0, Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS);
        _foregroundHook = Win32.SetWinEventHook(
            Win32.EVENT_SYSTEM_FOREGROUND, Win32.EVENT_SYSTEM_FOREGROUND,
            0, _proc, 0, 0, Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS);

        Sync();
    }

    /// <summary>
    /// 设置变了（开关、显示形态、总开关、手动藏/拿回、歌词条收起/叫回）之后调一次，把状态对齐。
    /// </summary>
    public void Sync()
    {
        if (_disposed) return;

        // 歌词条被「×」收着：Apple Music 不能也待在屏幕外。托管藏的还成最小化（GiveBack 只对它最小化），
        // 手动藏的挪回原位。见类注释。还不回来（Apple Music 没响应）时标志留着，它恢复后被激活就会还。
        if (_barSession.Hidden)
        {
            _takeOverTimer.Stop();
            _keeper.Deactivate();
            if (_settings.AppleMusicHidden)
            {
                Log.Write("[托管] 歌词条收起了，把 Apple Music 还回去");
                GiveBack(minimize: true);
            }

            return;
        }

        if (!CustodyActive)
        {
            _takeOverTimer.Stop();
            _keeper.Deactivate();
            if (_parkedFromMinimize) GiveBack(minimize: true);
            return;
        }

        // 已经藏着（托管藏的，或者用户点了「藏起来」）：保证歌词页开着。
        if (_settings.AppleMusicHidden)
        {
            if (!_keeper.IsActive) Activate();
            return;
        }

        // 没藏着：用户从托盘或那只眼睛把它拿回去了（那条路直接调 Restore，不经过这里）。
        // 我们手上已经没有它，别再替它点歌词页，也别在关托管时去最小化一个用户正在用的窗口。
        _keeper.Deactivate();
        _parkedFromMinimize = false;

        // 刚打开托管、或者程序刚启动时 Apple Music 就在任务栏里：直接接管。
        TryTakeOver("接管已最小化的窗口");
    }

    private void OnWinEvent(
        nint hook, uint eventType, nint hwnd, int idObject, int idChild,
        uint eventThread, uint eventTime)
    {
        if (idObject != Win32.OBJID_WINDOW) return;
        HandleWinEvent(eventType, hwnd);
    }

    /// <summary>
    /// 激活事件已经收下、正等着 250ms 后确认（<see cref="ConfirmActivation"/>）。测试拿它代替「等定时器响」：
    /// 直接调 ConfirmActivation 会绕过 <see cref="HandleWinEvent"/> 里那道门，门挂回托管开关下面也测不出来。
    /// </summary>
    internal bool ActivationArmed => _foregroundTimer.IsEnabled;

    /// <summary>钩子回调里与系统无关的那一半。测试直接调它。</summary>
    internal void HandleWinEvent(uint eventType, nint hwnd)
    {
        if (_disposed || !_desktop.IsMainWindow(hwnd)) return;

        switch (eventType)
        {
            case Win32.EVENT_SYSTEM_MINIMIZESTART:
                // 拦最小化是托管的事，只在托管开着时做。
                if (!CustodyActive) return;

                // 先不动，等一下看是不是切去了迷你播放器。见类注释。
                _takeOverTimer.Stop();
                _takeOverTimer.Start();
                break;

            case Win32.EVENT_SYSTEM_FOREGROUND:
                _takeOverTimer.Stop();

                // 不当场还：先确认一下（见 ConfirmActivation）。**不看托管开关**：手动藏的、待还原的都要管。
                if (_settings.AppleMusicHidden || _settings.AppleMusicRestorePending)
                {
                    _foregroundTimer.Stop();
                    _foregroundTimer.Start();
                }

                break;
        }
    }

    /// <summary>
    /// 用户点了任务栏图标或 Alt+Tab 切过来：他要看它。藏着的一律还回去 ——
    /// 包括用户手动点「藏起来」的那种（不管托管开没开），否则点任务栏只会得到一个看不见的前台窗口。
    /// 「待还原」也在这里收尾：Apple Music 被激活时它要么已经在屏幕上、要么落在屏幕外，两种都在这一刻办掉。
    ///
    /// 但先排除我们自己引起的那一下：刚接管、刚手动藏起、刚点过歌词按钮 / 喜爱的 1.5 秒内不算，
    /// 而且过了 250ms 前台必须**还是**它 —— UIA 切开关那次激活是瞬时的，前台并没有留在它身上。
    /// </summary>
    internal void ConfirmActivation()
    {
        if (_disposed) return;

        var main = _desktop.FindMainWindow();
        if (main == 0) return;

        // 待还原：不看是不是还在前台，认到它就办（它落在屏幕外时，用户正是因为看不见才在点它）。
        if (_settings.AppleMusicRestorePending) _parker.TryFinishPendingRestore(main);

        if (!_settings.AppleMusicHidden || _desktop.ForegroundWindow() != main) return;

        var now = _clock();
        if (now - _takenOverAtMs < SelfInflictedMs || now - _keeper.LastAttemptMs < SelfInflictedMs)
        {
            Log.WriteDeduped("[托管]", "刚替用户点过歌词页，这次激活不算");
            return;
        }

        if (now - _parker.LastParkedMs < SelfInflictedMs)
        {
            Log.WriteDeduped("[托管]", "刚藏起来，这次激活不算");
            return;
        }

        if (now - _favorite.LastInvokeMs < SelfInflictedMs)
        {
            Log.WriteDeduped("[托管]", "刚替用户点过「喜爱」，这次激活不算");
            return;
        }

        Log.Write("[托管] Apple Music 被激活，挪回原位");
        GiveBack(minimize: false);
    }

    /// <summary>替用户点完歌词按钮之后，把焦点还给原来的窗口。见 <see cref="ForegroundReturn"/>。</summary>
    private void GiveFocusBack(nint before, nint appleMusic) =>
        ForegroundReturn.Run(before, appleMusic, "[托管] 点歌词页时", () => !_disposed);

    private void TryTakeOver(string why)
    {
        if (!CustodyActive || _settings.AppleMusicHidden) return;

        var main = _desktop.FindMainWindow();
        if (main == 0 || !_desktop.IsIconic(main)) return;

        if (_desktop.MiniPlayerShowing())
        {
            Log.WriteDeduped("[托管]", "切到了迷你播放器，不接管主窗口");
            return;
        }

        if (!_parker.ParkFromMinimize(main, MinParkedWidth, MinParkedHeight)) return;

        Log.Write($"[托管] {why}：已藏到屏幕外，接着替用户打开歌词页");
        _takenOverAtMs = _clock();
        _parkedFromMinimize = true;
        _hiddenChanged();
        Activate();
    }

    private void Activate()
    {
        _keeper.Activate(_clock());
        _wakeCapture();
    }

    /// <param name="minimize">
    /// 还成最小化（只对托管藏起来的那种生效，手动藏的一律还到屏幕上）。关掉托管、收起歌词条、退出程序时是 true ——
    /// 用户最后一次对它的操作是「最小化」；被激活时是 false —— 用户这会儿就要看它。
    /// </param>
    private void GiveBack(bool minimize)
    {
        _keeper.Deactivate();
        var wasMinimized = _parkedFromMinimize;
        _parkedFromMinimize = false;

        if (!_settings.AppleMusicHidden) return;

        var main = _desktop.FindMainWindow();

        // Restore 碰上 Apple Music 没响应时会把标志留着，退出、下次启动、它恢复后被激活时再试；
        // 找不到窗口时记成待还原（标志清掉，界面要跟着翻）。
        var outcome = _parker.Restore(main);
        if (outcome is RestoreOutcome.Restored or RestoreOutcome.Pending) _hiddenChanged();
        if (outcome != RestoreOutcome.Restored) return;

        if (minimize && wasMinimized && main != 0)
        {
            _desktop.MinimizeNoActivateAsync(main);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;

        _takeOverTimer.Stop();
        _foregroundTimer.Stop();

        // 先摘钩子再还窗口：还成最小化会触发一次 MINIMIZESTART，钩子还在的话会被自己拦下来。
        if (_minimizeHook != 0) Win32.UnhookWinEvent(_minimizeHook);
        if (_foregroundHook != 0) Win32.UnhookWinEvent(_foregroundHook);
        _minimizeHook = 0;
        _foregroundHook = 0;

        if (_parkedFromMinimize) GiveBack(minimize: true);
        _keeper.Deactivate();
        _disposed = true;
    }
}
