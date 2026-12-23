using System.Diagnostics;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;

namespace UiaProbe;

/// <summary>
/// 探测「把 Apple Music 挪到屏幕外之后，它还渲不渲染歌词」。
///
/// 存在的理由：歌词条要显示实时歌词就得让 AM 的歌词页开着，可用户不想看见那个窗口。
/// 最小化不行 —— 面板矩形会变空，UIA 树上一行都没有。挪到屏幕外理论上两全：
/// 窗口仍然 <c>IsWindowVisible</c>、非最小化、矩形非空，只是人眼看不到。
///
/// **但 WinUI 完全可能因为"看不见"而降帧甚至停止渲染。** 一旦停了，
/// <c>PrintWindow(PW_RENDERFULLCONTENT)</c> 抓到的就是一张不动的画面，
/// 像素判高亮会一直停在同一行 —— 而那个失败长得跟"这首歌间奏很长"一模一样。
/// 这个只能实测，推理没有用。
///
/// 这个子命令会**移动你的 Apple Music 窗口**，跑完原样挪回去。
/// </summary>
internal static class FakeCloseProbe
{
    /// <summary>挪出去之后盯多久。要跨过好几次换行才说明得了问题。</summary>
    private static readonly TimeSpan WatchSpan = TimeSpan.FromSeconds(20);

    /// <summary>挪出去之前先在原位盯一小段，拿一个对照组。</summary>
    private static readonly TimeSpan BaselineSpan = TimeSpan.FromSeconds(8);

    private const int PollMs = 250;

    public static void Run(LyricSelectors selectors)
    {
        Console.WriteLine("--- 挪到屏幕外之后还渲不渲染 ---");

        var arbiter = new HostArbiter(selectors);
        var host = arbiter.Tick();

        if (host is null)
        {
            Console.WriteLine("  没有合格宿主。要 Apple Music 开着歌词页**在放歌**。");
            Console.WriteLine();
            return;
        }

        var hwnd = host.Hwnd;
        if (!Win32.GetWindowRect(hwnd, out var original))
        {
            Console.WriteLine("  读不到窗口矩形，放弃。");
            Console.WriteLine();
            return;
        }

        Console.WriteLine($"  宿主 {host.Kind} hwnd=0x{hwnd:X}");
        Console.WriteLine($"  原位置 ({original.Left},{original.Top}) {original.Width}x{original.Height}");
        Console.WriteLine();

        // 挪到整个虚拟桌面的左边之外。留 200px 余量，免得贴边时被系统吸回来。
        var virtualLeft = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        var parkX = virtualLeft - original.Width - 200;
        var parkY = original.Top;

        Console.WriteLine($"=== 对照组：原位 {BaselineSpan.TotalSeconds:F0} 秒 ===");
        var before = Watch(arbiter, BaselineSpan);

        Console.WriteLine();
        Console.WriteLine($"=== 挪到 ({parkX},{parkY}) 之后 {WatchSpan.TotalSeconds:F0} 秒 ===");

        var moved = Win32.SetWindowPos(
            hwnd, nint.Zero, parkX, parkY, 0, 0,
            Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);

        if (!moved)
        {
            Console.WriteLine("  SetWindowPos 失败 —— 挪不动，这条路直接堵死。");
            Console.WriteLine();
            return;
        }

        Sample after;
        try
        {
            after = Watch(arbiter, WatchSpan);
        }
        finally
        {
            // 无论中间出什么事都要挪回去。留一个找不回来的 Apple Music 是最不能接受的失败。
            Win32.SetWindowPos(
                hwnd, nint.Zero, original.Left, original.Top, 0, 0,
                Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
            Console.WriteLine();
            Console.WriteLine($"  已挪回 ({original.Left},{original.Top})");
        }

        Console.WriteLine();
        Console.WriteLine("=== 结论 ===");
        Console.WriteLine($"  原位  ：{before}");
        Console.WriteLine($"  屏幕外：{after}");
        Console.WriteLine();

        if (after.NoHost > after.Samples / 2)
        {
            Console.WriteLine("  【不可行】挪出去之后仲裁认为它不合格 —— 面板矩形没了或窗口被判为不可用。");
        }
        else if (after.Advances == 0 && before.Advances > 0)
        {
            Console.WriteLine("  【不可行】原位时高亮在走，挪出去就不走了 —— WinUI 看不见就停止渲染。");
        }
        else if (after.Advances > 0)
        {
            Console.WriteLine("  【可行】挪出屏幕后高亮照常前进，可以做「假关闭」。");
            Console.WriteLine("  做的时候三个安全垫一个都不能少：原始矩形立刻落盘、退出时还原、");
            Console.WriteLine("  托盘留一项「把 Apple Music 拉回来」——否则会留下一个找不回来的窗口。");
        }
        else
        {
            Console.WriteLine("  【判不了】两段都没观察到换行。歌可能暂停了或正处在长间奏，重跑一次。");
        }

        Console.WriteLine();
    }

    private readonly record struct Sample(int Samples, int NoHost, int Advances, int Unresolved)
    {
        public override string ToString() =>
            $"{Samples} 拍，无宿主 {NoHost}，换行 {Advances} 次，判不出高亮 {Unresolved} 拍";
    }

    private static Sample Watch(HostArbiter arbiter, TimeSpan span)
    {
        var deadline = DateTime.UtcNow + span;
        var last = int.MinValue;
        var samples = 0;
        var noHost = 0;
        var advances = 0;
        var unresolved = 0;

        while (DateTime.UtcNow < deadline)
        {
            var host = arbiter.Tick();
            if (host is null)
            {
                noHost++;
                Thread.Sleep(PollMs);
                continue;
            }

            // 必须真的采一次：Tick() 只做仲裁，像素判高亮是在 Capture() 里跑的。
            // 少了这一行，CurrentIndex 永远是 -1 —— SeekScanProbe 第一版就栽在这儿。
            var sw = Stopwatch.StartNew();
            var snapshot = host.Capture();
            sw.Stop();
            samples++;

            var current = snapshot.CurrentIndex;
            if (current < 0) unresolved++;

            if (current >= 0 && last >= 0 && current != last)
            {
                advances++;
                Console.WriteLine(
                    $"  {DateTime.Now:HH:mm:ss.fff}  行 {last} → {current}  " +
                    $"采集 {sw.ElapsedMilliseconds}ms  {host.HighlightDiagnostic}");
            }

            if (current >= 0) last = current;

            Thread.Sleep(PollMs);
        }

        return new Sample(samples, noHost, advances, unresolved);
    }
}
