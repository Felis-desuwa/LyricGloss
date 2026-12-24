using System.Windows;

namespace LyricGloss.Bar;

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
    /// 算出真正该用的矩形。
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

    /// <summary>默认落点：主屏右下角。那里最不容易压住别人正在用的东西。</summary>
    private static Rect AtBottomRight(Rect screen, double width, double height) =>
        new(
            screen.Right - width - Margin,
            screen.Bottom - height - Margin,
            width,
            height);

    /// <summary><c>Math.Clamp</c> 对 NaN 原样返回，所以要先判有限。</summary>
    private static double Sanitize(double value, double min, double fallback)
    {
        if (!double.IsFinite(value)) return fallback;
        return value < min ? min : value;
    }
}
