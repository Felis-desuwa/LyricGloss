using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Interop;
using LyricGloss.Settings;

namespace LyricGloss;

/// <summary>手动「藏起来」的结果。App 按它决定气泡怎么说。</summary>
internal enum ParkOutcome
{
    /// <summary>挪到了屏幕外（或者本来就在屏幕外，原位记成了兜底位置）。</summary>
    Parked,

    /// <summary>Apple Music 原来是最小化着的：原位按常规位置记，先还原到只露 1 像素再挪走。</summary>
    ParkedFromMinimized,

    /// <summary>已经藏着了，什么都没动。</summary>
    AlreadyHidden,

    NoWindow,

    /// <summary>迷你播放器开着：不藏主窗口（那是 Apple Music 自己最小化的，拽出来就是把它从迷你播放器模式里硬拉出来）。</summary>
    MiniPlayer,

    Hung,

    NoRect,

    /// <summary>投递挪窗口失败。最小化那一路常规位置已经改到屏幕边上，标志留着；普通那一路撤销了标志。</summary>
    MoveFailed,

    /// <summary>原位没能落盘（配置文件写不进去、或者还没读出来）：一下都没动窗口。</summary>
    NotPersisted,
}

/// <summary>还原的结果。</summary>
internal enum RestoreOutcome
{
    /// <summary>本来就没藏着。</summary>
    NotHidden,

    Restored,

    /// <summary>Apple Music 没在运行：标志换成「待还原」、原位留着，见 <see cref="AppleMusicParker.TryFinishPendingRestore"/>。</summary>
    Pending,

    /// <summary>Apple Music 没响应：什么都没动，标志留着。</summary>
    Hung,

    /// <summary>投递失败：标志留着，下次再试。</summary>
    PostFailed,
}

/// <summary>
/// 「假关闭」：把 Apple Music 的窗口挪到所有屏幕之外，人看不见摸不着，
/// 但它照常渲染 —— 歌词页保持打开、UIA 树上有行、像素还能判高亮，
/// 于是歌词条能继续显示**实时**歌词，而不是退回按时间轴推算。
///
/// 实测 2026-08-30（`UiaProbe --fakeclose`）：挪出虚拟桌面 1329px 之后连采 68 拍，
/// 高亮照常前进 5 次，对比度 3.2–4.7（门槛 1.7），采集 31–37ms —— 一点没掉。
///
/// **最危险的失败是"留下一个找不回来的窗口"**，所以垫子一个都不能少：
/// 挪之前先把原始矩形落盘、退出时还原、托盘留一个还原入口、被激活（点任务栏 / Alt+Tab）就还原；
/// 程序被强杀也没关系 —— 下次启动看到那个标志就会还原；该还原时 Apple Music 没在运行，
/// 就记成「待还原」，之后第一次认到它落在够不着的地方时拉回来（<see cref="TryFinishPendingRestore"/>）。
///
/// <para>
/// **这里的每一次调用都在 UI 线程上，而对象是别的进程的窗口。** 所以两条规矩：
/// 挪窗口一律带 <c>SWP_ASYNCWINDOWPOS</c>（只投递、不等回复）；
/// Apple Music 没响应（<c>IsHungAppWindow</c>）时既不挪、也不动标志。
/// 2026-09-12 实测过反例：Apple Music 1.6.4.90 自己卡住一分多钟，这里同步的
/// <c>SetWindowPos</c> 跟着一起等，系统把我们判成「未响应」，用户只能强关。
/// </para>
///
/// <para>
/// 桌面上的动作全部经过 <see cref="IAppleMusicDesktop"/>，测试换成假的桌面。认窗口一律按标题，
/// 见那个接口的注释。
/// </para>
/// </summary>
internal sealed class AppleMusicParker
{
    private readonly AppSettings _settings;
    private readonly IAppleMusicDesktop _desktop;
    private readonly Func<long> _clock;

    public AppleMusicParker(AppSettings settings, IAppleMusicDesktop desktop, Func<long>? clock = null)
    {
        _settings = settings;
        _desktop = desktop;
        _clock = clock ?? (() => Environment.TickCount64);
    }

    /// <summary>
    /// 上一次藏起来是什么时候（<see cref="Environment.TickCount64"/>）。托管器用：藏完紧跟着的那一下激活
    /// （比如托盘菜单收起时系统把前台还给了 Apple Music）不能当成用户点了任务栏、又把它挪回来。
    /// </summary>
    public long LastParkedMs { get; private set; } = long.MinValue / 2;

    /// <summary>
    /// 托管那一路因为原位落不了盘而没接管。手动藏的由 <see cref="Park"/> 的返回值说；托管是用户点了最小化引起的，
    /// 没有返回值可看，不说的话就是「托管开着却不管用」。
    /// </summary>
    public event Action? TakeOverNotPersisted;

    /// <summary>用户点了「藏起来」（托盘那一项 / 歌词条上的眼睛）。</summary>
    public ParkOutcome Park()
    {
        // 排在最前：盘上那份配置还没读进来的话，里面可能正写着「藏着、原位在哪」（上次被强杀）。
        // 先试着读回来，下面看的才是真的状态；读不回来就落不了盘，不许动窗口。
        if (!_settings.TryRecover())
        {
            Log.Write("[假关闭] 设置文件还读不出来，原位没处存，这次不藏");
            return ParkOutcome.NotPersisted;
        }

        if (_settings.AppleMusicHidden) return ParkOutcome.AlreadyHidden;

        var hwnd = _desktop.FindMainWindow();
        if (hwnd == nint.Zero)
        {
            Log.Write("[假关闭] 找不到 Apple Music 主窗口");
            return ParkOutcome.NoWindow;
        }

        // 迷你播放器开着时主窗口是 Apple Music 自己最小化的（实测 2026-09-18）。下面最小化那一路会把它还原到屏幕外，
        // 等于把主窗口从迷你播放器模式里硬拽出来 —— 托管那边为此专门等 350ms 看迷你播放器出没出来，这里同样不动。
        // 迷你播放器自己本来就是实时歌词宿主，藏它没有意义。
        if (_desktop.MiniPlayerShowing())
        {
            Log.Write("[假关闭] 迷你播放器开着，不藏主窗口");
            return ParkOutcome.MiniPlayer;
        }

        // 放在落盘**之前**：这时候什么都还没写，直接退出最干净。
        // 卡死的窗口挪了也不会动（请求只是在它的队列里排着），而那段时间里
        // 用户看到的会是"点了藏起来，Apple Music 还在原地"。
        if (_desktop.IsHung(hwnd))
        {
            Log.Write("[假关闭] Apple Music 没有响应，这次不藏");
            return ParkOutcome.Hung;
        }

        // **最小化着的窗口不能按 GetWindowRect 记原位**：那是任务栏图标那个 -32000 附近、160×28 上下的框。
        // 原来它被判成「本来就在屏幕外」、换成兜底位置，宽高却照抄 160×28，不挪窗口就报「已藏起」——
        // 之后任何一次「拿回」都把 Apple Music 挪到主屏左上角、缩成它允许的最小尺寸。
        // 原位改取常规位置（还原之后在哪），再照后台托管那一路先还原到只露 1 像素、异步挪走。
        if (_desktop.IsIconic(hwnd)) return ParkIconic(hwnd, 0, 0, "[假关闭]");

        if (!_desktop.TryGetWindowRect(hwnd, out var original) || !original.IsValid)
        {
            Log.Write("[假关闭] 读不到窗口矩形");
            return ParkOutcome.NoRect;
        }

        var virtualLeft = _desktop.VirtualLeft;

        // 窗口可能**已经**在屏幕外（上次藏完被强杀，Apple Music 自己记住了那个位置）。
        // 那种情况下当前矩形不能当原位记 —— 记了就等于永远还原到屏幕外。
        var remembered = WindowParking.OriginToRemember(original, virtualLeft, FallbackOrigin(original));

        // **先落盘再动窗口。** 顺序反了的话，两者之间崩一次就留下一个找不回来的窗口。
        //
        // 而且矩形与标志**必须一起写**：AppSettings.Normalize 里"矩形为 null 就把标志
        // 一起作废"，只写标志的话下次启动它就被抹掉，托盘那个还原入口第一行就 return，
        // 用户再也拿不回窗口 —— 这正是这套代码声明为"最不能接受"的那种失败。
        if (!PersistHidden(remembered, "[假关闭]")) return ParkOutcome.NotPersisted;

        if (WindowParking.LooksParked(original, virtualLeft))
        {
            Log.Write($"[假关闭] 窗口本来就在屏幕外，原位记为 ({remembered.Left},{remembered.Top}) " +
                      $"{remembered.Width}x{remembered.Height}");
            return ParkOutcome.Parked;
        }

        var (x, y) = WindowParking.ParkPosition(virtualLeft, original);

        // 异步投递，见类注释。万一 Apple Music 恰好在上面那道检查之后才卡住，
        // 请求会在它的队列里排着、等它缓过来才生效 —— 标志此时已经是 true，
        // 所以不管它什么时候真的挪过去，退出与下次启动都会把它拿回来。
        if (!_desktop.MoveAsync(hwnd, new ParkedRect(x, y, original.Width, original.Height), resize: false))
        {
            _settings.AppleMusicHidden = false;
            _settings.Save();
            Log.Write("[假关闭] SetWindowPos 失败，已撤销标志");
            return ParkOutcome.MoveFailed;
        }

        Log.Write($"[假关闭] 已藏起 ({original.Left},{original.Top}) → ({x},{y}) " +
                  $"{original.Width}x{original.Height}");
        return ParkOutcome.Parked;
    }

    /// <summary>
    /// 后台托管：用户点了最小化，拦下来改成还原到屏幕外。用户看到的是「最小化了」，
    /// 实际上它在屏幕外照常渲染歌词页。
    ///
    /// 实测 2026-09-18（<c>UiaProbe --custody --custody-min</c>）：最小化事件 11–31ms 就到，
    /// 这时候发还原来得及；还原不会抢前台。两个坑：
    /// <c>SetWindowPlacement</c> 会把完全在屏幕外的位置拉回屏幕里（落到 x=0），
    /// 所以先还原到只露 1 像素的地方、再异步挪走；最小化会让 Apple Music **自己把歌词页关掉**，
    /// 那一半交给采集线程（<c>LyricsPageKeeper</c>）去点回来。
    ///
    /// 窗口已经是最小化着的（接管时 Apple Music 本来就在任务栏里）也走这条路。
    /// </summary>
    public bool ParkFromMinimize(nint hwnd, int minWidth, int minHeight)
    {
        if (_desktop.IsHung(hwnd))
        {
            Log.Write("[托管] Apple Music 没有响应，这次不接管最小化");
            return false;
        }

        // 理由同 Park 第一行。读回来之后发现盘上写着「藏着」：原位已经有了，不能拿现在的位置盖掉它。
        if (!_settings.TryRecover())
        {
            Log.WriteDeduped("[托管]", "设置文件还读不出来，原位没处存，不接管");
            TakeOverNotPersisted?.Invoke();
            return false;
        }

        if (_settings.AppleMusicHidden) return false;

        var outcome = ParkIconic(hwnd, minWidth, minHeight, "[托管]");
        if (outcome == ParkOutcome.NotPersisted) TakeOverNotPersisted?.Invoke();
        return outcome == ParkOutcome.ParkedFromMinimized;
    }

    /// <summary>最小化着的窗口藏到屏幕外。调之前已经问过 IsHung（SetWindowPlacement 是同步的）。</summary>
    private ParkOutcome ParkIconic(nint hwnd, int minWidth, int minHeight, string tag)
    {
        // 原位**一律取常规位置**（还原之后在哪）：最小化着时 GetWindowRect 是图标框。
        // 原来托管这一路在 GetWindowRect 还没缩下去（Left > -30000）时取它 —— 托管等了 350ms、又先问过 IsIconic，
        // 走到这里时早就缩下去了，那一支实际走不到；手动藏那一路则必须取常规位置。
        // 常规位置是工作区坐标，任务栏不在左/上边时与屏幕坐标相同；在左/上边时还原会差一条任务栏宽，与原来一样。
        if (!_desktop.TryGetNormalPosition(hwnd, out var normal) || !normal.IsValid)
        {
            Log.Write($"{tag} 读不到窗口的常规位置，这次不藏");
            return ParkOutcome.NoRect;
        }

        var virtualLeft = _desktop.VirtualLeft;
        var remembered = WindowParking.OriginToRemember(normal, virtualLeft, FallbackOrigin(normal));

        // **先落盘再动窗口**，与 Park 同一条规矩：矩形与标志一起写，写不进去就不动。
        if (!PersistHidden(remembered, tag)) return ParkOutcome.NotPersisted;

        var parked = WindowParking.CustodySize(normal, minWidth, minHeight);
        var (x, y) = WindowParking.ParkPosition(virtualLeft, parked);
        var sliver = WindowParking.SliverLeft(virtualLeft, parked.Width);

        // 同步调用，调用方已经问过 IsHungAppWindow。只改「还原后在哪」，窗口仍保持最小化；紧接着的两条都是只投递的。
        _desktop.SetNormalPositionMinimized(hwnd, new ParkedRect(sliver, normal.Top, parked.Width, parked.Height));
        _desktop.ShowNoActivateAsync(hwnd);

        if (!_desktop.MoveAsync(hwnd, new ParkedRect(x, y, parked.Width, parked.Height), resize: true))
        {
            // 常规位置已经改到了屏幕边上，标志留着 —— 退出与下次启动都会把它拿回原位。
            Log.Write($"{tag} 挪到屏幕外失败（SetWindowPos 返回 false），标志保留");
            return ParkOutcome.MoveFailed;
        }

        Log.Write($"{tag} {(tag == "[托管]" ? "拦下最小化" : "最小化着的窗口")}，藏到屏幕外 ({normal.Left},{normal.Top}) " +
                  $"{normal.Width}x{normal.Height} → ({x},{y}) {parked.Width}x{parked.Height}");
        return ParkOutcome.ParkedFromMinimized;
    }

    /// <summary>把窗口挪回原位。没藏过就是空操作。</summary>
    /// <param name="window">
    /// 指定要还原的窗口（托管器手上已经按标题认准了的主窗口）。0 = 现找，同样按标题。
    /// </param>
    public RestoreOutcome Restore(nint window = 0)
    {
        if (!_settings.AppleMusicHidden) return RestoreOutcome.NotHidden;

        var saved = ReadSaved();
        var hwnd = window != 0 ? window : _desktop.FindMainWindow();

        if (hwnd == nint.Zero)
        {
            // **不清原位，记成待还原。** 原来这里连标志带矩形一起清掉，注释说位置「早就被 Apple Music 自己记住并恢复了」——
            // 可它记住的恰恰是屏幕外那个位置（下面卡死那一段与 WindowParking.OriginToRemember 都这么写），
            // 于是本程序退出时 Apple Music 已经关了、或者强杀后重启时它还没开，下一次启动它就落在屏幕外，
            // 再没有任何东西去拿它。待还原不复用「藏着」那个标志，见 AppSettings.AppleMusicRestorePending。
            MarkPending();
            return RestoreOutcome.Pending;
        }

        // **卡死时不清标志、也不发请求。** 这是标志必须留着的情形：
        // 清掉了而请求没生效，接着 Apple Music 被结束重开（卡死的常见结局），
        // 它会回到自己记住的屏幕外位置 —— 留着标志，退出时、下次启动、它恢复后被激活时都会再试一次。
        if (_desktop.IsHung(hwnd))
        {
            Log.Write("[假关闭] Apple Music 没有响应，暂不还原（标志保留，它恢复后点任务栏图标、再点一次拿回，或下次启动自动还原）");
            return RestoreOutcome.Hung;
        }

        var target = WindowParking.EnsureReachable(saved, _desktop.WorkAreas(), Fallback(saved));

        // 返回 true 只说明投递成功。**连尺寸一起还原**：后台托管藏着的时候可能把窗口放宽过（见 WindowParking.CustodySize）。
        // 手动藏的窗口尺寸本来就没变，带上尺寸也是原样。
        if (!Place(hwnd, target))
        {
            // 投递都失败了（窗口句柄刚好失效之类），标志留着让下一次再试。
            Log.Write("[假关闭] 还原失败：投递返回 false，标志保留");
            return RestoreOutcome.PostFailed;
        }

        _settings.AppleMusicHidden = false;
        _settings.AppleMusicRestorePending = false;
        _settings.AppleMusicRect = null;
        _settings.Save();
        Log.Write($"[假关闭] 已还原到 ({target.Left},{target.Top}) {target.Width}x{target.Height}");
        return RestoreOutcome.Restored;
    }

    /// <summary>
    /// 进程马上要没了（别的线程上抛了没人接的异常、收尾卡住了）：只把窗口挪回来，别的什么都不做。
    ///
    /// 不写盘、不清标志：出事的那条线程可能正攥着存盘那把锁。标志留着，下次启动照着再还一次 ——
    /// 窗口已经在原位，再还一次看不出来。可以在任何线程上调。
    /// </summary>
    public void Rescue()
    {
        if (!_settings.AppleMusicHidden) return;

        var hwnd = _desktop.FindMainWindow();
        if (hwnd == nint.Zero || _desktop.IsHung(hwnd)) return;

        var saved = ReadSaved();
        Place(hwnd, WindowParking.EnsureReachable(saved, _desktop.WorkAreas(), Fallback(saved)));
    }

    /// <summary>
    /// 「待还原」：认到 Apple Music 主窗口时调。它落在够不着的地方就拉回原位（原位也够不着就落到兜底位置），
    /// 已经在屏幕上就不动它、只清掉待还原。启动时调一次（Apple Music 比本程序先开），
    /// 之后每次它被激活（点任务栏、Alt+Tab、刚启动拿到前台）时托管器再调 —— 那个钩子不看托管开关。
    /// </summary>
    /// <returns>清掉了待还原（拉回来了，或者发现不用拉）。</returns>
    public bool TryFinishPendingRestore(nint window = 0)
    {
        if (!_settings.AppleMusicRestorePending) return false;

        if (_settings.AppleMusicHidden)
        {
            // 又藏起来了：原位已经被新的那一次覆盖，按「藏着」那一套走。（Park 会顺手清掉，这里只是兜底。）
            _settings.AppleMusicRestorePending = false;
            _settings.Save();
            return false;
        }

        var hwnd = window != 0 ? window : _desktop.FindMainWindow();
        if (hwnd == nint.Zero) return false;

        // 卡着：SetWindowPlacement 会跟着等，异步的挪了也不会动。下一次被激活再看。
        if (_desktop.IsHung(hwnd)) return false;

        // 一块屏幕都枚举不到（远程会话断开）时没有依据判断够不够得着。
        var screens = _desktop.WorkAreas();
        if (screens.Count == 0) return false;

        // 最小化着的看「还原之后在哪」：那才是用户点任务栏之后会出现的地方。
        var iconic = _desktop.IsIconic(hwnd);
        var current = ParkedRect.None;
        var read = iconic
            ? _desktop.TryGetNormalPosition(hwnd, out current)
            : _desktop.TryGetWindowRect(hwnd, out current);
        if (!read) return false;

        // **判据是「够不够得着」，不是「整个在左边界之外」**：托管藏着时常规位置被设成只露 1 像素，
        // Apple Music 记住的可能是那个位置。见 WindowParking.IsReachable。
        if (WindowParking.IsReachable(current, screens))
        {
            ClearPending();
            Log.Write($"[假关闭] 待还原：Apple Music 已经在屏幕上 ({current.Left},{current.Top})，不用拉");
            return true;
        }

        var saved = ReadSaved();
        var target = WindowParking.EnsureReachable(saved, screens, Fallback(saved));
        if (!Place(hwnd, target))
        {
            Log.Write("[假关闭] 待还原：投递返回 false，下次再试");
            return false;
        }

        ClearPending();
        Log.Write($"[假关闭] 待还原：Apple Music 落在够不着的地方 ({current.Left},{current.Top}){(iconic ? "（最小化着，改常规位置）" : string.Empty)}，" +
                  $"已拉回 ({target.Left},{target.Top}) {target.Width}x{target.Height}");
        return true;
    }

    /// <summary>
    /// 把窗口放到 <paramref name="target"/>。
    ///
    /// **最小化着的窗口不能用 SetWindowPos**：那挪的是它的图标，还原之后它照样回到屏幕外 ——
    /// 而标志已经清了，没人再管它。（Win+D、任务栏右键最小化，都能让一个藏在屏幕外的窗口进入最小化。）
    /// 改它的常规位置（同步，调用方已经问过 IsHung），它保持最小化，用户点任务栏时出现在 target。
    /// </summary>
    private bool Place(nint hwnd, ParkedRect target) =>
        _desktop.IsIconic(hwnd)
            ? _desktop.SetNormalPositionMinimized(hwnd, target)
            : _desktop.MoveAsync(hwnd, target, resize: true);

    /// <summary>
    /// 把原位与标志落盘。**返回 false 时调用方一下都不许动窗口**：盘上没有原位，挪走之后程序一崩就再也找不回来。
    /// 内存里的三个值也退回原样 —— 待还原的那份原位还得留着用。
    ///
    /// 还原那几处（清标志、记待还原）存不进去不用拦：盘上仍写着「藏着、原位在哪」，下次启动会照着再还一次，是安全的一侧。
    /// </summary>
    private bool PersistHidden(ParkedRect remembered, string tag)
    {
        var (rect, hidden, pending) = (_settings.AppleMusicRect, _settings.AppleMusicHidden, _settings.AppleMusicRestorePending);

        _settings.AppleMusicRect = [remembered.Left, remembered.Top, remembered.Width, remembered.Height];
        _settings.AppleMusicHidden = true;

        // 这一次的原位覆盖了待还原那一份（FallbackOrigin 已经把那一份用上了）。
        _settings.AppleMusicRestorePending = false;
        if (!_settings.Save())
        {
            (_settings.AppleMusicRect, _settings.AppleMusicHidden, _settings.AppleMusicRestorePending) = (rect, hidden, pending);
            Log.Write($"{tag} 原位没能存进设置文件，这次不藏");
            return false;
        }

        LastParkedMs = _clock();
        return true;
    }

    private void MarkPending()
    {
        _settings.AppleMusicHidden = false;
        _settings.AppleMusicRestorePending = true;

        // AppleMusicRect 留着：那就是之后要拉回去的原位。
        _settings.Save();
        Log.Write("[假关闭] 还原时找不到 Apple Music 主窗口（没在运行）：记成待还原，下次认到它落在够不着的地方时拉回原位");
    }

    private void ClearPending()
    {
        _settings.AppleMusicRestorePending = false;
        _settings.AppleMusicRect = null;
        _settings.Save();
    }

    private ParkedRect ReadSaved()
    {
        var values = _settings.AppleMusicRect;
        return values is { Length: 4 }
            ? new ParkedRect(values[0], values[1], values[2], values[3])
            : ParkedRect.None;
    }

    /// <summary>存的位置已经够不着时落到哪儿。尺寸有下限，见 <see cref="WindowParking.MinFallbackWidth"/>。</summary>
    private ParkedRect Fallback(ParkedRect saved) => WindowParking.Fallback(saved, _desktop.PrimaryWorkArea());

    /// <summary>
    /// 当前位置不能当原位记（已经在屏幕外）时用哪个。待还原着的话那一份就是真的原位，比兜底位置好；
    /// 否则兜底。
    /// </summary>
    private ParkedRect FallbackOrigin(ParkedRect current)
    {
        if (_settings.AppleMusicRestorePending && ReadSaved() is { IsValid: true } pending)
        {
            return WindowParking.EnsureReachable(pending, _desktop.WorkAreas(), Fallback(pending));
        }

        return Fallback(current);
    }
}
