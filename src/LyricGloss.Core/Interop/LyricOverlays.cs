using System.Windows;
using System.Windows.Automation;

namespace LyricGloss.Core.Interop;

/// <summary>
/// 浮在歌词面板上面的按钮（右下角的「歌词选项」）占着哪几块。判高亮时要抠掉。
///
/// 当前行是按「哪一行的笔画最深」认的，而这个按钮的图标和正在唱的那一行一样黑（实测 2026-12-24：208–210），
/// 它压着的那一行于是永远够格当「当前行」。当前行固定停在面板第二行、按钮固定在右下角，所以错出来的总是
/// 「正在唱的 + 8」左右 —— 换句那一瞬新的一句还没变黑，按钮就赢了，歌词条闪出一句后面的歌词；歌词页刚打开时
/// 撞上它，<see cref="HighlightContinuity"/> 还会因为「那一行自己也够格」一路跟着错下去。
///
/// 不按 AutomationId 认（现在是 <c>LyricsMenuButton</c>）：Apple Music 更新时改过 id，改了又会悄悄错回去。
/// 认的是位置：歌词面板的同级、是个按钮、压在面板上、而且只有一小块。
/// </summary>
internal static class LyricOverlays
{
    /// <summary>按钮四周再多抠这么多像素：边缘的抗锯齿和描边也是深的。</summary>
    private const double Margin = 2;

    /// <summary>大过面板的这么多分之一就不是浮着的小按钮了（铺满整面的透明层也可能报成按钮），抠掉它等于没有歌词可量。</summary>
    private const double MaxPanelShare = 1.0 / 8;

    private static readonly CacheRequest SiblingCache = CreateCache();

    private static CacheRequest CreateCache()
    {
        var request = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.None };
        request.Add(AutomationElement.BoundingRectangleProperty);
        return request;
    }

    /// <summary>
    /// 面板的上一层。只在刚找到面板时取一次；取不到（面板正在重建）是 null，那一轮就不抠。
    /// </summary>
    public static AutomationElement? ParentOf(AutomationElement panel)
    {
        try
        {
            return TreeWalker.ControlViewWalker.GetParent(panel);
        }
        catch (Exception ex) when (UiaLyricsReader.IsTransientUiaFailure(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// 这一刻压在面板上的按钮。只看直接子节点、一次往返，不往下走（面板的同级里可能有待播清单，见 <see cref="PanelLocator"/>）。
    /// 读不到时是 null，调用方接着用上一次的。
    /// </summary>
    public static IReadOnlyList<Rect>? Read(AutomationElement parent, Rect panel)
    {
        try
        {
            using (SiblingCache.Activate())
            {
                var found = parent.FindAll(
                    TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                return Pick(panel, found.Cast<AutomationElement>().Select(element => element.Cached.BoundingRectangle));
            }
        }
        catch (Exception ex) when (UiaLyricsReader.IsTransientUiaFailure(ex))
        {
            return null;
        }
    }

    /// <summary>从同级按钮的矩形里挑出要抠掉的几块（已经含四周那圈余量）。</summary>
    public static IReadOnlyList<Rect> Pick(Rect panel, IEnumerable<Rect> buttons)
    {
        if (panel.IsEmpty) return [];

        var picked = new List<Rect>();
        foreach (var button in buttons)
        {
            // 屏幕外的元素报空矩形，或者宽高是无穷大（那种过不了下面的面积）。
            if (button.IsEmpty || button.Width <= 0 || button.Height <= 0) continue;
            if (button.Width * button.Height > panel.Width * panel.Height * MaxPanelShare) continue;
            if (Rect.Intersect(button, panel) is not { IsEmpty: false, Width: > 0, Height: > 0 }) continue;

            picked.Add(new Rect(button.X - Margin, button.Y - Margin, button.Width + (2 * Margin), button.Height + (2 * Margin)));
        }

        return picked;
    }
}
