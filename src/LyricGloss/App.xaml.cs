using System.Drawing;
using System.Windows;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Bar;
using LyricGloss.Interop;
using LyricGloss.Overlay;
using LyricGloss.Settings;
using Forms = System.Windows.Forms;
// 同名冲突：WinForms 也有 Application / MessageBox，这里一律用 WPF 的
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace LyricGloss;

/// <summary>
/// 应用入口。没有主窗口 —— 常驻托盘，只在需要时弹出叠加层与设置界面。
/// </summary>
public partial class App : Application
{
    /// <summary>
    /// 用 Local\\ 而不是 Global\\：这是**每个登录会话**一个实例，不是整台机器一个。
    ///
    /// Global\\ 的作用域跨越所有会话，于是远程桌面或快速用户切换下，
    /// 第二个用户启动时会被判成"已经在运行"直接退出 —— 而那个"正在运行"的实例
    /// 在他的桌面上根本不存在，托盘里也找不到，只会以为程序坏了。
    /// </summary>
    private const string SingleInstanceMutexName = "Local\\LyricGloss.SingleInstance";

    private Mutex? _instanceMutex;
    private Forms.NotifyIcon? _tray;
    private OverlayWindow? _overlay;
    private LyricsOverlayController? _controller;
    private AppSettings _settings = new();
    private Forms.ToolStripMenuItem? _enabledItem;
    private Forms.ToolStripMenuItem? _overlayModeItem;
    private Forms.ToolStripMenuItem? _barModeItem;
    private Forms.ToolStripMenuItem? _lockBarItem;
    private Forms.ToolStripMenuItem? _resetBarItem;
    private Forms.ToolStripMenuItem? _hideAppleMusicItem;
    private Forms.ToolStripMenuItem? _showBarItem;

    /// <summary>歌词条右上角「×」那个只在本次运行里有效的收起标志。见 <see cref="BarSession"/>。读到配置之后才建。</summary>
    private BarSession? _barSession;

    /// <summary>藏 / 拿回 Apple Music。读到配置之后才建（它直接改那份配置）。</summary>
    private AppleMusicParker? _parker;

    /// <summary>认 Apple Music 的窗口（按标题）、挪窗口。parker 与托管器共用。</summary>
    private IAppleMusicDesktop? _desktop;

    /// <summary>
    /// 下一次「显示译文」勾选变化是谁引起的（写进日志）。null = 用户直接点了托盘那一项。
    /// 原来开关切换不记日志：用户的配置里 enabled=false，是「×」、托盘、热键还是设置关的，事后查不出来。
    /// </summary>
    private string? _enabledSource;

    /// <summary>同上，「锁定歌词条」。</summary>
    private string? _lockSource;

    /// <summary>同上，显示形态。null = 设置界面（它直接改配置再回调 ApplyDisplayMode）。</summary>
    private string? _modeSource;

    /// <summary>上一次 ApplyDisplayMode 时的形态。变了才记日志（ApplyDisplayMode 每次关设置都会调）。</summary>
    private DisplayMode? _appliedMode;

    /// <summary>谁让程序退出的（写进日志）。null = 系统（注销、关机）。</summary>
    private string? _exitSource;

    /// <summary>
    /// 这是唯一的那个实例。第二个实例弹完「已经在运行了」就 Shutdown，OnExit 里不能写日志 ——
    /// 那时它还没开自己的日志会话，写进去的是正在运行的那个实例的 lyricgloss.log。
    /// </summary>
    private bool _isPrimaryInstance;

    /// <summary>
    /// 正在把托盘的勾选状态对齐到 _settings，期间 CheckedChanged 里的动作要跳过。
    ///
    /// 托盘那两项都是 CheckOnClick 的，程序化赋值 Checked 一样会触发 CheckedChanged，
    /// 而「把 Apple Music 藏起来」的处理器会**真的**去挪窗口 ——
    /// 只想同步一下显示状态，结果把人家的窗口搬到了屏幕外。所以同步必须能关掉事件。
    /// </summary>
    private bool _syncingTrayChecks;

    /// <summary>认窗口用的那份选择器（主窗口 / 迷你播放器的标题）。托管器与仲裁用同一份。</summary>
    private LyricGloss.Core.Lyrics.LyricSelectors _selectors = LyricGloss.Core.Lyrics.LyricSelectors.Default;
    private HotkeyManager? _hotkeys;
    private LyricBarWindow? _bar;

    /// <summary>后台托管 Apple Music（拦最小化、替用户开歌词页）。控制器建好之后才有。</summary>
    private AppleMusicCustodian? _custodian;

    /// <summary>
    /// 正开着的设置窗口。ShowDialog 只禁用本线程的 WPF 窗口，托盘图标与全局热键照样能进来 ——
    /// 原来 OpenSettings 没有防重入，开着设置再双击托盘就会叠出第二个模态窗。
    /// </summary>
    private SettingsWindow? _settingsWindow;

    /// <summary>本进程里上次关设置时停在哪一页。托盘 / 热键打开时回到这里（只记在内存里）。</summary>
    private SettingsPage _lastSettingsPage = SettingsPage.General;

    /// <summary>
    /// 正在退（用户点了退出，或者 <see cref="ExitAfterError"/>）。这之后再冒出没人接的异常一律按「没法继续」算：
    /// 放过去的话可能停在「窗口关了一半、托盘还在」的样子。
    /// </summary>
    private bool _exiting;

    /// <summary>因为反复出错、救不回来、或者没能起来而退的：收尾做完要告诉用户为什么没了。</summary>
    private bool _exitedByError;

    /// <summary>Windows 正在注销或关机：这时弹框只会拦住关机。</summary>
    private bool _sessionEnding;

    /// <summary>OnExit 走完了。<see cref="ExitAfterError"/> 的看门线程等它。</summary>
    private readonly ManualResetEventSlim _cleanedUp = new(false);

    /// <summary>启动时没读出来的设置文件，隔一会儿再试。读到了就停。</summary>
    private System.Windows.Threading.DispatcherTimer? _settingsRetry;

    /// <summary>设置文件没读出来期间关过设置窗：开机自启那一步先没写注册表，见 <see cref="OpenSettings"/>。</summary>
    private bool _autoStartDeferred;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 两个实例会各自装一套钩子、抢同一个叠加层位置，必须挡住。
        _instanceMutex = new Mutex(true, SingleInstanceMutexName, out var isFirst);
        if (!isFirst)
        {
            MessageBox.Show(
                "LyricGloss 已经在运行了。请在系统托盘中找到它。",
                "LyricGloss", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _isPrimaryInstance = true;

        // 不是清空，是把上一次会话挪到 lyricgloss.prev.log。
        // 2026-09-12 那次「未响应」被强关之后重开，挂起之前的日志被这一行删得一干二净，
        // 只能从 WER 报告和代码倒推根因 —— 而崩溃/挂起之后重开，恰恰是最需要上一段日志的时候。
        Log.BeginSession();
        // 版本号后面带着构建时的 commit（.NET SDK 自带的 SourceLink 填的「+sha」）。
        // 罗马音那一版曾经只在本地工作区里、打进了正在跑的 exe 却没有提交，
        // 日志里看不出跑的是哪份代码 —— 有了这一段，查问题时能对上源码。
        var version = typeof(App).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion ?? "?";
        Log.Write($"[启动] LyricGloss {version}");

        // 挂在 BeginSession 之后：第二个实例走不到这里，不会往正在运行的那个实例的日志里写。
        // 托盘图标还没有时出的错一律退出 —— 放过去的话留下的是一个看不见、也关不掉的进程。
        new ErrorNet(new UnhandledErrorPolicy(), () => _tray is not null && !_exiting, ExitAfterError, () => _parker?.Rescue())
            .Attach(Dispatcher);
        SessionEnding += (_, _) => _sessionEnding = true;

        _settings = AppSettings.Load();
        _settings.Recovered += OnSettingsRecovered;

        // 日志开关要在读到配置之后立刻生效：晚一步，关掉日志的用户仍会被写进去一批启动日志。
        Log.SetEnabled(_settings.LogEnabled);

        _overlay = new OverlayWindow();
        // 先创建句柄，这样扩展样式（点击穿透等）在第一次显示前就已就位。
        _overlay.Show();
        _overlay.HideOverlay();

        // 托盘与热键先起来，再构造控制器。
        //
        // 顺序反过来的话，控制器构造里任何一个异常（它会打开 SQLite 缓存库、装鼠标钩子、
        // 订阅窗口事件）都会让启动中断在"还没有托盘图标"的那一刻 —— 用户看到的是
        // 双击了没反应：没有窗口、没有图标、没有任何提示，连"去哪看日志"都无从知道。
        _selectors = LyricGloss.Core.Lyrics.LyricSelectors
            .LoadOrDefault(System.IO.Path.Combine(AppSettings.Directory, "selectors.json"));
        _desktop = new Win32AppleMusicDesktop(_selectors);
        _parker = new AppleMusicParker(_settings, _desktop);
        _parker.TakeOverNotPersisted += () => ShowBalloonRarely(ref _lastTakeOverBalloon,
            "后台托管没接管这次最小化：Apple Music 原来的位置存不进设置文件，怕之后找不回窗口，所以没动它。");
        _barSession = new BarSession(_settings);

        // 上次可能是被强杀的（崩溃、断电、任务管理器）。标志还留着就说明
        // 桌面上有一个被挪到屏幕外的 Apple Music —— 先把它拿回来再说别的。
        // Apple Music 这会儿没在运行的话记成待还原；它比本程序先开、上次是待还原的，在这里收尾。
        if (_settings.AppleMusicHidden) _parker.Restore();
        if (_settings.AppleMusicRestorePending) _parker.TryFinishPendingRestore();

        // 退出时先关窗口、再调 OnExit。关窗时又抛的话 WPF 照样结束消息循环，OnExit 整个被跳过、进程当场没掉 ——
        // 不管是反复出错退的还是用户点的「退出」，Apple Music 都留在屏幕外。进程的最后一刻再看一眼。
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            if (!_cleanedUp.IsSet) Guarded.RunWithin("把 Apple Music 挪回来", 2000, _parker.Rescue);
        };

        SetupTray();
        SetupHotkeys();

        try
        {
            _controller = new LyricsOverlayController(_settings, _overlay) { BarSession = _barSession };
            _controller.StatusChanged += OnStatusChanged;
            _controller.TranslationFailed += OnTranslationFailed;

            // 运行途中读到缓存库里有坏的内容：不说的话，用户只看到听过的歌又在重新翻译。
            _controller.CacheTrouble += text => ShowBalloon(text, Forms.ToolTipIcon.Warning);

            ApplyDisplayMode();
            ScheduleStructureNotice();

            _custodian = new AppleMusicCustodian(
                _settings, _desktop, _parker, _barSession,
                _controller.LyricsPageKeeper, _controller.FavoriteChannel, _controller.WakeCapture,
                OnCustodyHiddenChanged);
            _custodian.Start();

            ShowStartupNotices(
                problems: [_settings.Report.Notice(_settings.StoredAt), _controller.CacheNotice],
                // 总开关落了盘：上次关掉之后，这次启动什么都不会出现，原来也没有任何提示 ——
                // 看上去就是「程序坏了」。每次启动都说一次（它关着本身就是要人记得的状态）。
                reminder: _settings.Enabled ? null : "「显示译文」现在是关着的，歌词条和译文都不会出现。右键托盘图标，勾上「显示译文」即可打开。");
            WatchProtectedSettings();

            await _controller.StartAsync();
        }
        catch (Exception ex)
        {
            // 异常消息只给用户看，不进日志（里面可能有任何东西），所以不走会记日志的 ShowStartupNotices。
            // 设置文件出的事一起说：气泡是后一条顶掉前一条的。
            Log.Write($"[启动] 失败：{ExceptionDigest.Describe(ex)}");
            ShowBalloon(
                StartupNotices.Compose($"启动失败：{ex.Message}", _settings.Report.Notice(_settings.StoredAt))!,
                Forms.ToolTipIcon.Error);
            WatchProtectedSettings();
        }
    }

    /// <summary>
    /// 启动后要跟用户说的几件事，合成一条气泡（分开弹的话后一条顶掉前一条）。空的跳过。
    /// 放不下的只进日志，所以每一条都先记一行 —— 传进来的话里别带歌名、歌词、异常消息。
    /// </summary>
    /// <param name="problems">出了什么事（设置文件坏了、数据库重建过……），要紧的放前面。</param>
    /// <param name="reminder">只是提醒一句，排在最后。</param>
    private void ShowStartupNotices(IReadOnlyList<string?> problems, string? reminder)
    {
        string?[] all = [.. problems, reminder];
        foreach (var message in all)
        {
            if (!string.IsNullOrWhiteSpace(message)) Log.Write($"[启动] 提示：{message}");
        }

        if (StartupNotices.Compose(all) is not { } text) return;
        ShowBalloon(text, problems.Any(p => !string.IsNullOrWhiteSpace(p)) ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
    }

    // ==================== 设置文件 ====================

    /// <summary>
    /// 启动时设置文件没读出来：隔 5 秒再看一次，读到了就停。
    /// 每次只是打开一下文件；一直读不出来也就一直这么看着（占着它的多半是同步软件或杀毒，早晚会松手）。
    /// </summary>
    private void WatchProtectedSettings()
    {
        if (!_settings.IsDiskProtected) return;

        if (_settingsRetry is null)
        {
            _settingsRetry = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _settingsRetry.Tick += ErrorNet.Steady(() =>
            {
                if (_settings.TryRecover()) _settingsRetry.Stop();
            });
        }

        _settingsRetry.Start();
    }

    /// <summary>
    /// 换回了盘上那份设置。在存盘 / 重读的那条线程上、内容刚换完时调，所以先记下此刻的样子，再排到界面线程上对齐。
    /// </summary>
    private void OnSettingsRecovered()
    {
        // 盘上写着「藏着」= 上次被强杀时留在屏幕外的，这次启动还没来得及还。
        // 必须在这里看：排到界面线程上时，用户可能刚点了「藏起来」，那一次是真要藏。
        var leftover = _settings.AppleMusicHidden;
        Dispatcher.BeginInvoke(() => ApplyRecoveredSettings(leftover));
    }

    private void ApplyRecoveredSettings(bool appleMusicLeftOutside)
    {
        if (_exiting) return;

        Log.SetEnabled(_settings.LogEnabled);

        // 和启动时一样：先把窗口拿回来，再说别的。
        if (appleMusicLeftOutside) _parker?.Restore();
        if (_settings.AppleMusicRestorePending) _parker?.TryFinishPendingRestore();

        SetupHotkeys();
        if (_enabledItem is not null && _enabledItem.Checked != _settings.Enabled) SetEnabled(_settings.Enabled, "设置文件恢复");
        SyncTrayCheck(_hideAppleMusicItem, _settings.AppleMusicHidden);

        // 歌词条这会儿若开着，用的是默认位置。
        _bar?.RestoreGeometry(_settings);
        _modeSource = "设置文件恢复";
        try
        {
            ApplyDisplayMode();
        }
        finally
        {
            _modeSource = null;
        }

        _controller?.RefreshBarStyle();
        if (!_settings.Enabled) _overlay?.HideOverlay();

        if (_autoStartDeferred)
        {
            _autoStartDeferred = false;
            SettingsWindow.AutoStartWriter(_settings.StartWithWindows);
        }

        ShowBalloon(_settings.Report.RecoveredNotice(_settings.StoredAt),
            _settings.Report.Problem == SettingsProblem.None ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.Warning);
    }

    /// <summary>用户改了设置：存盘，没存上要说一声（不说的话他重启之后才发现白改了）。</summary>
    private void SaveUserChange()
    {
        if (_settings.Save()) return;

        ShowBalloonRarely(ref _lastSaveFailureBalloon, _settings.SaveFailureNotice);

        // 以为没了的设置文件又出现、一时还读不出来的话，得接着看着它（平时启动时读得出来，这一步什么都不做）。
        WatchProtectedSettings();
    }

    private long _lastSaveFailureBalloon = -BalloonGapMs;
    private long _lastTakeOverBalloon = -BalloonGapMs;

    // ==================== 出错退出 ====================

    /// <summary>
    /// 反复出错、或者救不回来：收尾退出。收尾走正常的 <see cref="OnExit"/>（Apple Music 在那里还原）。
    ///
    /// 收尾里要停采集线程、放声音捕获、关数据库，哪一步都可能卡住不返回，那时进程半死不活地挂着、Apple Music 还在屏幕外。
    /// 所以另起一条线程看着：到时间还没收完就挪回窗口、直接结束进程。
    /// （关窗口时又抛一次、OnExit 整个被跳过的那种不归它管：进程当场就没了，由 ProcessExit 那一处接着。）
    /// </summary>
    private void ExitAfterError()
    {
        _exiting = true;
        _exitedByError = true;
        _exitSource = "没法继续的错误";

        new Thread(() =>
        {
            if (_cleanedUp.Wait(TimeSpan.FromSeconds(15))) return;

            Guarded.Run("把 Apple Music 挪回来", () => _parker?.Rescue());
            Log.Write("[异常] 收尾没走完，直接结束进程");
            Environment.Exit(1);
        }) { IsBackground = true, Name = "LyricGloss.ExitWatch" }.Start();

        Shutdown(1);
    }

    /// <summary>
    /// 藏 / 拿回 Apple Music 的窗口。
    ///
    /// 只在歌词条模式下有意义：叠加层是**画在 Apple Music 的歌词上**的，
    /// 把宿主挪到屏幕外，译文也跟着去了屏幕外，用户看到的是译文整个消失。
    /// </summary>
    private void ApplyAppleMusicHidden(bool hidden)
    {
        if (_parker is null) return;

        var parked = ParkOutcome.NoWindow;
        var restored = RestoreOutcome.NotHidden;
        if (hidden) parked = _parker.Park();
        else restored = _parker.Restore();

        // 托盘与歌词条上那颗眼睛是同一件事的两个入口，从哪一边点都要一起翻。
        // 读的是 _settings 而不是参数：Park 失败时它自己会把标志撤回去（最小化那一路投递失败时则留着），
        // Restore 碰上 Apple Music 没响应时会把标志**留着** —— 几种情况下
        // 界面都必须跟着标志走，而不是跟着用户刚点的那一下走。走 SyncTrayCheck：直接赋值会把自己再触发一遍。
        SyncTrayCheck(_hideAppleMusicItem, _settings.AppleMusicHidden);
        _bar?.ApplyAppleMusicHidden(_settings.AppleMusicHidden);

        // 藏 Apple Music 就是为了看歌词条：歌词条正被「×」收着的话一起叫回来，
        // 否则托管器那边按「收起期间 Apple Music 不待在屏幕外」当场又把它还回去。
        if (hidden && _settings.AppleMusicHidden) RevealBar("藏起 Apple Music");

        // 手动藏起来时托管要接着保证歌词页开着；手动拿回来时托管要放手。
        _custodian?.Sync();

        if (hidden)
        {
            var message = parked switch
            {
                ParkOutcome.Parked or ParkOutcome.AlreadyHidden =>
                    "Apple Music 已藏到屏幕外，歌词照常走。歌词条上那只眼睛和托盘都能拿回来，点它的任务栏图标也会回来。",
                ParkOutcome.ParkedFromMinimized when _custodian?.CustodyActive == true =>
                    "Apple Music 原来是最小化的，已藏到屏幕外，正替你把歌词页点开。歌词条上那只眼睛和托盘都能拿回来。",
                ParkOutcome.ParkedFromMinimized =>
                    "Apple Music 原来是最小化的，已藏到屏幕外。它最小化时会自己关掉歌词页 —— 歌词条先按本机档案推算；"
                    + "想一直是实时歌词，在设置里打开「后台托管」。眼睛、托盘、点它的任务栏图标都能拿回来。",
                ParkOutcome.MiniPlayer =>
                    "迷你播放器开着时不藏主窗口：迷你播放器本身就有实时歌词。",
                ParkOutcome.Hung => "没藏成：Apple Music 现在没有响应。",
                ParkOutcome.MoveFailed when _settings.AppleMusicHidden =>
                    "没能把 Apple Music 挪走，标志先留着：退出或者再点一次都会把它拿回来。",
                ParkOutcome.NoWindow => "没藏成：没找到 Apple Music 的主窗口。",
                ParkOutcome.NotPersisted =>
                    "没藏成：Apple Music 原来的位置存不进设置文件，怕之后找不回窗口，所以没动它。"
                    + $"看看 {SettingsReport.Display(_settings.StoredAt)} 是不是只读、被别的程序占着，或者磁盘满了。",
                _ => "没藏成：读不到或挪不动 Apple Music 的窗口。",
            };

            var ok = parked is ParkOutcome.Parked or ParkOutcome.AlreadyHidden or ParkOutcome.ParkedFromMinimized;
            ShowBalloon(message, ok ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.Warning);
            return;
        }

        if (restored == RestoreOutcome.Hung || _settings.AppleMusicHidden)
        {
            ShowBalloon("Apple Music 现在没有响应，等它恢复之后再点一次（点它的任务栏图标也行）。退出时也会自动把它拿回来。",
                Forms.ToolTipIcon.Warning);
            return;
        }

        if (restored == RestoreOutcome.Pending)
        {
            ShowBalloon("Apple Music 已经关了。下次打开它时如果还在屏幕外，会自动拉回原位。", Forms.ToolTipIcon.Info);
        }
    }

    // ==================== 歌词条「×」 ====================

    /// <summary>
    /// 只在本次运行里收起歌词条（右上角「×」）。不碰总开关、不落盘（除了「已提示过」）。
    /// 收起期间 Apple Music 不待在屏幕外：托管器的 Sync 把它还回来。见 <see cref="BarSession"/>。
    /// </summary>
    private void HideBarForSession(string source)
    {
        if (_barSession is null) return;

        var result = _barSession.Hide(source);
        if (result == BarHideResult.AlreadyHidden) return;

        if (_controller is not null) _controller.RefreshBarVisibility();
        else _bar?.SetVisible(false, _settings);

        if (_custodian is not null)
        {
            _custodian.Sync();
        }
        else if (_settings.AppleMusicHidden)
        {
            // 控制器没起来时没有托管器：直接按手动藏的还。
            _parker?.Restore();
            OnCustodyHiddenChanged();
        }

        SyncBarSessionUi();

        if (_settings.AppleMusicHidden)
        {
            // 还不回来（Apple Music 没响应）：歌词条和它此刻都看不见，必须说一声。
            // 第一次点「×」时「已提示过」已经落盘（BarSession.Hide），这里是唯一一次机会，
            // 「去哪叫回」要并进这一条 —— 分两条弹的话后一条会顶掉前一条。
            var warning = "歌词条已收起，但 Apple Music 现在没有响应、还停在屏幕外。它恢复后点任务栏图标就会回来，退出时也会自动拿回。";
            if (result == BarHideResult.HiddenFirstTime)
                warning += "歌词条只在这次运行里收起，要叫回来：右键托盘图标 →「显示歌词条」。";
            ShowBalloon(warning, Forms.ToolTipIcon.Warning);
            return;
        }

        if (result == BarHideResult.HiddenFirstTime)
        {
            ShowBalloon("歌词条已收起，只在这次运行里有效，下次启动会照常出现。要现在叫回来：右键托盘图标 →「显示歌词条」。"
                        + "要彻底不显示，取消托盘里的「显示译文」。",
                Forms.ToolTipIcon.Info);
        }
    }

    /// <summary>把「×」收起的歌词条叫回来。没收着就什么都不做。</summary>
    private void RevealBar(string source)
    {
        if (_barSession is null || !_barSession.Show(source)) return;

        _controller?.RefreshBarVisibility();

        // 托管照常接管（Apple Music 这会儿若在任务栏里，当场接管）。
        _custodian?.Sync();
        SyncBarSessionUi();
    }

    /// <summary>托盘「显示歌词条」只在歌词条模式、而且被「×」收着时可点。</summary>
    private void SyncBarSessionUi()
    {
        if (_showBarItem is null) return;
        _showBarItem.Enabled = _settings.DisplayMode == DisplayMode.Bar && _barSession?.Hidden == true;
    }

    // ==================== 总开关 ====================

    /// <summary>
    /// 从托盘以外的地方（热键、设置）改「显示译文」。走托盘那一项：勾选、落盘、隐藏都在它的处理器里，
    /// 绕过去就会出现"关了但托盘还打着勾"。<paramref name="source"/> 写进日志。
    /// </summary>
    private void SetEnabled(bool on, string source)
    {
        if (_enabledItem is null) return;

        _enabledSource = source;
        try
        {
            _enabledItem.Checked = on;
        }
        finally
        {
            _enabledSource = null;
        }
    }

    private void SetupTray()
    {
        var menu = new Forms.ContextMenuStrip();

        _enabledItem = new Forms.ToolStripMenuItem("显示译文")
        {
            Checked = _settings.Enabled,
            CheckOnClick = true,
        };
        _enabledItem.CheckedChanged += (_, _) =>
        {
            var source = _enabledSource ?? "托盘";
            _settings.Enabled = _enabledItem.Checked;
            SaveUserChange();
            _settingsWindow?.SyncFromSettings();
            Log.Write($"[操作] 显示译文 → {(_settings.Enabled ? "开" : "关")}（来源：{source}）");

            if (!_settings.Enabled)
            {
                _overlay?.HideOverlay();
                _bar?.SetVisible(false, _settings);
            }
            else
            {
                // 重新打开译文却还看不到歌词条，只会以为没生效：「×」收着的一起叫回来。
                RevealBar(source);
            }

            // 关掉译文就不再托管：把 Apple Music 还给用户（还成最小化）。
            _custodian?.Sync();
        };
        menu.Items.Add(_enabledItem);

        // 两种显示形态二选一。放在总开关下面：先决定要不要显示，再决定显示在哪儿。
        _overlayModeItem = new Forms.ToolStripMenuItem("贴在歌词下方")
        {
            Checked = _settings.DisplayMode == DisplayMode.Overlay,
        };
        _overlayModeItem.Click += (_, _) => SwitchDisplayMode(DisplayMode.Overlay, "托盘");

        _barModeItem = new Forms.ToolStripMenuItem("独立歌词条")
        {
            Checked = _settings.DisplayMode == DisplayMode.Bar,
        };
        _barModeItem.Click += (_, _) => SwitchDisplayMode(DisplayMode.Bar, "托盘");

        var modeMenu = new Forms.ToolStripMenuItem("显示形态");
        modeMenu.DropDownItems.Add(_overlayModeItem);
        modeMenu.DropDownItems.Add(_barModeItem);
        menu.Items.Add(modeMenu);

        // 「×」只在本次运行里收起歌词条，这一项是把它叫回来的入口（第一次点「×」时气泡会指到这里）。
        // 只在被收着时可点。
        _showBarItem = new Forms.ToolStripMenuItem("显示歌词条") { Enabled = false };
        _showBarItem.Click += (_, _) => RevealBar("托盘");
        menu.Items.Add(_showBarItem);

        // 锁定之后歌词条整条点击穿透，自己收不到任何鼠标事件 ——
        // 所以解锁的入口**必须**在它外面，否则用户锁上就再也解不开了。
        _lockBarItem = new Forms.ToolStripMenuItem("锁定歌词条")
        {
            Checked = _settings.BarLocked,
            CheckOnClick = true,
            Enabled = _settings.DisplayMode == DisplayMode.Bar,
        };
        _lockBarItem.CheckedChanged += (_, _) =>
        {
            if (_syncingTrayChecks) return;
            ApplyBarLock(_lockBarItem.Checked, _lockSource ?? "托盘");
        };
        menu.Items.Add(_lockBarItem);

        // 歌词条跑到看不见的地方时（换了屏幕、改了缩放），自己是拖不回来的，入口必须在它外面。
        _resetBarItem = new Forms.ToolStripMenuItem("把歌词条移回右下角")
        {
            Enabled = _settings.DisplayMode == DisplayMode.Bar,
        };
        _resetBarItem.Click += (_, _) =>
        {
            Log.Write("[操作] 歌词条移回右下角（来源：托盘）");

            // 会触发 GeometryChanged → SaveBarGeometry，不用另外存。
            _bar?.ResetPosition();
            RevealBar("托盘");
        };
        menu.Items.Add(_resetBarItem);

        // 「假关闭」：把 Apple Music 挪到屏幕外，人看不见，但它照常渲染歌词页 ——
        // 于是歌词条能继续走**实时**来源，而不是退回按时间轴推算。
        // 这一项是把窗口拿回来的**主要**入口，所以它必须一直在托盘里看得见。
        _hideAppleMusicItem = new Forms.ToolStripMenuItem("把 Apple Music 藏起来")
        {
            Checked = _settings.AppleMusicHidden,
            CheckOnClick = true,
            Enabled = _settings.DisplayMode == DisplayMode.Bar,
        };
        _hideAppleMusicItem.CheckedChanged += (_, _) =>
        {
            if (_syncingTrayChecks) return;
            ApplyAppleMusicHidden(_hideAppleMusicItem.Checked);
        };
        menu.Items.Add(_hideAppleMusicItem);

        menu.Items.Add(new Forms.ToolStripSeparator());

        // 译得不好时原本只有一条出路 —— 清空整个缓存库，把几十首译好的一起赔进去。
        var retranslateItem = new Forms.ToolStripMenuItem("重译当前曲");
        retranslateItem.Click += (_, _) => _controller?.RetranslateCurrent();
        menu.Items.Add(retranslateItem);

        var exportItem = new Forms.ToolStripMenuItem("导出译文…");
        exportItem.Click += (_, _) => ExportLyrics();
        menu.Items.Add(exportItem);

        // 学错了一个锚点（离线时这首总在某处提前 / 卡住），原来只能连所有译文一起清。这里只删正在放的这首的时间轴。
        var forgetTimelineItem = new Forms.ToolStripMenuItem("忘掉这首的时间轴");
        forgetTimelineItem.Click += (_, _) => ForgetCurrentTimeline();
        menu.Items.Add(forgetTimelineItem);

        menu.Items.Add(new Forms.ToolStripSeparator());

        var settingsItem = new Forms.ToolStripMenuItem("设置…");
        settingsItem.Click += (_, _) => OpenSettings();
        menu.Items.Add(settingsItem);

        var exitItem = new Forms.ToolStripMenuItem("退出");
        exitItem.Click += (_, _) =>
        {
            _exitSource = "托盘";
            _exiting = true;
            Shutdown();
        };
        menu.Items.Add(exitItem);

        _tray = new Forms.NotifyIcon
        {
            Icon = LoadIcon("tray.ico") ?? SystemIcons.Application,
            Text = "LyricGloss — Apple Music 中文歌词",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _tray.DoubleClick += (_, _) => OpenSettings();
    }

    /// <summary>
    /// 把当前这首的译文存成 LRC。从不含原文歌词。
    ///
    /// 先生成内容再弹对话框：扩展名要看有没有学到时间轴才能定 ——
    /// 一份没有时间戳的稿子命名成 .lrc，播放器加载后一行都不显示，
    /// 用户会以为导出坏了，而其实只是这首歌还没听够、时间轴没学到。
    ///
    /// 中间夹一个自己的确认窗口：先说清楚文件里有什么、只供个人使用，系统保存对话框没地方写这句话。
    /// </summary>
    private void ExportLyrics()
    {
        var controller = _controller;

        var preview = controller?.PrepareExport();
        if (preview is null)
        {
            ShowBalloon("当前没有可导出的译文。打开 Apple Music 的歌词页，等译文出来再试；整首都是中文的歌没有译文。",
                Forms.ToolTipIcon.Info);
            return;
        }

        if (new ExportDialog(preview.Summary).ShowDialog() != true) return;

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = preview.SuggestedFileName,
            DefaultExt = preview.Synced ? ".lrc" : ".txt",
            Filter = preview.Synced
                ? "LRC 歌词 (*.lrc)|*.lrc|文本文件 (*.txt)|*.txt"
                : "文本文件 (*.txt)|*.txt|LRC 歌词 (*.lrc)|*.lrc",
            Title = "导出译文（仅供个人使用）",
            AddExtension = true,
            OverwritePrompt = true,
        };

        if (dialog.ShowDialog() != true) return;

        try
        {
            // 不带 BOM：带 BOM 的 LRC 有些播放器会把第一个标签连着 BOM 一起当成歌词文本。
            System.IO.File.WriteAllText(
                dialog.FileName, preview.Content, new System.Text.UTF8Encoding(false));

            ShowBalloon(preview.Summary, Forms.ToolTipIcon.Info);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            ShowBalloon($"保存失败：{ex.Message}", Forms.ToolTipIcon.Error);
        }
    }

    /// <summary>
    /// 托盘「忘掉这首的时间轴」：只删正在放的这首学到的时间轴，译文与歌词档案都不动
    /// （见 <c>LyricsOverlayController.ForgetCurrentTimeline</c>）。删得掉的东西开着歌词页再放一遍就学回来，不弹确认框。
    /// </summary>
    private void ForgetCurrentTimeline()
    {
        var result = _controller?.ForgetCurrentTimeline();
        if (result is null || !result.HasTrack)
        {
            ShowBalloon("现在没有在放的歌。", Forms.ToolTipIcon.Info);
            return;
        }

        ShowBalloon(result.Removed > 0
                ? "已忘掉这首学到的时间轴。开着歌词页再放一遍会重新学；译文和歌词档案都还在。"
                : "这首还没有学到时间轴，没有可忘的。",
            Forms.ToolTipIcon.Info);
    }

    /// <summary>
    /// 注册全局快捷键。配置改动之后再调一次即可，内部会先注销旧的。
    ///
    /// 注册失败（多半是被别的程序占了）不是致命错误，只记日志 ——
    /// 但绝不能静默：用户按了没反应，第一反应会是"这功能坏了"。
    /// </summary>
    private void SetupHotkeys()
    {
        _hotkeys ??= new HotkeyManager();
        _hotkeys.Triggered -= OnHotkey;
        _hotkeys.Triggered += OnHotkey;

        _hotkeys.Apply(new Dictionary<HotkeyAction, string>
        {
            [HotkeyAction.ToggleOverlay] = _settings.HotkeyToggleOverlay,
            [HotkeyAction.RetranslateCurrent] = _settings.HotkeyRetranslate,
            [HotkeyAction.OpenSettings] = _settings.HotkeyOpenSettings,
            [HotkeyAction.ToggleBar] = _settings.HotkeyToggleBar,
            [HotkeyAction.LockBar] = _settings.HotkeyLockBar,
        });
    }

    /// <summary>
    /// 供设置窗口调用：按当前配置重新注册，并把失败情况交回去显示。
    /// 快捷键被别的程序占用是很常见的事，用户需要当场看到，而不是按了没反应才去翻日志。
    /// </summary>
    private IReadOnlyDictionary<HotkeyAction, string> ReapplyHotkeys()
    {
        SetupHotkeys();
        return _hotkeys?.Failures ?? new Dictionary<HotkeyAction, string>();
    }

    private void OnHotkey(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.ToggleOverlay:
                // 走托盘那一项而不是直接改配置：勾选状态、隐藏叠加层、落盘都在它的处理器里，
                // 绕过去就会出现"快捷键关了但托盘还打着勾"。
                if (_enabledItem is not null) SetEnabled(!_enabledItem.Checked, "热键");
                ShowBalloon(_settings.Enabled ? "译文已开启" : "译文已关闭", Forms.ToolTipIcon.Info);
                break;

            case HotkeyAction.RetranslateCurrent:
                _controller?.RetranslateCurrent();
                break;

            case HotkeyAction.OpenSettings:
                OpenSettings();
                break;

            case HotkeyAction.ToggleBar:
                SwitchDisplayMode(
                    _settings.DisplayMode == DisplayMode.Bar ? DisplayMode.Overlay : DisplayMode.Bar, "热键");
                ShowBalloon(
                    _settings.DisplayMode == DisplayMode.Bar ? "已切到歌词条" : "已切回歌词页叠加",
                    Forms.ToolTipIcon.Info);
                break;

            case HotkeyAction.LockBar:
                ToggleBarLock("热键");
                break;
        }
    }

    /// <summary>
    /// 从内嵌资源加载图标。资源缺失时返回 null，由调用方回退到系统图标 ——
    /// 图标加载失败不该让程序起不来。
    /// </summary>
    private static Icon? LoadIcon(string fileName)
    {
        try
        {
            var assembly = typeof(App).Assembly;
            var name = Array.Find(
                assembly.GetManifestResourceNames(),
                n => n.EndsWith(fileName, StringComparison.OrdinalIgnoreCase));

            if (name is null) return null;

            using var stream = assembly.GetManifestResourceStream(name);
            return stream is null ? null : new Icon(stream);
        }
        catch (Exception ex) when (ex is System.IO.IOException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// 打开设置。<paramref name="page"/> 为 null 时回到本进程里上次停留的那一页（默认「常规」）；
    /// 歌词条上的齿轮传 <see cref="SettingsPage.Bar"/> —— 从歌词条点齿轮，第一眼该看到歌词条的设置。
    /// </summary>
    private void OpenSettings(SettingsPage? page = null)
    {
        if (_settingsWindow is not null)
        {
            // 已经开着：切到要去的那一页并把它提到前面，不再叠一个。
            if (page is not null) _settingsWindow.Navigate(page.Value);

            // Activate 只是 SetForegroundWindow，对最小化的窗口不会还原：设置窗是模态的、还把歌词条一起禁用了，
            // 用户最小化之后双击托盘 / 热键看上去毫无反应。用 SC_RESTORE 而不是 WindowState = Normal ——
            // 最大化之后再最小化的，还原回去仍是最大化。
            if (_settingsWindow.WindowState == System.Windows.WindowState.Minimized)
            {
                System.Windows.SystemCommands.RestoreWindow(_settingsWindow);
            }

            _settingsWindow.Activate();
            return;
        }

        // 设置文件启动时没读出来：开窗前再试一次，别让用户对着一屏默认值以为设置全丢了。
        if (!_settings.TryRecover())
        {
            ShowBalloon("设置文件还读不出来，这里显示的是默认值。你改过的项会先记着，等它能读了一起存进去，没改的不动。",
                Forms.ToolTipIcon.Warning);
        }

        var window = new SettingsWindow(
            _settings,
            ReapplyHotkeys,
            ApplyDisplayMode,
            () => _controller?.RefreshBarStyle(),
            // 清档案要走控制器那份缓存实例：它的 ArchiveRevision 一动，离线来源才知道
            // 该重查。设置窗自己另开连接清库的话，控制器会抱着已删的档案继续出词。
            () => _controller?.ClearArchives() ?? 0,
            () => _controller?.DiscordState ?? LyricGloss.Core.Discord.DiscordLinkState.Off);
        window.Navigate(page ?? _lastSettingsPage);

        // 没读出来期间窗口里「开机自动启动」是默认的「关」，关窗时照它写注册表会把用户真实的自启项删掉。
        // 先不写，等换回盘上那份再按最后的结果写一次（ApplyRecoveredSettings）。
        var autoStartWriter = SettingsWindow.AutoStartWriter;
        if (_settings.IsDiskProtected)
        {
            _autoStartDeferred = true;
            SettingsWindow.AutoStartWriter = _ => { };
        }

        // 窗口每改一处就把所有控件的值写回配置，所以开着的时候不许换成盘上那份。
        _settings.HoldRecovery = true;
        _settingsWindow = window;
        try
        {
            window.ShowDialog();
        }
        finally
        {
            _settingsWindow = null;
            _lastSettingsPage = window.CurrentPage;
            _settings.HoldRecovery = false;
            SettingsWindow.AutoStartWriter = autoStartWriter;
        }

        SaveUserChange();

        // 设置里改了快捷键，关窗时再落一次 —— 窗口内每次改动也会即时重注册，
        // 这一下是兜底（比如用户改完直接点了 X）。
        SetupHotkeys();

        // 设置页里也能切总开关，托盘的勾要跟着走，否则两处显示会对不上。
        if (_enabledItem is not null && _enabledItem.Checked != _settings.Enabled)
        {
            SetEnabled(_settings.Enabled, "设置");
        }

        ApplyDisplayMode();

        if (!_settings.Enabled)
        {
            _overlay?.HideOverlay();
            _bar?.SetVisible(false, _settings);
        }
    }

    // ==================== 显示形态 ====================

    private void SwitchDisplayMode(DisplayMode mode, string source)
    {
        if (_settings.DisplayMode == mode)
        {
            // 已经在歌词条模式、歌词条却被「×」收着：点「独立歌词条」就是想看到它。
            if (mode == DisplayMode.Bar) RevealBar(source);
            return;
        }

        _settings.DisplayMode = mode;
        SaveUserChange();

        // 「拿回 Apple Music」与托盘那两项的勾选 / 可用状态都在 ApplyDisplayMode 里统一做。
        // 原本这里各做一遍，于是从设置界面切模式（它直接回调 ApplyDisplayMode）那条路上
        // 一样都不做 —— 同一件事分两处写，就必然有一处漏。
        _modeSource = source;
        try
        {
            ApplyDisplayMode();
        }
        finally
        {
            _modeSource = null;
        }

        _settingsWindow?.SyncFromSettings();
    }

    /// <summary>
    /// 按当前模式创建或销毁歌词条窗口。
    ///
    /// 这件事**必须**由 App 来做：控制器持有的是同一个 AppSettings 实例、每帧重读，
    /// 所以样式类的改动天然即时生效，但"换一个窗口"靠重读做不到。
    /// 设置界面同样不自己 new 窗口，而是回调到这里（与 ReapplyHotkeys 一个路子）。
    /// </summary>
    private void ApplyDisplayMode()
    {
        var wantBar = _settings.DisplayMode == DisplayMode.Bar;

        // 显示形态变了记一行。从托盘 / 热键切的由 SwitchDisplayMode 填来源；设置界面直接改配置再回调这里。
        if (_appliedMode is { } previous && previous != _settings.DisplayMode)
        {
            Log.Write($"[操作] 显示形态 → {(wantBar ? "独立歌词条" : "贴在歌词下方")}（来源：{_modeSource ?? "设置"}）");
        }

        _appliedMode = _settings.DisplayMode;

        // 「×」只收起这一次运行里的**歌词条**：离开歌词条模式就作废，之后再切回来时用户要的就是看到它。
        // 排在托管器 Sync 之前：收着的时候托管器什么都不接管。
        if (!wantBar && _barSession?.Hidden == true) _barSession.Show("切到叠加层");

        // 排在最前：切到叠加层（或关掉托管）时，托管藏起来的窗口要还成**最小化**，
        // 而下面那段通用的还原只会把它挪回屏幕上。先让托管器还，通用那段就成了空操作。
        _custodian?.Sync();

        if (_overlayModeItem is not null) _overlayModeItem.Checked = !wantBar;
        if (_barModeItem is not null) _barModeItem.Checked = wantBar;
        if (_lockBarItem is not null) _lockBarItem.Enabled = wantBar;
        if (_resetBarItem is not null) _resetBarItem.Enabled = wantBar;
        SyncBarSessionUi();

        // 这两项只有歌词条模式下才有意义，叠加层模式要一并灰掉 ——
        // 「藏起来」原本只在 SwitchDisplayMode 里跟着改，从设置界面切到歌词条时
        // 它就一直是灰的，用户在托盘里点不动。
        if (_hideAppleMusicItem is not null) _hideAppleMusicItem.Enabled = wantBar;

        // 设置界面里的「锁定歌词条」是直接写 _settings.BarLocked 的（走 ApplyToSettings），
        // 绕过了 ApplyBarLock，所以关窗回来必须把托盘那一项拉回来对齐。不对齐的话：
        // 设置里锁上 → 托盘仍显示未勾选 → 用户点托盘 → Checked 变 true →
        // ApplyBarLock(true) → 本来就是锁着的，屏幕上毫无变化，要点第二次才解得开。
        if (_lockBarItem is not null && _lockBarItem.Checked != _settings.BarLocked)
        {
            Log.Write($"[操作] 锁定歌词条 → {(_settings.BarLocked ? "锁上" : "解开")}（来源：设置）");
        }

        SyncTrayCheck(_lockBarItem, _settings.BarLocked);

        if (!wantBar)
        {
            // 叠加层是**画在 Apple Music 的歌词上**的，宿主停在屏幕外就等于译文也在屏幕外，
            // 用户只会看到"译文没了"。所以离开歌词条模式必须先把窗口拿回来 ——
            // 这里做，从设置界面切模式那条路才一样有效。
            if (_settings.AppleMusicHidden)
            {
                _parker?.Restore();
                SyncTrayCheck(_hideAppleMusicItem, _settings.AppleMusicHidden);
            }

            _controller?.AttachBar(null);
            DestroyBar();
            return;
        }

        // 换成歌词条：叠加层要立刻收掉，否则两处会同时显示同一句。
        _overlay?.HideOverlay();

        // 亚克力是 DWM 合成的，要求窗口不能开 AllowsTransparency，
        // 而那个属性在句柄创建之后就改不了 —— 所以它和另外两档是两套窗口壳。
        // 换到或换离亚克力，只能把窗口整个重建，几何沿用。
        if (_bar is not null && NeedsNewShell(_bar.Backdrop, _settings.BarBackdrop))
        {
            _controller?.AttachBar(null);
            DestroyBar();
        }

        if (_bar is null)
        {
            _bar = new LyricBarWindow(_settings.BarBackdrop);
            _bar.LockToggled += () => ToggleBarLock("歌词条按钮");
            // 走托盘那一项而不是直接调 ApplyAppleMusicHidden：勾选状态、
            // 藏不成时的回滚、气泡提示全在它的处理器里。上面那颗锁也是这个写法。
            _bar.HideAppleMusicToggled += () =>
            {
                if (_hideAppleMusicItem is not null)
                    _hideAppleMusicItem.Checked = !_hideAppleMusicItem.Checked;
                else
                    ApplyAppleMusicHidden(!_settings.AppleMusicHidden);
            };
            _bar.SettingsRequested += () => OpenSettings(SettingsPage.Bar);
            // 「×」只在本次运行里收起歌词条，**不碰总开关**。原来它走托盘那一项「显示译文」：
            // 落盘、重启之后也不出来、托管藏着的 Apple Music 被还成最小化、结构学习跟着停，提示却写着「隐藏歌词条」。
            // 见 BarSession。
            _bar.CloseRequested += () => HideBarForSession("歌词条×");
            _bar.GeometryChanged += SaveBarGeometry;

            // 传输控制走控制器（它持有 SMTC 会话），窗口自己不碰播放器。
            _bar.PreviousRequested += () => _controller?.MediaPrevious();
            _bar.PlayPauseRequested += () => _controller?.MediaPlayPause();
            _bar.NextRequested += () => _controller?.MediaNext();
            _bar.FavoriteRequested += () => _controller?.ToggleFavorite();
            _bar.HoverStarted += () => _controller?.FavoriteHover();

            _bar.RestoreGeometry(_settings);
            _bar.Show();
        }

        _bar.ApplyLock(_settings.BarLocked);

        // 换背景要重建窗口（亚克力那档的壳不一样），新窗口不知道 AM 此刻藏没藏 ——
        // 不对齐的话那颗眼睛会显示"没藏"，而窗口正停在屏幕外。
        _bar.ApplyAppleMusicHidden(_settings.AppleMusicHidden);

        _controller?.AttachBar(_bar);

        ShowArchiveNoticeOnce();
        ShowSpectrumNoticeOnce();
    }

    /// <summary>
    /// 这两档背景是不是要换一套窗口壳。
    /// 「封面渐变 ↔ 纯色」可以就地换色；只要有一边是亚克力，就得重建。
    /// </summary>
    private static bool NeedsNewShell(BarBackdrop current, BarBackdrop wanted) =>
        (current == BarBackdrop.Acrylic) != (wanted == BarBackdrop.Acrylic);

    /// <summary>
    /// 一次性提示：频谱柱子会读 Apple Music 正在放的声音。
    ///
    /// 和 DeepSeek 那条、歌词归档那条一个道理 —— 用户有权在第一次就知道这件事，
    /// 而不是从代码或某个设置项的小字里读出来。而且这一条还多一层：
    /// 按进程捕获读不到时（老系统、找不到 Apple Music 出声的进程）退回**整个系统**的混音，不只是 Apple Music。
    /// </summary>
    private void ShowSpectrumNoticeOnce()
    {
        if (!_settings.BarSpectrum) return;
        if (_settings.SpectrumNoticeAcknowledged) return;

        _settings.SpectrumNoticeAcknowledged = true;
        _settings.Save();

        ShowBalloon(
            "歌词条底部的频谱柱子会读取 Apple Music 正在放的声音来计算高度（不录音、不存盘、不上传）。"
            + "Windows 11 上只听 Apple Music 自己；读不到时退回整个系统的声音，那时别的程序出声柱子也会跳。可在设置的「歌词条」页关掉。",
            Forms.ToolTipIcon.Info);
    }

    /// <summary>
    /// 一次性提示：「边听边记住歌曲结构」会在放歌时读系统音频（两种显示形态都会）。
    ///
    /// 同频谱那一条一个道理，而且叠加层模式下也在读 —— 打开之后第一次启动时说一遍。
    /// 晚 8 秒再弹：歌词条模式下启动时会连着弹档案、频谱两条，气泡是后一条顶掉前一条的（一条 4 秒）。
    /// </summary>
    private void ScheduleStructureNotice()
    {
        if (!_settings.LearnSongStructure || _settings.StructureNoticeAcknowledged) return;

        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!_settings.LearnSongStructure || _settings.StructureNoticeAcknowledged) return;

            _settings.StructureNoticeAcknowledged = true;
            _settings.Save();
            ShowBalloon(
                "「边听边记住歌曲结构」已开启：放歌时读取 Apple Music 正在放的声音（读不到时退回整个系统的声音），"
                + "只记下每首约 30 KB 的和声轮廓（12 个音级的强弱与整体音量，不录音、不上传），用来认出换了词的副歌。"
                + "叠加层与歌词条两种形态下都会读。可在设置「歌词条 → 效果」里关掉。",
                Forms.ToolTipIcon.Info);
        };
        timer.Start();
    }

    private void DestroyBar()
    {
        if (_bar is null) return;

        // 这里不存位置：拖过、拉过的当场就存了（GeometryChanged），拖到一半被关掉的由窗口自己在关的时候补存。
        // 原来多存这一次，存盘途中换回盘上那份设置时（见 AppSettings.Save），旧窗口的默认位置会把刚读回来的盖掉。
        _bar.Close();
        _bar = null;
    }

    /// <summary>
    /// 歌词条上的锁、热键：走托盘那一项（勾选、落盘都在它的处理器里），<paramref name="source"/> 写进日志。
    /// </summary>
    private void ToggleBarLock(string source)
    {
        if (_lockBarItem is null)
        {
            ApplyBarLock(!_settings.BarLocked, source);
            return;
        }

        _lockSource = source;
        try
        {
            _lockBarItem.Checked = !_lockBarItem.Checked;
        }
        finally
        {
            _lockSource = null;
        }
    }

    private void ApplyBarLock(bool locked, string source)
    {
        if (_settings.BarLocked == locked && _bar is null) return;

        if (_settings.BarLocked != locked)
        {
            Log.Write($"[操作] 锁定歌词条 → {(locked ? "锁上" : "解开")}（来源：{source}）");
        }

        _settings.BarLocked = locked;
        SaveUserChange();
        _bar?.ApplyLock(locked);

        SyncTrayCheck(_lockBarItem, locked);
        _settingsWindow?.SyncFromSettings();
    }

    /// <summary>
    /// 把托盘某一项的勾选状态对齐到给定值，期间压住它的 CheckedChanged。
    ///
    /// 「同步显示」与「执行动作」必须分开：那两项的 CheckedChanged 挂的都是真动作
    /// （锁窗、挪 Apple Music），照直赋值就会在只想对齐状态时把动作也做一遍。
    /// </summary>
    private void SyncTrayCheck(Forms.ToolStripMenuItem? item, bool value)
    {
        if (item is null || item.Checked == value) return;

        var previous = _syncingTrayChecks;
        _syncingTrayChecks = true;
        try
        {
            item.Checked = value;
        }
        finally
        {
            _syncingTrayChecks = previous;
        }
    }

    private void SaveBarGeometry()
    {
        if (_bar is null) return;

        _bar.SaveGeometry(_settings);
        _settings.Save();
    }

    /// <summary>
    /// 一次性提示：离线歌词会把歌词原文存到本机。
    ///
    /// 和 DeepSeek 那条提示同一个道理 —— 用户有权在第一次就知道这件事，
    /// 而不是从代码或某个设置项的小字里读出来。看过一次就不再打扰。
    /// </summary>
    private void ShowArchiveNoticeOnce()
    {
        if (!_settings.BarOfflineLyrics) return;
        if (_settings.LyricArchiveNoticeAcknowledged) return;

        _settings.LyricArchiveNoticeAcknowledged = true;
        _settings.Save();

        ShowBalloon(
            "歌词条会把你听过的歌词原文存在本机，用于 Apple Music 歌词页关闭时继续显示。"
            + "可在设置的「歌词条」页关闭，在「诊断与数据 → 存储」里清空。",
            Forms.ToolTipIcon.Info);
    }

    private void OnStatusChanged(string status)
    {
        if (_tray is null) return;
        // 托盘提示文本上限 63 字符，超了会直接抛异常。
        var text = $"LyricGloss — {status}";
        _tray.Text = text.Length > 62 ? text[..62] : text;
    }

    /// <summary>同一种坏消息的气泡隔多久才再弹：后端挂着时每换一首都会失败一次，不限频就是每首歌弹一个。</summary>
    private const long BalloonGapMs = 10 * 60 * 1000;

    /// <summary>
    /// 初值取「一个间隔之前」而不是 long.MinValue：后者让 now − last 溢出成负数，第一次就被当成「刚弹过」。
    /// </summary>
    private long _lastTranslationFailureBalloon = -BalloonGapMs;

    private void OnTranslationFailed(string reason)
    {
        var hint = _settings.Engine == TranslationEngine.Ollama ? string.Empty : "可在设置 → 翻译里换个模型、换一家，或换回本机 Ollama。";
        ShowBalloonRarely(ref _lastTranslationFailureBalloon,
            $"这首没拿到译文：{reason}。先只显示原文，点「重译当前曲」或下次播放会再试。{hint}");
    }

    private void ShowBalloonRarely(ref long last, string message)
    {
        var now = Environment.TickCount64;
        if (now - last < BalloonGapMs) return;

        last = now;
        ShowBalloon(message, Forms.ToolTipIcon.Warning);
    }

    private void ShowBalloon(string message, Forms.ToolTipIcon icon)
    {
        _tray?.ShowBalloonTip(4000, "LyricGloss", message, icon);
    }

    /// <summary>托管器藏起 / 还回了 Apple Music：托盘那一项和歌词条上那只眼睛跟着翻。</summary>
    private void OnCustodyHiddenChanged()
    {
        SyncTrayCheck(_hideAppleMusicItem, _settings.AppleMusicHidden);
        _bar?.ApplyAppleMusicHidden(_settings.AppleMusicHidden);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 第二个实例：它没开日志会话、没建托盘，什么都不用收拾。往下走的话日志会写进正在运行的那个实例的文件，
        // 而且它并不持有互斥量，ReleaseMutex 会抛。
        if (!_isPrimaryInstance)
        {
            _instanceMutex?.Dispose();
            base.OnExit(e);
            return;
        }

        _exiting = true;
        _settingsRetry?.Stop();
        Log.Write($"[操作] 退出（来源：{_exitSource ?? "系统"}）");

        // 每一步各自兜住：出错退出时某一步很可能还会再抛，不能因为它后面的就都不做了。

        // 先让托管器还窗口：它还成最小化（用户最后一次对它的操作就是最小化），
        // 而且要先摘掉它的钩子 —— 不然那一下最小化又会被自己拦下来。
        Guarded.Run("停掉托管", () => _custodian?.Dispose());

        // 退出前把 Apple Music 拿回来。留下一个找不回来的窗口是这一整套里
        // 最不能接受的失败 —— 用户甚至不会想到是这个程序干的。
        // Apple Music 已经关了的话记成待还原：它下次启动若落在屏幕外，本程序认到它时拉回来。
        Guarded.Run("拿回 Apple Music", () =>
        {
            if (_settings.AppleMusicHidden) _parker?.Restore();
        });

        Guarded.Run("关掉歌词条", DestroyBar);

        // 上一次存盘时文件恰好被占着的话，那次改动（比如刚拖完的位置）还只在内存里。
        Guarded.Run("补存设置", () =>
        {
            if (_settings.HasUnsaved) _settings.Save();
        });
        Guarded.Run("停掉采集", () => _controller?.Dispose());
        Guarded.Run("撤掉托盘图标", () =>
        {
            if (_tray is null) return;
            _tray.Visible = false;
            _tray.Dispose();
        });

        Guarded.Run("放开单实例锁", () =>
        {
            _instanceMutex?.ReleaseMutex();
            _instanceMutex?.Dispose();
        });

        _cleanedUp.Set();

        // 放在最后：这时什么都收拾完了，用户看着这句话的时候就可以重新打开程序。
        if (_exitedByError && !_sessionEnding)
        {
            Guarded.Run("说明为什么退出", () => MessageBox.Show(
                "LyricGloss 出了没法继续的错误，已经自己退出了。可以重新打开试试。\n\n"
                + $"还是这样的话，日志在：\n{Log.Path}",
                "LyricGloss", MessageBoxButton.OK, MessageBoxImage.Error));
        }

        base.OnExit(e);
    }
}
