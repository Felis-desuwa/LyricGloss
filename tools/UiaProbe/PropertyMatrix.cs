using System.Windows.Automation;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;

namespace UiaProbe;

/// <summary>
/// 在可见歌词行之间做属性差分，寻找能标识"当前正在唱的那一行"的信号。
///
/// 背景：AutomationId="CurrentLine" 实测只在窗口激活瞬间被设置一次，之后不再维护，
/// 常规播放时压根不存在，因此不能作为判定依据。TextPattern 的字重/颜色对所有行
/// 也返回相同的静态值。这里改用穷举法：把每行（以及它的 Group 父节点）的所有
/// UIA 属性都读出来，自动列出"在行之间存在差异"的属性。
///
/// 若某个属性恰好只有一行与众不同，那它就是我们要的高亮信号。
/// </summary>
internal static class PropertyMatrix
{
    /// <summary>值随行内容天然不同的属性，列出来也没意义，直接排除。</summary>
    private static readonly HashSet<string> Ignored =
    [
        "Name", "BoundingRectangle", "RuntimeId", "ClickablePoint",
        "LabeledBy", "NativeWindowHandle", "ProcessId", "AutomationId",
    ];

    public static void Run(LyricSelectors selectors)
    {
        var arbiter = new HostArbiter(selectors);
        arbiter.Tick();

        var host = arbiter.ActiveHost;
        if (host is null || !host.RefreshEligibility())
        {
            Console.WriteLine("没有打开歌词页的宿主。");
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

        // 只比对可见行：屏幕外的行状态没有参考价值。
        var visible = new List<(int Index, AutomationElement Element)>();
        for (var i = 0; i < found.Count; i++)
        {
            var rect = found[i].Current.BoundingRectangle;
            if (rect.IsEmpty || double.IsInfinity(rect.Width) || rect.Width <= 0) continue;
            visible.Add((i, found[i]));
        }

        if (visible.Count < 2)
        {
            Console.WriteLine($"可见行不足（{visible.Count} 行），无法比对。");
            return;
        }

        Console.WriteLine($"=== 属性差分（{visible.Count} 个可见行，下标 {visible[0].Index}..{visible[^1].Index}）===");
        Console.WriteLine();

        Compare("歌词行本身", visible.Select(v => v.Element).ToList(), visible);

        var walker = TreeWalker.ControlViewWalker;
        var parents = new List<AutomationElement>();
        foreach (var (_, element) in visible)
        {
            var parent = walker.GetParent(element);
            if (parent is not null) parents.Add(parent);
        }

        if (parents.Count == visible.Count)
        {
            Console.WriteLine();
            Compare("父节点 Group", parents, visible);
        }
    }

    private static void Compare(
        string label,
        IReadOnlyList<AutomationElement> elements,
        IReadOnlyList<(int Index, AutomationElement Element)> visible)
    {
        Console.WriteLine($"--- {label} ---");

        // 以第一个元素支持的属性集为基准逐个比对。
        var properties = elements[0].GetSupportedProperties();
        var differing = 0;

        foreach (var property in properties)
        {
            var name = property.ProgrammaticName.Split('.').Last().Replace("Property", string.Empty);
            if (Ignored.Contains(name)) continue;

            var values = new List<string>(elements.Count);
            foreach (var element in elements)
            {
                values.Add(Describe(element, property));
            }

            var distinct = values.Distinct(StringComparer.Ordinal).Count();
            if (distinct <= 1) continue;

            differing++;
            Console.WriteLine($"  {name}（{distinct} 种取值）");
            for (var i = 0; i < values.Count; i++)
            {
                // 只出现一次的取值最可疑 —— 当前行正是"与众不同"的那一个。
                var unique = values.Count(v => string.Equals(v, values[i], StringComparison.Ordinal)) == 1;
                Console.WriteLine($"      [{visible[i].Index,3}] {values[i]}{(unique ? "   <== 唯一值" : string.Empty)}");
            }
        }

        Console.WriteLine(differing == 0
            ? "  所有属性在各行之间完全相同 —— 此层级没有可用信号。"
            : $"  共 {differing} 个属性存在差异。");
    }

    private static string Describe(AutomationElement element, AutomationProperty property)
    {
        try
        {
            var value = element.GetCurrentPropertyValue(property, ignoreDefaultValue: false);
            if (value is null) return "<null>";
            if (ReferenceEquals(value, AutomationElement.NotSupported)) return "<不支持>";
            if (value is double[] doubles) return string.Join(",", doubles.Select(d => d.ToString("F0")));
            return value.ToString() ?? "<null>";
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException
                                       or System.Runtime.InteropServices.COMException
                                       or ElementNotAvailableException)
        {
            return "<读取失败>";
        }
    }
}
