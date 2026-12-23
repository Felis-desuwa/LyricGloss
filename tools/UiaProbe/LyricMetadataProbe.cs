using System.Windows.Automation;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;

namespace UiaProbe;

/// <summary>
/// 探测「Apple Music 有没有把每一行的时刻暴露在 UIA 上」。
///
/// 存在的理由：离线歌词需要一条时间轴，而时间轴目前只能靠**完整听一遍**慢慢学 ——
/// SMTC 定位被实测堵死（<see cref="SeekScanProbe"/>），没有别的捷径。
/// 如果 UIA 树上本来就带着时刻，那是最优解：一次遍历拿到整首，不联网、不靠第三方、
/// 也不用听完。
///
/// 值得一探的具体理由：Apple Music 的歌词是**逐字**高亮的，渲染层必然握有词级时刻。
/// 问题只是它有没有顺手挂到 UIA 上。
///
/// 与既有的 <see cref="PropertyMatrix"/> 不重复 —— 那个只打"行与行之间有差异"的属性，
/// 而且只看行本身与它的父 Group。这里补上它够不着的三块：
/// <list type="bullet">
/// <item>**一整行的全部属性**（含各行相同的那些）——
///       时刻若是挂在某个所有行都支持的属性上，差分法看得到，但值被差分逻辑淹没了。</item>
/// <item>**支持的模式**（Value / RangeValue / ItemContainer …）—— 差分法一个都不看。</item>
/// <item>**行的子树** —— 逐字高亮意味着行底下可能还有词级节点，那才是时刻最可能的落点。</item>
/// </list>
///
/// 默认不打印任何歌词文本，加 <c>--show-text</c> 才打印（与其余子命令一致）。
/// </summary>
internal static class LyricMetadataProbe
{
    /// <summary>取几行来看就够了。全打出来只会把真正的信号淹掉。</summary>
    private const int SampleLines = 3;

    /// <summary>子树最多往下钻几层。再深就不是"词"了。</summary>
    private const int MaxDepth = 4;

    public static void Run(LyricSelectors selectors, bool showText)
    {
        Console.WriteLine("--- 歌词行上有没有时刻信息 ---");

        var arbiter = new HostArbiter(selectors);
        arbiter.Tick();

        var host = arbiter.ActiveHost;
        if (host is null || !host.RefreshEligibility())
        {
            Console.WriteLine("  没有打开歌词页的宿主。把 Apple Music 的歌词页打开再跑。");
            Console.WriteLine();
            return;
        }

        var panel = UiaLyricsReader.FindPanel(host.Window, selectors);
        if (panel is null)
        {
            Console.WriteLine("  找不到歌词面板。");
            Console.WriteLine();
            return;
        }

        // 面板自己先看一遍：整份带时刻的文档若存在，最可能挂在容器上而不是每一行上。
        Console.WriteLine();
        Console.WriteLine("=== 歌词面板本身 ===");
        DumpElement(panel, showText, indent: "  ");

        var condition = new OrCondition(
            new PropertyCondition(AutomationElement.AutomationIdProperty, "Line"),
            new PropertyCondition(AutomationElement.AutomationIdProperty, "CurrentLine"));

        var found = panel.FindAll(TreeScope.Descendants, condition);
        if (found.Count == 0)
        {
            Console.WriteLine();
            Console.WriteLine("  面板里一行都没有。");
            Console.WriteLine();
            return;
        }

        var visible = new List<(int Index, AutomationElement Element)>();
        for (var i = 0; i < found.Count; i++)
        {
            var rect = found[i].Current.BoundingRectangle;
            if (rect.IsEmpty || double.IsInfinity(rect.Width) || rect.Width <= 0) continue;
            visible.Add((i, found[i]));
        }

        Console.WriteLine();
        Console.WriteLine($"=== 共 {found.Count} 行，可见 {visible.Count} 行 ===");

        var sample = visible.Count > 0 ? visible : [(0, found[0])];
        foreach (var (index, element) in sample.Take(SampleLines))
        {
            Console.WriteLine();
            Console.WriteLine($"--- 行 {index} ---");
            DumpElement(element, showText, indent: "  ");

            Console.WriteLine("  子树：");
            DumpSubtree(element, showText, depth: 1, indent: "    ");
        }

        Console.WriteLine();
        Console.WriteLine("怎么读：任何**逐行不同、且看起来像毫秒/秒/时间码**的取值都是线索。");
        Console.WriteLine("全是 <不支持> / <null> / 各行雷同，就说明这条路走不通，写进 docs/DEVELOPMENT.md 别再试。");
        Console.WriteLine();
    }

    /// <summary>把一个元素的全部受支持属性与模式打出来。</summary>
    private static void DumpElement(AutomationElement element, bool showText, string indent)
    {
        AutomationProperty[] properties;
        try
        {
            properties = element.GetSupportedProperties();
        }
        catch (Exception ex) when (IsTransient(ex))
        {
            Console.WriteLine($"{indent}<读属性失败：{ex.GetType().Name}>");
            return;
        }

        foreach (var property in properties.OrderBy(p => p.ProgrammaticName, StringComparer.Ordinal))
        {
            var name = property.ProgrammaticName.Split('.').Last().Replace("Property", string.Empty);

            // 这几个要么是歌词文本本身，要么是每次都变的运行时噪音。
            if (name is "BoundingRectangle" or "RuntimeId" or "ClickablePoint"
                or "NativeWindowHandle" or "ProcessId")
            {
                continue;
            }

            var value = Describe(element, property, showText, name);
            if (value.Length == 0) continue;

            Console.WriteLine($"{indent}{name,-24} {value}");
        }

        try
        {
            var patterns = element.GetSupportedPatterns();
            // 模式的 ProgrammaticName 形如 "ScrollPatternIdentifiers.Pattern" ——
            // 按 '.' 取末段拿到的是 "Pattern" 而不是模式名，全打成空串。
            var names = patterns
                .Select(p => p.ProgrammaticName.Split("Identifiers")[0])
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToArray();

            Console.WriteLine($"{indent}{"支持的模式",-24} {(names.Length == 0 ? "<无>" : string.Join(", ", names))}");

            // Value 模式最有可能藏结构化数据 —— 界面上看不见它，开发者拿它当自由字段用。
            if (patterns.Any(p => p.Id == ValuePattern.Pattern.Id)
                && element.TryGetCurrentPattern(ValuePattern.Pattern, out var raw)
                && raw is ValuePattern value)
            {
                Console.WriteLine($"{indent}{"Value.Value",-24} {Quote(value.Current.Value, showText)}");
            }
        }
        catch (Exception ex) when (IsTransient(ex))
        {
            Console.WriteLine($"{indent}<读模式失败：{ex.GetType().Name}>");
        }
    }

    private static void DumpSubtree(
        AutomationElement element, bool showText, int depth, string indent)
    {
        if (depth > MaxDepth)
        {
            Console.WriteLine($"{indent}…（更深的层不再展开）");
            return;
        }

        AutomationElementCollection children;
        try
        {
            children = element.FindAll(TreeScope.Children, Condition.TrueCondition);
        }
        catch (Exception ex) when (IsTransient(ex))
        {
            Console.WriteLine($"{indent}<枚举子节点失败：{ex.GetType().Name}>");
            return;
        }

        if (children.Count == 0)
        {
            if (depth == 1) Console.WriteLine($"{indent}<没有子节点 —— 行是叶子，词级时刻不在 UIA 上>");
            return;
        }

        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            string head;
            try
            {
                var current = child.Current;
                head = $"[{i}] {current.ControlType.ProgrammaticName.Split('.').Last()} " +
                       $"id={Quote(current.AutomationId, showText: true)} " +
                       $"class={Quote(current.ClassName, showText: true)} " +
                       $"name={Quote(current.Name, showText)}";
            }
            catch (Exception ex) when (IsTransient(ex))
            {
                head = $"[{i}] <读取失败：{ex.GetType().Name}>";
            }

            Console.WriteLine($"{indent}{head}");
            DumpElement(child, showText, indent + "    ");
            DumpSubtree(child, showText, depth + 1, indent + "    ");
        }
    }

    private static string Describe(
        AutomationElement element, AutomationProperty property, bool showText, string name)
    {
        try
        {
            var value = element.GetCurrentPropertyValue(property, ignoreDefaultValue: false);
            if (value is null) return "<null>";
            if (ReferenceEquals(value, AutomationElement.NotSupported)) return "<不支持>";

            if (value is double[] doubles) return string.Join(",", doubles.Select(d => d.ToString("F0")));
            if (value is int[] ints) return string.Join(",", ints);

            var text = value.ToString() ?? "<null>";
            if (text.Length == 0) return "<空>";

            // Name 就是歌词本身，默认不打印。
            return name == "Name" ? Quote(text, showText) : Quote(text, showText: true);
        }
        catch (Exception ex) when (IsTransient(ex))
        {
            return $"<读取失败：{ex.GetType().Name}>";
        }
    }

    /// <summary>不许打印的文本一律折成"N 字"。日志与探测都不留歌词内容。</summary>
    private static string Quote(string? value, bool showText)
    {
        if (string.IsNullOrEmpty(value)) return "<空>";
        if (showText) return value;

        // 数字、冒号、点、逗号这类**不可能是歌词**的短串照常打印 ——
        // 时间码正是长这样，遮掉它这个探测就白做了。
        var mechanical = value.Length <= 64 && value.All(
            c => char.IsAsciiDigit(c) || c is ':' or '.' or ',' or '-' or '+' or ' '
                 or '{' or '}' or '[' or ']' or '"' or '\'');

        return mechanical ? value : $"<{value.Length} 字>";
    }

    private static bool IsTransient(Exception ex) =>
        ex is ElementNotAvailableException or InvalidOperationException
            or NotSupportedException or System.Runtime.InteropServices.COMException;
}
