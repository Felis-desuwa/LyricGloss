using System.Windows;
using System.Windows.Media;
using FlowDirection = System.Windows.FlowDirection;
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;

namespace LyricGloss.Bar;

/// <summary>
/// 把一个元素自己的横坐标换成「从左边量起」。
///
/// 从右到左排的字（<see cref="FrameworkElement.FlowDirection"/>），WPF 把整个元素镜像了一遍：它自己的坐标从**右边**量起，
/// 换到父元素、量字的位置（<c>GetCharacterRect</c>）、换裁剪矩形拿到的都是这一套；而拍出来的像素、画字的画刷仍然从左边量起
/// （2026-12-24 离屏量过）。副歌光、逐字灯管把这几样放在一起算，先统一成从左边量起。
/// 从左到右的字这里什么都不改，一个数都不变。只管外面都是从左到右的元素 —— 歌词条上只有那几段字自己会反过来。
/// </summary>
internal static class LeftBased
{
    public static bool IsMirrored(FrameworkElement element) => element.FlowDirection == FlowDirection.RightToLeft;

    /// <summary>元素看得见的左上角在 <paramref name="ancestor"/> 里的位置。不在同一棵树上时抛 <see cref="InvalidOperationException"/>。</summary>
    public static Point TopLeft(FrameworkElement element, Visual ancestor) =>
        element.TransformToAncestor(ancestor).Transform(new Point(IsMirrored(element) ? element.ActualWidth : 0, 0));

    /// <summary>元素自己坐标里的一块 → 从左边量起的同一块。</summary>
    public static Rect Of(FrameworkElement element, Rect local) =>
        IsMirrored(element) && !local.IsEmpty
            ? new Rect(element.ActualWidth - local.Right, local.Y, local.Width, local.Height)
            : local;
}
