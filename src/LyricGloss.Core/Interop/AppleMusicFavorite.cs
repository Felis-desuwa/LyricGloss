using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using LyricGloss.Core.Diagnostics;

namespace LyricGloss.Core.Interop;

/// <summary>Apple Music 里此刻这首歌「喜爱」了没有。<see cref="Unknown"/>：读不到（窗口最小化、在迷你播放器里、没开着……）。</summary>
public enum FavoriteState
{
    Unknown,
    No,
    Yes,
}

/// <summary>
/// 读一次「喜爱」的结果。<paramref name="Lcd"/> 是 Apple Music 顶栏正在播放那一块的名字（曲名 + 空格 + 艺人 — 专辑），
/// 用来核对读到的是不是此刻这首（换歌那一瞬它可能还是上一首的）。<paramref name="Why"/> 只在读不到时有，写日志用。
/// </summary>
public readonly record struct FavoriteReading(FavoriteState State, string Lcd, string Why, long ElapsedMs);

/// <summary>
/// Apple Music 自己那颗「喜爱」星：找到它、点它、看它是实心还是空心。
///
/// 实测 2026-09-29（Apple Music 1.6.x，<c>UiaProbe --custody --custody-transport</c>，点过一次再点回来）：
/// <list type="bullet">
///   <item>SMTC 没有「喜爱」这个操作，只能点它界面上那颗星。星在顶栏传输控制带里正在播放那一块（<c>LCD</c>，
///         <c>NamedContainerAutomationPeer</c>）的直接子节点里：<c>Button</c>、类名 <c>Button</c>、**没有 AutomationId**，
///         Name 是本地化的「喜爱」。同一层里另外两个 <c>Button</c> 都有 id（<c>ActionButton</c> / <c>AudioBadgeButton</c>），
///         所以按「类名 Button、id 为空」认；认出不止一个时当找不到，不猜。</item>
///   <item>只有 <c>Invoke</c>，**没有 Toggle，Name 也不随状态变**（喜爱 / 没喜爱都叫「喜爱」），属性里没有任何一样会变。
///         状态只能看画出来的样子：已喜爱是实心星，没喜爱是空心星（描边）。所以读状态 = <c>PrintWindow</c> 整个窗口
///         （与判高亮同一个办法，见 <see cref="HighlightDetector"/>），裁出这颗星，看星心。</item>
///   <item>点一下 28ms 返回，Apple Music 1.5 秒内画成另一个样子；Invoke 同样会顺带授予它「切到前台」的权限，
///         点完前台就被它拿走了（与点歌词按钮同一个坑，还前台要在 UI 线程上做）。</item>
///   <item>100% 缩放下按钮 23×21、星本身约 9×9，空心星中间的洞只有 2×2 左右，正好落在按钮中心略偏上 ——
///         见 <see cref="FavoriteStar.Classify"/>。</item>
/// </list>
/// 这里的方法全是跨进程调用，**只在采集线程上调**，调之前先问过 <c>IsHungAppWindow</c>。
/// </summary>
public static class AppleMusicFavorite
{
    /// <summary>窗口 → 顶栏正在播放那一块（<c>LCD</c>）。前四层与歌词按钮（<see cref="LyricsPageOpener.ButtonPath"/>）相同。</summary>
    public static readonly IReadOnlyList<PanelPathStep> LcdPath =
    [
        new(ControlType.Pane.Id, "Microsoft.UI.Content.DesktopChildSiteBridge", ""),
        new(ControlType.Pane.Id, "InputSiteWindowClass", ""),
        new(ControlType.Custom.Id, "", "NavView"),
        new(ControlType.Group.Id, "LandmarkTarget", "TransportBar"),
        new(ControlType.Group.Id, "NamedContainerAutomationPeer", "LCD"),
    ];

    private const uint PW_RENDERFULLCONTENT = 0x00000002;

    public enum InvokeOutcome
    {
        Pressed,
        NotFound,
        Failed,
    }

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint nFlags);

    /// <summary>沿固定路径找到 LCD 与那颗星。找不到、或者认出不止一颗时返回 null。</summary>
    public static AutomationElement? FindStar(AutomationElement window, out string lcd, out int visited)
    {
        lcd = string.Empty;
        var host = PanelLocator.FollowExact(window, LcdPath, out visited);
        if (host is null) return null;

        var cache = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.ClassNameProperty);
        cache.Add(AutomationElement.AutomationIdProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);

        AutomationElementCollection children;
        try
        {
            lcd = host.Current.Name ?? string.Empty;
            using (cache.Activate()) children = host.FindAll(TreeScope.Children, Condition.TrueCondition);
        }
        catch (Exception ex) when (UiaLyricsReader.IsTransientUiaFailure(ex) || ex is InvalidOperationException)
        {
            return null;
        }

        visited += children.Count;
        AutomationElement? star = null;
        foreach (AutomationElement child in children)
        {
            var c = child.Cached;
            if (c.ControlType != ControlType.Button || c.ClassName != "Button" || c.AutomationId.Length != 0) continue;
            if (star is not null) return null;
            star = child;
        }

        return star;
    }

    /// <summary>点一下那颗星。</summary>
    public static InvokeOutcome Invoke(AutomationElement window, out int visited)
    {
        var star = FindStar(window, out _, out visited);
        if (star is null) return InvokeOutcome.NotFound;

        try
        {
            if (!star.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern)) return InvokeOutcome.Failed;
            ((InvokePattern)pattern).Invoke();
            return InvokeOutcome.Pressed;
        }
        catch (Exception ex) when (UiaLyricsReader.IsTransientUiaFailure(ex) || ex is InvalidOperationException)
        {
            Log.WriteDeduped("[喜爱]", $"点星时 UIA 失败：{ex.GetType().Name}");
            return InvokeOutcome.Failed;
        }
    }

    /// <summary>
    /// 读一次：找到星、让窗口自己画一遍、裁出星看星心。<paramref name="scratch"/> 是调用方复用的整窗位图（尺寸变了会换一张）。
    /// </summary>
    public static FavoriteReading Read(nint hwnd, AutomationElement window, ref Bitmap? scratch)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        if (Win32.IsIconic(hwnd)) return new(FavoriteState.Unknown, string.Empty, "窗口最小化了", clock.ElapsedMilliseconds);

        var star = FindStar(window, out var lcd, out _);
        if (star is null) return new(FavoriteState.Unknown, lcd, "沿路径找不到那颗星", clock.ElapsedMilliseconds);

        System.Windows.Rect rect;
        try
        {
            rect = star.Cached.BoundingRectangle;
        }
        catch (Exception ex) when (UiaLyricsReader.IsTransientUiaFailure(ex) || ex is InvalidOperationException)
        {
            return new(FavoriteState.Unknown, lcd, "星的位置读不到", clock.ElapsedMilliseconds);
        }

        if (rect.IsEmpty || rect.Width < 7 || rect.Height < 7)
        {
            return new(FavoriteState.Unknown, lcd, "星没有画出来", clock.ElapsedMilliseconds);
        }

        if (!Win32.GetWindowRect(hwnd, out var windowRect) || windowRect.Width <= 0 || windowRect.Height <= 0)
        {
            return new(FavoriteState.Unknown, lcd, "读不到窗口矩形", clock.ElapsedMilliseconds);
        }

        // 坐标都是物理像素（本程序 PerMonitorV2，UIA 与 GetWindowRect 同一套），直接相减。
        var x = (int)Math.Round(rect.Left) - windowRect.Left;
        var y = (int)Math.Round(rect.Top) - windowRect.Top;
        var w = (int)Math.Round(rect.Width);
        var h = (int)Math.Round(rect.Height);
        if (x < 0 || y < 0 || x + w > windowRect.Width || y + h > windowRect.Height)
        {
            return new(FavoriteState.Unknown, lcd, "星在窗口外", clock.ElapsedMilliseconds);
        }

        if (scratch is null || scratch.Width != windowRect.Width || scratch.Height != windowRect.Height)
        {
            scratch?.Dispose();
            scratch = new Bitmap(windowRect.Width, windowRect.Height, PixelFormat.Format32bppArgb);
        }

        using (var graphics = Graphics.FromImage(scratch))
        {
            var hdc = graphics.GetHdc();
            try
            {
                if (!PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT))
                {
                    return new(FavoriteState.Unknown, lcd, "PrintWindow 失败", clock.ElapsedMilliseconds);
                }
            }
            finally
            {
                graphics.ReleaseHdc(hdc);
            }
        }

        var data = scratch.LockBits(new Rectangle(x, y, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bytes = new byte[data.Stride * h];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            var state = FavoriteStar.Classify(bytes, w, h, data.Stride);
            return new(state, lcd, state == FavoriteState.Unknown ? "星的样子认不出" : string.Empty, clock.ElapsedMilliseconds);
        }
        finally
        {
            scratch.UnlockBits(data);
        }
    }
}

/// <summary>那颗星画出来是实心还是空心。纯函数，可测。</summary>
public static class FavoriteStar
{
    /// <summary>与底色的亮度差超过这么多才算墨迹（0–255）。</summary>
    public const int InkThreshold = 40;

    /// <summary>
    /// 按钮那一块（BGRA，<paramref name="stride"/> 字节一行）：底色取四个角的中位，
    /// 整块墨迹太少（没画出来、窗口在最小化里截成一片空白）→ 读不到；
    /// 看星心 —— 按钮中心那 3×2 个像素（横向正中、纵向 0.47 处，星形的外接圆心比包围盒中心偏上）：
    /// 实测 100% 缩放下实心星这 6 个全是墨迹，空心星只有 1 个。5 个以上算实心，2 个以下算空心，中间的认不出。
    /// 深色主题下星比底色亮，按亮度差的绝对值算，一样成立。
    /// </summary>
    public static FavoriteState Classify(ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        if (width < 7 || height < 7 || bgra.Length < (stride * (height - 1)) + (width * 4)) return FavoriteState.Unknown;

        Span<int> corners = [Luma(bgra, stride, 0, 0), Luma(bgra, stride, width - 1, 0), Luma(bgra, stride, 0, height - 1), Luma(bgra, stride, width - 1, height - 1)];
        corners.Sort();
        var background = (corners[1] + corners[2]) / 2;

        var ink = 0;
        for (var py = 0; py < height; py++)
        {
            for (var px = 0; px < width; px++)
            {
                if (Math.Abs(Luma(bgra, stride, px, py) - background) > InkThreshold) ink++;
            }
        }

        if (ink < Math.Max(8, width * height / 25)) return FavoriteState.Unknown;

        var cx = width / 2;
        var cy = (int)Math.Round(height * 0.47);
        var center = 0;
        for (var py = cy - 1; py <= cy; py++)
        {
            for (var px = cx - 1; px <= cx + 1; px++)
            {
                if (Math.Abs(Luma(bgra, stride, px, py) - background) > InkThreshold) center++;
            }
        }

        return center >= 5 ? FavoriteState.Yes : center <= 2 ? FavoriteState.No : FavoriteState.Unknown;
    }

    private static int Luma(ReadOnlySpan<byte> bgra, int stride, int px, int py)
    {
        var i = (py * stride) + (px * 4);
        return ((bgra[i + 2] * 299) + (bgra[i + 1] * 587) + (bgra[i] * 114)) / 1000;
    }
}

/// <summary>
/// UI 线程与采集线程之间关于「喜爱」的交接（照 <see cref="LyricsPageKeeper"/> 的样子：UI 这边只置请求、唤醒，
/// 真正的 UIA / PrintWindow 在采集线程上做，结果用事件报回来，订阅方自己 marshal 回 UI 线程）。
/// </summary>
public sealed class AppleMusicFavoriteChannel
{
    private readonly object _gate = new();
    private bool _togglePending;
    private long _readDueMs = long.MaxValue;
    private long _lastInvokeMs = long.MinValue / 2;

    /// <summary>
    /// 上一次替用户点星是什么时候（<c>Environment.TickCount64</c>）。托管器要用：点完 Apple Music 会被激活一下，
    /// 它藏在屏幕外时这一下不能当成「用户点了任务栏要看它」（与 <see cref="LyricsPageKeeper.LastAttemptMs"/> 同一个理由）。
    /// </summary>
    public long LastInvokeMs
    {
        get
        {
            lock (_gate) return _lastInvokeMs;
        }
    }

    /// <summary>点完了（在采集线程上触发）：结果、点之前的前台窗口、Apple Music 主窗口、用了多久。</summary>
    public event Action<AppleMusicFavorite.InvokeOutcome, nint, nint, long>? Toggled;

    /// <summary>读完一次（在采集线程上触发）。</summary>
    public event Action<FavoriteReading>? Read;

    /// <summary>请用户点一下（UI 线程上调）。调用方随后要唤醒采集线程。</summary>
    public void RequestToggle()
    {
        lock (_gate) _togglePending = true;
    }

    /// <summary>请在 <paramref name="delayMs"/> 之后读一次；已经排了更早的就不动。</summary>
    public void RequestRead(long nowMs, long delayMs)
    {
        lock (_gate) _readDueMs = Math.Min(_readDueMs, nowMs + Math.Max(0, delayMs));
    }

    /// <summary>采集线程每拍问一次：这一拍要不要点。返回 true 时已经记下了这次点击。</summary>
    public bool TakeToggle(long nowMs)
    {
        lock (_gate)
        {
            if (!_togglePending) return false;
            _togglePending = false;
            _lastInvokeMs = nowMs;
            return true;
        }
    }

    /// <summary>采集线程每拍问一次：这一拍要不要读。</summary>
    public bool TakeRead(long nowMs)
    {
        lock (_gate)
        {
            if (nowMs < _readDueMs) return false;
            _readDueMs = long.MaxValue;
            return true;
        }
    }

    /// <summary>离下一次该读还有多久（采集线程据此缩短这一拍的等待）；没排就是 null。</summary>
    public TimeSpan? UntilNextRead(long nowMs)
    {
        lock (_gate)
        {
            if (_togglePending) return TimeSpan.Zero;
            if (_readDueMs == long.MaxValue) return null;
            return TimeSpan.FromMilliseconds(Math.Max(0, _readDueMs - nowMs));
        }
    }

    public void RaiseToggled(AppleMusicFavorite.InvokeOutcome outcome, nint before, nint appleMusic, long ms) =>
        Toggled?.Invoke(outcome, before, appleMusic, ms);

    public void RaiseRead(FavoriteReading reading) => Read?.Invoke(reading);
}
