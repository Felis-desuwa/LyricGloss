using LyricGloss.Core.Interop;

namespace LyricGloss.Overlay;

/// <summary>
/// 监听 Apple Music 窗口的移动、最小化、显隐与前台切换。
///
/// 这是译文"跟着窗口走"的驱动力：窗口一动就立刻重新定位叠加层，而不是等下一个轮询周期，
/// 否则拖动窗口时译文会明显拖尾。注意"重新定位"不等于"重新采集" ——
/// 见下面 EVENT_OBJECT_LOCATIONCHANGE 那一支。
///
/// 同时它也是宿主仲裁的输入：最小化、销毁、新窗口出现都可能改变
/// "谁该显示译文"，需要尽快重新枚举而不是等 2 秒的巡检间隔。
///
/// **钩子是全系统的，回调里按进程筛**（<see cref="WindowEventFilter"/>）：原来只看 idObject，
/// 桌面上任何程序的窗口动一下都唤醒采集线程多跑一拍 —— Apple Music 关着时平均 1.78 拍/秒（该是 1），
/// 开着、没有宿主时最密约 235 拍/秒。
/// </summary>
public sealed class WindowEventTracker : IDisposable
{
    private readonly Action _onHostSetChanged;
    private readonly Action _onGeometryChanged;
    private readonly Func<AppleMusicWindowSet> _appleMusic;
    private readonly Func<nint, uint> _ownerOf;

    // 必须持有委托的强引用：系统回调直接指向这个 thunk，被 GC 回收就会崩。
    private readonly Win32.WinEventProc _proc;

    /// <summary>
    /// 挂哪几段事件，一段一个钩子。每一段里的每一个事件都必须是 <see cref="WindowEventFilter"/> 用得上的
    /// （<c>WindowEventFilterTests.钩子只挂要用的事件</c> 逐个查）。
    ///
    /// <list type="bullet">
    ///   <item>LOCATIONCHANGE：现任宿主挪了，叠加层跟上。</item>
    ///   <item>FOREGROUND、MINIMIZESTART..MINIMIZEEND 各一个：照托管器（AppleMusicCustodian）的写法拆开 ——
    ///     原来一个钩子挂 FOREGROUND..MINIMIZEEND 那一整段（0x0003–0x0017），里面有菜单、拖动、对话框、切换任务等十几种事件，
    ///     全系统的都投递到 UI 线程上来再丢掉。</item>
    ///   <item>DESTROY..HIDE：窗口销毁 / 显示 / 隐藏在 0x8001–0x8003 段，不在上面几个范围里 ——
    ///     少了这一个钩子，切到迷你播放器时没有任何事件到达，只能干等 2 秒一次的定时重新枚举，
    ///     表现就是"切过去要等好几秒才出译文"。</item>
    /// </list>
    /// </summary>
    internal static readonly (uint Min, uint Max)[] HookRanges =
    [
        (Win32.EVENT_OBJECT_LOCATIONCHANGE, Win32.EVENT_OBJECT_LOCATIONCHANGE),
        (Win32.EVENT_SYSTEM_FOREGROUND, Win32.EVENT_SYSTEM_FOREGROUND),
        (Win32.EVENT_SYSTEM_MINIMIZESTART, Win32.EVENT_SYSTEM_MINIMIZEEND),
        (Win32.EVENT_OBJECT_DESTROY, Win32.EVENT_OBJECT_HIDE),
    ];

    private readonly List<nint> _hooks = [];
    private bool _disposed;

    /// <param name="appleMusic">采集线程此刻认得的 Apple Music 窗口（<see cref="HostArbiter.Windows"/>）。</param>
    /// <param name="ownerOf">窗口属于哪个进程。测试换成假的；默认 <c>GetWindowThreadProcessId</c>（只读内核，不发消息）。</param>
    public WindowEventTracker(
        Action onHostSetChanged, Action onGeometryChanged, Func<AppleMusicWindowSet> appleMusic,
        Func<nint, uint>? ownerOf = null)
    {
        _onHostSetChanged = onHostSetChanged;
        _onGeometryChanged = onGeometryChanged;
        _appleMusic = appleMusic;
        _ownerOf = ownerOf ?? OwnerProcessOf;
        _proc = OnWinEvent;
    }

    public void Start()
    {
        if (_hooks.Count != 0 || _disposed) return;

        // 不按进程挂钩子：Apple Music 可能尚未启动、之后才出现，也可能关掉重开换了进程号 ——
        // 按进程挂就得跟着它在 UI 线程上重挂。进程在回调里筛（WindowEventFilter），只读内核、不发消息。
        foreach (var (min, max) in HookRanges)
        {
            var hook = Win32.SetWinEventHook(
                min, max, 0, _proc, 0, 0, Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS);
            if (hook != 0) _hooks.Add(hook);
        }
    }

    private void OnWinEvent(
        nint hook, uint eventType, nint hwnd, int idObject, int idChild,
        uint eventThread, uint eventTime) =>
        Dispatch(eventType, hwnd, idObject);

    /// <summary>
    /// 钩子回调的全部逻辑（测试直接调它，不挂真钩子）。**这里绝不调 UIA**：这是 UI 线程上的钩子回调，
    /// 能做的只有矩形 / 进程号这类只读内核的查询与置标志位。
    /// </summary>
    internal void Dispatch(uint eventType, nint hwnd, int idObject)
    {
        if (_disposed) return;

        switch (WindowEventFilter.Classify(eventType, idObject, hwnd, _appleMusic(), _ownerOf))
        {
            case WindowEventAction.HostSetChanged:
                // 可能改变"谁合格"（显隐、销毁、最小化），或者冷启动 / 移交时挑谁当继任者（前台）：登记一次重新枚举。
                _onHostSetChanged();
                break;

            case WindowEventAction.Geometry:
                // 现任宿主移动/缩放：位置要立刻跟上。
                //
                // 这条**不能**触发急速采集。拖动时它会持续不断地到达，
                // 进急速档就是按 50ms 对 Apple Music 做全量 UIA 遍历 + PrintWindow，
                // 而 PrintWindow 是在它自己的 UI 线程上渲染的 —— 实测把迷你播放器拖出短暂假死。
                _onGeometryChanged();
                break;
        }
    }

    private static uint OwnerProcessOf(nint hwnd)
    {
        Win32.GetWindowThreadProcessId(hwnd, out var pid);
        return pid;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var hook in _hooks) Win32.UnhookWinEvent(hook);
        _hooks.Clear();
    }
}
