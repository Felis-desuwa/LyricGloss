namespace LyricGloss.Core.Interop;

/// <summary>
/// 采集线程认得的 Apple Music 窗口：进程号、此刻的宿主、已知的宿主窗口。一份不可变快照，
/// 由 <see cref="HostArbiter"/> 在采集线程上换整份，WinEvent 回调（UI 线程）读。
/// </summary>
/// <param name="ProcessId">Apple Music 的进程号；0 表示此刻没找到它（没开、刚关、还没巡检到）。</param>
/// <param name="ActiveHost">此刻持有显示权的宿主窗口；0 表示没有宿主。</param>
/// <param name="Hosts">已知的宿主窗口（含现任）。窗口销毁之后查不到属于哪个进程，只能按句柄认。</param>
public sealed record AppleMusicWindowSet(uint ProcessId, nint ActiveHost, IReadOnlyList<nint> Hosts)
{
    public static readonly AppleMusicWindowSet Empty = new(0, 0, []);

    public bool IsKnownHost(nint hwnd)
    {
        if (hwnd == 0) return false;
        if (hwnd == ActiveHost) return true;
        foreach (var h in Hosts)
        {
            if (h == hwnd) return true;
        }

        return false;
    }
}

/// <summary>一个 WinEvent 该怎么处理。</summary>
public enum WindowEventAction
{
    /// <summary>与 Apple Music 无关，丢掉：不唤醒采集线程。</summary>
    Ignore,

    /// <summary>Apple Music 的窗口显隐 / 销毁 / 最小化 / 到前台：宿主集合可能变了，登记一次重新枚举。</summary>
    HostSetChanged,

    /// <summary>现任宿主窗口挪了：叠加层位置跟上（平移快路径）。</summary>
    Geometry,
}

/// <summary>
/// WinEvent 钩子回调里的那道筛子。钩子是全系统的（Apple Music 可能还没启动、之后才出现，
/// 按进程挂钩子就得跟着它重启重挂），所以按进程过滤只能放在回调里做。
///
/// **原来回调只看 <c>idObject</c>，不看窗口属于谁。** 桌面上任何程序的窗口挪一下、开关一下、换一次前台，
/// 都会唤醒采集线程多跑一拍：显隐 / 前台那几种还把重新枚举的 250ms 闸清掉（<c>_lastDiscovery = MinValue</c>），
/// 每一次都去问 Apple Music 的 UIA 提供者；挪窗口那种在有宿主时还会退回一次真正的 UIA + PrintWindow 采集。
/// 实测（2026-10，按 <c>[采集]</c> 日志还原拍数）：Apple Music 关着的 9.57 小时平均 1.78 拍/秒（空闲档该是 1），
/// 最密一段 372 拍 / 10.7 秒；开着、没有宿主的时段平均 3.15 拍/秒，最密一段 2393 拍 / 10.2 秒（约 235 拍/秒）。
///
/// 这里**只读内核状态**：<c>GetWindowThreadProcessId</c> 不给窗口发消息，Apple Music 卡死时照样立刻返回。
/// 绝不能在这里调 UIA（这是 UI 线程上的钩子回调，见 docs/DEVELOPMENT.md 「每一次跨进程调用都要先问」）。
/// </summary>
public static class WindowEventFilter
{
    /// <param name="ownerOf">窗口属于哪个进程（<c>GetWindowThreadProcessId</c>）。只在需要时调；Apple Music 不在时一次都不调。</param>
    public static WindowEventAction Classify(
        uint eventType, int idObject, nint hwnd, AppleMusicWindowSet appleMusic, Func<nint, uint> ownerOf)
    {
        // 只关心窗口本身的事件；控件级的位置变化量极大，处理它们会把 CPU 吃满。
        if (idObject != Win32.OBJID_WINDOW || hwnd == 0) return WindowEventAction.Ignore;

        switch (eventType)
        {
            case Win32.EVENT_OBJECT_LOCATIONCHANGE:
                // 只有现任宿主挪了才有意义：平移快路径只认它（TryTranslate 要求同一个宿主）。
                // 别的 Apple Music 窗口挪了不改变「谁合格」，没有宿主时挪什么都没用。
                return hwnd == appleMusic.ActiveHost ? WindowEventAction.Geometry : WindowEventAction.Ignore;

            case Win32.EVENT_SYSTEM_MINIMIZESTART:
            case Win32.EVENT_SYSTEM_MINIMIZEEND:
            case Win32.EVENT_OBJECT_DESTROY:
            case Win32.EVENT_OBJECT_SHOW:
            case Win32.EVENT_OBJECT_HIDE:
            case Win32.EVENT_SYSTEM_FOREGROUND:
                return IsAppleMusicWindow(hwnd, appleMusic, ownerOf)
                    ? WindowEventAction.HostSetChanged
                    : WindowEventAction.Ignore;

            default:
                return WindowEventAction.Ignore;
        }
    }

    private static bool IsAppleMusicWindow(nint hwnd, AppleMusicWindowSet appleMusic, Func<nint, uint> ownerOf)
    {
        // 已知的宿主窗口按句柄认：DESTROY 到的时候窗口多半已经没了，查不到进程号。
        if (appleMusic.IsKnownHost(hwnd)) return true;

        // Apple Music 不在（或还没巡检到）：一律丢掉。它启动之后靠空闲档每秒一次的巡检发现，最多晚一秒。
        if (appleMusic.ProcessId == 0) return false;

        return ownerOf(hwnd) == appleMusic.ProcessId;
    }
}
