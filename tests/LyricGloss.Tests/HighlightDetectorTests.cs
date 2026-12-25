using System.Drawing.Imaging;
using LyricGloss.Core.Audio;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using Xunit;
using DrawingBitmap = System.Drawing.Bitmap;
using DrawingColor = System.Drawing.Color;
using DrawingGraphics = System.Drawing.Graphics;
using DrawingRectangle = System.Drawing.Rectangle;
using DrawingSolidBrush = System.Drawing.SolidBrush;
using WpfRect = System.Windows.Rect;

namespace LyricGloss.Tests;

/// <summary>
/// 像素判高亮：Apple Music 1.1792（2026-11-08）之后浅色主题下，原来的「亮度标准差」判不出短句。
///
/// 错了不报错：判不出来的那几句，歌词条停在上一句、等下一句判出来再跳过去 —— 中间几句一闪都不闪，
/// 日志里只有「比值=1.51 门槛=1.7」。实测 40 秒里 16、17、18 三句（各 6 个字）一次都没判出来。
/// 数字都来自 2026-11-24 的 <c>UiaProbe --highlight-ab</c>：非当前行的深度 105–106、当前行 211；
/// 无高亮 1.01–1.03、换行过渡 1.82–1.93、稳定 1.99–2.01。
/// </summary>
public class HighlightDetectorTests
{
    private const int LineWidth = 318;
    private const int LineHeight = 29;

    /// <summary>在 (x, y) 起画一行「字」：每个字是一个 3 像素粗的方框加一横，像笔画那样稀疏，不是实心块。</summary>
    private static void DrawLine(DrawingGraphics g, int x, int y, int glyphs, DrawingColor ink)
    {
        using var brush = new DrawingSolidBrush(ink);
        for (var i = 0; i < glyphs; i++)
        {
            var gx = x + 4 + (i * 20);
            var gy = y + 5;
            g.FillRectangle(brush, gx, gy, 16, 3);
            g.FillRectangle(brush, gx, gy + 16, 16, 3);
            g.FillRectangle(brush, gx, gy, 3, 19);
            g.FillRectangle(brush, gx + 13, gy, 3, 19);
            g.FillRectangle(brush, gx, gy + 8, 16, 3);
        }
    }

    private static LyricLine Line(int index, int y) => new(index, string.Empty, new WpfRect(10, y, LineWidth, LineHeight), false);

    /// <summary>画一屏歌词，量每一行的深度与标准差。</summary>
    private static (double[] Depth, double[] Std) Measure(DrawingColor background, params (int Glyphs, DrawingColor Ink)[] lines)
    {
        using var bitmap = new DrawingBitmap(360, 60 + (lines.Length * 50), PixelFormat.Format32bppArgb);
        using (var g = DrawingGraphics.FromImage(bitmap))
        {
            g.Clear(background);
            for (var i = 0; i < lines.Length; i++) DrawLine(g, 10, 20 + (i * 50), lines[i].Glyphs, lines[i].Ink);
        }

        var window = new Win32.RECT { Left = 0, Top = 0, Right = bitmap.Width, Bottom = bitmap.Height };
        var data = bitmap.LockBits(new DrawingRectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var depth = new double[lines.Length];
            var std = new double[lines.Length];
            for (var i = 0; i < lines.Length; i++)
            {
                var line = Line(i, 20 + (i * 50));
                depth[i] = HighlightDetector.MeasureInkDepth(data, window, line);
                std[i] = HighlightDetector.MeasureContrast(data, window, line);
            }

            return (depth, std);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    private static readonly DrawingColor LightBackground = DrawingColor.FromArgb(249, 249, 249);
    private static readonly DrawingColor LightDim = DrawingColor.FromArgb(142, 142, 142);
    private static readonly DrawingColor LightCurrent = DrawingColor.FromArgb(36, 36, 36);

    [Fact]
    public void 浅色主题下短句的当前行也赢得过长句的淡色行()
    {
        // 当前行只有 2 个字、黑；其余行都是 15 个字的灰字。标准差跟墨的多少成正比，长灰句的标准差反而更高 ——
        // 这就是 1.1792 之后短句一次都判不出来的原因。深度只看最深的笔画，跟字数无关。
        // （3 个字时两边的标准差 47.6 对 47.2 打平，测不出差别，所以用 2 个字。）
        var (depth, std) = Measure(LightBackground,
            (15, LightDim), (15, LightDim), (2, LightCurrent), (15, LightDim), (15, LightDim));

        Assert.True(std[0] > std[2], $"对照：标准差 长灰句 {std[0]:F1} 应高于短黑句 {std[2]:F1}（不然这条测试测不出旧判据的毛病）");

        var verdict = HighlightDetector.Decide([.. depth.Select((d, i) => (i, d))], depth.Length, hoveredIndex: -1);
        Assert.Equal(2, verdict.Chosen);
        Assert.InRange(depth[2] / depth[0], 1.8, 2.2);
    }

    [Fact]
    public void 深色主题下白字当前行照样认得出()
    {
        // 深度两个方向都算：浅色主题是黑字往下深，深色主题是白字往上亮。
        var dark = DrawingColor.FromArgb(28, 28, 32);
        var (depth, _) = Measure(dark,
            (12, DrawingColor.FromArgb(96, 96, 100)), (4, DrawingColor.FromArgb(250, 250, 250)), (12, DrawingColor.FromArgb(96, 96, 100)));

        var verdict = HighlightDetector.Decide([.. depth.Select((d, i) => (i, d))], depth.Length, hoveredIndex: -1);
        Assert.Equal(1, verdict.Chosen);
    }

    /// <summary>
    /// 右下角浮着的「歌词选项」按钮和当前行一样黑（2026-12-24 实测 208 对 210）。它压着的那一行量出来跟当前行一样深，
    /// 换句那一瞬新的一句还没变黑，歌词条就闪出那一行 —— 总是「正在唱的 + 8」左右。抠掉按钮之后那一行只剩自己的灰字。
    /// </summary>
    [Fact]
    public void 压在歌词上的按钮不算那一行的墨()
    {
        // 窗口不在屏幕原点：按钮和行都是屏幕坐标，换算漏了窗口左上角就抠错地方。
        const int left = 700, top = 300;
        var button = new WpfRect(left + 265, top + 165, 58, 35);
        using var bitmap = new DrawingBitmap(360, 260, PixelFormat.Format32bppArgb);
        using (var g = DrawingGraphics.FromImage(bitmap))
        {
            g.Clear(LightBackground);
            for (var i = 0; i < 4; i++) DrawLine(g, 10, 20 + (i * 50), 15, LightDim);
            using var black = new DrawingSolidBrush(LightCurrent);
            g.FillRectangle(black, 270, 170, 48, 25);
        }

        var lines = Enumerable.Range(0, 4)
            .Select(i => new LyricLine(i, "x", new WpfRect(left + 10, top + 20 + (i * 50), LineWidth, LineHeight), false)).ToArray();
        var snapshot = new LyricSnapshot(lines, new WpfRect(left, top, 360, 260), DateTimeOffset.UnixEpoch);
        var window = new Win32.RECT { Left = left, Top = top, Right = left + bitmap.Width, Bottom = top + bitmap.Height };

        using var detector = new HighlightDetector();
        Assert.Equal(3, detector.Analyze(bitmap, window, snapshot, hoveredIndex: -1)); // 对照：不抠就判成按钮压着的第 3 行
        Assert.Equal(-1, detector.Analyze(bitmap, window, snapshot, hoveredIndex: -1, LyricOverlays.Pick(snapshot.PanelRect, [button])));
    }

    /// <summary>抠哪几块：压在歌词面板上的小按钮。面板外面的、铺满整面的透明层、屏幕外的都不算（抠掉整面就什么都量不到了）。</summary>
    [Fact]
    public void 只抠压在面板上的小按钮()
    {
        var panel = new WpfRect(748, 317, 358, 601);
        var button = new WpfRect(1036, 871, 58, 35);

        var picked = LyricOverlays.Pick(panel,
        [
            button,
            new WpfRect(100, 871, 58, 35),
            new WpfRect(748, 317, 358, 601),
            WpfRect.Empty,
            new WpfRect(800, 400, double.PositiveInfinity, 20),
        ]);

        var only = Assert.Single(picked);
        Assert.True(only.Contains(button) && only.Width > button.Width && only.Width < button.Width + 10, $"{only}");
        Assert.Empty(LyricOverlays.Pick(WpfRect.Empty, [button]));
    }

    [Fact]
    public void 所有行一样淡时判不出()
    {
        // 间奏、句间，或者鼠标压着当前行（那一行已被排除）：其余行全是同一种灰。
        var (depth, _) = Measure(LightBackground, (15, LightDim), (6, LightDim), (15, LightDim), (9, LightDim));

        var verdict = HighlightDetector.Decide([.. depth.Select((d, i) => (i, d))], depth.Length, hoveredIndex: -1);
        Assert.Equal(-1, verdict.Chosen);
    }

    [Fact]
    public void 门槛落在无高亮与换行过渡之间()
    {
        // 真机量到的三档，原样喂进去。门槛 1.5：无高亮 1.01–1.03 判不出，过渡 1.82 与稳定 2.01 都判得出。
        (int, double)[] Row(params double[] d) => [.. d.Select((v, i) => (i, v))];

        Assert.Equal(2, HighlightDetector.Decide(Row(105, 106, 211, 105, 106, 105, 105), 7, -1).Chosen);
        Assert.Equal(0, HighlightDetector.Decide(Row(193, 179, 106, 106, 105, 106, 105), 7, -1).Chosen);
        Assert.Equal(-1, HighlightDetector.Decide(Row(109, 106, 106, 105, 106, 105, 106), 7, 3).Chosen);
        Assert.Equal(-1, HighlightDetector.Decide(Row(0, 0, 0, 0), 4, -1).Chosen);
    }

    /// <summary>
    /// 除了最深那一行，自己也过了门槛的行都交出来：换句那一拍最深的落在远处（「新的一句 + 8」）时，
    /// <see cref="HighlightContinuity"/> 要看下一行 / 上一行够不够格（逐字歌词新的一句刚起头时深度 60、中位 29，比值 2.0）。
    /// 只交最深那一行的话，那种拍只能判「判不出」，用不上真的下一行。
    /// </summary>
    [Fact]
    public void 自己过了门槛的行都交出来()
    {
        (int, double)[] Row(params double[] d) => [.. d.Select((v, i) => (i, v))];

        var verdict = HighlightDetector.Decide(Row(29, 29, 60, 29, 30, 28, 29, 29, 29, 29, 95), 11, -1);
        Assert.Equal(10, verdict.Chosen);
        Assert.Equal([2, 10], verdict.Passing.Order());

        // 判不出时一行都没有；可见行太少时只有被采信的那一行（与原来一样）。
        Assert.Empty(HighlightDetector.Decide(Row(109, 106, 106, 105, 106, 105, 106), 7, -1).Passing);
        Assert.Equal([1], HighlightDetector.Decide(Row(40, 90), 2, -1).Passing);
    }

    [Fact]
    public void 只有走到与中位数比那一步才去采背景色()
    {
        // 采背景色是给自适应配色用的；原来只在「与中位数比」那一步采，可见行太少、中位为 0 时不采 —— 抽成纯函数之后保持原样。
        (int, double)[] Row(params double[] d) => [.. d.Select((v, i) => (i, v))];

        Assert.True(HighlightDetector.Decide(Row(105, 211, 106), 3, -1).Ranked);
        Assert.False(HighlightDetector.Decide(Row(105, 211), 2, -1).Ranked);
        Assert.False(HighlightDetector.Decide(Row(0, 211, 0), 3, -1).Ranked);
    }

    // ==================== 「报着在放却没出声」的诊断日志 ====================

    [Fact]
    public void 连续3秒全是0才记一行_恢复出声时再记一行()
    {
        // 曲间、乐句之间的数字静音很短，不该进日志；真卡住要记，
        // 好分清是 Apple Music 自己没出声，还是声音去了别的设备。
        var log = new LoopbackSilenceLog();
        var lines = new List<string>();
        for (long t = 0; t <= 10_000; t += 10)
        {
            var sound = t < 1000 || (t >= 1500 && t < 2000) || t >= 8000;   // 中间 0.5 秒的小静音不记，2.0–8.0 秒那段记
            if (log.OnBatch(sound, t) is { } line) lines.Add(line);
        }

        Assert.Equal(2, lines.Count);
        Assert.Contains("全是 0", lines[0]);
        Assert.Contains("又出声了", lines[1]);
        Assert.Contains("6.0 秒", lines[1]);
    }
}
