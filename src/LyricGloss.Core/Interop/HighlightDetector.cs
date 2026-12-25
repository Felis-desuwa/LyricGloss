using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using LyricGloss.Core.Lyrics;

namespace LyricGloss.Core.Interop;

/// <summary>
/// 通过读取渲染像素判定"当前正在唱的是哪一行"。
///
/// 为什么不用 UIA：实测 Apple Music 1.1540 完全不提供可用的高亮信号 ——
/// <c>AutomationId="CurrentLine"</c> 只在窗口被激活的瞬间设置一次，之后不再维护，
/// 常规播放时整整 30 秒都读不到；TextPattern 的 FontWeight / ForegroundColor / FontSize
/// 对所有行返回同一组静态值；行级与 Group 级的全部 UIA 属性在各行之间逐一比对后完全相同。
///
/// 但屏幕上的差异是明确的：当前行是高对比度实色文字，其余行被调淡到接近背景。
/// 实测这个差异在对比度类指标上有 3.3–3.9 倍的区分度，远超噪声（1.1540 深色主题，按亮度标准差量）。
/// Apple Music 1.1792（2026-11-08）之后的浅色主题里淡色行没那么淡（灰字，离背景 105 级；当前行黑字 211 级），
/// 标准差又跟字数成正比，短的当前行常常赢不了长的淡色行 —— 改按「最深的笔画有多深」量（<see cref="MeasureInkDepth"/>）。
/// 1.1792 起 UIA 上每一行也换了结构（见 <c>LyricSelectors.LineIds</c>），而且一样没有任何属性标着当前行
/// （<c>UiaProbe --custody --custody-linestate</c>：可见行之间 31 个属性只有名字与是否在屏外不同）。
///
/// 这仍然是**对渲染结果的直接观测**，不是根据播放进度推算 ——
/// 因此不会出现"译文比歌词早跳一行"。
/// </summary>
public sealed class HighlightDetector : IDisposable
{
    private const uint PW_RENDERFULLCONTENT = 0x00000002;

    /// <summary>
    /// 最深的那一行（<see cref="MeasureInkDepth"/>）相对**所有可见行中位数**的倍数门槛。
    ///
    /// 刻意不用"最高 vs 次高"：Apple Music 换行时会做交叉淡入淡出，
    /// 那一瞬间两行亮度接近，次高判据会拒绝判定，导致每次换行前译文都闪一下
    /// （实测 93 次采样里有 22 次落在这种过渡态）。
    ///
    /// 中位数不受"有两行同时偏亮"影响，因此过渡期间仍能判出更亮的那一行 ——
    /// 而那正是此刻屏幕上更醒目的一行，判定结果与用户所见一致。
    /// 反过来，间奏时所有行齐平、中位数随之抬高，倍数达不到门槛，照样拒绝判定。
    ///
    /// 门槛按实测分布标定（2026-11-24，Apple Music 1.1792 浅色主题，<c>UiaProbe --highlight-ab</c>，45 秒约 105 次采样）：
    ///   稳定高亮   1.99 – 2.01（几乎不动：非当前行的深度全是 105–106，当前行 211）
    ///   换行过渡   1.82 – 1.93
    ///   确实无高亮 1.01 – 1.03（鼠标压着当前行、句间）
    /// 门槛取 1.5，落在无高亮与过渡态之间。同一批截图上旧判据（标准差）在 1.7 下只判出 70 次、新判据 97 次。
    ///
    /// 旧判据（标准差，门槛 1.7）在 1.1540 深色主题下标定过：稳定 3.0–4.5、过渡 2.0–2.6、无高亮 1.1–1.35；
    /// 1.1792 起它的比值掉到 1.2–2.1、短句常常凑不到，详见 <see cref="MeasureInkDepth"/>。
    /// </summary>
    internal const double RequiredMedianRatio = 1.5;

    /// <summary>深度绝对下限（亮度级），挡掉整块都是平的（截到一片空白、歌词整体淡出）的情况。实测非当前行也有 105。</summary>
    internal const double MinInkDepth = 16.0;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint nFlags);

    /// <summary>最近一次判定的内部量，供诊断日志使用。</summary>
    public string LastDiagnostic { get; private set; } = "尚未运行";

    /// <summary>上一次采信的行号。悬停造成判定失灵时用它兜底。</summary>
    private int _confirmed = -1;

    private string _fingerprint = string.Empty;

    /// <summary>按行号的连续性挑（换句那一拍判到远处的那种错判，见 <see cref="HighlightContinuity"/>）。</summary>
    private readonly HighlightContinuity _continuity = new();

    /// <summary>最近一次 <see cref="Analyze"/> 里自己过了门槛的行（不只是最深那一行）。</summary>
    private readonly HashSet<int> _passing = [];

    /// <summary>最近一次 <see cref="Analyze"/> 量到的每一行的墨色深度（指针压着的那一行不量）。</summary>
    private readonly Dictionary<int, double> _depths = [];

    /// <summary>每次认出新的一句时记下 Apple Music 换句落在哪个区间里（歌词条的逐字起点用，见 <see cref="LineOnsetObserver"/>）。</summary>
    private readonly LineOnsetObserver _onsets = new();

    /// <summary>
    /// 最近一次 <see cref="Detect"/> 采信的那一句是在哪个区间里开始唱的；判不出时是 null。
    /// 调用方紧接着 <see cref="Detect"/> 在同一个线程上读（<see cref="LyricHost.Capture"/>）。
    /// </summary>
    public LineOnset? LastOnset { get; private set; }

    /// <summary>
    /// 译文即将落笔那片区域的实际背景色（高亮行正下方的行间空档）。
    /// 自适应配色靠它决定用深字还是浅字 —— 没有它就只能瞎猜，
    /// 而歌词页背景是随专辑封面变化的渐变色，猜必然出错。
    /// </summary>
    public (byte R, byte G, byte B)? LastBackground { get; private set; }

    private Bitmap? _bitmap;
    private int _bitmapWidth;
    private int _bitmapHeight;
    private bool _disposed;

    /// <summary>
    /// 找出快照里正在高亮的那一行，返回其下标；无法明确判定时返回 -1。
    /// </summary>
    /// <param name="hoveredIndex">
    /// 鼠标指针正压着的行；-1 表示指针不在歌词面板里。这一行会被排除在竞争之外。
    /// </param>
    /// <param name="afterJump">
    /// 刚发生过跳转（点击歌词 / 拖进度条 / 切歌）。此时上一次的结论已经作废，
    /// 不能再拿它兜底 —— 宁可这一帧不显示，也不能把跳转前那句留在屏幕上。
    /// </param>
    /// <param name="overlays">浮在歌词上的按钮（屏幕坐标），量深浅时抠掉。见 <see cref="LyricOverlays"/>。</param>
    public int Detect(
        nint hwnd, LyricSnapshot snapshot, int hoveredIndex, bool afterJump, IReadOnlyList<System.Windows.Rect>? overlays = null)
    {
        LastOnset = null;
        if (_disposed || !snapshot.HasLyrics)
        {
            LastDiagnostic = "无歌词";
            _confirmed = -1;
            _continuity.Reset();
            _onsets.Reset();
            return -1;
        }

        // 换歌了就把上一首的行号丢掉，绝不跨曲沿用。
        if (snapshot.DocFingerprint != _fingerprint)
        {
            _fingerprint = snapshot.DocFingerprint;
            _confirmed = -1;
            _continuity.Reset();
            _onsets.Reset();
        }

        if (!Win32.GetWindowRect(hwnd, out var windowRect) || windowRect.Width <= 0 || windowRect.Height <= 0)
        {
            LastDiagnostic = "取窗口矩形失败";
            return -1;
        }

        var bitmap = EnsureBitmap(windowRect.Width, windowRect.Height);
        if (bitmap is null)
        {
            LastDiagnostic = "位图分配失败";
            return -1;
        }

        // PrintWindow 前后的时刻：画面是这两刻之间的某一刻画的（逐字起点按它算，见 LineOnsetObserver）。
        var startMs = LineOnsetObserver.NowMs();
        if (!Capture(hwnd, bitmap))
        {
            LastDiagnostic = "PrintWindow 失败";
            return -1;
        }

        var endMs = LineOnsetObserver.NowMs();
        var detected = Analyze(bitmap, windowRect, snapshot, hoveredIndex, overlays);

        // 最深的那一行离上一次采信的那一行太远时不马上信（滚动、悬停改样式时会判到别处，见 HighlightContinuity）。
        detected = _continuity.Choose(
            detected, _passing.Contains, afterJump, PointerInPanel(snapshot), Environment.TickCount64, out var note);
        if (note is not null) LastDiagnostic += "｜" + note;

        // 只有一种情况值得兜底：**指针正压着当前显示的那一行**，其余行本来就都是暗的，
        // 于是判不出来。这时候把结论撤掉再闪回来就是用户看到的"跳回"。
        //
        // 换成指针压着别的行，判不出来就是真判不出来（比如唱到了指针底下那一行，
        // 它被排除了），那就宁可不显示 —— 绝不能把上一句留在屏幕上冒充这一句。
        if (detected < 0 && hoveredIndex >= 0 && hoveredIndex == _confirmed && !afterJump)
        {
            LastDiagnostic += "｜悬停中，维持上一行 " + _confirmed;
            detected = _confirmed;
        }

        _confirmed = detected;
        LastOnset = _onsets.Observe(detected, DepthOf, afterJump, startMs, endMs);
        return detected;
    }

    private double DepthOf(int line) => _depths.TryGetValue(line, out var depth) ? depth : double.NaN;

    /// <summary>
    /// 指针压着哪一行。不在面板里返回 -1。
    /// 坐标都是物理像素：UIA 给的矩形和 GetCursorPos 本来就在同一坐标系。
    /// </summary>
    public static int HoveredLine(LyricSnapshot snapshot)
    {
        if (!Win32.GetCursorPos(out var point)) return -1;
        return LineAt(snapshot, point.X, point.Y);
    }

    /// <summary>指针在不在歌词面板里（压没压着某一行都算）。跳行只在指针不在面板里时才认，见 <see cref="HighlightContinuity"/>。</summary>
    private static bool PointerInPanel(LyricSnapshot snapshot) =>
        !snapshot.PanelRect.IsEmpty
        && Win32.GetCursorPos(out var point)
        && snapshot.PanelRect.Contains(point.X, point.Y);

    /// <summary>
    /// 屏幕上这一点压着哪一行（物理像素），没有返回 -1。按 <see cref="LyricLine.HitRect"/> 判（逐字歌词是整个行按钮，
    /// 包括底下那行小字 —— Apple Music 的悬停样式就是按整个按钮改的），没有就按 <see cref="LyricLine.Rect"/>。
    /// </summary>
    internal static int LineAt(LyricSnapshot snapshot, double x, double y)
    {
        if (snapshot.PanelRect.IsEmpty) return -1;
        if (!snapshot.PanelRect.Contains(x, y)) return -1;

        foreach (var line in snapshot.Lines)
        {
            if (!line.IsVisible) continue;
            var hit = line.HitRect.IsEmpty ? line.Rect : line.HitRect;
            if (hit.Contains(x, y)) return line.Index;
        }

        return -1;
    }

    /// <summary>窗口尺寸不变时复用位图，避免每次轮询都分配几 MB。</summary>
    private Bitmap? EnsureBitmap(int width, int height)
    {
        if (_bitmap is not null && _bitmapWidth == width && _bitmapHeight == height) return _bitmap;

        _bitmap?.Dispose();
        try
        {
            _bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            _bitmapWidth = width;
            _bitmapHeight = height;
            return _bitmap;
        }
        catch (Exception ex) when (ex is ArgumentException or OutOfMemoryException)
        {
            _bitmap = null;
            return null;
        }
    }

    private bool Capture(nint hwnd, Bitmap bitmap)
    {
        try
        {
            using var graphics = Graphics.FromImage(bitmap);
            var hdc = graphics.GetHdc();
            try
            {
                // PW_RENDERFULLCONTENT 是关键：WinUI3 走 DirectComposition，
                // 不加这个标志抓到的是全黑。实测加上后可以正常取到画面。
                return PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT);
            }
            finally
            {
                graphics.ReleaseHdc(hdc);
            }
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or ArgumentException)
        {
            LastDiagnostic = $"抓取异常：{ex.GetType().Name} {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 逐可见行量墨色深度（<see cref="MeasureInkDepth"/>），交给 <see cref="Decide"/> 挑。
    /// </summary>
    internal int Analyze(
        Bitmap bitmap, Win32.RECT windowRect, LyricSnapshot snapshot, int hoveredIndex,
        IReadOnlyList<System.Windows.Rect>? overlays = null)
    {
        _passing.Clear();
        _depths.Clear();
        BitmapData? data = null;
        try
        {
            data = bitmap.LockBits(
                new Rectangle(0, 0, bitmap.Width, bitmap.Height),
                ImageLockMode.ReadOnly,
                PixelFormat.Format32bppArgb);

            var depths = new List<(int Index, double Depth)>(snapshot.Lines.Count);
            foreach (var line in snapshot.Lines)
            {
                if (!line.IsVisible) continue;

                // 指针底下那一行整行都被 Apple Music 改了样式，它的对比度这一帧
                // 不再说明"它是不是正在唱的那句"。排除掉，让其余行照常竞争 ——
                // 真正在唱的那句只要不在指针底下就仍然赢，指针底下的那句
                // 则永远不会因为被鼠标划过而抢走显示权。
                if (line.Index == hoveredIndex) continue;

                var depth = MeasureInkDepth(data, windowRect, line, overlays);
                depths.Add((line.Index, depth));
                _depths[line.Index] = depth;
            }

            var verdict = Decide(depths, snapshot.Lines.Count, hoveredIndex);
            _passing.Clear();
            foreach (var index in verdict.Passing) _passing.Add(index);
            if (verdict.Ranked) SampleBackdrop(data, windowRect, snapshot, verdict.Best);
            LastDiagnostic = verdict.Diagnostic;
            return verdict.Chosen;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            LastDiagnostic = $"分析异常：{ex.GetType().Name}";
            return -1;
        }
        finally
        {
            if (data is not null) bitmap.UnlockBits(data);
        }
    }

    /// <summary>
    /// 一次判定的结论。<see cref="Chosen"/> 是采信的行（-1 = 判不出）；<see cref="Best"/> 是最深的那行，
    /// 不管采不采信；<see cref="Ranked"/> = 走到了「与中位数比」那一步（只有那时才去采样高亮行下面的背景色，与原来一致）。
    /// <see cref="Passing"/> = 自己过了门槛的每一行（按与中位数比的那一步算；没走到那一步时只有被采信的那一行）——
    /// 最深的那一行离上一次太远时，<see cref="HighlightContinuity"/> 拿它看下一行 / 上一行够不够格。
    /// </summary>
    internal readonly record struct Verdict(int Chosen, int Best, bool Ranked, string Diagnostic)
    {
        public IReadOnlyList<int> Passing { get; init; } = Chosen >= 0 ? [Chosen] : [];
    }

    /// <summary>
    /// 从每一可见行的墨色深度里挑出当前行。纯函数，测试直接打它。
    /// 指针底下那一行调用方已经排除过了，<paramref name="hoveredIndex"/> 只用来写诊断。
    /// </summary>
    internal static Verdict Decide(IReadOnlyList<(int Index, double Depth)> depths, int totalLines, int hoveredIndex)
    {
        if (depths.Count == 0) return new Verdict(-1, -1, false, $"无可见行（共 {totalLines} 行）");

        var best = depths[0];
        foreach (var entry in depths)
        {
            if (entry.Depth > best.Depth) best = entry;
        }

        if (best.Depth < MinInkDepth)
        {
            return new Verdict(-1, best.Index, false, $"最深 {best.Depth:F0} 低于下限 {MinInkDepth}");
        }

        // 可见行太少时中位数没有统计意义，只能靠绝对门槛，已在上面判过。
        if (depths.Count < 3)
        {
            return new Verdict(best.Index, best.Index, false, $"可见行仅 {depths.Count} 个，直接采信行 {best.Index}");
        }

        var sorted = depths.Select(d => d.Depth).OrderBy(d => d).ToArray();
        var median = sorted[sorted.Length / 2];

        // 中位数接近 0 说明除高亮行外全是纯背景，那高亮行更加确凿。
        if (median <= 0.01)
        {
            return new Verdict(best.Index, best.Index, false, $"中位数为 0，采信行 {best.Index}");
        }

        var ratio = best.Depth / median;
        var diagnostic =
            $"可见 {depths.Count} 行，最深={best.Depth:F0}(行{best.Index}) 中位={median:F0} " +
            $"比值={ratio:F2} 门槛={RequiredMedianRatio}"
            + (hoveredIndex >= 0 ? $" 已排除悬停行 {hoveredIndex}" : string.Empty);

        var passing = new List<int>();
        foreach (var entry in depths)
        {
            if (entry.Depth >= MinInkDepth && entry.Depth / median >= RequiredMedianRatio) passing.Add(entry.Index);
        }

        return new Verdict(ratio >= RequiredMedianRatio ? best.Index : -1, best.Index, true, diagnostic) { Passing = passing };
    }

    /// <summary>
    /// 采样高亮行正下方那条空档的背景色，也就是译文将要覆盖的位置。
    /// 取中位数而非均值：空档里可能残留下一行歌词的笔画，中位数不受这些离群点影响。
    /// </summary>
    private unsafe void SampleBackdrop(
        BitmapData data, Win32.RECT windowRect, LyricSnapshot snapshot, int currentIndex)
    {
        LastBackground = null;
        if (currentIndex < 0 || currentIndex >= snapshot.Lines.Count) return;

        var line = snapshot.Lines[currentIndex];
        if (!line.IsVisible) return;

        var x0 = Math.Max(0, (int)Math.Round(line.Rect.Left) - windowRect.Left);
        var x1 = Math.Min(data.Width, x0 + (int)Math.Round(line.Rect.Width));
        var y0 = Math.Max(0, (int)Math.Round(line.Rect.Bottom) - windowRect.Top);
        var y1 = Math.Min(data.Height, y0 + 24);
        if (x1 <= x0 || y1 <= y0) return;

        var reds = new List<byte>();
        var greens = new List<byte>();
        var blues = new List<byte>();

        var basePtr = (byte*)data.Scan0;
        for (var y = y0; y < y1; y += 2)
        {
            var row = basePtr + ((long)y * data.Stride);
            for (var x = x0; x < x1; x += 4)
            {
                var pixel = row + ((long)x * 4);
                blues.Add(pixel[0]);
                greens.Add(pixel[1]);
                reds.Add(pixel[2]);
            }
        }

        if (reds.Count < 8) return;

        reds.Sort();
        greens.Sort();
        blues.Sort();
        LastBackground = (reds[reds.Count / 2], greens[greens.Count / 2], blues[blues.Count / 2]);
    }

    /// <summary>
    /// 墨色深度：这一行最深的那一小撮笔画离背景多远 —— 背景取这一行的亮度中位数（字是稀疏的，中位数落在背景上），
    /// 深的一端取第 <see cref="InkPercent"/> 百分位、浅的一端取 100 − 它，两个方向取大的（浅色主题是黑字、深色主题是白字）。
    ///
    /// 和标准差的区别：标准差跟「这一行有多少墨」成正比，一句很短的实色字可能比不过一句很长的淡色字；
    /// 深度只看最深的笔画有多深，跟字数无关。Apple Music 1.1792 浅色主题下实测（2026-11-21，<c>UiaProbe --pixels</c>）：
    /// 非当前行的 P95−P05 全都正好 107、当前行 213；而标准差 32–41 对 75，短句（6 个字）当前行的标准差常常凑不到中位数的 1.7 倍，
    /// 40 秒里 16、17、18 三句一次都没判出来。
    /// </summary>
    /// <param name="overlays">浮在歌词上的按钮（屏幕坐标）：落在里面的像素不量，它的图标和当前行一样黑。</param>
    public static unsafe double MeasureInkDepth(
        BitmapData data, Win32.RECT windowRect, LyricLine line, IReadOnlyList<System.Windows.Rect>? overlays = null)
    {
        var x0 = Math.Max(0, (int)Math.Round(line.Rect.Left) - windowRect.Left);
        var y0 = Math.Max(0, (int)Math.Round(line.Rect.Top) - windowRect.Top);
        var x1 = Math.Min(data.Width, x0 + (int)Math.Round(line.Rect.Width));
        var y1 = Math.Min(data.Height, y0 + (int)Math.Round(line.Rect.Height));
        if (x1 <= x0 || y1 <= y0) return 0;

        // 绝大多数行一块都碰不到，下面那层判断只在碰到的那一两行上跑。
        var holes = overlays?
            .Select(o => (
                Left: (int)Math.Floor(o.Left) - windowRect.Left, Top: (int)Math.Floor(o.Top) - windowRect.Top,
                Right: (int)Math.Ceiling(o.Right) - windowRect.Left, Bottom: (int)Math.Ceiling(o.Bottom) - windowRect.Top))
            .Where(o => o.Left < x1 && o.Right > x0 && o.Top < y1 && o.Bottom > y0)
            .ToArray() ?? [];

        var histogram = stackalloc int[256];
        var basePtr = (byte*)data.Scan0;
        var count = 0;

        // 与标准差同样隔行隔列抽样。
        for (var y = y0; y < y1; y += 2)
        {
            var row = basePtr + ((long)y * data.Stride);
            for (var x = x0; x < x1; x += 2)
            {
                var hidden = false;
                foreach (var hole in holes) hidden |= x >= hole.Left && x < hole.Right && y >= hole.Top && y < hole.Bottom;
                if (hidden) continue;

                var pixel = row + ((long)x * 4);
                var luminance = (int)((0.0722 * pixel[0]) + (0.7152 * pixel[1]) + (0.2126 * pixel[2]) + 0.5);
                histogram[Math.Clamp(luminance, 0, 255)]++;
                count++;
            }
        }

        if (count < 16) return 0;

        var low = Percentile(histogram, count, InkPercent);
        var median = Percentile(histogram, count, 50);
        var high = Percentile(histogram, count, 100 - InkPercent);
        return Math.Max(median - low, high - median);
    }

    /// <summary>
    /// 深度取最深的百分之几。短句（两三个字）在 318 宽的行框里墨只占几个百分点，取得太宽会落到笔画边缘的抗锯齿上，
    /// 取得太窄会被单个噪点带偏。
    /// </summary>
    public const double InkPercent = 2;

    private static unsafe int Percentile(int* histogram, int count, double percent)
    {
        var target = (long)Math.Ceiling(count * percent / 100.0);
        long seen = 0;
        for (var value = 0; value < 256; value++)
        {
            seen += histogram[value];
            if (seen >= target) return value;
        }

        return 255;
    }

    /// <summary>
    /// 用亮度标准差衡量一行的对比度 —— 2026-11-24 之前的判据，现在**不参与判定**，
    /// 只留给 <c>UiaProbe --highlight-ab</c> 当对照（Apple Music 再改样式时拿两种判据比同一批截图）。
    /// 当前行是实色文字压在平滑背景上，标准差高；被调淡的行接近纯背景，标准差低。
    /// 走 LockBits 直接读内存 —— GetPixel 逐点调用慢两个数量级，撑不起轮询。
    /// </summary>
    public static unsafe double MeasureContrast(BitmapData data, Win32.RECT windowRect, LyricLine line)
    {
        var x0 = Math.Max(0, (int)Math.Round(line.Rect.Left) - windowRect.Left);
        var y0 = Math.Max(0, (int)Math.Round(line.Rect.Top) - windowRect.Top);
        var x1 = Math.Min(data.Width, x0 + (int)Math.Round(line.Rect.Width));
        var y1 = Math.Min(data.Height, y0 + (int)Math.Round(line.Rect.Height));
        if (x1 <= x0 || y1 <= y0) return 0;

        var basePtr = (byte*)data.Scan0;
        double sum = 0;
        double sumSquares = 0;
        var count = 0;

        // 隔行隔列抽样：文字笔画远宽于 2 像素，精度足够，代价减到四分之一。
        for (var y = y0; y < y1; y += 2)
        {
            var row = basePtr + ((long)y * data.Stride);
            for (var x = x0; x < x1; x += 2)
            {
                var pixel = row + ((long)x * 4);
                // 32bppArgb 在内存里是 BGRA 顺序
                double luminance = (0.0722 * pixel[0]) + (0.7152 * pixel[1]) + (0.2126 * pixel[2]);
                sum += luminance;
                sumSquares += luminance * luminance;
                count++;
            }
        }

        if (count < 16) return 0;

        var mean = sum / count;
        var variance = (sumSquares / count) - (mean * mean);
        return variance <= 0 ? 0 : Math.Sqrt(variance);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _bitmap?.Dispose();
        _bitmap = null;
    }
}
