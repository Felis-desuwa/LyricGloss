using System.IO;
using System.Diagnostics;
using System.Windows;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;

namespace UiaProbe;

/// <summary>
/// P0 诊断工具：对真实运行的 Apple Music 验证选择器、宿主仲裁与采集性能。
/// Apple Music 版本更新后若插件失灵，先跑这个工具定位是哪一层失配。
///
/// 用法：
///   UiaProbe                 一次性报告
///   UiaProbe --watch         持续跟踪当前高亮行（观察切歌、点击跳转的响应）
///   UiaProbe --bench         采集性能基准（带缓存 vs 不带缓存）
///   UiaProbe --dump          逐行结构转储 + 断言（树顺序、可见性、高亮行位置）
///   UiaProbe --stale         对比缓存读取与实时读取，判定 CurrentLine 是否滞后
///   UiaProbe --attrs         检查 TextPattern 是否暴露字重/颜色（备用判定路径）
///   UiaProbe --props         在可见行之间做属性差分，寻找高亮信号
///   UiaProbe --pixels        抓取窗口像素，按亮度识别高亮行
///   UiaProbe --smtc          SMTC 字段与专辑封面（不需要歌词页打开）
///   UiaProbe --seekscan      拖动进度条之后还读不读得到高亮（会动你的播放位置，跑完拖回）
///   UiaProbe --apple-cache   只扫 Apple Music 本机歌词缓存（ttmlLyrics*），报计数与耗时；不碰 Apple Music
///   UiaProbe --chorus-eval   再对上 cache.db 副本：采信闸、银标准上的副歌 P/R/F 与段落对齐、时间基准差、
///                            时间轴残差（改前改后）与「用 TTML 补时间轴」的留一法回放；只打印数字
///   UiaProbe --show-text     输出歌词原文，默认只输出长度与首二字
/// </summary>
internal static class Program
{
    private static bool _showText;

    /// <summary>跟踪模式持续时长。</summary>
    private const int WatchSeconds = 45;

    [STAThread]
    private static int Main(string[] args)
    {
        // UIA 跨进程调用在 MTA 下明显更快且不会被 STA 消息泵串行化。
        var exitCode = 0;
        var thread = new Thread(() => exitCode = Run(args), 1024 * 1024);
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        thread.Join();
        return exitCode;
    }

    private static int Run(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        _showText = args.Contains("--show-text");

        // Log 默认开着、写的是正在跑的 LyricGloss 那份 lyricgloss.log：探针建的仲裁、开的捕获都会往里写，
        // 之后读日志排障的人分不清哪几行是探针写的（2026-11-21 就混进去过一行「[仲裁] 无宿主」）。
        // 探针要说的都打在控制台上。
        LyricGloss.Core.Diagnostics.Log.SetEnabled(false);

        // Apple Music 本机歌词缓存与副歌评估：纯文件 IO，不碰 Apple Music 的进程与窗口 ——
        // 排在建仲裁、枚举窗口之前，跑完直接返回（那之后的一切都会对 Apple Music 做 UIA 调用）。
        if (args.Contains("--chorus-eval")) return ChorusEvalProbe.Run(evaluate: true);
        if (args.Contains("--apple-cache")) return ChorusEvalProbe.Run(evaluate: false);

        var selectorPath = Path.Combine(AppContext.BaseDirectory, "selectors.json");
        var selectors = LyricSelectors.LoadOrDefault(selectorPath);
        var arbiter = new HostArbiter(selectors);

        arbiter.ActiveHostChanged += host =>
            Console.WriteLine($"  [仲裁] 显示权移交 -> {(host?.ToString() ?? "<无>")}");

        Console.WriteLine("=== LyricGloss UIA 探测 ===");
        Console.WriteLine($"选择器来源: {(File.Exists(selectorPath) ? selectorPath : "内置默认值")}");
        Console.WriteLine();

        // SMTC 既不依赖歌词页打开，也不依赖窗口可见 —— 所以它排在窗口检查之前。
        // "Apple Music 在放歌但窗口最小化"正是歌词条模式最关心的那个场景，
        // 要能在那个状态下验封面拿不拿得到。
        // 频谱那两个探测不碰 Apple Music，排在窗口检查之前。
        if (args.Contains("--spectrum-sim")) SpectrumProbe.Sim();
        if (args.Contains("--spectrum-ab")) SpectrumProbe.Ab(20);
        if (args.Contains("--audio-sources")) AudioSourceProbe.Run();
        if (args.Contains("--spectrum-sim") || args.Contains("--spectrum-ab") || args.Contains("--audio-sources")) return 0;

        if (args.Contains("--kick-shape-sim"))
        {
            KickProbe.ShapeSim();
            return 0;
        }

        if (args.Contains("--kick-sim"))
        {
            KickProbe.Sim();
            return 0;
        }

        if (args.Contains("--kick-sim-trace"))
        {
            KickProbe.TraceAccents();
            return 0;
        }

        if (args.Contains("--kick-live"))
        {
            var at = Array.IndexOf(args, "--kick-live");
            KickProbe.Live(at + 1 < args.Length && int.TryParse(args[at + 1], out var s) ? s : 45);
            return 0;
        }

        var smtcOnly = args.Contains("--smtc");
        if (smtcOnly) SmtcProbe.Run(_showText);

        var active = arbiter.Tick();

        if (arbiter.Hosts.Count == 0)
        {
            Console.WriteLine("未找到 Apple Music 窗口。请先启动 Apple Music。");
            return smtcOnly ? 0 : 1;
        }

        ReportHosts(arbiter, selectors);

        if (args.Contains("--panelpath")) PanelPathProbe.Run(arbiter, selectors);
        if (args.Contains("--custody"))
        {
            CustodyProbe.Run(selectors, args.Contains("--custody-invoke"), args.Contains("--custody-min"),
                args.Contains("--custody-open"));
        }
        if (args.Contains("--dump")) TreeDump.Run(selectors);
        if (args.Contains("--stale")) StalenessCheck.Run(selectors);
        if (args.Contains("--attrs")) TextAttributes.Run(selectors);
        if (args.Contains("--props")) PropertyMatrix.Run(selectors);
        if (args.Contains("--pixels")) PixelProbe.Run(selectors);
        if (args.Contains("--highlight")) HighlightWatch.Run(selectors);
        if (args.Contains("--highlight-ab")) HighlightAbProbe.Run(selectors);
        if (args.Contains("--seekscan")) SeekScanProbe.Run(selectors);
        if (args.Contains("--timing")) LyricMetadataProbe.Run(selectors, _showText);
        if (args.Contains("--fakeclose")) FakeCloseProbe.Run(selectors);
        if (args.Contains("--bench")) Benchmark(arbiter, selectors);
        if (args.Contains("--watch")) Watch(arbiter);

        return active is null ? 2 : 0;
    }

    private static void ReportHosts(HostArbiter arbiter, LyricSelectors selectors)
    {
        Console.WriteLine($"发现 {arbiter.Hosts.Count} 个宿主窗口：");
        foreach (var host in arbiter.Hosts)
        {
            var eligible = host.RefreshEligibility();
            Console.WriteLine();
            Console.WriteLine($"  {host}");
            Console.WriteLine($"    窗口可用   : {host.IsWindowUsable}   (可见={Win32.IsWindowVisible(host.Hwnd)}, 最小化={Win32.IsIconic(host.Hwnd)})");
            Console.WriteLine($"    歌词页打开 : {eligible}");
            if (!eligible) continue;

            Console.WriteLine($"    面板矩形   : {FormatRect(host.PanelRect)}");

            var sw = Stopwatch.StartNew();
            var snapshot = host.Capture();
            sw.Stop();

            Console.WriteLine($"    采集耗时   : {sw.Elapsed.TotalMilliseconds:F1}ms");
            Console.WriteLine($"    歌词行数   : {snapshot.Lines.Count}");
            Console.WriteLine($"    可见行数   : {snapshot.Lines.Count(l => l.IsVisible)}");
            Console.WriteLine($"    高亮行下标 : {snapshot.CurrentIndex}");
            Console.WriteLine($"    文档指纹   : {Short(snapshot.DocFingerprint)}");

            ReportLineGeometry(snapshot);
        }

        Console.WriteLine();
        Console.WriteLine($"仲裁结果（先入为主）: {(arbiter.ActiveHost?.ToString() ?? "<无>")}");
        Console.WriteLine();
    }

    /// <summary>输出行几何：译文要塞进行间空档，必须先确认空档确实存在且稳定。</summary>
    private static void ReportLineGeometry(LyricSnapshot snapshot)
    {
        var visible = snapshot.Lines.Where(l => l.IsVisible).ToList();
        if (visible.Count < 2) return;

        Console.WriteLine("    可见行几何（行间空档决定译文可用高度）：");
        for (var i = 0; i < visible.Count; i++)
        {
            var line = visible[i];
            var gap = i + 1 < visible.Count
                ? visible[i + 1].Rect.Top - line.Rect.Bottom
                : double.NaN;

            var marker = line.IsCurrent ? " <== 高亮" : string.Empty;
            var gapText = double.IsNaN(gap) ? "  -  " : $"{gap,5:F0}";
            Console.WriteLine(
                $"      [{line.Index,3}] y={line.Rect.Top,6:F0} h={line.Rect.Height,4:F0} 下方空档={gapText}  {Mask(line.Text)}{marker}");
        }
    }

    /// <summary>对照实验：证明 CacheRequest 是必需的，而不是过早优化。</summary>
    private static void Benchmark(HostArbiter arbiter, LyricSelectors selectors)
    {
        var host = arbiter.ActiveHost;
        if (host is null || !host.RefreshEligibility())
        {
            Console.WriteLine("基准测试跳过：没有打开歌词页的宿主。");
            return;
        }

        Console.WriteLine("=== 采集性能基准 ===");

        const int warmup = 3;
        const int rounds = 20;

        for (var i = 0; i < warmup; i++) host.Capture();

        var sw = Stopwatch.StartNew();
        for (var i = 0; i < rounds; i++) host.Capture();
        sw.Stop();

        var per = sw.Elapsed.TotalMilliseconds / rounds;
        Console.WriteLine($"  带 CacheRequest : {per:F1}ms/次  （{rounds} 次共 {sw.Elapsed.TotalMilliseconds:F0}ms）");
        // 25ms 是按实测地板定的：托管 UIA 遍历百来个节点就要 ~22ms。
        // 明显超出这个数（例如回到 70ms+）说明 CacheRequest 失效了，那才是真问题。
        Console.WriteLine($"  达标线          : < 25ms/次（托管 UIA 的实际地板约 22ms）");
        Console.WriteLine($"  结论            : {(per < 25 ? "达标" : "偏慢 —— 检查 CacheRequest 是否生效")}");
        Console.WriteLine();
    }

    /// <summary>
    /// 持续跟踪模式。用来肉眼验证两件事：
    /// 切歌时指纹变化、点击歌词跳转时高亮行是否立刻跟上（不提前、不滞后）。
    /// </summary>
    /// <summary>
    /// 持续跟踪模式。核心目的是关联"Apple Music 是否前台"与"CurrentLine 是否存在"，
    /// 判断高亮标记是否依赖窗口焦点 —— 这决定了失焦时能否继续显示译文。
    /// </summary>
    private static void Watch(HostArbiter arbiter)
    {
        Console.WriteLine("=== 跟踪模式 ===");
        Console.WriteLine("时间          前台窗口        宿主        高亮  可见区间   采集");
        Console.WriteLine("------------  --------------  ----------  ----  ---------  ------");

        var lastKey = string.Empty;
        var deadline = DateTime.UtcNow.AddSeconds(WatchSeconds);

        while (DateTime.UtcNow < deadline)
        {
            var host = arbiter.Tick();
            var foreground = DescribeForeground(arbiter);

            if (host is null)
            {
                Log(foreground, "<无宿主>", -1, "-", 0);
                Thread.Sleep(500);
                continue;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var snapshot = host.Capture();
            sw.Stop();

            var visible = snapshot.Lines.Where(l => l.IsVisible).Select(l => l.Index).ToList();
            var range = visible.Count == 0 ? "-" : $"{visible[0]}..{visible[^1]}";
            var key = $"{foreground}|{host.Kind}|{snapshot.CurrentIndex}|{range}";

            if (key != lastKey)
            {
                Log(foreground, host.Kind.ToString(), snapshot.CurrentIndex, range, sw.Elapsed.TotalMilliseconds);
                lastKey = key;
            }

            Thread.Sleep(300);
        }

        Console.WriteLine("跟踪结束。");
    }

    private static void Log(string foreground, string host, int current, string range, double ms)
    {
        var mark = current < 0 ? "  无" : $"{current,4}";
        Console.WriteLine($"{Now()}  {foreground,-14}  {host,-10}  {mark}  {range,-9}  {ms,5:F1}ms");
    }

    /// <summary>前台窗口属于哪个宿主；不属于任何宿主则标为"其他程序"。</summary>
    private static string DescribeForeground(HostArbiter arbiter)
    {
        var foreground = Win32.GetForegroundWindow();
        foreach (var host in arbiter.Hosts)
        {
            if (host.Hwnd == foreground) return host.Kind == HostKind.MainWindow ? "AM主窗口" : "AM迷你播放器";
        }

        return "其他程序";
    }

    private static string Now() => DateTime.Now.ToString("HH:mm:ss.fff");

    private static string Short(string s) => s.Length <= 12 ? s : s[..12];

    private static string FormatRect(Rect r) =>
        r.IsEmpty ? "<空>" : $"({r.Left:F0},{r.Top:F0} {r.Width:F0}x{r.Height:F0})";

    /// <summary>
    /// 默认只输出长度与首二字。诊断需要的是"行有没有对上、边界在哪里"，
    /// 不需要歌词原文，日志里也不该留整首歌。--show-text 供本机排障时使用。
    /// </summary>
    private static string Mask(string text)
    {
        if (_showText) return $"\"{text}\"";
        if (text.Length == 0) return "<空行>";
        var head = text.Length > 2 ? text[..2] : text;
        return $"[{text.Length}字 起始\"{head}\"]";
    }
}
