using System.Windows;
using System.Windows.Automation;
using LyricGloss.Core.Lyrics;

namespace LyricGloss.Core.Interop;

public enum HostKind
{
    MainWindow,
    MiniPlayer,
}

/// <summary>
/// 一个可能显示歌词的 Apple Music 顶层窗口。
///
/// 实测主窗口与迷你播放器使用完全相同的 AutomationId 体系
/// （TimeBasedLyrics / Line / CurrentLine），因此这一个类同时覆盖两者。
///
/// 每个宿主独立持有自己的面板引用与快照 —— 实测两窗口的行数可能不一致（58 vs 57），
/// 绝不能共用快照。
/// </summary>
public sealed class LyricHost : IDisposable
{
    private readonly LyricSelectors _selectors;

    /// <summary>
    /// 高亮行判定器。UIA 完全不提供可用的高亮信号（详见 HighlightDetector 的说明），
    /// 因此每个宿主各自持有一个，通过读取自己窗口的渲染像素来判定。
    /// </summary>
    private readonly HighlightDetector _highlight = new();

    private AutomationElement? _panel;
    private readonly PanelSearchBackoff _panelSearch = new();

    /// <summary>浮在歌词上的按钮从谁的子节点里找（面板的上一层），以及上一次读到的那几块。见 <see cref="LyricOverlays"/>。</summary>
    private AutomationElement? _overlayParent;
    private AutomationElement? _overlayPanel;

    /// <summary>上一次读到的、浮在歌词上的按钮（屏幕坐标）。</summary>
    public IReadOnlyList<Rect> Overlays { get; private set; } = [];

    public LyricHost(nint hwnd, AutomationElement window, HostKind kind, string title, LyricSelectors selectors)
    {
        Hwnd = hwnd;
        Window = window;
        Kind = kind;
        Title = title;
        _selectors = selectors;
    }

    public nint Hwnd { get; }
    public AutomationElement Window { get; }
    public HostKind Kind { get; }
    public string Title { get; }

    /// <summary>最近一次成功采集的快照。宿主失格时会被清空。</summary>
    public LyricSnapshot Snapshot { get; private set; } = LyricSnapshot.Empty;

    /// <summary>最近一次高亮判定的内部量，供诊断日志使用。</summary>
    public string HighlightDiagnostic => _highlight.LastDiagnostic;

    /// <summary>最近一次采集里，UIA 遍历与像素判定各花了多少毫秒。用于定位卡顿。</summary>
    public long LastEligibilityMs { get; private set; }

    public long LastUiaMs { get; private set; }

    public long LastPixelMs { get; private set; }

    /// <summary>
    /// 本拍查找歌词面板花了多少毫秒；0 表示这一拍复用了缓存的面板引用，没有搜索。
    ///
    /// 面板找不到时 <see cref="_panel"/> 一直是 null，于是每一拍都要对整个窗口重做一次
    /// TreeScope.Descendants 搜索。仲裁偶尔要 500ms 的钱多半就花在这里，
    /// 单独量出来才能分清"接班窗口还没出现"和"搜它太慢"。
    /// </summary>
    public long LastPanelSearchMs { get; private set; }

    /// <summary>本拍面板是怎么找的（沿路径 / 父节点下补找 / 迷你播放器整窗）。</summary>
    public string LastPanelSearchHow { get; private set; } = string.Empty;

    /// <summary>译文落笔区域的实际背景色，供自适应配色使用。</summary>
    public (byte R, byte G, byte B)? Backdrop => _highlight.LastBackground;

    /// <summary>窗口本身是否可用：句柄有效、可见、未最小化。</summary>
    public bool IsWindowUsable =>
        Hwnd != 0
        && Win32.IsWindow(Hwnd)
        && Win32.IsWindowVisible(Hwnd)
        && !Win32.IsIconic(Hwnd);

    /// <summary>
    /// 宿主是否合格 —— 仲裁的唯一判据：窗口可用 且 歌词面板存在且有可用矩形。
    /// 注意这里不要求存在 CurrentLine：间奏期间 CurrentLine 会短暂消失，
    /// 那时不应该把显示权拱手让给另一个窗口。
    /// </summary>
    public bool IsEligible { get; private set; }

    public Rect PanelRect { get; private set; } = Rect.Empty;

    /// <summary>最近一次判定不合格的原因。移交诊断用。</summary>
    public string IneligibleReason { get; private set; } = string.Empty;

    /// <summary>
    /// Apple Music 在这个窗口的歌词页上写着「此歌曲的歌词不可用」时，就是那句话；否则空串。
    /// 只有真的沿路径看过、看见了才会有；最小化、面板在、看不见了都会清掉。
    /// </summary>
    public string UnavailableNotice { get; private set; } = string.Empty;

    /// <summary>
    /// 上一次**亲眼确认**那句提示的时刻（<c>Environment.TickCount64</c>）。
    ///
    /// 用的人要拿它跟「换歌的时刻」比：退避期间不重看，这个值可能是上一首时看到的 ——
    /// 从没词的一首切到另一首时，不比时间就会把上一首的结论安到这一首头上。
    /// </summary>
    public long UnavailableObservedMs { get; private set; }

    private const string NoPanelReason = "找不到歌词面板（歌词页未打开）";
    private const string UnavailableReason = "Apple Music 显示这首没有歌词";

    /// <summary>
    /// 只做轻量合格性检查，不采集全部歌词行。
    /// 用于非活动宿主与低频巡检，避免为了仲裁而付出整树遍历的代价。
    /// </summary>
    public bool RefreshEligibility()
    {
        LastPanelSearchMs = 0;

        if (!IsWindowUsable)
        {
            UnavailableNotice = string.Empty;
            IneligibleReason = !Win32.IsWindow(Hwnd) ? "窗口已销毁"
                : !Win32.IsWindowVisible(Hwnd) ? "窗口不可见"
                : Win32.IsIconic(Hwnd) ? "窗口已最小化"
                : "窗口不可用";
            Invalidate();
            return false;
        }

        // **Apple Music 卡死时一个 UIA / PrintWindow 调用都不要发。**
        // 这两样都要在它自己的 UI 线程上执行，卡死时我们这边会一直等到超时 ——
        // 实测 2026-09-12：它卡住的那一分多钟里，一次 Discover 在 UIA 里等了 98758ms。
        // 等待本身不伤它，但那段时间采集线程什么都干不了，而它一缓过来就要先处理
        // 我们积压的请求。IsHungAppWindow 只读内核状态、不发消息，自己不会被卡住。
        //
        // 刻意**不丢面板引用**（不走 Invalidate 里清 _panel 的那条路）：它缓过来的
        // 下一拍就能直接接回来，不用再付一次整窗面板搜索。
        if (Win32.IsHungAppWindow(Hwnd))
        {
            IsEligible = false;
            IneligibleReason = "Apple Music 没有响应";
            return false;
        }

        try
        {
            if (_panel is null)
            {
                var now = Environment.TickCount64;

                // 节流中：不搜，结论与"搜了没找到"一样。原因文案刻意保持同一句 ——
                // 两句交替出现的话，仲裁那条"无宿主"去重会被打断，日志每拍刷一行。
                if (!_panelSearch.MayAttempt(now))
                {
                    // 上一次看到的结论沿用到下一次真的去看 —— 两种原因交替写的话仲裁那条日志的去重会被打断。
                    IneligibleReason = UnavailableNotice.Length > 0 ? UnavailableReason : NoPanelReason;
                    Invalidate();
                    return false;
                }

                var search = System.Diagnostics.Stopwatch.StartNew();

                // **不能再用 UiaLyricsReader.FindPanel**：面板不在的时候它会把整个窗口从头走到尾，
                // 实测会把 Apple Music 的界面线程拖进死循环、再也不恢复。见 PanelLocator。
                _panel = PanelLocator.Find(Window, Kind, _selectors, PanelPathStore.Shared, out var how, out var unavailable);
                LastPanelSearchMs = search.ElapsedMilliseconds;
                LastPanelSearchHow = how;
                if (_panel is null)
                {
                    if (unavailable.Length > 0)
                    {
                        UnavailableNotice = unavailable;
                        UnavailableObservedMs = now;
                        _panelSearch.OnUnavailable(now);
                        IneligibleReason = UnavailableReason;
                    }
                    else
                    {
                        UnavailableNotice = string.Empty;
                        _panelSearch.OnMissing(now);
                        IneligibleReason = NoPanelReason;
                    }

                    Invalidate();
                    return false;
                }

                UnavailableNotice = string.Empty;
                _panelSearch.OnFound();
            }

            var rect = _panel.Current.BoundingRectangle;
            if (rect.IsEmpty || double.IsInfinity(rect.Width) || rect.Width <= 0 || rect.Height <= 0)
            {
                // 面板还在树里但已不渲染 —— 歌词页刚被关闭，或者切歌正在重建。
                // 丢弃引用，但先别急着重搜：见 PanelSearchBackoff。
                _panel = null;
                UnavailableNotice = string.Empty;
                _panelSearch.OnPanelLost(Environment.TickCount64);
                IneligibleReason = "歌词面板矩形为空（歌词页刚关闭）";
                Invalidate();
                return false;
            }

            PanelRect = rect;
            IsEligible = true;
            IneligibleReason = string.Empty;
            return true;
        }
        catch (Exception ex) when (UiaLyricsReader.IsTransientUiaFailure(ex))
        {
            _panel = null;
            UnavailableNotice = string.Empty;
            _panelSearch.OnMissing(Environment.TickCount64);
            IneligibleReason = $"UIA 调用失败：{ex.GetType().Name}";
            Invalidate();
            return false;
        }
    }

    /// <summary>采集一次完整快照。仅对活动宿主调用。</summary>
    /// <param name="afterJump">刚发生过跳转，判定不得沿用上一次的结论。</param>
    public LyricSnapshot Capture(bool afterJump = false)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();

        if (!RefreshEligibility())
        {
            LastEligibilityMs = clock.ElapsedMilliseconds;
            LastUiaMs = 0;
            LastPixelMs = 0;
            Snapshot = LyricSnapshot.Empty;
            return Snapshot;
        }

        LastEligibilityMs = clock.ElapsedMilliseconds;
        clock.Restart();

        var snapshot = UiaLyricsReader.Capture(_panel!, _selectors);
        if (snapshot.HasLyrics) ReadOverlays(snapshot.PanelRect);
        LastUiaMs = clock.ElapsedMilliseconds;
        clock.Restart();
        if (!snapshot.HasLyrics)
        {
            // 面板在、但一行歌词都读不到：歌词页正在关闭或本曲无歌词。
            _panel = null;
            IsEligible = false;
            LastPixelMs = 0;
            Snapshot = snapshot;
            return snapshot;
        }

        // 文本与矩形来自 UIA，高亮行来自渲染像素。两者取自同一时刻，仍是一次原子观测。
        var current = _highlight.Detect(
            Hwnd, snapshot, HighlightDetector.HoveredLine(snapshot), afterJump, Overlays);
        LastPixelMs = clock.ElapsedMilliseconds;
        snapshot = snapshot.WithCurrentIndex(current, _highlight.LastOnset);

        Snapshot = snapshot;
        return snapshot;
    }

    /// <summary>
    /// 这一刻浮在歌词上的按钮。每拍读一次：它跟着窗口大小挪，有的歌没有它，切歌时会消失再出来。
    /// 读不到（那一层正在重建）时接着用上一次的 —— 少抠一拍就是一拍错的歌词。
    /// </summary>
    private void ReadOverlays(Rect panelRect)
    {
        if (!ReferenceEquals(_overlayPanel, _panel))
        {
            _overlayPanel = _panel;
            _overlayParent = null;
            Overlays = [];
        }

        _overlayParent ??= _panel is null ? null : LyricOverlays.ParentOf(_panel);
        if (_overlayParent is null) return;

        if (LyricOverlays.Read(_overlayParent, panelRect) is { } read) Overlays = read;
        else _overlayParent = null;
    }

    /// <summary>宿主失格时清空全部缓存状态，防止陈旧矩形被下一次渲染复用。</summary>
    private void Invalidate()
    {
        IsEligible = false;
        PanelRect = Rect.Empty;
        Snapshot = LyricSnapshot.Empty;
    }

    /// <summary>
    /// 下一拍立刻找面板，不等退避。替用户点开歌词页之后调 —— 不然面板已经出来了，
    /// 退避还让它再等最多 4 秒才去看。
    /// </summary>
    public void SearchPanelNow() => _panelSearch.OnFound();

    public void Dispose() => _highlight.Dispose();

    public override string ToString() => $"{Kind}('{Title}', hwnd=0x{Hwnd:X})";
}
