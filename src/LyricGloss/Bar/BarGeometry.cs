using System.Windows;

namespace LyricGloss.Bar;

/// <summary>一块屏幕：矩形都是物理像素，<paramref name="Scale"/> 是它自己的缩放（1.5 = 150%）。</summary>
public readonly record struct BarScreen(Rect Bounds, Rect WorkArea, double Scale, bool IsPrimary);

/// <summary>
/// 歌词条该摆在哪：左上角是**物理像素**，宽高是逻辑单位（WPF 的 <c>Width / Height</c>），
/// <paramref name="Scale"/> 是那个位置所在屏幕的缩放。
///
/// 位置不用逻辑单位给：一个逻辑坐标落在哪块屏幕上取决于拿谁的缩放去乘，几块屏幕缩放不同时会有歧义（见 <see cref="BarGeometry.Place"/>）。
/// </summary>
public readonly record struct BarPlacement(int X, int Y, double Width, double Height, double Scale)
{
    public double Left => X / Scale;
    public double Top => Y / Scale;
    public int PixelWidth => BarGeometry.ToPixels(Width, Scale);
    public int PixelHeight => BarGeometry.ToPixels(Height, Scale);
}

/// <summary>
/// 歌词条的位置与尺寸校验。纯函数，不碰任何窗口 —— 因为它要挡的那些情况
/// （副屏拔掉、分辨率改小、配置被手改）在开发机上几乎不可能复现，只能靠测试。
///
/// 坏掉的表现是"歌词条打开了但哪儿都找不到"：窗口确实存在、确实在渲染，
/// 只是落在了一块已经不存在的屏幕上。用户能做的只有删配置文件，而他不会知道要这么做。
/// </summary>
public static class BarGeometry
{
    public const double MinWidth = 260;
    public const double MinHeight = 96;

    /// <summary>离屏幕边缘的默认留白。</summary>
    private const double Margin = 24;

    /// <summary>
    /// 至少要有这么大比例落在某块屏幕的工作区里才算"看得见"。
    /// 不要求 100%：把歌词条故意挂在屏幕边上露半截是合理用法，不该被强行拽回来。
    /// </summary>
    private const double MinVisibleFraction = 0.5;

    /// <summary>
    /// 把存着的位置（逻辑单位）换成屏幕上的落点；看不见、没存过的落到主屏右下角。
    ///
    /// 存的 Left / Top 是「物理坐标 ÷ 窗口那时所在屏幕的缩放」（WPF 对已经建好的窗口就是这么报的），
    /// 所以还原要乘回**同一块**屏幕的缩放。逐个缩放试：乘回去之后那一条确实主要落在缩放正是这个数的屏幕上，才算对上。
    /// 原来一律当缩放是 1（窗口句柄还没建，读不到真值），150% 的 4K 屏上默认落点算到约 (5034, 2874)，整条在屏幕外，
    /// 而且随后就被存了下来 —— 那种坐标在这里哪个缩放都对不上，落回右下角。
    ///
    /// 两块屏幕缩放不同时同一个逻辑坐标可能两边都说得通（主屏 100% 宽 1920、右边副屏 150%：逻辑 1300 既是主屏上的 1300，
    /// 也是副屏上的 1950）。知道存的时候是哪个缩放（<paramref name="savedScale"/>）就先按它；不知道时先试主屏。
    /// </summary>
    /// <param name="savedScale">存这个位置时窗口的缩放；没记过传 NaN。</param>
    public static BarPlacement Place(
        double left, double top, double width, double height,
        IReadOnlyList<BarScreen> screens, double savedScale = double.NaN)
    {
        if (screens is null || screens.Count == 0) return ToPlacement(Resolve(left, top, width, height, []), 1);

        // 主屏排最前：Resolve 拿第一个当默认落点，同样说得通的时候也先认它。
        var ordered = screens.OrderBy(s => s.IsPrimary ? 0 : 1).ToList();
        var size = Resolve(0, 0, width, height, []).Size;

        foreach (var scale in ordered.Select(s => s.Scale).Prepend(savedScale).Where(s => s > 0 && double.IsFinite(s)).Distinct())
        {
            if (!double.IsFinite(left) || !double.IsFinite(top)) break;

            var pixels = new Rect(left * scale, top * scale, size.Width * scale, size.Height * scale);
            if (MainScreen(pixels, ordered) is not { } home || Math.Abs(home.Scale - scale) > 1e-6) continue;

            var rect = Resolve(left, top, width, height, ordered.Select(s => Divide(s.WorkArea, scale)).ToList());
            if (rect.Left == left && rect.Top == top) return ToPlacement(rect, scale);
        }

        return Default(width, height, ordered);
    }

    /// <summary>默认落点：主屏右下角（按主屏自己的缩放），宽高不变，只有比屏幕还宽时才收窄。</summary>
    public static BarPlacement Default(double width, double height, IReadOnlyList<BarScreen> screens)
    {
        if (screens is null || screens.Count == 0) return ToPlacement(Resolve(double.NaN, double.NaN, width, height, []), 1);

        var primary = screens.FirstOrDefault(s => s.IsPrimary, screens[0]);
        var scale = primary.Scale > 0 && double.IsFinite(primary.Scale) ? primary.Scale : 1;
        return ToPlacement(Resolve(double.NaN, double.NaN, width, height, [Divide(primary.WorkArea, scale)]), scale);
    }

    /// <summary>这块矩形主要落在哪块屏幕上（重叠最多的那块，系统定窗口的缩放用的是同一条规则）；哪块都不沾时 null。</summary>
    private static BarScreen? MainScreen(Rect pixels, IReadOnlyList<BarScreen> screens)
    {
        BarScreen? best = null;
        var most = 0.0;
        foreach (var screen in screens)
        {
            var overlap = Rect.Intersect(pixels, screen.Bounds);
            if (overlap.IsEmpty || overlap.Width * overlap.Height <= most) continue;
            most = overlap.Width * overlap.Height;
            best = screen;
        }

        return best;
    }

    private static Rect Divide(Rect rect, double scale) =>
        new(rect.Left / scale, rect.Top / scale, rect.Width / scale, rect.Height / scale);

    private static BarPlacement ToPlacement(Rect rect, double scale) =>
        new(ToPixels(rect.Left, scale), ToPixels(rect.Top, scale), rect.Width, rect.Height, scale);

    /// <summary>四舍五入到整像素，与 WPF 自己摆窗口时同一个舍入（.5 往远离 0 的方向）。</summary>
    internal static int ToPixels(double value, double scale) =>
        (int)Math.Round(value * scale, MidpointRounding.AwayFromZero);

    /// <summary>
    /// 只有一种缩放时：算出真正该用的矩形。坐标与 <paramref name="workAreas"/> 是同一套单位。
    /// </summary>
    /// <param name="workAreas">各显示器的工作区，第一个当作主屏。空表时退回一个兜底矩形。</param>
    public static Rect Resolve(
        double left, double top, double width, double height, IReadOnlyList<Rect> workAreas)
    {
        var w = Sanitize(width, MinWidth, 460);
        var h = Sanitize(height, MinHeight, 148);

        if (workAreas is null || workAreas.Count == 0)
        {
            // 一块屏幕都报不上来（远程会话切换时会短暂出现）。给一个绝对不会是负数的位置，
            // 下一次 Resolve 会把它摆正。
            return new Rect(double.IsFinite(left) ? left : 0, double.IsFinite(top) ? top : 0, w, h);
        }

        var primary = workAreas[0];

        if (!double.IsFinite(left) || !double.IsFinite(top))
        {
            return AtBottomRight(primary, w, h);
        }

        var candidate = new Rect(left, top, w, h);
        var area = w * h;

        foreach (var screen in workAreas)
        {
            var overlap = Rect.Intersect(candidate, screen);
            if (overlap.IsEmpty) continue;
            if (overlap.Width * overlap.Height >= area * MinVisibleFraction) return candidate;
        }

        return AtBottomRight(primary, w, h);
    }

    /// <summary>
    /// 拖动时窗口左上角该在哪（屏幕物理像素）：抓住的那一点始终贴着光标。
    /// 抓点按 DIP 记、用此刻的缩放换回像素 —— 拖到缩放不同的屏幕上窗口会变大变小，按像素记的话光标就从抓住的地方滑开了。
    /// </summary>
    public static (int X, int Y) DragTarget(int cursorX, int cursorY, Vector grab, double dpiScale) =>
        ((int)Math.Round(cursorX - grab.X * dpiScale), (int)Math.Round(cursorY - grab.Y * dpiScale));

    /// <summary>
    /// 默认落点：主屏右下角。那里最不容易压住别人正在用的东西。
    /// 比屏幕还宽的（在更大的屏幕上拉宽过）收窄到放得下：不收的话左边那一截在屏幕外，封面和缩放的把手都够不着。
    /// </summary>
    private static Rect AtBottomRight(Rect screen, double width, double height)
    {
        var fit = Math.Min(width, Math.Max(MinWidth, screen.Width - (2 * Margin)));
        return new Rect(screen.Right - fit - Margin, screen.Bottom - height - Margin, fit, height);
    }

    /// <summary><c>Math.Clamp</c> 对 NaN 原样返回，所以要先判有限。</summary>
    private static double Sanitize(double value, double min, double fallback)
    {
        if (!double.IsFinite(value)) return fallback;
        return value < min ? min : value;
    }
}
