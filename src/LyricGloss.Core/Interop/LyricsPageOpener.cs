using System.Windows.Automation;

namespace LyricGloss.Core.Interop;

/// <summary>
/// 替用户点开 Apple Music 的歌词页（「后台托管」用）。
///
/// 实测 2026-09-18（<c>UiaProbe --custody</c>，Apple Music 1.6.x）：顶栏传输控制条里的
/// <c>LyricsToggleButton</c> 是一个 <c>ToggleButton</c>，支持 <c>TogglePattern</c>、读得出开/关。
/// 切换调用 114ms 返回，面板 33ms 内出现/消失，全程 <c>IsHungAppWindow</c> 为假。
///
/// **只沿固定路径走，不搜。** 探测时为了找它做过一次 500 节点的有界广度搜索（204ms，没卡），
/// 但运行时不需要：按钮离窗口只有五层，沿路径一次十几个节点。找不到就报找不到 ——
/// 跟歌词面板一样，Apple Music 改了界面结构时的解法是重新量路径，不是退回整窗遍历。
/// </summary>
public static class LyricsPageOpener
{
    /// <summary>
    /// 窗口 → 歌词按钮。前三层与歌词面板的路径相同，第四层是顶栏那条传输控制带。
    /// </summary>
    public static readonly IReadOnlyList<PanelPathStep> ButtonPath =
    [
        new(ControlType.Pane.Id, "Microsoft.UI.Content.DesktopChildSiteBridge", ""),
        new(ControlType.Pane.Id, "InputSiteWindowClass", ""),
        new(ControlType.Custom.Id, "", "NavView"),
        new(ControlType.Group.Id, "LandmarkTarget", "TransportBar"),
        new(ControlType.Button.Id, "ToggleButton", "LyricsToggleButton"),
    ];

    public enum Outcome
    {
        /// <summary>本来就开着，什么都没做。</summary>
        AlreadyOpen,

        /// <summary>替用户点开了。</summary>
        Opened,

        /// <summary>沿路径找不到那个按钮（Apple Music 改了界面，或者窗口正在重建）。</summary>
        NotFound,

        /// <summary>找到了但点不动（不是开关按钮、元素失效、调用出错）。</summary>
        Failed,
    }

    /// <summary>
    /// 歌词页关着就点开。**跨进程调用，只能在采集线程上调**，调之前调用方要先问过
    /// <c>IsHungAppWindow</c> —— 对一个卡死的窗口发 UIA 调用只会跟着一起等。
    /// </summary>
    public static Outcome EnsureOpen(AutomationElement window, out int visited)
    {
        var button = PanelLocator.FollowExact(window, ButtonPath, out visited);
        if (button is null) return Outcome.NotFound;

        try
        {
            if (!button.TryGetCurrentPattern(TogglePattern.Pattern, out var pattern)) return Outcome.Failed;

            var toggle = (TogglePattern)pattern;
            if (toggle.Current.ToggleState == ToggleState.On) return Outcome.AlreadyOpen;

            toggle.Toggle();
            return Outcome.Opened;
        }
        catch (Exception ex) when (UiaLyricsReader.IsTransientUiaFailure(ex) || ex is InvalidOperationException)
        {
            return Outcome.Failed;
        }
    }
}

/// <summary>
/// 什么时候该替用户点开歌词页。纯逻辑，采集线程每拍问一次。
///
/// 只在「托管中」（Apple Music 被我们藏到屏幕外、用户看不见它）才动手 —— 用户看得见的窗口，
/// 歌词页开不开是用户自己的事。而且要等：
///
/// <list type="bullet">
///   <item>刚接管时先等 <see cref="SettleMs"/>。最小化会让 Apple Music **自己把歌词页关掉**
///         （实测：拦下最小化还原之后，开关从「开」变成「关」），太早去点可能点在它关之前，
///         白点一次；</item>
///   <item>有实时歌词了就什么都不做，并把尝试次数清零；</item>
///   <item>点过之后隔 <see cref="RetryMs"/> 再看；连续 <see cref="MaxAttempts"/> 次都没出来就停手，
///         等下一次接管再说 —— 点不开的原因（界面改了、窗口太窄换了布局）不会自己变好，
///         一直点只是一直在动别人的界面。</item>
/// </list>
/// </summary>
public sealed class LyricsPageKeeper
{
    public const long SettleMs = 500;
    public const long RetryMs = 4000;
    public const int MaxAttempts = 3;

    private readonly object _gate = new();
    private bool _active;
    private int _attempts;
    private long _notBefore;
    private long _lastAttemptMs = long.MinValue / 2;

    /// <summary>
    /// 上一次去点歌词按钮是什么时候（<c>Environment.TickCount64</c>）。
    ///
    /// 托管器要用：实测 2026-09-18，用 UIA 切歌词开关的那 50ms 里 Apple Music 会冒出一次
    /// <c>EVENT_SYSTEM_FOREGROUND</c>（之后前台并没有留在它身上）。托管器把它当成「用户点了任务栏」，
    /// 刚藏好的窗口就被挪回了屏幕上。那一下要认出来是我们自己引起的。
    /// </summary>
    public long LastAttemptMs
    {
        get
        {
            lock (_gate) return _lastAttemptMs;
        }
    }

    public bool IsActive
    {
        get
        {
            lock (_gate) return _active;
        }
    }

    /// <summary>接管了（藏到屏幕外了）。从头计数。</summary>
    public void Activate(long nowMs)
    {
        lock (_gate)
        {
            _active = true;
            _attempts = 0;
            _notBefore = nowMs + SettleMs;
        }
    }

    /// <summary>
    /// 替用户点开了歌词页（在采集线程上触发）。参数：点之前的前台窗口、Apple Music 主窗口。
    ///
    /// 托管器要用它把焦点还回去：UIA 的 Toggle 会顺带授予 Apple Music「把自己切到前台」的权限，
    /// 实测它点完 2ms 内就拿走了前台。还焦点要借 <c>AttachThreadInput</c>，那要求本线程有消息队列 ——
    /// 采集线程没有（实测在这里直接还，<c>SetForegroundWindow</c> 返回 false），只能交给 UI 线程。
    /// </summary>
    public event Action<nint, nint>? Opened;

    public void RaiseOpened(nint foregroundBefore, nint appleMusic) => Opened?.Invoke(foregroundBefore, appleMusic);

    /// <summary>还给用户了。</summary>
    public void Deactivate()
    {
        lock (_gate) _active = false;
    }

    /// <summary>这一拍要不要去点。返回 true 时已经记下了这一次尝试。</summary>
    public bool TryBegin(bool hasLiveHost, long nowMs)
    {
        lock (_gate)
        {
            if (!_active) return false;

            if (hasLiveHost)
            {
                _attempts = 0;
                return false;
            }

            if (_attempts >= MaxAttempts || nowMs < _notBefore) return false;

            _attempts++;
            _notBefore = nowMs + RetryMs;
            _lastAttemptMs = nowMs;
            return true;
        }
    }
}
