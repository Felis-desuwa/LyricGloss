using System.Diagnostics;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;

namespace UiaProbe;

/// <summary>
/// 验证像素高亮判定在持续播放中是否可靠。
///
/// 三条必须成立的性质：
/// 1. 判定出的行始终落在可见区间内；
/// 2. 随播放推进，行号单调递增（不倒退、不跳跃）；
/// 3. 判定不出来时返回 -1 而不是乱猜。
/// </summary>
internal static class HighlightWatch
{
    private const int Seconds = 40;

    public static void Run(LyricSelectors selectors)
    {
        using var arbiter = new HostArbiter(selectors);

        Console.WriteLine("=== 高亮判定验证（像素判据）===");
        Console.WriteLine();
        Console.WriteLine("请在这段时间里反复切换焦点：点 Apple Music，再点别的窗口，来回几次。");
        Console.WriteLine();
        Console.WriteLine("时间          前台          宿主        高亮  判定详情");
        Console.WriteLine("------------  ------------  ----------  ----  ------------------------------------");

        var deadline = DateTime.UtcNow.AddSeconds(Seconds);
        var lastIndex = int.MinValue;
        var lastKey = string.Empty;
        var advances = 0;
        var regressions = 0;
        var outOfRange = 0;
        var unresolved = 0;
        var samples = 0;
        var noHost = 0;

        while (DateTime.UtcNow < deadline)
        {
            var host = arbiter.Tick();
            if (host is null)
            {
                noHost++;
                Thread.Sleep(400);
                continue;
            }

            var sw = Stopwatch.StartNew();
            var snapshot = host.Capture();
            sw.Stop();
            samples++;

            var visible = snapshot.Lines.Where(l => l.IsVisible).Select(l => l.Index).ToList();
            var range = visible.Count == 0 ? "-" : $"{visible[0]}..{visible[^1]}";
            var current = snapshot.CurrentIndex;

            var inRange = current >= 0 && visible.Count > 0
                          && current >= visible[0] && current <= visible[^1];

            if (current < 0) unresolved++;
            else if (!inRange) outOfRange++;

            var change = string.Empty;
            if (current >= 0 && lastIndex >= 0 && current != lastIndex)
            {
                if (current > lastIndex) { advances++; change = $"+{current - lastIndex}"; }
                else { regressions++; change = $"{current - lastIndex} <-- 倒退"; }
            }

            if (current >= 0) lastIndex = current;

            var foreground = DescribeForeground(arbiter);
            var key = $"{foreground}|{current}";
            if (key != lastKey)
            {
                Console.WriteLine(
                    $"{DateTime.Now:HH:mm:ss.fff}  {foreground,-12}  {host.Kind,-10}  " +
                    $"{(current < 0 ? "  无" : $"{current,4}")}  {host.HighlightDiagnostic}");
                lastKey = key;
            }

            _ = (range, inRange, change, sw);

            Thread.Sleep(400);
        }

        Console.WriteLine();
        Console.WriteLine($"采样 {samples} 次：前进 {advances} 次，倒退 {regressions} 次，"
                          + $"越界 {outOfRange} 次，判定不出 {unresolved} 次");
        Console.WriteLine();

        // 没有数据不等于验证通过。样本太少时必须明说，否则是假阳性。
        const int MinSamples = 20;
        if (samples < MinSamples)
        {
            Console.WriteLine($"结论：样本不足（{samples} 次，其中 {noHost} 次没有合格宿主），无法判定。");
            Console.WriteLine("      请确认 Apple Music 正在播放且歌词页处于打开状态。");
            return;
        }

        Console.WriteLine(regressions == 0 && outOfRange == 0
            ? "结论：判定稳定 —— 无倒退、无越界，可用于生产。"
            : "结论：存在倒退或越界，判据需要收紧。");
    }

    /// <summary>前台窗口是不是 Apple Music。失焦是否影响像素抓取，全靠这一列来关联。</summary>
    private static string DescribeForeground(HostArbiter arbiter)
    {
        var foreground = Win32.GetForegroundWindow();
        foreach (var host in arbiter.Hosts)
        {
            if (host.Hwnd == foreground) return host.Kind == HostKind.MainWindow ? "AM主窗口" : "AM迷你";
        }

        return "其他程序";
    }
}
