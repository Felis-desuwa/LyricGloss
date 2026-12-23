using System.Windows;
using Panel = System.Windows.Controls.Panel;
using Size = System.Windows.Size;

namespace LyricGloss.Bar;

/// <summary>
/// 曲名 + 紧跟在它后面的「喜爱」星（设计稿「歌词条 · 喜爱按钮」选定的 B：跟在曲名后面）。
///
/// 两个孩子：第一个是曲名，第二个是星。星先量、永远留出它的宽度，曲名在剩下的宽度里排（太长就省略号）；
/// 星贴着曲名**实际画出来**的末尾，而不是被推到这一栏的最右边。
/// 现成的面板都做不到：横向 StackPanel 给孩子的宽度是无穷，TextTrimming 永远不触发（歌名长一点就顶出窗口）；
/// Grid 的 * 列能让曲名省略，但短曲名时星会跑到最右边。
///
/// 星没显示（没喜爱、鼠标不在条上）时宽度照样留着 —— 否则一悬停曲名的省略点就往回缩一截，整行一跳。
/// 曲名被收起来（极矮的档位，<c>BarLayout.ShowTitle</c>）时整行都收起来，星也不排。
/// </summary>
public sealed class TitleRowPanel : Panel
{
    private double _topInset;

    /// <summary>
    /// 星在这一行里居中时上面跳过多高。原文那一行标罗马音（「逐词对齐」）时头上多一条音，
    /// 星该对着字居中，不是对着「音 + 字」居中 —— 不跳的话它比原文高出半条音。默认 0，曲名那一行用不到。
    /// </summary>
    public double TopInset
    {
        get => _topInset;
        set
        {
            if (!double.IsFinite(value) || Math.Abs(_topInset - value) < 0.001) return;
            _topInset = value;
            InvalidateArrange();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (InternalChildren.Count == 0) return default;

        var title = InternalChildren[0];
        var star = InternalChildren.Count > 1 ? InternalChildren[1] : null;
        if (title.Visibility == Visibility.Collapsed)
        {
            star?.Measure(default);
            return default;
        }

        var starWidth = 0.0;
        var starHeight = 0.0;
        if (star is not null)
        {
            star.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            starWidth = star.DesiredSize.Width;
            starHeight = star.DesiredSize.Height;
        }

        title.Measure(new Size(Math.Max(0, availableSize.Width - starWidth), availableSize.Height));
        var width = title.DesiredSize.Width + starWidth;
        if (!double.IsInfinity(availableSize.Width)) width = Math.Min(width, availableSize.Width);
        return new Size(width, Math.Max(title.DesiredSize.Height, starHeight));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (InternalChildren.Count == 0) return finalSize;

        var title = InternalChildren[0];
        var star = InternalChildren.Count > 1 ? InternalChildren[1] : null;
        if (title.Visibility == Visibility.Collapsed)
        {
            star?.Arrange(default);
            return finalSize;
        }

        var starWidth = star?.DesiredSize.Width ?? 0;
        var titleWidth = Math.Max(0, Math.Min(title.DesiredSize.Width, finalSize.Width - starWidth));
        title.Arrange(new Rect(0, 0, titleWidth, finalSize.Height));
        if (star is not null)
        {
            var starHeight = Math.Min(star.DesiredSize.Height, finalSize.Height);
            var top = Math.Clamp(_topInset, 0, Math.Max(0, finalSize.Height - starHeight));
            star.Arrange(new Rect(titleWidth, top + ((finalSize.Height - top - starHeight) / 2), starWidth, starHeight));
        }

        return finalSize;
    }
}
