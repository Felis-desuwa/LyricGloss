using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;

namespace UiaProbe;

/// <summary>
/// <c>--custody</c>：「后台托管歌词页」动手之前要量的三件事。
///
/// <list type="number">
///   <item>歌词按钮在哪、能不能被程序点（只读，有界搜索，不碰任何列表）；</item>
///   <item><c>--custody-invoke</c>：点一下，看歌词面板出没出来、Apple Music 卡没卡，再点回去；</item>
///   <item><c>--custody-min</c>：模拟一次最小化，拦下来改成挪到屏幕外，看歌词面板还在不在，最后放回原位。</item>
/// </list>
///
/// 后两步会动 Apple Music 的窗口，结束时都会还原。**绝不做整窗 UIA 遍历** —— 见 docs/DEVELOPMENT.md 那段卡死的根因。
/// </summary>
internal static class CustodyProbe
{
    private const int SearchBudget = 500;
    private const int SearchDepth = 12;

    public static void Run(LyricSelectors selectors, bool invoke, bool minimize, bool open = false)
    {
        Console.WriteLine("=== 后台托管探测（--custody）===");

        var hwnd = FindAppleMusic();
        if (hwnd == 0)
        {
            Console.WriteLine("  找不到 Apple Music 主窗口。");
            return;
        }

        Console.WriteLine($"  hwnd=0x{hwnd:X} iconic={Win32.IsIconic(hwnd)} hung={Win32.IsHungAppWindow(hwnd)}");
        var window = AutomationElement.FromHandle(hwnd);

        if (Environment.GetCommandLineArgs().Contains("--custody-where"))
        {
            WherePanel(window);
            return;
        }

        if (Environment.GetCommandLineArgs().Contains("--custody-pane"))
        {
            DumpPaneRoot(window);
            return;
        }

        if (Environment.GetCommandLineArgs().Contains("--custody-transport"))
        {
            DumpTransport(window);
            return;
        }

        if (Environment.GetCommandLineArgs().Contains("--custody-lyrics"))
        {
            DumpLyricsPanel(window);
            return;
        }

        if (Environment.GetCommandLineArgs().Contains("--custody-linestate"))
        {
            DumpLineState(window);
            return;
        }

        if (Environment.GetCommandLineArgs().Contains("--custody-favwatch"))
        {
            WatchFavorite(hwnd, window, 900);
            return;
        }

        if (Environment.GetCommandLineArgs().Contains("--custody-favtoggle"))
        {
            ToggleFavoriteTwice(hwnd, window);
            return;
        }

        var clock = Stopwatch.StartNew();
        var (button, path, visited) = FindLyricsButton(window);
        Console.WriteLine($"  有界搜索看了 {visited} 个节点，{clock.ElapsedMilliseconds}ms，hung={Win32.IsHungAppWindow(hwnd)}");

        if (button is null)
        {
            Console.WriteLine("  没找到歌词按钮。");
            return;
        }

        Console.WriteLine("  歌词按钮路径：");
        foreach (var step in path) Console.WriteLine($"    {step}");
        Describe(button);

        var store = new PanelPathStore(
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"custody-probe-{Environment.ProcessId}.json"),
            PanelLocator.BuiltInPaths);

        if (invoke) InvokeTest(hwnd, window, button, selectors, store);
        if (minimize) MinimizeTest(hwnd, window, button, selectors, store);
        if (open) EnsureOn(button);
    }

    private static bool IsOn(AutomationElement button) =>
        ((TogglePattern)button.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.On;

    private static void EnsureOn(AutomationElement button)
    {
        if (IsOn(button))
        {
            Console.WriteLine("  歌词页本来就开着。");
            return;
        }

        Press(button);
        Thread.Sleep(300);
        Console.WriteLine($"  已打开歌词页：{IsOn(button)}");
    }

    // ==================== 1. 找按钮 ====================

    private static (AutomationElement? Button, List<string> Path, int Visited) FindLyricsButton(AutomationElement window)
    {
        var cache = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.ClassNameProperty);
        cache.Add(AutomationElement.AutomationIdProperty);
        cache.Add(AutomationElement.NameProperty);

        var nodes = new List<(AutomationElement Element, int Parent, string Label)> { (window, -1, "窗口") };
        var level = new List<int> { 0 };
        var budget = SearchBudget;
        var buttons = new List<int>();

        for (var depth = 0; depth < SearchDepth && level.Count > 0 && budget > 0; depth++)
        {
            var next = new List<int>();
            foreach (var index in level)
            {
                if (budget <= 0) break;

                AutomationElementCollection children;
                using (cache.Activate())
                {
                    children = nodes[index].Element.FindAll(TreeScope.Children, Condition.TrueCondition);
                }

                budget -= children.Count;
                if (children.Count > PanelLocator.MaxChildrenPerLevel)
                {
                    Console.WriteLine($"    跳过一个列表（{children.Count} 个子节点）：{nodes[index].Label}");
                    continue;
                }

                foreach (AutomationElement child in children)
                {
                    // 列表不往里走（2026-09-18 在迷你播放器的待播清单里搜，把 Apple Music 拖死过）。
                    if (PanelLocator.IsListLike(child.Cached.ControlType)) continue;

                    var type = child.Cached.ControlType.ProgrammaticName.Replace("ControlType.", "");
                    var label = $"{type} class={child.Cached.ClassName} id={child.Cached.AutomationId} name={child.Cached.Name}";
                    nodes.Add((child, index, label));
                    next.Add(nodes.Count - 1);
                    if (child.Cached.ControlType == ControlType.Button) buttons.Add(nodes.Count - 1);
                }
            }

            level = next;
        }

        Console.WriteLine($"  找到 {buttons.Count} 个按钮：");
        foreach (var index in buttons.Take(40)) Console.WriteLine($"    [{index}] {nodes[index].Label}");

        var hit = buttons.FirstOrDefault(i =>
        {
            var e = nodes[i].Element;
            var name = e.Cached.Name ?? "";
            var id = e.Cached.AutomationId ?? "";
            return name.Contains("歌词") || name.Contains("Lyric", StringComparison.OrdinalIgnoreCase)
                   || id.Contains("Lyric", StringComparison.OrdinalIgnoreCase);
        }, -1);

        if (hit < 0) return (null, [], SearchBudget - budget);

        var path = new List<string>();
        for (var i = hit; i > 0; i = nodes[i].Parent) path.Add(nodes[i].Label);
        path.Reverse();
        return (nodes[hit].Element, path, SearchBudget - budget);
    }

    /// <summary>歌词面板现在挂在哪：跳过列表的有界广度搜索，找到就打印整条路径。只读。</summary>
    private static void WherePanel(AutomationElement window)
    {
        var cache = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.ClassNameProperty);
        cache.Add(AutomationElement.AutomationIdProperty);

        var nodes = new List<(AutomationElement Element, int Parent, string Label, int Depth)> { (window, -1, "窗口", 0) };
        var level = new List<int> { 0 };
        var budget = SearchBudget;

        for (var depth = 0; depth < SearchDepth && level.Count > 0 && budget > 0; depth++)
        {
            var next = new List<int>();
            foreach (var index in level)
            {
                if (budget <= 0) break;
                AutomationElementCollection children;
                using (cache.Activate()) children = nodes[index].Element.FindAll(TreeScope.Children, Condition.TrueCondition);
                budget -= children.Count;
                if (children.Count > PanelLocator.MaxChildrenPerLevel) continue;

                foreach (AutomationElement child in children)
                {
                    if (PanelLocator.IsListLike(child.Cached.ControlType)) continue;
                    var type = child.Cached.ControlType.ProgrammaticName.Replace("ControlType.", "");
                    nodes.Add((child, index, $"{type} class={child.Cached.ClassName} id={child.Cached.AutomationId}", depth + 1));
                    next.Add(nodes.Count - 1);

                    if (child.Cached.AutomationId == "TimeBasedLyrics")
                    {
                        Console.WriteLine($"  找到歌词面板（看了 {SearchBudget - budget} 个节点）：");
                        var chain = new List<string>();
                        for (var i = nodes.Count - 1; i > 0; i = nodes[i].Parent) chain.Add(nodes[i].Label);
                        chain.Reverse();
                        foreach (var step in chain) Console.WriteLine($"    {step}");
                        return;
                    }
                }
            }

            level = next;
        }

        Console.WriteLine($"  {SearchBudget - budget} 个节点内没找到歌词面板。前三层：");
        foreach (var node in nodes.Where(n => n.Depth is >= 1 and <= 4).Take(40))
        {
            Console.WriteLine($"    {new string(' ', node.Depth * 2)}{node.Label}");
        }
    }

    /// <summary>
    /// 右侧栏（<c>PaneRoot</c>）里此刻有什么：沿固定路径走到它，再往下有界看四层。只读。
    /// 不进列表、不进歌词面板本身 —— 面板里每一行的 Name 就是歌词原文，这里不打印。
    /// 用来找「此歌曲的歌词不可用」那类提示挂在哪。
    /// </summary>
    private static void DumpPaneRoot(AutomationElement window)
    {
        var path = PanelLocator.BuiltInPaths[HostKind.MainWindow];
        var paneRoot = PanelLocator.FollowExact(window, path.Take(path.Count - 2).ToList(), out var visited);
        if (paneRoot is null)
        {
            Console.WriteLine($"  沿路径 {visited} 个节点，没走到 PaneRoot。");
            return;
        }

        var cache = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.ClassNameProperty);
        cache.Add(AutomationElement.AutomationIdProperty);
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);
        cache.Add(AutomationElement.IsOffscreenProperty);

        var level = new List<(AutomationElement Element, int Depth)> { (paneRoot, 0) };
        var budget = 400;
        Console.WriteLine("  PaneRoot 之下：");

        while (level.Count > 0 && budget > 0)
        {
            var next = new List<(AutomationElement, int)>();
            foreach (var (element, depth) in level)
            {
                if (depth >= 5 || budget <= 0) continue;

                AutomationElementCollection children;
                using (cache.Activate()) children = element.FindAll(TreeScope.Children, Condition.TrueCondition);
                budget -= children.Count;
                if (children.Count > PanelLocator.MaxChildrenPerLevel) continue;

                foreach (AutomationElement child in children)
                {
                    var c = child.Cached;
                    var type = c.ControlType.ProgrammaticName.Replace("ControlType.", "");
                    var inPanel = c.AutomationId == "TimeBasedLyrics";
                    var name = inPanel || c.Name.Length == 0 ? "" : $" name=\"{(c.Name.Length > 40 ? c.Name[..40] + "…" : c.Name)}\"";
                    var r = c.BoundingRectangle;
                    Console.WriteLine($"    {new string(' ', (depth + 1) * 2)}{type} class={c.ClassName} id={c.AutomationId}{name} "
                                      + $"rect={(r.IsEmpty ? "空" : $"{r.Width:0}x{r.Height:0}")} offscreen={c.IsOffscreen}");

                    if (inPanel || PanelLocator.IsListLike(c.ControlType)) continue;
                    next.Add((child, depth + 1));
                }
            }

            level = next;
        }

        Console.WriteLine($"  （还剩预算 {budget}）");
    }

    /// <summary>
    /// <c>--custody-lyrics</c>：歌词面板（<c>TimeBasedLyrics</c>）里面长什么样。沿内置路径一层层走到面板（与运行时同一条路，
    /// 不做任何整窗搜索），然后只在面板里往下看几层、总共最多 400 个节点。
    ///
    /// 为什么要它：Apple Music 1.1792.39942.0（2026-11-08 自动更新）之后日志一直是「行数=0」—— 面板找得到，
    /// 按 <c>AutomationId=Line / CurrentLine</c> 一行都找不到，说明行的标识变了。这里打印每个节点的类型、类名、id、
    /// 名字的长度与短哈希（**不打印歌词文本**），同一组名字长度一行一行对得上歌词，就知道新的「行」是哪种节点。
    /// </summary>
    private static void DumpLyricsPanel(AutomationElement window)
    {
        var path = PanelLocator.BuiltInPaths[HostKind.MainWindow];
        var panel = PanelLocator.FollowExact(window, path, out var visited);
        if (panel is null)
        {
            Console.WriteLine($"  沿路径 {visited} 个节点，没走到 TimeBasedLyrics（歌词页没开？）。");
            return;
        }

        var cache = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.ClassNameProperty);
        cache.Add(AutomationElement.AutomationIdProperty);
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);
        cache.Add(AutomationElement.IsOffscreenProperty);

        var level = new List<(AutomationElement Element, int Depth)> { (panel, 0) };
        var budget = 400;
        var printed = 0;
        Console.WriteLine($"  沿路径 {visited} 个节点走到面板。面板之下（名字只给长度与哈希）：");

        while (level.Count > 0 && budget > 0)
        {
            var next = new List<(AutomationElement, int)>();
            foreach (var (element, depth) in level)
            {
                if (depth >= 4 || budget <= 0) continue;

                AutomationElementCollection children;
                using (cache.Activate()) children = element.FindAll(TreeScope.Children, Condition.TrueCondition);
                budget -= children.Count;

                // 同一层兄弟太多时只打前 12 个和最后 2 个：一首歌几十行，结构看前几行就够了。
                for (var i = 0; i < children.Count; i++)
                {
                    var c = children[i].Cached;
                    if (i < 12 || i >= children.Count - 2)
                    {
                        var type = c.ControlType.ProgrammaticName.Replace("ControlType.", "");
                        var r = c.BoundingRectangle;
                        var hash = c.Name.Length == 0
                            ? ""
                            : Convert.ToHexString(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(c.Name)))[..6];
                        Console.WriteLine($"    {new string(' ', depth * 2)}[{i}/{children.Count}] {type} class={c.ClassName} id={c.AutomationId} "
                                          + $"名字长度={c.Name.Length} {hash} {CharClasses(c.Name)} rect={(r.IsEmpty || double.IsInfinity(r.Width) ? "空" : $"{r.Left:0},{r.Top:0} {r.Width:0}x{r.Height:0}")} offscreen={c.IsOffscreen}");
                        printed++;
                    }
                    else if (i == 12)
                    {
                        Console.WriteLine($"    {new string(' ', depth * 2)}… 中间 {children.Count - 14} 个省略");
                    }

                    // 只往前几个孩子里钻：同一种行的内部结构看两三个就知道了，省预算。
                    if (i < 3 || (c.Name.Length == 0 && i < 6)) next.Add((children[i], depth + 1));
                }
            }

            level = next;
        }

        Console.WriteLine($"  （打印 {printed} 个，还剩预算 {budget}）");
    }

    /// <summary>
    /// 名字里各类字符各有几个（拉丁字母 / 假名 / 汉字 / 谚文 / 其它），**不打印文字本身**。
    /// 用来认一个没见过的节点装的是原文、罗马音还是译文：罗马音全是拉丁字母，简体译文全是汉字没有假名。
    /// </summary>
    private static string CharClasses(string name)
    {
        if (name.Length == 0) return "";
        int latin = 0, kana = 0, han = 0, hangul = 0, other = 0;
        var odd = new List<string>();
        for (var i = 0; i < name.Length; i++)
        {
            var ch = name[i];
            if (char.IsAsciiLetter(ch) || (ch >= '\u00C0' && ch <= '\u024F')) latin++;
            else if (ch >= '\u3040' && ch <= '\u30FF') kana++;
            else if ((ch >= '\u4E00' && ch <= '\u9FFF') || (ch >= '\u3400' && ch <= '\u4DBF')) han++;
            else if (ch >= '\uAC00' && ch <= '\uD7AF') hangul++;
            else if (!char.IsWhiteSpace(ch) && !char.IsPunctuation(ch))
            {
                other++;
                // 只给码位、类别与位置（第几个 / 共几个）：认这个字符是什么用，不泄露歌词。
                if (odd.Count < 8) odd.Add($"U+{(int)ch:X4}/{char.GetUnicodeCategory(ch)}@{i}");
            }
        }

        return $"[拉丁{latin} 假名{kana} 汉{han}{(hangul > 0 ? $" 谚{hangul}" : "")}{(other > 0 ? $" 其它{other}" : "")}]"
            + (odd.Count > 0 ? $" {{{string.Join(' ', odd)}}}" : "");
    }

    /// <summary>
    /// <c>--custody-linestate</c>：1.1792 起每一行是一个按钮，它（或它里面的 <c>LineContainer</c>）上有没有哪个属性标着「正在唱的那一行」。
    /// 沿内置路径走到面板，只看面板的直接子节点里屏幕上可见的那几个按钮，隔 2 秒读 4 遍它们与 <c>LineContainer</c> 的全部支持属性，
    /// 打印「各行之间取值不同」的那些（名字类属性只给长度，不打印歌词）。只读，不点任何东西。
    /// </summary>
    private static void DumpLineState(AutomationElement window)
    {
        var path = PanelLocator.BuiltInPaths[HostKind.MainWindow];
        var panel = PanelLocator.FollowExact(window, path, out var visited);
        if (panel is null)
        {
            Console.WriteLine($"  沿路径 {visited} 个节点，没走到 TimeBasedLyrics（歌词页没开？）。");
            return;
        }

        var lineCondition = new PropertyCondition(AutomationElement.AutomationIdProperty, "LineContainer");
        for (var round = 0; round < 4; round++)
        {
            if (round > 0) Thread.Sleep(2000);
            Console.WriteLine($"  --- 第 {round + 1} 遍 {DateTime.Now:HH:mm:ss.fff} ---");

            var rows = new List<(int Index, Dictionary<string, string> Values)>();
            var children = panel.FindAll(TreeScope.Children, Condition.TrueCondition);
            for (var i = 0; i < children.Count; i++)
            {
                var button = children[i];
                if (button.Current.IsOffscreen) continue;
                var text = button.FindFirst(TreeScope.Children, lineCondition);
                if (text is null) continue;

                var values = new Dictionary<string, string>();
                Read(button, "按钮.", values);
                Read(text, "文字.", values);
                rows.Add((i, values));
            }

            if (rows.Count == 0)
            {
                Console.WriteLine("    屏幕上没有可见的行。");
                continue;
            }

            var keys = rows.SelectMany(r => r.Values.Keys).Distinct().OrderBy(k => k, StringComparer.Ordinal).ToList();
            var differing = keys.Where(k => rows.Select(r => r.Values.GetValueOrDefault(k, "∅")).Distinct().Count() > 1).ToList();
            Console.WriteLine($"    可见行 {rows.Count} 个（面板子节点下标 {rows[0].Index}..{rows[^1].Index}），共 {keys.Count} 个属性，各行取值不同的 {differing.Count} 个：");
            foreach (var key in differing)
            {
                Console.WriteLine($"      {key}: " + string.Join(" | ", rows.Select(r => $"[{r.Index}]{r.Values.GetValueOrDefault(key, "∅")}")));
            }
        }
    }

    private static void Read(AutomationElement element, string prefix, Dictionary<string, string> into)
    {
        foreach (var property in element.GetSupportedProperties())
        {
            object value;
            try
            {
                value = element.GetCurrentPropertyValue(property, ignoreDefaultValue: true);
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or ArgumentException)
            {
                continue;
            }

            var name = property.ProgrammaticName.Replace("AutomationElementIdentifiers.", "").Replace("Property", "");
            if (value == AutomationElement.NotSupported) continue;

            // 名字类属性里是歌词本身：只给长度。矩形只给高与纵坐标的量级没意义，整个跳过（各行本来就不同）。
            string shown = value switch
            {
                string s when name.Contains("Name", StringComparison.Ordinal) || name.Contains("HelpText", StringComparison.Ordinal)
                              || name.Contains("ItemStatus", StringComparison.Ordinal) || name.Contains("Value", StringComparison.Ordinal)
                              || name.Contains("Description", StringComparison.Ordinal) || name.Contains("FullDescription", StringComparison.Ordinal)
                    => $"长{s.Length}",
                string s => s.Length > 24 ? s[..24] + "…" : s,
                System.Windows.Rect => "",
                int[] runtimeId => "",
                null => "null",
                _ => value.ToString() ?? "",
            };

            if (shown.Length == 0) continue;
            into[prefix + name] = shown;
        }
    }

    /// <summary>
    /// 顶栏传输控制带（<c>TransportBar</c>，歌词按钮就在这里）里有什么：沿固定路径走到它，往下有界看五层。只读，不点任何东西。
    /// 不进列表。按钮打印能不能点（Invoke / Toggle）与开关状态 —— 找「喜爱」按钮用。
    /// 名字截到 30 字：这一块里有曲名、艺人（不是歌词），只为认出是哪个元素。
    /// </summary>
    private static void DumpTransport(AutomationElement window)
    {
        var path = LyricsPageOpener.ButtonPath;
        var bar = PanelLocator.FollowExact(window, path.Take(path.Count - 1).ToList(), out var visited);
        if (bar is null)
        {
            Console.WriteLine($"  沿路径 {visited} 个节点，没走到 TransportBar。");
            return;
        }

        var cache = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.ClassNameProperty);
        cache.Add(AutomationElement.AutomationIdProperty);
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);
        cache.Add(AutomationElement.IsOffscreenProperty);
        cache.Add(AutomationElement.IsEnabledProperty);
        cache.Add(AutomationElement.IsInvokePatternAvailableProperty);
        cache.Add(AutomationElement.IsTogglePatternAvailableProperty);
        cache.Add(AutomationElement.HelpTextProperty);
        cache.Add(TogglePattern.ToggleStateProperty);

        var clock = Stopwatch.StartNew();
        var level = new List<(AutomationElement Element, int Depth)> { (bar, 0) };
        const int total = 300;
        var budget = total;
        Console.WriteLine("  TransportBar 之下：");
        while (level.Count > 0 && budget > 0)
        {
            var next = new List<(AutomationElement, int)>();
            foreach (var (element, depth) in level)
            {
                if (depth >= 5 || budget <= 0) continue;

                AutomationElementCollection children;
                using (cache.Activate()) children = element.FindAll(TreeScope.Children, Condition.TrueCondition);
                budget -= children.Count;
                if (children.Count > PanelLocator.MaxChildrenPerLevel) continue;

                foreach (AutomationElement child in children)
                {
                    var c = child.Cached;
                    var type = c.ControlType.ProgrammaticName.Replace("ControlType.", "");
                    var name = c.Name.Length == 0 ? "" : $" name=\"{Clip(c.Name)}\"";
                    var help = c.HelpText.Length == 0 ? "" : $" help=\"{Clip(c.HelpText)}\"";
                    var invoke = (bool)child.GetCachedPropertyValue(AutomationElement.IsInvokePatternAvailableProperty);
                    var toggle = (bool)child.GetCachedPropertyValue(AutomationElement.IsTogglePatternAvailableProperty);
                    var state = toggle ? $" toggle={child.GetCachedPropertyValue(TogglePattern.ToggleStateProperty)}" : "";
                    var r = c.BoundingRectangle;
                    Console.WriteLine($"    {new string(' ', (depth + 1) * 2)}{type} class={c.ClassName} id={c.AutomationId}{name}{help} "
                                      + $"rect={(r.IsEmpty ? "空" : $"{r.Width:0}x{r.Height:0}")} offscreen={c.IsOffscreen} enabled={c.IsEnabled}"
                                      + $"{(invoke ? " [Invoke]" : "")}{(toggle ? " [Toggle]" : "")}{state}");

                    if (PanelLocator.IsListLike(c.ControlType)) continue;
                    next.Add((child, depth + 1));
                }
            }

            level = next;
        }

        Console.WriteLine($"  （沿路径 {visited} 个节点，往下看了 {total - budget} 个，{clock.ElapsedMilliseconds}ms，还剩预算 {budget}）");

        // 「喜爱」按钮：LCD 里没有 AutomationId 的那个 Button。把它支持的每个属性、每个模式都读一遍（只读），
        // 看哪一样会随「已喜爱 / 没喜爱」变。
        var lcd = bar.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.AutomationIdProperty, "LCD"));
        if (lcd is null) return;
        foreach (AutomationElement child in lcd.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)))
        {
            if (child.Current.AutomationId.Length != 0) continue;
            Console.WriteLine($"  LCD 里没有 id 的按钮「{child.Current.Name}」的全部属性：");
            foreach (var property in child.GetSupportedProperties().OrderBy(x => x.ProgrammaticName))
            {
                object? value;
                try
                {
                    value = child.GetCurrentPropertyValue(property, true);
                }
                catch (Exception e)
                {
                    value = "（读失败 " + e.GetType().Name + "）";
                }

                if (value is null || value == AutomationElement.NotSupported) continue;
                if (value is string text && text.Length == 0) continue;
                if (value is System.Windows.Rect rect) value = $"{rect.X:0},{rect.Y:0} {rect.Width:0}x{rect.Height:0}";
                if (value is Array array) value = "[" + string.Join(",", array.Cast<object>()) + "]";
                Console.WriteLine($"    {property.ProgrammaticName.Replace("AutomationElementIdentifiers.", "")} = {value}");
            }

            Console.WriteLine("    模式：" + string.Join(" ", child.GetSupportedPatterns().Select(x => x.ProgrammaticName.Replace("PatternIdentifiers.Pattern", ""))));
            SnapButton(child.Current.BoundingRectangle);
        }

        static string Clip(string s) => s.Length > 30 ? s[..30] + "…" : s;
    }

    /// <summary>
    /// 让 Apple Music 自己把窗口画一遍（<c>PrintWindow</c>，与判高亮同一个办法），裁出这个按钮那一小块：
    /// 放大 8 倍存 PNG 到临时目录，并数像素 —— 星星是空心（只有描边）还是实心、有没有彩色。只读。
    /// </summary>
    private static void SnapButton(System.Windows.Rect screen)
    {
        var hwnd = FindAppleMusic();
        if (hwnd == 0 || screen.IsEmpty) return;
        if (!GetWindowRect(hwnd, out var w)) return;
        var width = w.Right - w.Left;
        var height = w.Bottom - w.Top;
        using var full = new System.Drawing.Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = System.Drawing.Graphics.FromImage(full))
        {
            var hdc = g.GetHdc();
            try
            {
                PrintWindow(hwnd, hdc, 2);
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
        }

        var x = (int)screen.X - w.Left;
        var y = (int)screen.Y - w.Top;
        var cw = (int)Math.Ceiling(screen.Width);
        var ch = (int)Math.Ceiling(screen.Height);
        if (x < 0 || y < 0 || x + cw > width || y + ch > height) return;

        var colored = 0;
        var bright = 0;
        var total = 0;
        double r = 0, gSum = 0, b = 0;
        for (var j = 0; j < ch; j++)
        {
            for (var i = 0; i < cw; i++)
            {
                var c = full.GetPixel(x + i, y + j);
                total++;
                var max = Math.Max(c.R, Math.Max(c.G, c.B));
                var min = Math.Min(c.R, Math.Min(c.G, c.B));
                if (max - min > 60) colored++;
                if (max > 150) bright++;
                r += c.R;
                gSum += c.G;
                b += c.B;
            }
        }

        var file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"am-favorite-{DateTime.Now:HHmmss}.png");
        using (var big = new System.Drawing.Bitmap(cw * 8, ch * 8))
        using (var g = System.Drawing.Graphics.FromImage(big))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
            g.DrawImage(full, new System.Drawing.Rectangle(0, 0, cw * 8, ch * 8), new System.Drawing.Rectangle(x, y, cw, ch), System.Drawing.GraphicsUnit.Pixel);
            big.Save(file, System.Drawing.Imaging.ImageFormat.Png);
        }

        Console.WriteLine($"    像素：{cw}x{ch}，彩色 {colored} 个、亮 {bright} 个，平均 RGB {r / total:0}/{gSum / total:0}/{b / total:0}  → {file}");
    }

    /// <summary>
    /// 只读地盯着「喜爱」那颗星：每 3 秒沿固定路径读一次 LCD（曲名 / 艺人，截短）与那颗星在不在、叫什么、像素像空心还是实心；
    /// 有变化才打印一行。Apple Music 卡死（<c>IsHungAppWindow</c>）时跳过那一拍。不点任何东西。
    /// </summary>
    private static void WatchFavorite(nint hwnd, AutomationElement window, int seconds)
    {
        Console.WriteLine($"  盯「喜爱」按钮 {seconds} 秒，每 3 秒一次，有变化才打印：");
        var last = "";
        var end = DateTime.Now.AddSeconds(seconds);
        var path = LyricsPageOpener.ButtonPath;
        while (DateTime.Now < end)
        {
            try
            {
                if (Win32.IsHungAppWindow(hwnd))
                {
                    Thread.Sleep(3000);
                    continue;
                }

                var bar = PanelLocator.FollowExact(window, path.Take(path.Count - 1).ToList(), out _);
                var lcd = bar?.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.AutomationIdProperty, "LCD"));
                var title = lcd?.Current.Name ?? "（没有 LCD）";
                if (title.Length > 36) title = title[..36] + "…";
                var star = "没有星";
                if (lcd is not null)
                {
                    foreach (AutomationElement child in lcd.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)))
                    {
                        if (child.Current.AutomationId.Length != 0) continue;
                        var fill = StarFill(hwnd, child.Current.BoundingRectangle);
                        star = $"「{child.Current.Name}」 offscreen={child.Current.IsOffscreen} {fill}";
                    }
                }

                var line = $"{title} | {star}";
                if (line != last)
                {
                    Console.WriteLine($"  {DateTime.Now:HH:mm:ss}  {line}");
                    last = line;
                }
            }
            catch (Exception e)
            {
                Console.WriteLine($"  {DateTime.Now:HH:mm:ss}  读失败 {e.GetType().Name}");
                window = AutomationElement.FromHandle(hwnd);
            }

            Thread.Sleep(3000);
        }
    }

    /// <summary>
    /// <c>--custody-favtoggle</c>：**会改你的资料库，跑之前想清楚。** 点一下「喜爱」、记下变化，再点一下还原。
    /// 每一步前问 <c>IsHungAppWindow</c>；记下 Invoke 用了多久、点完前台窗口有没有被 Apple Music 拿走（点歌词按钮时实测会）。
    /// </summary>
    private static void ToggleFavoriteTwice(nint hwnd, AutomationElement window)
    {
        AutomationElement? Find()
        {
            var path = LyricsPageOpener.ButtonPath;
            var bar = PanelLocator.FollowExact(window, path.Take(path.Count - 1).ToList(), out _);
            var lcd = bar?.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.AutomationIdProperty, "LCD"));
            if (lcd is null) return null;
            foreach (AutomationElement child in lcd.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)))
            {
                if (child.Current.AutomationId.Length == 0) return child;
            }

            return null;
        }

        void Report(string when)
        {
            var b = Find();
            if (b is null)
            {
                Console.WriteLine($"  {when}：没找到按钮");
                return;
            }

            Console.WriteLine($"  {when}：「{b.Current.Name}」 {StarFill(hwnd, b.Current.BoundingRectangle)}  前台=0x{GetForegroundWindow():X}");
            SnapButton(b.Current.BoundingRectangle);
        }

        bool Press(string what)
        {
            if (Win32.IsHungAppWindow(hwnd))
            {
                Console.WriteLine("  Apple Music 卡着，不点。");
                return false;
            }

            var b = Find();
            if (b is null || !b.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern)) return false;
            var before = GetForegroundWindow();
            var clock = Stopwatch.StartNew();
            ((InvokePattern)pattern).Invoke();
            var took = clock.ElapsedMilliseconds;
            Thread.Sleep(50);
            var after = GetForegroundWindow();
            Console.WriteLine($"  {what}：Invoke {took}ms 返回；前台 0x{before:X} → 0x{after:X}{(after == hwnd && before != hwnd ? "（被 Apple Music 拿走了）" : "")}");
            return true;
        }

        Report("点之前");
        if (!Press("第一下")) return;
        Thread.Sleep(1500);
        Report("第一下之后 1.5 秒");
        Thread.Sleep(3500);
        Report("第一下之后 5 秒");
        if (!Press("第二下（还原）")) return;
        Thread.Sleep(1500);
        Report("第二下之后 1.5 秒");
        Thread.Sleep(3500);
        Report("第二下之后 5 秒");
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    /// <summary>星星那一小块：比背景深的像素有几个（实心的星远多于空心的描边）、有没有彩色的。粗分到「深 N 彩 M」。</summary>
    private static string StarFill(nint hwnd, System.Windows.Rect screen)
    {
        if (screen.IsEmpty || !GetWindowRect(hwnd, out var w)) return "（没有矩形）";
        var width = w.Right - w.Left;
        var height = w.Bottom - w.Top;
        using var full = new System.Drawing.Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = System.Drawing.Graphics.FromImage(full))
        {
            var hdc = g.GetHdc();
            try
            {
                PrintWindow(hwnd, hdc, 2);
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
        }

        var x = (int)screen.X - w.Left;
        var y = (int)screen.Y - w.Top;
        var cw = (int)Math.Ceiling(screen.Width);
        var ch = (int)Math.Ceiling(screen.Height);
        if (x < 0 || y < 0 || x + cw > width || y + ch > height) return "（在窗口外）";
        var corner = full.GetPixel(x, y);
        var bg = (corner.R + corner.G + corner.B) / 3.0;
        int dark = 0, colored = 0;
        for (var j = 0; j < ch; j++)
        {
            for (var i = 0; i < cw; i++)
            {
                var c = full.GetPixel(x + i, y + j);
                if (Math.Abs(((c.R + c.G + c.B) / 3.0) - bg) > 40) dark++;
                if (Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B)) > 60) colored++;
            }
        }

        return $"异于底色 {dark} 彩色 {colored}";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(nint hwnd, nint hdc, uint flags);

    private static void Describe(AutomationElement button)
    {
        var invoke = (bool)button.GetCurrentPropertyValue(AutomationElement.IsInvokePatternAvailableProperty);
        var toggle = (bool)button.GetCurrentPropertyValue(AutomationElement.IsTogglePatternAvailableProperty);
        var selection = (bool)button.GetCurrentPropertyValue(AutomationElement.IsSelectionItemPatternAvailableProperty);
        Console.WriteLine($"  模式：Invoke={invoke} Toggle={toggle} SelectionItem={selection}");
        if (toggle) Console.WriteLine($"  开关状态：{((TogglePattern)button.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState}");
        if (selection) Console.WriteLine($"  选中：{((SelectionItemPattern)button.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected}");
    }

    private static void Press(AutomationElement button)
    {
        if ((bool)button.GetCurrentPropertyValue(AutomationElement.IsTogglePatternAvailableProperty))
        {
            ((TogglePattern)button.GetCurrentPattern(TogglePattern.Pattern)).Toggle();
            return;
        }

        ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
    }

    // ==================== 2. 点一下 ====================

    private static (bool Present, string How) Panel(AutomationElement window, LyricSelectors selectors, PanelPathStore store)
    {
        var panel = PanelLocator.Find(window, HostKind.MainWindow, selectors, store, out var how, out _);
        if (panel is null) return (false, how);

        try
        {
            var rect = panel.Current.BoundingRectangle;
            return (!rect.IsEmpty && rect.Width > 0, $"{how}，矩形 {rect.Width:F0}x{rect.Height:F0}");
        }
        catch (ElementNotAvailableException)
        {
            return (false, "元素已失效");
        }
    }

    private static void InvokeTest(nint hwnd, AutomationElement window, AutomationElement button,
        LyricSelectors selectors, PanelPathStore store)
    {
        Console.WriteLine();
        Console.WriteLine("  --- 点一下歌词按钮 ---");
        var before = Panel(window, selectors, store);
        Console.WriteLine($"  点之前：面板 {(before.Present ? "在" : "不在")}（{before.How}）");

        var clock = Stopwatch.StartNew();
        Press(button);
        Console.WriteLine($"  点击调用返回 {clock.ElapsedMilliseconds}ms");

        var flipped = WaitFor(() => Panel(window, selectors, store).Present != before.Present, 5000, out var waited);
        Console.WriteLine($"  面板{(flipped ? "变了" : "没变")}：{waited}ms，hung={Win32.IsHungAppWindow(hwnd)}");
        Describe(button);

        for (var i = 0; i < 10; i++)
        {
            Thread.Sleep(300);
            if (Win32.IsHungAppWindow(hwnd)) Console.WriteLine($"  !! 第 {i} 次检查 Apple Music 无响应");
        }

        Console.WriteLine("  点回去，恢复原状……");
        Press(button);
        var restored = WaitFor(() => Panel(window, selectors, store).Present == before.Present, 5000, out waited);
        Console.WriteLine($"  {(restored ? "已恢复" : "没恢复")}：{waited}ms，hung={Win32.IsHungAppWindow(hwnd)}");
    }

    // ==================== 3. 拦最小化 ====================

    private delegate void WinEventProc(nint hook, uint evt, nint hwnd, int idObject, int idChild, uint thread, uint time);

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(uint min, uint max, nint module, WinEventProc proc, uint pid, uint tid, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(nint hook);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(nint hwnd, int cmd);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out MSG msg, nint hwnd, uint min, uint max, uint remove);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(nint hwnd, ref WINDOWPLACEMENT placement);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPlacement(nint hwnd, ref WINDOWPLACEMENT placement);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint Hwnd;
        public uint Message;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int Length;
        public int Flags;
        public int ShowCmd;
        public int MinX, MinY, MaxX, MaxY;
        public int Left, Top, Right, Bottom;
    }

    private const int SW_MINIMIZE = 6;
    private const int SW_SHOWNOACTIVATE = 4;
    private const int SW_SHOWMINNOACTIVE = 7;

    private static void MinimizeTest(
        nint hwnd, AutomationElement window, AutomationElement button, LyricSelectors selectors, PanelPathStore store)
    {
        Console.WriteLine();
        Console.WriteLine("  --- 拦最小化 ---");

        if (Win32.IsIconic(hwnd))
        {
            Console.WriteLine("  Apple Music 本来就最小化着，跳过。");
            return;
        }

        var original = new WINDOWPLACEMENT { Length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        GetWindowPlacement(hwnd, ref original);
        Win32.GetWindowRect(hwnd, out var rect);
        Console.WriteLine($"  原位 ({rect.Left},{rect.Top}) {rect.Width}x{rect.Height}，面板：{Panel(window, selectors, store).How}");

        var virtualLeft = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        var parkX = virtualLeft - rect.Width - 200;

        // SetWindowPlacement 会把「完全在屏幕外」的还原位置拉回屏幕里（上一轮实测落到了 x=0）。
        // 留 1 像素在屏幕内躲开那道校正，还原之后再用 SetWindowPos 异步挪到彻底看不见。
        var sliverX = virtualLeft - rect.Width + 1;

        var clock = Stopwatch.StartNew();
        long seenAt = -1, restoredAt = -1;
        uint pid;
        Win32.GetWindowThreadProcessId(hwnd, out pid);

        WinEventProc proc = (_, evt, target, idObject, _, _, _) =>
        {
            if (target != hwnd || idObject != 0) return;
            if (evt != Win32.EVENT_SYSTEM_MINIMIZESTART || seenAt >= 0) return;

            seenAt = clock.ElapsedMilliseconds;

            // 最小化进行中：先把「还原后的位置」改到屏幕外（仍保持最小化），再异步还原。
            // 这样它直接还原到屏幕外，不会先在原位闪一下。
            var placement = new WINDOWPLACEMENT { Length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            GetWindowPlacement(hwnd, ref placement);
            var width = placement.Right - placement.Left;
            var height = placement.Bottom - placement.Top;
            placement.Left = sliverX;
            placement.Right = sliverX + width;
            placement.Top = rect.Top;
            placement.Bottom = rect.Top + height;
            placement.ShowCmd = SW_SHOWMINNOACTIVE;
            SetWindowPlacement(hwnd, ref placement);
            ShowWindowAsync(hwnd, SW_SHOWNOACTIVATE);
            Win32.SetWindowPos(hwnd, 0, parkX, rect.Top, 0, 0,
                Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_ASYNCWINDOWPOS);
            restoredAt = clock.ElapsedMilliseconds;
        };

        var hook = SetWinEventHook(Win32.EVENT_SYSTEM_MINIMIZESTART, Win32.EVENT_SYSTEM_MINIMIZEEND,
            0, proc, pid, 0, Win32.WINEVENT_OUTOFCONTEXT);

        try
        {
            ShowWindowAsync(hwnd, SW_MINIMIZE);
            Pump(800);

            Console.WriteLine($"  还原后歌词开关：{(IsOn(button) ? "开" : "关")}");
            if (!IsOn(button))
            {
                var pressed = Stopwatch.StartNew();
                Press(button);
                Console.WriteLine($"  替用户重新点开：调用 {pressed.ElapsedMilliseconds}ms");
            }

            Pump(2200);

            Win32.GetWindowRect(hwnd, out var after);
            var panel = Panel(window, selectors, store);
            Console.WriteLine($"  最小化事件 {seenAt}ms 收到，{restoredAt}ms 发出还原");
            Console.WriteLine($"  3 秒后：iconic={Win32.IsIconic(hwnd)} 位置 ({after.Left},{after.Top}) " +
                              $"前台是它={Win32.GetForegroundWindow() == hwnd} hung={Win32.IsHungAppWindow(hwnd)}");
            Console.WriteLine($"  面板：{(panel.Present ? "在" : "不在")}（{panel.How}）");
        }
        finally
        {
            UnhookWinEvent(hook);
            GC.KeepAlive(proc);

            original.ShowCmd = SW_SHOWNOACTIVATE;
            SetWindowPlacement(hwnd, ref original);
            Pump(800);
            Win32.GetWindowRect(hwnd, out var back);
            Console.WriteLine($"  已放回 ({back.Left},{back.Top}) iconic={Win32.IsIconic(hwnd)}");
        }
    }

    private static void Pump(int milliseconds)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < milliseconds)
        {
            while (PeekMessage(out var msg, 0, 0, 0, 1))
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }

            Thread.Sleep(10);
        }
    }

    private static bool WaitFor(Func<bool> condition, int timeoutMs, out long waited)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            if (condition())
            {
                waited = clock.ElapsedMilliseconds;
                return true;
            }

            Thread.Sleep(150);
        }

        waited = clock.ElapsedMilliseconds;
        return false;
    }

    private static nint FindAppleMusic()
    {
        foreach (var process in Process.GetProcessesByName("AppleMusic"))
        {
            using (process)
            {
                if (process.MainWindowHandle != 0) return process.MainWindowHandle;
            }
        }

        return 0;
    }
}
