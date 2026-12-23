using System.Diagnostics;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using Forms = System.Windows.Forms;

namespace LyricGloss;

/// <summary>
/// 「藏起 Apple Music」「后台托管」对桌面做的全部动作：认窗口、读位置、挪窗口。
///
/// 抽成接口是为了测。这一套最不能接受的失败是**留下一个找不回来的窗口**，而触发它的几条路径
/// （Apple Music 没在运行时还原、最小化着时藏、迷你播放器开着时藏）真机上不好凑、凑出来也是在动用户的窗口；
/// 测试里换成一个按 Win32 规矩模拟的假桌面，逐条钉住。
///
/// 规矩（实现与假桌面都照这个来）：
/// <list type="bullet">
///   <item>认窗口一律**按标题**（<see cref="LyricSelectors.MainWindowTitles"/>，用不给对方发消息的
///         <c>InternalGetWindowText</c>），不用 <c>Process.MainWindowHandle</c> —— 迷你播放器模式下它返回的是迷你播放器，
///         手动「藏起来」原来就因此可能藏的是迷你播放器、还原挪的却是主窗口。</item>
///   <item>挪窗口一律 <c>SWP_ASYNCWINDOWPOS</c>（只投递、不等回复），见 <see cref="AppleMusicParker"/> 的类注释。</item>
///   <item><see cref="SetNormalPositionMinimized"/> 是**同步**的（<c>SetWindowPlacement</c> 会给对方发消息），
///         调之前必须先问过 <see cref="IsHung"/>。</item>
///   <item>对最小化着的窗口 <c>SetWindowPos</c> 挪的是它的图标、不是它还原之后的位置 —— 要改后者只能
///         <see cref="SetNormalPositionMinimized"/>。</item>
/// </list>
/// </summary>
internal interface IAppleMusicDesktop
{
    /// <summary>按标题认出的 Apple Music 主窗口。没在运行 / 没有主窗口返回 0。</summary>
    nint FindMainWindow();

    /// <summary>这个窗口是不是 Apple Music 的主窗口（标题 + 进程名都对）。</summary>
    bool IsMainWindow(nint hwnd);

    /// <summary>迷你播放器开着（可见、没最小化）。</summary>
    bool MiniPlayerShowing();

    /// <summary><c>IsHungAppWindow</c>：只读内核状态，不发消息。</summary>
    bool IsHung(nint hwnd);

    bool IsIconic(nint hwnd);

    /// <summary><c>GetWindowRect</c>，屏幕坐标。最小化着时是 -32000 附近的图标框。</summary>
    bool TryGetWindowRect(nint hwnd, out ParkedRect rect);

    /// <summary><c>GetWindowPlacement</c> 的常规位置（还原之后在哪），工作区坐标。</summary>
    bool TryGetNormalPosition(nint hwnd, out ParkedRect rect);

    /// <summary>
    /// 改「还原之后在哪」、窗口保持最小化（<c>SetWindowPlacement</c> + <c>SW_SHOWMINNOACTIVE</c>）。
    /// **同步**，先问 <see cref="IsHung"/>。
    /// </summary>
    bool SetNormalPositionMinimized(nint hwnd, ParkedRect normal);

    /// <summary><c>ShowWindowAsync(SW_SHOWNOACTIVATE)</c>：从最小化还原，不抢前台。</summary>
    void ShowNoActivateAsync(nint hwnd);

    /// <summary><c>ShowWindowAsync(SW_SHOWMINNOACTIVE)</c>：最小化，不抢前台。</summary>
    void MinimizeNoActivateAsync(nint hwnd);

    /// <summary>
    /// <c>SetWindowPos</c>，带 <c>SWP_ASYNCWINDOWPOS | SWP_NOZORDER | SWP_NOACTIVATE</c>。
    /// <paramref name="resize"/> 为 false 时带 <c>SWP_NOSIZE</c>、宽高不看。返回 true 只说明投递成功。
    /// </summary>
    bool MoveAsync(nint hwnd, ParkedRect rect, bool resize);

    nint ForegroundWindow();

    /// <summary>虚拟桌面左边界（<c>SM_XVIRTUALSCREEN</c>）。</summary>
    int VirtualLeft { get; }

    /// <summary>各屏幕的工作区。远程会话断开这类情况下可能是空的。</summary>
    IReadOnlyList<ParkedRect> WorkAreas();

    ParkedRect PrimaryWorkArea();
}

/// <summary>真的桌面。全部只读内核状态或只投递，唯一会同步发消息的是 <see cref="SetNormalPositionMinimized"/>。</summary>
internal sealed class Win32AppleMusicDesktop : IAppleMusicDesktop
{
    private readonly LyricSelectors _selectors;

    public Win32AppleMusicDesktop(LyricSelectors selectors) => _selectors = selectors;

    private IEnumerable<nint> AppleMusicWindows()
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName(_selectors.ProcessName);
        }
        catch (InvalidOperationException)
        {
            yield break;
        }

        foreach (var process in processes)
        {
            uint pid;
            try
            {
                using (process) pid = (uint)process.Id;
            }
            catch (InvalidOperationException)
            {
                // 进程正好退出了。
                continue;
            }

            foreach (var hwnd in Win32.TopLevelWindowsOf(pid)) yield return hwnd;
        }
    }

    public nint FindMainWindow() =>
        AppleMusicWindows().FirstOrDefault(h =>
            _selectors.MainWindowTitles.Contains(Win32.WindowTitle(h), StringComparer.Ordinal));

    public bool IsMainWindow(nint hwnd)
    {
        if (!_selectors.MainWindowTitles.Contains(Win32.WindowTitle(hwnd), StringComparer.Ordinal)) return false;

        Win32.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0) return false;

        try
        {
            using var process = Process.GetProcessById((int)pid);
            return string.Equals(process.ProcessName, _selectors.ProcessName, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    public bool MiniPlayerShowing() =>
        AppleMusicWindows().Any(h =>
            Win32.IsWindowVisible(h) && !Win32.IsIconic(h)
            && _selectors.MiniPlayerTitles.Contains(Win32.WindowTitle(h), StringComparer.Ordinal));

    public bool IsHung(nint hwnd) => Win32.IsHungAppWindow(hwnd);

    public bool IsIconic(nint hwnd) => Win32.IsIconic(hwnd);

    public bool TryGetWindowRect(nint hwnd, out ParkedRect rect)
    {
        if (Win32.GetWindowRect(hwnd, out var r))
        {
            rect = new ParkedRect(r.Left, r.Top, r.Width, r.Height);
            return true;
        }

        rect = ParkedRect.None;
        return false;
    }

    public bool TryGetNormalPosition(nint hwnd, out ParkedRect rect)
    {
        var placement = Win32.WINDOWPLACEMENT.Create();
        if (Win32.GetWindowPlacement(hwnd, ref placement))
        {
            var n = placement.NormalPosition;
            rect = new ParkedRect(n.Left, n.Top, n.Width, n.Height);
            return true;
        }

        rect = ParkedRect.None;
        return false;
    }

    public bool SetNormalPositionMinimized(nint hwnd, ParkedRect normal)
    {
        var placement = Win32.WINDOWPLACEMENT.Create();
        if (!Win32.GetWindowPlacement(hwnd, ref placement)) return false;

        placement.NormalPosition = new Win32.RECT
        {
            Left = normal.Left,
            Top = normal.Top,
            Right = normal.Right,
            Bottom = normal.Bottom,
        };
        placement.ShowCmd = Win32.SW_SHOWMINNOACTIVE;

        return Win32.SetWindowPlacement(hwnd, ref placement);
    }

    public void ShowNoActivateAsync(nint hwnd) => Win32.ShowWindowAsync(hwnd, Win32.SW_SHOWNOACTIVATE);

    public void MinimizeNoActivateAsync(nint hwnd) => Win32.ShowWindowAsync(hwnd, Win32.SW_SHOWMINNOACTIVE);

    public bool MoveAsync(nint hwnd, ParkedRect rect, bool resize)
    {
        var flags = Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_ASYNCWINDOWPOS;
        if (!resize) flags |= Win32.SWP_NOSIZE;

        return Win32.SetWindowPos(
            hwnd, nint.Zero, rect.Left, rect.Top, resize ? rect.Width : 0, resize ? rect.Height : 0, flags);
    }

    public nint ForegroundWindow() => Win32.GetForegroundWindow();

    public int VirtualLeft => Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);

    public IReadOnlyList<ParkedRect> WorkAreas()
    {
        var screens = Forms.Screen.AllScreens;
        var areas = new ParkedRect[screens.Length];
        for (var i = 0; i < screens.Length; i++)
        {
            var area = screens[i].WorkingArea;
            areas[i] = new ParkedRect(area.Left, area.Top, area.Width, area.Height);
        }

        return areas;
    }

    public ParkedRect PrimaryWorkArea()
    {
        var area = Forms.Screen.PrimaryScreen?.WorkingArea ?? new System.Drawing.Rectangle(0, 0, 1280, 800);
        return new ParkedRect(area.Left, area.Top, area.Width, area.Height);
    }
}
