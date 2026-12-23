using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;

namespace UiaProbe;

/// <summary>
/// 逐行结构转储。用来验证采集器赖以成立的两个核心假设：
/// 1. UIA 树顺序 == 歌词的视觉顺序（可见行的 y 坐标必须单调递增）；
/// 2. CurrentLine 唯一，且它在树里的下标落在可见行区间内。
///
/// 只输出下标、矩形、文本长度与文本哈希 —— 定位问题够用，且不把整首歌词写进日志。
/// </summary>
internal static class TreeDump
{
    public static void Run(LyricSelectors selectors)
    {
        var arbiter = new HostArbiter(selectors);
        arbiter.Tick();

        foreach (var host in arbiter.Hosts)
        {
            Console.WriteLine($"=== {host} ===");
            if (!host.RefreshEligibility())
            {
                Console.WriteLine(host.IsWindowUsable ? "  歌词页未打开" : "  窗口不可用");
                Console.WriteLine();
                continue;
            }

            var snapshot = host.Capture();
            Console.WriteLine($"  面板矩形 : {Fmt(snapshot.PanelRect)}");
            Console.WriteLine($"  总行数   : {snapshot.Lines.Count}");
            Console.WriteLine($"  高亮下标 : {snapshot.CurrentIndex}");
            Console.WriteLine();

            DumpLines(snapshot);
            Verify(snapshot);
            Console.WriteLine();
        }
    }

    private static void DumpLines(LyricSnapshot snapshot)
    {
        Console.WriteLine("  下标 |        矩形         | 哈希   | 字数 | 标记");
        Console.WriteLine("  -----+---------------------+--------+------+------");

        foreach (var line in snapshot.Lines)
        {
            var isCurrent = line.Index == snapshot.CurrentIndex;
            if (!line.IsVisible && !isCurrent) continue;

            var rect = line.IsVisible ? Fmt(line.Rect) : "        —（屏幕外）  ";
            var mark = isCurrent ? "<== 高亮" : string.Empty;
            Console.WriteLine(
                $"  {line.Index,4} | {rect,-19} | {Hash(line.Text)} | {line.Text.Length,4} | {mark}");
        }
    }

    /// <summary>把假设写成断言。任何一条不成立，采集器的定位逻辑就是错的。</summary>
    private static void Verify(LyricSnapshot snapshot)
    {
        Console.WriteLine();
        Console.WriteLine("  --- 断言 ---");

        // 断言 1：可见行的 y 坐标必须随树顺序单调递增。
        var lastY = double.NegativeInfinity;
        var inversions = 0;
        var visible = new List<int>();
        foreach (var line in snapshot.Lines)
        {
            if (!line.IsVisible) continue;
            visible.Add(line.Index);
            if (line.Rect.Top < lastY) inversions++;
            lastY = line.Rect.Top;
        }

        Report("树顺序 == 视觉顺序", inversions == 0, $"可见行 {visible.Count} 个，y 逆序 {inversions} 次");

        // 断言 2：可见行的下标必须连续。不连续说明树里混进了别的东西。
        var gaps = 0;
        for (var i = 1; i < visible.Count; i++)
        {
            if (visible[i] != visible[i - 1] + 1) gaps++;
        }

        Report("可见行下标连续", gaps == 0, $"断裂 {gaps} 处");

        // 断言 3：高亮行必须在可见区间内 —— 译文要画在它下面，它必须真的在屏幕上。
        var current = snapshot.CurrentIndex;
        if (current < 0)
        {
            Report("高亮行可见", true, "当前无高亮行（间奏 / 已退出自动跟随）");
        }
        else
        {
            var currentLine = snapshot.Lines[current];
            var inRange = visible.Count > 0 && current >= visible[0] && current <= visible[^1];
            Report("高亮行在可见区间内", inRange,
                visible.Count == 0 ? "无可见行" : $"高亮={current}, 可见区间=[{visible[0]}, {visible[^1]}]");
            Report("高亮行有有效矩形", currentLine.IsVisible,
                currentLine.IsVisible ? Fmt(currentLine.Rect) : "矩形为空 —— 译文无处安放");
        }

        // 断言 4：文本重复情况。指纹按整篇算，重复行本身不是问题，但数量异常值得知道。
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var duplicates = 0;
        foreach (var line in snapshot.Lines)
        {
            if (line.Text.Length == 0) continue;
            if (!seen.Add(line.Text)) duplicates++;
        }

        Console.WriteLine($"    · 重复文本行 {duplicates} / {snapshot.Lines.Count}（副歌重复属正常）");
    }

    private static void Report(string name, bool ok, string detail) =>
        Console.WriteLine($"    {(ok ? "[通过]" : "[失败]")} {name} —— {detail}");

    private static string Fmt(Rect r) =>
        r.IsEmpty ? "—" : $"{r.Left,6:F0},{r.Top,5:F0} {r.Width,3:F0}x{r.Height,3:F0}";

    private static string Hash(string text)
    {
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes)[..6];
    }
}
