using System.Windows.Automation;
using System.Windows.Automation.Text;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;

namespace UiaProbe;

/// <summary>
/// 检查歌词行的 TextPattern 文本属性是否可读。
///
/// 动机：Apple Music 把当前行渲染成加粗高亮、其余行暗淡。如果 UIA 能读到
/// FontWeight 或 ForegroundColor，就能直接从渲染样式识别当前行，
/// 不依赖 AutomationId="CurrentLine" —— 后者疑似只在窗口有焦点时才被设置。
///
/// 这条路成立的话，失焦、后台播放都能正常显示译文。
/// </summary>
internal static class TextAttributes
{
    private static readonly (string Name, AutomationTextAttribute Attribute)[] Probed =
    [
        ("FontWeight", TextPattern.FontWeightAttribute),
        ("ForegroundColor", TextPattern.ForegroundColorAttribute),
        ("BackgroundColor", TextPattern.BackgroundColorAttribute),
        ("FontSize", TextPattern.FontSizeAttribute),
        ("FontName", TextPattern.FontNameAttribute),
        ("IsItalic", TextPattern.IsItalicAttribute),
    ];

    public static void Run(LyricSelectors selectors)
    {
        var arbiter = new HostArbiter(selectors);
        arbiter.Tick();

        var host = arbiter.ActiveHost;
        if (host is null || !host.RefreshEligibility())
        {
            Console.WriteLine("没有打开歌词页的宿主，无法检查文本属性。");
            return;
        }

        var panel = UiaLyricsReader.FindPanel(host.Window, selectors);
        if (panel is null)
        {
            Console.WriteLine("找不到歌词面板。");
            return;
        }

        var condition = new OrCondition(
            new PropertyCondition(AutomationElement.AutomationIdProperty, "Line"),
            new PropertyCondition(AutomationElement.AutomationIdProperty, "CurrentLine"));

        var found = panel.FindAll(TreeScope.Descendants, condition);
        Console.WriteLine($"=== 文本属性检查（{found.Count} 行）===");
        Console.WriteLine();

        var shown = 0;
        for (var i = 0; i < found.Count && shown < 12; i++)
        {
            var element = found[i];
            var rect = element.Current.BoundingRectangle;
            var visible = !rect.IsEmpty && !double.IsInfinity(rect.Width) && rect.Width > 0;
            var isCurrent = element.Current.AutomationId == "CurrentLine";

            // 只看可见行：屏幕外的行样式没有参考价值。
            if (!visible && !isCurrent) continue;
            shown++;

            Console.WriteLine($"[{i,3}] {(isCurrent ? "CurrentLine" : "Line")}  y={rect.Top,6:F0} h={rect.Height,4:F0}");

            if (element.TryGetCurrentPattern(TextPattern.Pattern, out var raw) &&
                raw is TextPattern textPattern)
            {
                DumpAttributes(textPattern);
            }
            else
            {
                Console.WriteLine("      不支持 TextPattern");
            }
        }
    }

    private static void DumpAttributes(TextPattern textPattern)
    {
        var range = textPattern.DocumentRange;
        foreach (var (name, attribute) in Probed)
        {
            object value;
            try
            {
                value = range.GetAttributeValue(attribute);
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException
                                           or System.Runtime.InteropServices.COMException)
            {
                Console.WriteLine($"      {name,-16} = <读取失败>");
                continue;
            }

            // MixedAttributeValue 表示范围内样式不统一；NotSupported 表示这个属性没实现。
            var text = value == TextPattern.MixedAttributeValue
                ? "<混合值>"
                : ReferenceEquals(value, AutomationElement.NotSupported)
                    ? "<不支持>"
                    : value?.ToString() ?? "<null>";

            Console.WriteLine($"      {name,-16} = {text}");
        }
    }
}
