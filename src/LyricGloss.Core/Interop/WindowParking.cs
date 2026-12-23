namespace LyricGloss.Core.Interop;

/// <summary>一个窗口的位置与大小。存进 settings.json，用来把藏起来的窗口还原回去。</summary>
public readonly record struct ParkedRect(int Left, int Top, int Width, int Height)
{
    public static readonly ParkedRect None = new(0, 0, 0, 0);

    public bool IsValid => Width > 0 && Height > 0;

    public int Right => Left + Width;

    public int Bottom => Top + Height;
}

/// <summary>
/// 「假关闭」的坐标算术：把 Apple Music 的窗口挪到所有屏幕之外，让人看不见摸不着，
/// 但它仍然在渲染 —— 于是歌词页保持打开、UIA 树上有行、像素还能判高亮。
///
/// 为什么必须是"挪走"而不是"最小化"或"隐藏"：最小化会让歌词面板矩形变空，
/// UIA 树上一行都不剩；<c>ShowWindow(SW_HIDE)</c> 更彻底，连窗口都不合格了。
/// 挪到屏幕外则三项判据全都保持成立：可见、非最小化、面板矩形非空。
///
/// 实测 2026-08-30（`UiaProbe --fakeclose`）：挪出虚拟桌面 1329px 之后连采 68 拍，
/// 高亮照常前进 5 次，对比度 3.2–4.7（门槛 1.7），采集耗时 31–37ms —— 一点没掉。
/// WinUI **不会**因为看不见就停止渲染。
///
/// 这个类只做纯算术，Win32 调用在调用方。**每一条边界都值一个测试** ——
/// 算错的后果是用户桌面上留下一个找不回来的 Apple Music 窗口，
/// 而他甚至不知道该怪谁。
/// </summary>
public static class WindowParking
{
    /// <summary>
    /// 停放位置再往外留的余量。贴着虚拟桌面边界放，系统有可能在显示器配置变化时
    /// 把窗口"吸"回可见区域，那样藏不住；留一截就不会正好卡在边界上。
    /// </summary>
    public const int Margin = 200;

    /// <summary>还原时至少要有这么多像素落在某块屏幕里，才算"够得着"。</summary>
    private const int MinVisible = 120;

    /// <summary>
    /// 兜底位置的尺寸下限。
    ///
    /// 兜底沿用存下来的宽高 —— 而存下来的可能是个根本不是窗口的矩形：Apple Music 最小化着时
    /// 手动「藏起来」，原来读到的是任务栏图标那个 160×28 的框（坐标在 -32000 附近）。
    /// 它被判成「本来就在屏幕外」、换成兜底位置，宽高却照抄，之后「拿回」把 Apple Music
    /// 挪到主屏左上角、缩成它允许的最小尺寸。<see cref="EnsureReachable"/> 发现 28 高够不着、退回兜底，
    /// 兜底还是同一个 160×28，挡不住。下限之下的尺寸一律当成不可信、抬到下限。
    ///
    /// 比 Apple Music 主窗口真能缩到的最小尺寸小（实测宽能到 366）：只抬兜底，
    /// 不改一个用户自己缩小过、仍够得着的窗口。
    /// </summary>
    public const int MinFallbackWidth = 400;

    /// <inheritdoc cref="MinFallbackWidth"/>
    public const int MinFallbackHeight = 300;

    /// <summary>没存过尺寸时兜底用的宽高（Apple Music 默认窗口差不多这么大）。</summary>
    private const int DefaultWidth = 1129;

    private const int DefaultHeight = 671;

    /// <summary>兜底位置离主屏工作区左上角多远。</summary>
    private const int FallbackInset = 80;

    /// <summary>
    /// 停放坐标：整扇窗都在虚拟桌面左边界之外。
    ///
    /// 只挪 X 不挪 Y —— 还原时少一个可能出错的量，而且如果哪天出了岔子、
    /// 用户用「移动」快捷键把它拽回来，纵向位置还是原来那个，找起来容易些。
    /// </summary>
    public static (int X, int Y) ParkPosition(int virtualLeft, ParkedRect original) =>
        (virtualLeft - original.Width - Margin, original.Top);

    /// <summary>这扇窗是不是已经整个在虚拟桌面左边界之外了。</summary>
    /// <summary>
    /// 后台托管时藏着的尺寸：太窄就放宽。
    ///
    /// Apple Music 窗口窄到一定程度会换一种布局，歌词不在侧栏里 —— 实测 366px 宽时
    /// 歌词开关是「开」，沿路径却找不到面板。藏着的时候没人看，放宽不影响谁；
    /// 还原时按记下的原尺寸（<c>AppleMusicParker.Restore</c> 连尺寸一起还原）。
    /// </summary>
    public static ParkedRect CustodySize(ParkedRect original, int minWidth, int minHeight) =>
        original with
        {
            Width = Math.Max(original.Width, minWidth),
            Height = Math.Max(original.Height, minHeight),
        };

    /// <summary>
    /// 从最小化还原时先落在哪：只露 1 像素。完全在屏幕外的话 <c>SetWindowPlacement</c>
    /// 会把它拉回屏幕里（实测落到 x=0，整个窗口闪出来）。
    /// </summary>
    public static int SliverLeft(int virtualLeft, int width) => virtualLeft - width + 1;

    public static bool LooksParked(ParkedRect current, int virtualLeft) =>
        current.IsValid && current.Right <= virtualLeft;

    /// <summary>
    /// 藏起来时该记下什么当"原始位置"。
    ///
    /// **窗口已经在屏幕外时，当前矩形绝对不能记。** 记下它就等于把"看不见的地方"
    /// 当成了原位，之后每一次"还原"都是把窗口从屏幕外挪到屏幕外。
    ///
    /// 这个分支不是假想的：上一次藏起来之后程序被强杀 → 重启时还原找不到窗口
    /// （Apple Music 已退出）→ 原来标志与矩形一起清掉，可 Apple Music 自己记住了那个位置，
    /// 下次启动又回到屏幕外 → 用户再点「藏起来」，此时读到的矩形就是屏幕外的。
    /// （现在找不到窗口时记成「待还原」、认到它就拉回来，见 <c>AppleMusicParker.Restore</c>；
    /// 但待还原之前用户就点了「藏起来」、或者配置丢了，这里仍会读到屏幕外的矩形。）
    /// 最小化着的窗口读到的是 -32000 附近的图标框，同样落在这一支。
    ///
    /// 而且**必须返回一个有效矩形**：<c>AppSettings.Normalize</c> 里
    /// "矩形为 null 就把藏起来标志一起作废"，标志一没，托盘那个还原入口
    /// 第一行就 return，用户再也拿不回窗口。
    /// </summary>
    public static ParkedRect OriginToRemember(
        ParkedRect current, int virtualLeft, ParkedRect fallback) =>
        LooksParked(current, virtualLeft) || !current.IsValid ? fallback : current;

    /// <summary>
    /// 把要还原的位置校正到"人能看见"的地方。
    ///
    /// 存下来的矩形可能已经无效：副屏拔了、分辨率变小、程序上次是被强杀的。
    /// 直接照着还原就等于把窗口从一个看不见的地方挪到另一个看不见的地方 ——
    /// 那比不还原更糟，因为用户以为已经拿回来了。
    /// </summary>
    /// <param name="saved">存下来的原始位置。无效时直接用 <paramref name="fallback"/>。</param>
    /// <param name="screens">各屏幕的工作区。</param>
    /// <param name="fallback">兜底位置，通常是主屏工作区偏左上一点。</param>
    public static ParkedRect EnsureReachable(
        ParkedRect saved, IReadOnlyList<ParkedRect> screens, ParkedRect fallback)
    {
        if (!saved.IsValid) return fallback;
        if (screens.Count == 0) return saved;

        return IsReachable(saved, screens) ? saved : fallback;
    }

    /// <summary>
    /// 这个矩形有没有一块够大的部分落在某块屏幕上（两个方向都至少 120 像素）。
    ///
    /// 「待还原」靠它判 Apple Music 是不是又回到了屏幕外。**不能只用 <see cref="LooksParked"/>**：
    /// 后台托管藏着的时候把常规位置设成了只露 1 像素（<see cref="SliverLeft"/>），Apple Music 记住的
    /// 可能是那个位置 —— 它不「整个在左边界之外」，可一样点不着。
    /// </summary>
    public static bool IsReachable(ParkedRect rect, IReadOnlyList<ParkedRect> screens)
    {
        if (!rect.IsValid) return false;

        foreach (var screen in screens)
        {
            var overlapX = Math.Min(rect.Right, screen.Right) - Math.Max(rect.Left, screen.Left);
            var overlapY = Math.Min(rect.Bottom, screen.Bottom) - Math.Max(rect.Top, screen.Top);

            // 光"碰到"不够：只露出一条边同样点不着，标题栏也拽不动。
            if (overlapX >= MinVisible && overlapY >= MinVisible) return true;
        }

        return false;
    }

    /// <summary>
    /// 存的位置已经够不着时落到哪儿：主屏工作区靠左上，留一点边距；宽高沿用存下来的，
    /// 但不小于 <see cref="MinFallbackWidth"/> × <see cref="MinFallbackHeight"/>（主屏比这还小时以主屏为准）。
    /// </summary>
    /// <param name="saved">存下来的原始位置。无效时用默认尺寸。</param>
    /// <param name="primaryWorkArea">主屏工作区。</param>
    public static ParkedRect Fallback(ParkedRect saved, ParkedRect primaryWorkArea)
    {
        var width = saved.IsValid ? saved.Width : Math.Min(DefaultWidth, primaryWorkArea.Width);
        var height = saved.IsValid ? saved.Height : Math.Min(DefaultHeight, primaryWorkArea.Height);

        width = Math.Max(width, Math.Min(MinFallbackWidth, primaryWorkArea.Width));
        height = Math.Max(height, Math.Min(MinFallbackHeight, primaryWorkArea.Height));

        return new ParkedRect(
            primaryWorkArea.Left + FallbackInset, primaryWorkArea.Top + FallbackInset, width, height);
    }
}
