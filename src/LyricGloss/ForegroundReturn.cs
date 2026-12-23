using System.Diagnostics;
using System.Windows.Threading;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Interop;

namespace LyricGloss;

/// <summary>
/// 替用户点了 Apple Music 的按钮之后，把前台还给原来的窗口。托管点歌词按钮、歌词条点「喜爱」两处共用。
///
/// 实测 2026-09-18：UIA 的 Toggle 会顺带授予目标进程「把自己切到前台」的权限（为读屏软件设计的），
/// Apple Music 点完 2ms 内就拿走了前台 —— 窗口在屏幕外时，用户接着在别的程序里打的字
/// 全落进它里面（空格就是暂停）。2026-09-29 点「喜爱」（Invoke）同样会拿走，实测前台当场换成了它。
/// 本进程没有改前台的权限，要先把 UI 线程的输入状态接到当前前台线程上才能改回去 ——
/// **只能在 UI 线程上调**：采集线程没有消息队列，在那里 <c>SetForegroundWindow</c> 实测返回 false。
/// 激活在它的 UI 线程上异步发生，所以隔一会儿再看几次。
/// </summary>
internal static class ForegroundReturn
{
    /// <param name="before">点之前的前台窗口。</param>
    /// <param name="appleMusic">Apple Music 主窗口。</param>
    /// <param name="what">日志开头，如「[托管] 点歌词页时」。</param>
    /// <param name="alive">调用方还活着（窗口 / 托管器没被销毁）。</param>
    public static void Run(nint before, nint appleMusic, string what, Func<bool> alive, int attempt = 0)
    {
        if (!alive() || before == 0 || before == appleMusic || !Win32.IsWindow(before)) return;

        Win32.GetWindowThreadProcessId(appleMusic, out var appleMusicPid);
        var now = Win32.GetForegroundWindow();
        var thread = Win32.GetWindowThreadProcessId(now, out var nowPid);

        if (now != before && now != 0 && nowPid == appleMusicPid && !Win32.IsHungAppWindow(now))
        {
            var how = ReturnForeground(before, thread);
            Log.Write($"{what}焦点被 Apple Music 拿走，{how}（原窗口 {Describe(before)}，第 {attempt + 1} 次）");
            if (Win32.GetForegroundWindow() == before) return;
        }

        // 还没被拿走（激活是异步的）或者这次没还成：隔一会儿再看，最多看四次（约 0.6 秒）。
        if (attempt >= 3) return;

        var retry = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        retry.Tick += (_, _) =>
        {
            retry.Stop();
            Run(before, appleMusic, what, alive, attempt + 1);
        };
        retry.Start();
    }

    /// <summary>
    /// 三种办法依次试，返回写日志用的一句话。
    ///
    /// 实测 2026-09-18：同一段代码有时一次就还回去了，有时四次都失败（程序刚启动就接管的那一回，
    /// 被拿走的是主窗口本身而不是它那个无标题弹窗）。所以挂上后备，而且每一步都记下来，
    /// 下次失败能看出是卡在哪一步。
    /// </summary>
    private static string ReturnForeground(nint before, uint foregroundThread)
    {
        // 一：把 UI 线程的输入状态接到当前前台线程上，本线程就有权改前台。
        var self = Win32Hook.GetCurrentThreadId();
        var attached = Win32.AttachThreadInput(self, foregroundThread, true);
        try
        {
            if (Win32.SetForegroundWindow(before)) return $"已还给原窗口（接输入，接上={attached}）";
        }
        finally
        {
            if (attached) Win32.AttachThreadInput(self, foregroundThread, false);
        }

        // 二：Alt+Tab 走的那条路，对前台锁的限制更宽。
        Win32.SwitchToThisWindow(before, true);
        if (Win32.GetForegroundWindow() == before) return $"已还给原窗口（SwitchToThisWindow，接上={attached}）";

        // 三：按一下 Alt —— 「收到最后一次输入」的进程可以改前台。这一下落在那个藏在屏幕外的
        // Apple Music 上，最多让它的菜单键提示闪一下；前台一换走就没了。
        Win32.keybd_event(Win32.VK_MENU, 0, 0, 0);
        Win32.keybd_event(Win32.VK_MENU, 0, Win32.KEYEVENTF_KEYUP, 0);
        var ok = Win32.SetForegroundWindow(before);
        return ok ? $"已还给原窗口（Alt 键，接上={attached}）" : $"没还回去（接上={attached}）";
    }

    private static string Describe(nint hwnd)
    {
        Win32.GetWindowThreadProcessId(hwnd, out var pid);
        string name;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            name = process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            name = "?";
        }

        return $"{name} 可见={Win32.IsWindowVisible(hwnd)} 最小化={Win32.IsIconic(hwnd)}";
    }
}
