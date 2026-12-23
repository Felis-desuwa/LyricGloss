using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;

namespace UiaProbe;

/// <summary>
/// 测试能否从 Apple Music 窗口抓取像素，并据此识别高亮行。
///
/// 为什么走到这一步：UIA 完全无法区分当前行 —— AutomationId="CurrentLine" 只在窗口
/// 激活瞬间设置一次且不再维护，TextPattern 的字重/颜色对所有行返回同一组静态值，
/// 行级与 Group 级的全部属性在各行之间完全相同。
///
/// 但屏幕上的差异是明确的：Apple Music 把非当前行调暗。直接测量每行渲染区域的亮度，
/// 最亮的那一行就是当前行。这是对渲染结果的直接观测，不涉及任何时间推算。
/// </summary>
internal static class PixelProbe
{
    private const uint PW_RENDERFULLCONTENT = 0x00000002;

    private const uint SRCCOPY = 0x00CC0020;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint nFlags);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(
        nint hdcDest, int xDest, int yDest, int w, int h,
        nint hdcSrc, int xSrc, int ySrc, uint rop);

    public static void Run(LyricSelectors selectors)
    {
        var arbiter = new HostArbiter(selectors);
        arbiter.Tick();

        var host = arbiter.ActiveHost;
        if (host is null || !host.RefreshEligibility())
        {
            Console.WriteLine("没有打开歌词页的宿主。");
            return;
        }

        var snapshot = host.Capture();
        if (!snapshot.HasLyrics)
        {
            Console.WriteLine("采集不到歌词行。");
            return;
        }

        if (!Win32.GetWindowRect(host.Hwnd, out var windowRect))
        {
            Console.WriteLine("取窗口矩形失败。");
            return;
        }

        var width = windowRect.Width;
        var height = windowRect.Height;
        Console.WriteLine($"=== 像素抓取测试 ===");
        Console.WriteLine($"窗口 {host.Kind}  {width}x{height}  at ({windowRect.Left},{windowRect.Top})");
        Console.WriteLine();

        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        bool captured;
        using (var graphics = Graphics.FromImage(bitmap))
        {
            var hdc = graphics.GetHdc();
            try
            {
                captured = PrintWindow(host.Hwnd, hdc, PW_RENDERFULLCONTENT);
            }
            finally
            {
                graphics.ReleaseHdc(hdc);
            }
        }

        Console.WriteLine($"PrintWindow 返回 : {captured}");

        if (!IsMeaningful(bitmap, out var nonBlackRatio))
        {
            Console.WriteLine($"抓取内容非空像素占比 : {nonBlackRatio:P1}");
            Console.WriteLine();
            Console.WriteLine("结论：PrintWindow 抓到的是空白 —— WinUI3 走 DirectComposition，");
            Console.WriteLine("      需要改用 Windows.Graphics.Capture (WinRT) 才能取到画面。");
            return;
        }

        Console.WriteLine($"抓取内容非空像素占比 : {nonBlackRatio:P1}  —— 抓取成功");
        Console.WriteLine();
        Console.WriteLine("########## 方式 A：PrintWindow（让应用重渲染）##########");
        MeasureLines(bitmap, windowRect, snapshot);

        Console.WriteLine();
        Console.WriteLine("########## 方式 B：屏幕 DC 直接取（真正合成后的画面）##########");
        using var screenshot = CaptureFromScreen(windowRect);
        if (screenshot is null)
        {
            Console.WriteLine("屏幕抓取失败。");
            return;
        }

        MeasureLines(screenshot, windowRect, snapshot);
    }

    /// <summary>
    /// 从屏幕 DC 直接取窗口所在区域。
    /// 拿到的是 DWM 合成后的真实画面，因此包含 PrintWindow 重渲染复现不出来的合成层效果；
    /// 代价是窗口被遮挡时取到的是遮挡物。
    /// </summary>
    private static Bitmap? CaptureFromScreen(Win32.RECT rect)
    {
        var bitmap = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
        var screenDc = GetDC(0);
        if (screenDc == 0)
        {
            bitmap.Dispose();
            return null;
        }

        try
        {
            using var graphics = Graphics.FromImage(bitmap);
            var hdc = graphics.GetHdc();
            try
            {
                if (!BitBlt(hdc, 0, 0, rect.Width, rect.Height, screenDc, rect.Left, rect.Top, SRCCOPY))
                {
                    return null;
                }
            }
            finally
            {
                graphics.ReleaseHdc(hdc);
            }

            return bitmap;
        }
        finally
        {
            ReleaseDC(0, screenDc);
        }
    }

    /// <summary>抓到全黑说明这条路不通，得换 WinRT 捕获。</summary>
    private static bool IsMeaningful(Bitmap bitmap, out double nonBlackRatio)
    {
        var nonBlack = 0;
        var total = 0;

        // 抽样即可，不必逐像素扫全图。
        for (var y = 0; y < bitmap.Height; y += 8)
        {
            for (var x = 0; x < bitmap.Width; x += 8)
            {
                var pixel = bitmap.GetPixel(x, y);
                total++;
                if (pixel.R + pixel.G + pixel.B > 24) nonBlack++;
            }
        }

        nonBlackRatio = total == 0 ? 0 : (double)nonBlack / total;
        return nonBlackRatio > 0.05;
    }

    /// <summary>
    /// 一次算出多个候选判据，用数据挑出区分度最好的那个，而不是靠猜。
    ///
    /// Apple Music 是靠降低不透明度把非当前行调暗的，所以真正的差异不在"整块区域多亮"
    /// （那主要由背景决定），而在"文字像素相对背景偏离多少"。
    /// </summary>
    private static void MeasureLines(Bitmap bitmap, Win32.RECT windowRect, LyricSnapshot snapshot)
    {
        var rows = new List<(int Index, double Mean, double Median, double StdDev, double Mad, double P95MinusP50, double Range)>();

        foreach (var line in snapshot.Lines)
        {
            if (!line.IsVisible) continue;

            var x0 = Math.Max(0, (int)Math.Round(line.Rect.Left) - windowRect.Left);
            var y0 = Math.Max(0, (int)Math.Round(line.Rect.Top) - windowRect.Top);
            var x1 = Math.Min(bitmap.Width, x0 + (int)Math.Round(line.Rect.Width));
            var y1 = Math.Min(bitmap.Height, y0 + (int)Math.Round(line.Rect.Height));
            if (x1 <= x0 || y1 <= y0) continue;

            var samples = new List<double>((x1 - x0) * (y1 - y0) / 4);
            for (var y = y0; y < y1; y++)
            {
                for (var x = x0; x < x1; x++)
                {
                    var pixel = bitmap.GetPixel(x, y);
                    samples.Add((0.2126 * pixel.R) + (0.7152 * pixel.G) + (0.0722 * pixel.B));
                }
            }

            if (samples.Count < 16) continue;
            samples.Sort();

            var mean = samples.Average();
            var median = samples[samples.Count / 2];
            var p95 = samples[(int)(samples.Count * 0.95)];
            var p05 = samples[(int)(samples.Count * 0.05)];

            var variance = samples.Sum(v => (v - mean) * (v - mean)) / samples.Count;
            var mad = samples.Sum(v => Math.Abs(v - median)) / samples.Count;

            rows.Add((line.Index, mean, median, Math.Sqrt(variance), mad, p95 - median, p95 - p05));
        }

        if (rows.Count == 0)
        {
            Console.WriteLine("没有可测量的可见行。");
            return;
        }

        Console.WriteLine("下标     均值    中位数   标准差   MAD    P95-P50   P95-P05");
        Console.WriteLine("-----  -------  -------  -------  -----  --------  -------");
        foreach (var r in rows)
        {
            Console.WriteLine($"{r.Index,5}  {r.Mean,7:F1}  {r.Median,7:F1}  {r.StdDev,7:F2}  {r.Mad,5:F2}  {r.P95MinusP50,8:F2}  {r.Range,7:F2}");
        }

        Console.WriteLine();
        Console.WriteLine("各判据的区分度（最大值 / 次大值，越高说明高亮行越突出）：");
        Report("标准差", rows.Select(r => (r.Index, r.StdDev)));
        Report("MAD", rows.Select(r => (r.Index, r.Mad)));
        Report("P95-P50", rows.Select(r => (r.Index, r.P95MinusP50)));
        Report("P95-P05", rows.Select(r => (r.Index, r.Range)));
        Report("均值偏离中位数", rows.Select(r => (r.Index, Math.Abs(r.Mean - r.Median))));
    }

    /// <summary>
    /// 一个判据只有在"最大值明显甩开次大值"时才可用 ——
    /// 否则高亮行和普通行分不开，拿它做判定就会错行。
    /// </summary>
    private static void Report(string name, IEnumerable<(int Index, double Value)> values)
    {
        var sorted = values.OrderByDescending(v => v.Value).ToList();
        if (sorted.Count < 2) return;

        var top = sorted[0];
        var second = sorted[1];
        var ratio = second.Value > 0.01 ? top.Value / second.Value : 0;
        var verdict = ratio >= 1.30 ? "可用" : ratio >= 1.15 ? "偏弱" : "不可用";

        Console.WriteLine($"  {name,-14} 最大={top.Value,7:F2}(行{top.Index})  次大={second.Value,7:F2}  比值={ratio,5:F2}x  {verdict}");
    }
}
