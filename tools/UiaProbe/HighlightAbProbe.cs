using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;

namespace UiaProbe;

/// <summary>
/// <c>--highlight-ab</c>：同一张截图上同时量两种判据 —— 亮度标准差（<see cref="HighlightDetector.MeasureContrast"/>）
/// 与墨色深度（<see cref="HighlightDetector.MeasureInkDepth"/>），每 0.3 秒一次、45 秒，看各自判出哪一行、比值（最高 / 中位）多大。
///
/// 起因：Apple Music 1.1792（2026-11-08）之后浅色主题下标准差的比值只有 1.5–2.1，压着 1.7 的门槛，一半的时刻判不出来，
/// 短句尤其判不出。真值没法直接拿到，用「判出来的行号是否一句不落、只增不减地往前走」当旁证。
/// 要正在放歌、歌词页开着；不打印歌词，只打印行号与数字。每次采样让 Apple Music 重画一遍窗口（与程序平时一样）。
/// </summary>
internal static class HighlightAbProbe
{
    private const uint PW_RENDERFULLCONTENT = 0x00000002;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint nFlags);

    private sealed record Sample(
        DateTime At, int Hovered, int Overlays,
        (int Index, double Value)[] Std, (int Index, double Value)[] Depth, (int Index, double Value)[] Covered);

    public static void Run(LyricSelectors selectors, int seconds = 45)
    {
        Console.WriteLine("=== 高亮判据 A/B（--highlight-ab）：标准差 vs 墨色深度 ===");
        using var arbiter = new HostArbiter(selectors);
        var samples = new List<Sample>();
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        Bitmap? bitmap = null;

        try
        {
            while (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(300);
                var host = arbiter.Tick();
                if (host is null) continue;

                var snapshot = host.Capture();
                if (!snapshot.HasLyrics || !Win32.GetWindowRect(host.Hwnd, out var rect) || rect.Width <= 0) continue;

                if (bitmap is null || bitmap.Width != rect.Width || bitmap.Height != rect.Height)
                {
                    bitmap?.Dispose();
                    bitmap = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
                }

                using (var graphics = Graphics.FromImage(bitmap))
                {
                    var hdc = graphics.GetHdc();
                    try
                    {
                        if (!PrintWindow(host.Hwnd, hdc, PW_RENDERFULLCONTENT)) continue;
                    }
                    finally
                    {
                        graphics.ReleaseHdc(hdc);
                    }
                }

                var hovered = HighlightDetector.HoveredLine(snapshot);
                var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    var visible = snapshot.Lines.Where(l => l.IsVisible && l.Index != hovered).ToList();
                    samples.Add(new Sample(
                        DateTime.Now,
                        hovered,
                        host.Overlays.Count,
                        [.. visible.Select(l => (l.Index, HighlightDetector.MeasureContrast(data, rect, l)))],
                        [.. visible.Select(l => (l.Index, HighlightDetector.MeasureInkDepth(data, rect, l, host.Overlays)))],
                        [.. visible.Select(l => (l.Index, HighlightDetector.MeasureInkDepth(data, rect, l)))]));
                }
                finally
                {
                    bitmap.UnlockBits(data);
                }
            }
        }
        finally
        {
            bitmap?.Dispose();
        }

        if (samples.Count < 20)
        {
            Console.WriteLine($"  样本不足（{samples.Count} 次）：要正在放歌、歌词页开着。");
            return;
        }

        Console.WriteLine("  时间          可见      标准差: 行 比值        深度: 行 比值  最高/次高/中位");
        foreach (var s in samples)
        {
            var (si, sr) = Winner(s.Std);
            var (di, dr) = Winner(s.Depth);
            var sorted = s.Depth.Select(d => d.Value).OrderByDescending(v => v).ToArray();
            var median = Median(s.Depth);
            Console.WriteLine($"  {s.At:HH:mm:ss.fff}  {s.Std.First().Index,3}..{s.Std.Last().Index,-3}  "
                              + $"{si,6} {sr,5:F2}      {di,6} {dr,5:F2}  {sorted[0]:F0}/{(sorted.Length > 1 ? sorted[1] : 0):F0}/{median:F0}"
                              + (si != di ? "  ← 不一致" : "") + (s.Hovered >= 0 ? $"  悬停 {s.Hovered}" : ""));
        }

        // 浮在歌词上的按钮（见 LyricOverlays）：抠掉它之前，它压着的那一行有多少次和当前行一样够格 / 比当前行还深。
        static bool OnlyWhenCovered(Sample s, int index) =>
            s.Covered.Single(d => d.Index == index).Value >= 1.5 * Median(s.Covered)
            && s.Depth.Single(d => d.Index == index).Value < 1.5 * Median(s.Depth);
        Console.WriteLine();
        Console.WriteLine($"  浮在歌词上的按钮：{samples.Count(s => s.Overlays > 0)}/{samples.Count} 次读到；"
                          + $"不抠的话多出一行够格 {samples.Count(s => s.Covered.Any(d => OnlyWhenCovered(s, d.Index)))} 次，"
                          + $"判到别的行 {samples.Count(s => Winner(s.Covered).Index != Winner(s.Depth).Index)} 次");

        Console.WriteLine();
        Console.WriteLine("  门槛   标准差 判出 / 倒退 / 覆盖的行          深度 判出 / 倒退 / 覆盖的行");
        foreach (var threshold in new[] { 1.3, 1.4, 1.5, 1.6, 1.7, 1.8, 2.0 })
        {
            Console.WriteLine($"  {threshold,4:F1}   {Summarize(samples.Select(s => s.Std), threshold),-32}  {Summarize(samples.Select(s => s.Depth), threshold)}");
        }

        Console.WriteLine();
        Console.WriteLine("  比值分布（全部样本，不分是否判出）：");
        Console.WriteLine($"    标准差 {Distribution(samples.Select(s => Winner(s.Std).Ratio))}");
        Console.WriteLine($"    深度   {Distribution(samples.Select(s => Winner(s.Depth).Ratio))}");
    }

    private static double Median((int Index, double Value)[] values)
    {
        var sorted = values.Select(v => v.Value).OrderBy(v => v).ToArray();
        return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
    }

    private static (int Index, double Ratio) Winner((int Index, double Value)[] values)
    {
        if (values.Length == 0) return (-1, 0);
        var best = values.MaxBy(v => v.Value);
        var median = Median(values);
        return (best.Index, median <= 0.01 ? 99 : best.Value / median);
    }

    private static string Summarize(IEnumerable<(int Index, double Value)[]> samples, double threshold)
    {
        var resolved = 0;
        var regressions = 0;
        var last = -1;
        var covered = new SortedSet<int>();
        foreach (var values in samples)
        {
            var (index, ratio) = Winner(values);
            if (index < 0 || ratio < threshold) continue;
            resolved++;
            if (last >= 0 && index < last) regressions++;
            last = index;
            covered.Add(index);
        }

        return $"{resolved,3} / {regressions} / {Compact(covered)}";
    }

    private static string Compact(SortedSet<int> set)
    {
        if (set.Count == 0) return "-";
        var parts = new List<string>();
        int start = set.Min, prev = set.Min;
        foreach (var i in set.Skip(1))
        {
            if (i == prev + 1) { prev = i; continue; }
            parts.Add(start == prev ? $"{start}" : $"{start}-{prev}");
            start = prev = i;
        }

        parts.Add(start == prev ? $"{start}" : $"{start}-{prev}");
        return string.Join(",", parts);
    }

    private static string Distribution(IEnumerable<double> ratios)
    {
        var sorted = ratios.OrderBy(r => r).ToArray();
        double P(double p) => sorted[Math.Clamp((int)(p / 100 * (sorted.Length - 1)), 0, sorted.Length - 1)];
        return $"P10 {P(10):F2}  P25 {P(25):F2}  P50 {P(50):F2}  P75 {P(75):F2}  P90 {P(90):F2}";
    }
}
