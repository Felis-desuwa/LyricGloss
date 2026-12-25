using System.IO;
using System.Text.Json;
using System.Windows.Automation;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Lyrics;
using UiaCondition = System.Windows.Automation.Condition;

namespace LyricGloss.Core.Interop;

/// <summary>从窗口往下走到歌词面板的一步。</summary>
public sealed record PanelPathStep(int ControlTypeId, string ClassName, string AutomationId);

/// <summary>
/// 找歌词面板，**绝不遍历整个窗口**。
///
/// <para>
/// 原来的找法是 <c>window.FindFirst(TreeScope.Descendants, AutomationId=TimeBasedLyrics)</c>，
/// 找不到再用 <c>FindAll(Descendants, ClassName=ScrollViewer)</c> 把每个 ScrollViewer 翻出来打分。
/// 面板在的时候前者找到就停，没事；**面板不在的时候两者都会把整个窗口从头走到尾**，
/// 专辑墙、播放列表那些几千项的虚拟化列表全在里面。
/// </para>
/// <para>
/// 实测 2026-09-12，三件事对上：Apple Music 单独开着 54 秒一切正常，LyricGloss 一启动
/// 2 秒内它就卡死（第一拍正是面板不在时的整树遍历）；卡死时它的界面线程满核空转，
/// 采样 40 次有 24 次在 Microsoft.UI.Xaml.dll、10 次在 wintypes.dll、1 次在 uiautomationcore.dll；
/// 把我们结束掉之后它照样空转、再也不恢复。此前两次卡死也都发生在面板不在的时刻
/// （切歌重建歌词视图、刚启动）。
/// </para>
/// <para>
/// 现在的找法：面板第一次被找到时，顺着它往上走到窗口，记下每一层的
/// (控件类型, 类名, AutomationId)——往上走只有路径深度那么多次调用。
/// 以后面板不在时，只沿这条路往下一层一层看直接子节点，走不通就停，不去碰任何别的子树。
/// 路径落盘，因为最危险的恰恰是「刚启动、歌词页还没开」的那一刻。
/// </para>
/// </summary>
public static class PanelLocator
{
    /// <summary>沿路径往下走时，某一层的直接子节点超过这个数就当作列表、不从那里走。</summary>
    public const int MaxChildrenPerLevel = 150;

    /// <summary>沿路径往下走（含回溯）最多看多少个节点。</summary>
    public const int MaxFollowNodes = 400;

    /// <summary>有界搜索总共最多看多少个节点。</summary>
    public const int MaxSearchNodes = 400;

    /// <summary>
    /// 列表类控件：搜索时**一律不往里走**，不管它有几个子节点。
    ///
    /// 实测 2026-09-18 22:04：用户在迷你播放器里关掉歌词，那块地方换成待播清单；
    /// 我们按路径找不到面板，退到「在父节点下找两层」，而那个父节点底下就是整个迷你播放器、
    /// 包括那张清单。那一拍在 UIA 调用上卡了 60368ms，Apple Music 从此界面线程满核空转
    /// （3 秒吃 3047ms CPU），跟 2026-09-12 那次整窗遍历是同一个症状，只能结束重开。
    /// 「超过 150 个子节点才当列表」挡不住一张几十首的清单 —— 要按控件类型挡。
    ///
    /// 歌词面板以及它的每一层上级都是 Pane / ScrollViewer / Custom / Window，这条不会误伤。
    /// </summary>
    public static bool IsListLike(ControlType type) =>
        type == ControlType.List || type == ControlType.ListItem
        || type == ControlType.Tree || type == ControlType.TreeItem
        || type == ControlType.DataGrid || type == ControlType.DataItem
        || type == ControlType.Table;

    /// <summary>往上记路径时最多走多深。实测深度见 docs/DEVELOPMENT.md。</summary>
    public const int MaxDepth = 60;

    private static readonly CacheRequest ChildCache = CreateChildCache();

    private static CacheRequest CreateChildCache()
    {
        var request = new CacheRequest
        {
            TreeScope = TreeScope.Element,
            // 要继续往下走，得留着元素引用，所以是 Full 不是 None。
            AutomationElementMode = AutomationElementMode.Full,
        };
        request.Add(AutomationElement.ControlTypeProperty);
        request.Add(AutomationElement.ClassNameProperty);
        request.Add(AutomationElement.AutomationIdProperty);
        return request;
    }

    /// <summary>
    /// 从面板往上走到窗口，返回从窗口的子节点到面板本身的那一串（不含窗口）。
    /// 走不到窗口（中途元素失效、或者超深）返回 null。
    /// </summary>
    public static IReadOnlyList<PanelPathStep>? Record(AutomationElement window, AutomationElement panel)
    {
        try
        {
            var windowId = window.GetRuntimeId();
            var walker = TreeWalker.ControlViewWalker;
            var steps = new List<PanelPathStep>();
            var current = panel;

            for (var depth = 0; depth < MaxDepth && current is not null; depth++)
            {
                if (current.GetRuntimeId().SequenceEqual(windowId))
                {
                    steps.Reverse();
                    return steps;
                }

                steps.Add(new PanelPathStep(
                    current.Current.ControlType.Id,
                    current.Current.ClassName ?? string.Empty,
                    current.Current.AutomationId ?? string.Empty));

                current = walker.GetParent(current);
            }

            return null;
        }
        catch (Exception ex) when (UiaLyricsReader.IsTransientUiaFailure(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// 内置路径。实测 Apple Music 1.1540.23042.0，2026-09-12，<c>UiaProbe --panelpath</c>：
    ///
    /// <code>
    /// 窗口
    ///  └ Pane    DesktopChildSiteBridge            （窗口下 4 个子节点）
    ///     └ Pane    InputSiteWindowClass           （1 个）
    ///        └ Custom  id=NavView                  （3 个）
    ///           └ Window  SplitViewPane id=PaneRoot  （NavView 下 7 个）
    ///              └ Pane    ScrollViewer id=TimeBasedLyrics  （PaneRoot 下只有它 1 个）
    /// </code>
    ///
    /// 沿这条路找一次总共看 16 个节点左右。曲库那一大片挂在 NavView 的另一侧，
    /// 原来的整窗遍历正是把那一侧走了个遍。迷你播放器没有内置路径：它窗口里没有曲库，
    /// 第一次允许整窗找，找到之后记下来。
    /// </summary>
    public static readonly IReadOnlyDictionary<HostKind, IReadOnlyList<PanelPathStep>> BuiltInPaths =
        new Dictionary<HostKind, IReadOnlyList<PanelPathStep>>
        {
            [HostKind.MainWindow] =
            [
                new(ControlType.Pane.Id, "Microsoft.UI.Content.DesktopChildSiteBridge", ""),
                new(ControlType.Pane.Id, "InputSiteWindowClass", ""),
                new(ControlType.Custom.Id, "", "NavView"),
                new(ControlType.Window.Id, "SplitViewPane", "PaneRoot"),
                new(ControlType.Pane.Id, "ScrollViewer", "TimeBasedLyrics"),
            ],
        };

    /// <summary>
    /// 找歌词面板。找不到返回 null，**任何情况下都不会遍历主窗口的整棵树**。
    /// </summary>
    /// <param name="how">这次是怎么找的，写日志用。</param>
    /// <param name="unavailable">
    /// 面板不在、而 Apple Music 在那个位置写着「此歌曲的歌词不可用」时，就是那句话（原样）；否则空串。
    /// 顺路看的 —— 走到面板父节点那一层时本来就要列一遍它的直接子节点。
    /// </param>
    public static AutomationElement? Find(
        AutomationElement window, HostKind kind, LyricSelectors selectors, PanelPathStore store,
        out string how, out string unavailable)
    {
        unavailable = string.Empty;

        // 两条路（内置的、学到的）每次只走一条，换不换由 store 定。
        var path = store.Next(kind, out var other);
        if (path is not null)
        {
            var route = other ? "沿另一条路径" : "沿路径";
            var panel = Follow(window, path, selectors, out var visited, out var parent, out var notice);
            if (panel is not null)
            {
                store.Report(kind, other, PanelPathResult.Found);
                how = $"{route} {visited} 个节点";
                return panel;
            }

            // 这首本来就没有歌词，Apple Music 自己说了。不用再往下补找 —— 知道面板为什么不在了。
            unavailable = ReadNotice(notice);
            if (unavailable.Length > 0)
            {
                store.Report(kind, other, PanelPathResult.NoLyrics);
                how = $"{route} {visited} 个节点，Apple Music 显示没有歌词";
                return null;
            }

            store.Report(kind, other, parent is null ? PanelPathResult.Broken : PanelPathResult.NoPanel);

            // 一路都对上了，只差最后一层：面板的父节点（主窗口里是 PaneRoot）还在，
            // 但面板不是它的直接子节点。可能是 Apple Music 在中间多包了一层，
            // 也可能只是歌词页没开。只在这个父节点下面找 —— 那是侧边栏自己那一小片，
            // 不会碰到曲库。找到了就把新路径记下来。
            // 换着看另一条的那一次不补找：那条路多半是过时的，它的「父节点」是什么说不准。
            if (parent is not null && !other)
            {
                // 只往下看两层：够覆盖「中间多包了一层」，又碰不到待播清单的内容。
                panel = SearchBounded(parent, selectors, maxDepth: 2);
                if (panel is not null)
                {
                    var recorded = Record(window, panel);
                    if (recorded is not null) store.Put(kind, recorded);
                    how = $"{route} {visited} 个节点，父节点下补找";
                    return panel;
                }
            }

            how = $"{route} {visited} 个节点，没有";
            return null;
        }

        // 没有记下的路径。主窗口永远有内置路径，走到这里的只有迷你播放器。
        // 这里仍然把主窗口挡一道：万一哪天内置路径被删了，也不能退回整窗遍历。
        if (kind == HostKind.MainWindow)
        {
            how = "主窗口没有路径，不搜";
            return null;
        }

        var found = SearchBounded(window, selectors, maxDepth: 16);
        if (found is not null)
        {
            var recorded = Record(window, found);
            if (recorded is not null) store.Put(kind, recorded);
        }

        how = found is not null ? "整窗（迷你播放器）" : "整窗（迷你播放器），没有";
        return found;
    }

    /// <summary>
    /// 「此歌曲的歌词不可用」那个提示此刻看不看得见、写的是什么。看不见（藏着、矩形为空）一律当没有 ——
    /// 歌词正常显示时它是否还留在树上没有实测过，不能只凭「在树上」就下结论。
    /// 只在路径那一层真的遇到它时才调，三次跨进程读。
    /// </summary>
    private static string ReadNotice(AutomationElement? notice)
    {
        if (notice is null) return string.Empty;

        try
        {
            var current = notice.Current;
            if (current.IsOffscreen) return string.Empty;

            var rect = current.BoundingRectangle;
            if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0) return string.Empty;

            return current.Name?.Trim() ?? string.Empty;
        }
        catch (Exception ex) when (UiaLyricsReader.IsTransientUiaFailure(ex))
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 有界的广度优先搜索：最多往下 <paramref name="maxDepth"/> 层、总共最多看
    /// <see cref="MaxSearchNodes"/> 个节点，某一层直接子节点超过 <see cref="MaxChildrenPerLevel"/>
    /// 就当作列表、不往里钻。
    ///
    /// **不能用 <c>FindFirst(TreeScope.Descendants)</c>**：面板的父节点 PaneRoot 是右侧那个侧栏，
    /// 歌词页关着时里面多半是「待播清单」—— 一个可能很长的虚拟化列表，整子树走一遍
    /// 和原来那个整窗遍历是同一类问题。迷你播放器同理，它也有待播清单。
    /// </summary>
    private static AutomationElement? SearchBounded(AutomationElement root, LyricSelectors selectors, int maxDepth)
    {
        try
        {
            var budget = MaxSearchNodes;
            var level = new List<AutomationElement> { root };

            for (var depth = 0; depth < maxDepth && level.Count > 0 && budget > 0; depth++)
            {
                var next = new List<AutomationElement>();
                foreach (var node in level)
                {
                    if (budget <= 0) break;

                    AutomationElementCollection children;
                    using (ChildCache.Activate())
                    {
                        children = node.FindAll(TreeScope.Children, UiaCondition.TrueCondition);
                    }

                    budget -= children.Count;
                    if (children.Count > MaxChildrenPerLevel) continue;

                    for (var i = 0; i < children.Count; i++)
                    {
                        var child = children[i];
                        if (selectors.IsPanelId(child.Cached.AutomationId)) return child;

                        // 列表不往里走，见 IsListLike。
                        if (IsListLike(child.Cached.ControlType)) continue;
                        next.Add(child);
                    }
                }

                level = next;
            }

            return null;
        }
        catch (Exception ex) when (UiaLyricsReader.IsTransientUiaFailure(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// 沿记下的路径往下走。每一层只看当前节点的**直接子节点**，按 (类型, 类名, id) 匹配；
    /// 同一层有多个匹配（没 id 的 Grid 常常有好几个）就逐个试，总共最多看
    /// <see cref="MaxFollowNodes"/> 个节点。走不通返回 null —— **不会**退回整树搜索。
    /// </summary>
    /// <param name="visited">实际看了多少个节点，写日志用。</param>
    /// <param name="panelParent">除最后一层外全都对上时，面板的那个父节点；否则 null。</param>
    /// <param name="unavailableNotice">面板那一层上「此歌曲的歌词不可用」那个提示元素（没找到面板时才有意义）。</param>
    public static AutomationElement? Follow(
        AutomationElement window, IReadOnlyList<PanelPathStep> path, LyricSelectors selectors,
        out int visited, out AutomationElement? panelParent, out AutomationElement? unavailableNotice)
    {
        visited = 0;
        panelParent = null;
        unavailableNotice = null;
        if (path.Count == 0 || !selectors.IsPanelId(path[^1].AutomationId)) return null;

        try
        {
            var budget = MaxFollowNodes;
            AutomationElement? parent = null;
            AutomationElement? notice = null;
            var found = Descend(window, path, 0, selectors, ref budget, ref parent, ref notice);
            visited = MaxFollowNodes - budget;
            panelParent = found is null ? parent : null;
            unavailableNotice = found is null ? notice : null;
            return found;
        }
        catch (Exception ex) when (UiaLyricsReader.IsTransientUiaFailure(ex))
        {
            visited = MaxFollowNodes;
            return null;
        }
    }

    /// <summary>
    /// 沿路径往下走到最后一层，逐层按 (类型, 类名, id) 精确匹配。规矩与 <see cref="Follow"/> 相同：
    /// 只看直接子节点、某层超过 <see cref="MaxChildrenPerLevel"/> 个就当列表不走、
    /// 总共最多看 <see cref="MaxFollowNodes"/> 个节点，走不通返回 null，**不会**退回任何搜索。
    /// 给歌词面板以外的东西用（歌词按钮，见 <c>LyricsPageOpener</c>）。
    /// </summary>
    public static AutomationElement? FollowExact(
        AutomationElement window, IReadOnlyList<PanelPathStep> path, out int visited)
    {
        visited = 0;
        if (path.Count == 0) return null;

        try
        {
            var budget = MaxFollowNodes;
            var found = DescendExact(window, path, 0, ref budget);
            visited = MaxFollowNodes - budget;
            return found;
        }
        catch (Exception ex) when (UiaLyricsReader.IsTransientUiaFailure(ex))
        {
            visited = MaxFollowNodes;
            return null;
        }
    }

    private static AutomationElement? DescendExact(
        AutomationElement parent, IReadOnlyList<PanelPathStep> path, int level, ref int budget)
    {
        if (budget <= 0) return null;

        AutomationElementCollection children;
        using (ChildCache.Activate())
        {
            children = parent.FindAll(TreeScope.Children, UiaCondition.TrueCondition);
        }

        budget -= children.Count;
        if (children.Count > MaxChildrenPerLevel) return null;

        var step = path[level];
        for (var i = 0; i < children.Count && budget > 0; i++)
        {
            var child = children[i];
            if (!Matches(child, step)) continue;
            if (level == path.Count - 1) return child;

            var found = DescendExact(child, path, level + 1, ref budget);
            if (found is not null) return found;
        }

        return null;
    }

    private static AutomationElement? Descend(
        AutomationElement parent, IReadOnlyList<PanelPathStep> path, int level,
        LyricSelectors selectors, ref int budget, ref AutomationElement? panelParent,
        ref AutomationElement? unavailable)
    {
        if (budget <= 0) return null;

        // 走到了面板的父节点那一层：记下来，面板找不到时调用方在它下面补找。
        if (level == path.Count - 1) panelParent ??= parent;

        AutomationElementCollection children;
        using (ChildCache.Activate())
        {
            children = parent.FindAll(TreeScope.Children, UiaCondition.TrueCondition);
        }

        budget -= children.Count;

        // 直接子节点这么多，这一层就是列表。路径不该从列表里穿过去；
        // 真穿过去了（Apple Music 改了结构）也宁可找不到，不能在这里翻几千项。
        if (children.Count > MaxChildrenPerLevel) return null;

        var step = path[level];
        for (var i = 0; i < children.Count && budget > 0; i++)
        {
            var child = children[i];

            // 面板那一层上，没有歌词时 Apple Music 放的是一句提示。已经列出来了，顺手认一下。
            if (level == path.Count - 1 && IsUnavailable(child, selectors)) unavailable ??= child;

            if (!Matches(child, step)) continue;

            if (level == path.Count - 1)
            {
                return selectors.IsPanelId(child.Cached.AutomationId) ? child : null;
            }

            var found = Descend(child, path, level + 1, selectors, ref budget, ref panelParent, ref unavailable);
            if (found is not null) return found;
        }

        return null;
    }

    private static bool IsUnavailable(AutomationElement element, LyricSelectors selectors)
    {
        try
        {
            return selectors.IsUnavailableId(element.Cached.AutomationId);
        }
        catch (Exception ex) when (UiaLyricsReader.IsTransientUiaFailure(ex))
        {
            return false;
        }
    }

    private static bool Matches(AutomationElement element, PanelPathStep step)
    {
        try
        {
            return element.Cached.ControlType.Id == step.ControlTypeId
                   && string.Equals(element.Cached.ClassName ?? string.Empty, step.ClassName, StringComparison.Ordinal)
                   && string.Equals(element.Cached.AutomationId ?? string.Empty, step.AutomationId, StringComparison.Ordinal);
        }
        catch (Exception ex) when (UiaLyricsReader.IsTransientUiaFailure(ex))
        {
            return false;
        }
    }
}

/// <summary>沿一条路径走下来的结果。</summary>
public enum PanelPathResult
{
    /// <summary>找到了面板。</summary>
    Found,

    /// <summary>走到了面板那一层，Apple Music 在那里写着「此歌曲的歌词不可用」：路是对的，只是这首没词。</summary>
    NoLyrics,

    /// <summary>走到了面板的父节点，面板不在。多半是歌词页没开，也可能是面板搬了家 —— 分不出来。</summary>
    NoPanel,

    /// <summary>半路就断了，连父节点都没走到。多半是 Apple Music 改了结构，也可能是它刚启动、界面还没建好。</summary>
    Broken,
}

/// <summary>
/// 按宿主类型（主窗口 / 迷你播放器）存路径。落盘在 <c>%LOCALAPPDATA%\LyricGloss\panel-paths.json</c>。
///
/// 必须落盘：最危险的时刻是「刚启动、歌词页还没开」，那时候内存里什么都没有。
/// 读写失败一律静默退回内置默认值 —— 这是个缓存，坏了不能影响启动。
///
/// <para>
/// 每种宿主最多两条：程序内置的、这台机器上学到的。**内置的从不写进文件** —— 原来写了，于是用户只要用过一次迷你播放器，
/// 主窗口当时那条内置路径就固化在盘上，之后发新版改了内置路径也永远轮不到（盘上的压着它）。
/// </para>
///
/// <para>
/// 先走哪条：学到的那条记着「当时的内置路径是哪一条」。内置没变过 = 它就是在内置不好使的时候学的，先走它；
/// 内置更新过（或者是旧格式的文件，说不清）= 先走新的内置。走错了能自己换：见 <see cref="Next"/>。
/// </para>
///
/// <para>
/// **每次找只走一条，不会两条都走一遍**：找一次对 Apple Music 的 UIA 调用不比原来多。
/// 换着看另一条的那一次更少 —— 只沿路径走，不在父节点下补找（见 <see cref="PanelLocator.Find"/>）。
/// </para>
/// </summary>
public sealed class PanelPathStore
{
    /// <summary>走得到父节点、面板不在时，隔几次看一眼另一条。</summary>
    private const int GlanceEvery = 4;

    private const int FileVersion = 2;

    private sealed class Entry
    {
        public IReadOnlyList<PanelPathStep>? BuiltIn;
        public IReadOnlyList<PanelPathStep>? Learned;

        /// <summary>学到（或上次用学到的那条找到面板）时内置路径的指纹。空 = 不知道，先走内置的。</summary>
        public string Under = string.Empty;

        public bool UseLearned;

        /// <summary>现在这条在这次运行里走通过。</summary>
        public bool Proven;

        /// <summary>
        /// 现在这条在**这一次打开的 Apple Music** 里走通过。它重开过之后可能已经是新版本，
        /// 旧路径的父节点还在、面板搬了家的话，每次都是「走得到、面板不在」，和歌词页关着一模一样。
        /// 与 <see cref="Proven"/> 分开记：那个还管着「刚断、另一条到得了父节点就换过去」，重开时界面没建好的那一两次不该触发它。
        /// </summary>
        public bool FoundSinceRestart;

        /// <summary>现在这条上一次走的时候，连父节点都没走到。</summary>
        public bool CurrentFailed;

        /// <summary>下一次该看另一条：现在这条刚断过，还没去看。</summary>
        public bool GlanceNext;

        /// <summary>离上一次看另一条过了几次。</summary>
        public int SinceGlance;

        public IReadOnlyList<PanelPathStep>? Current => UseLearned ? Learned : BuiltIn;

        public IReadOnlyList<PanelPathStep>? Other => UseLearned ? BuiltIn : Learned;

        public string BuiltInMark => BuiltIn is null ? string.Empty : Mark(BuiltIn);
    }

    private readonly string _path;
    private readonly object _gate = new();
    private readonly Dictionary<HostKind, Entry> _entries = [];

    public PanelPathStore(string path, IReadOnlyDictionary<HostKind, IReadOnlyList<PanelPathStep>> defaults)
    {
        _path = path;
        foreach (var kind in Enum.GetValues<HostKind>())
        {
            _entries[kind] = new Entry { BuiltIn = defaults.TryGetValue(kind, out var steps) ? steps : null };
        }

        Load();

        foreach (var entry in _entries.Values)
        {
            entry.UseLearned = entry.Learned is not null && (entry.BuiltIn is null || entry.Under == entry.BuiltInMark);
        }
    }

    private static readonly Lazy<PanelPathStore> SharedStore =
        new(() => new PanelPathStore(DefaultPath, PanelLocator.BuiltInPaths));

    /// <summary>进程内共用一份。仲裁器、设置页诊断、探测工具各自 new 一个的话会互相覆盖文件。</summary>
    public static PanelPathStore Shared => SharedStore.Value;

    /// <summary>默认位置。</summary>
    public static string DefaultPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LyricGloss", "panel-paths.json");

    /// <summary>现在用的那条。一条都没有是 null（迷你播放器还没学到）。</summary>
    public IReadOnlyList<PanelPathStep>? Get(HostKind kind)
    {
        lock (_gate) return _entries[kind].Current;
    }

    /// <summary>
    /// 这一次走哪条。走完用 <see cref="Report"/> 告诉它结果。平时就是现在用的那条，两种情形换着看一眼另一条：
    /// 上一次连父节点都没走到；或者走得到、面板一直不在，而 Apple Music 这次打开之后它还从没走通过。
    /// 走通过的那条只是面板不在时不换：那就是歌词页关着，拿一次去看另一条，刚打开歌词页时就晚几秒接上。
    /// </summary>
    /// <param name="other">这次看的是另一条。</param>
    public IReadOnlyList<PanelPathStep>? Next(HostKind kind, out bool other)
    {
        lock (_gate)
        {
            var entry = _entries[kind];
            other = entry.Other is not null
                    && (entry.GlanceNext || (!entry.FoundSinceRestart && entry.SinceGlance >= GlanceEvery - 1));
            entry.SinceGlance = other ? 0 : entry.SinceGlance + 1;

            // 另一条看过之后先回到现在这条，下一次再说。
            if (other) entry.GlanceNext = false;
            return other ? entry.Other : entry.Current;
        }
    }

    /// <summary>
    /// Apple Music 换了一个进程（重开、更新之后重开）。更新必然换进程，所以按进程认就够；
    /// 不按窗口认 —— 主窗口与迷你播放器来回切时窗口也会重新认一遍，白白多看几次另一条。
    /// </summary>
    public void OnAppleMusicRestarted()
    {
        lock (_gate)
        {
            foreach (var entry in _entries.Values) entry.FoundSinceRestart = false;
        }
    }

    /// <summary>走完了。另一条走通了（或者现在这条连父节点都到不了、它到得了）就换过去。</summary>
    public void Report(HostKind kind, bool other, PanelPathResult result)
    {
        byte[]? file = null;
        lock (_gate)
        {
            var entry = _entries[kind];
            var good = result is PanelPathResult.Found or PanelPathResult.NoLyrics;

            if (!other)
            {
                entry.GlanceNext = result == PanelPathResult.Broken;
                entry.CurrentFailed = entry.GlanceNext;
            }
            else if (good || (result == PanelPathResult.NoPanel && entry.CurrentFailed && !entry.Proven))
            {
                entry.UseLearned = !entry.UseLearned;
                entry.Proven = false;
                entry.FoundSinceRestart = false;
                entry.CurrentFailed = false;
                Log.Write($"[仲裁] {kind} 歌词面板换成{(entry.UseLearned ? "这台机器上学到的" : "内置的")}那条路径");
            }
            else
            {
                return;
            }

            if (good) entry.Proven = entry.FoundSinceRestart = true;

            // 真的找到了面板才落盘：下次启动从这条开始。
            if (result == PanelPathResult.Found && entry.Learned is not null)
            {
                var under = entry.UseLearned ? entry.BuiltInMark : string.Empty;
                if (entry.BuiltIn is not null && entry.Under != under)
                {
                    entry.Under = under;
                    file = Serialize();
                }
            }
        }

        if (file is not null) Write(file);
    }

    /// <summary>记下一条新路径，之后先走它。和现在用的一样就什么都不做，免得每次找到面板都写一次盘。</summary>
    public void Put(HostKind kind, IReadOnlyList<PanelPathStep> steps)
    {
        if (steps.Count == 0) return;

        byte[] file;
        lock (_gate)
        {
            var entry = _entries[kind];
            if (entry.Current is { } current && current.SequenceEqual(steps)) return;

            entry.Proven = entry.FoundSinceRestart = true;
            entry.GlanceNext = false;
            entry.CurrentFailed = false;
            entry.UseLearned = entry.BuiltIn is null || !entry.BuiltIn.SequenceEqual(steps);
            if (entry.UseLearned) entry.Learned = steps;
            entry.Under = entry.UseLearned ? entry.BuiltInMark : string.Empty;
            file = Serialize();
        }

        Log.Write($"[仲裁] 记下 {kind} 歌词面板路径，深度 {steps.Count}");
        Write(file);
    }

    // ==================== 文件 ====================

    /// <summary>
    /// <c>{"version":2,"learned":{"MiniPlayer":{"under":"…","steps":[…]}}}</c>。
    /// 旧格式没有 version，顶层直接是宿主名 → 步骤，主窗口那条多半是当时的内置路径，所以读成「不知道是在哪条内置下学的」。
    /// </summary>
    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;

            using var document = JsonDocument.Parse(File.ReadAllBytes(_path));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            var legacy = !root.TryGetProperty("version", out _);
            var learned = root;
            if (!legacy && (!root.TryGetProperty("learned", out learned) || learned.ValueKind != JsonValueKind.Object)) return;

            foreach (var property in learned.EnumerateObject())
            {
                if (!Enum.TryParse<HostKind>(property.Name, out var kind) || !_entries.TryGetValue(kind, out var entry)) continue;

                var steps = property.Value;
                var under = string.Empty;
                if (!legacy)
                {
                    if (property.Value.ValueKind != JsonValueKind.Object || !property.Value.TryGetProperty("steps", out steps)) continue;
                    if (property.Value.TryGetProperty("under", out var mark) && mark.ValueKind == JsonValueKind.String)
                        under = mark.GetString() ?? string.Empty;
                }

                if (ReadSteps(steps) is not { } read || (entry.BuiltIn?.SequenceEqual(read) ?? false)) continue;
                entry.Learned = read;
                entry.Under = under;
            }
        }
        catch (Exception ex) when (AtomicFile.IsFileFailure(ex) || ex is JsonException or InvalidOperationException)
        {
            // 用默认值。
        }
    }

    /// <summary>一条不对只丢这一条。缺了哪一样、是 null、长得离谱，都算不对。</summary>
    private static PanelPathStep[]? ReadSteps(JsonElement value)
    {
        try
        {
            var steps = value.Deserialize<PanelPathStep?[]>();
            return steps is { Length: > 0 and <= PanelLocator.MaxDepth }
                   && steps.All(s => s is { ClassName: not null, AutomationId: not null })
                ? steps!
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private byte[] Serialize() => JsonSerializer.SerializeToUtf8Bytes(
        new
        {
            version = FileVersion,
            learned = _entries.Where(e => e.Value.Learned is not null).ToDictionary(
                e => e.Key.ToString(),
                e => new { under = e.Value.Under, steps = e.Value.Learned!.ToArray() }),
        },
        new JsonSerializerOptions { WriteIndented = true });

    /// <summary>写不进去就算了，下次启动从内置的开始。不重试：这里在采集线程上。</summary>
    private void Write(byte[] file)
    {
        if (!AtomicFile.TryWrite(_path, file, out var error, retryDelaysMs: []))
            Log.WriteDeduped("[仲裁]", $"歌词面板路径没存上：{AtomicFile.Describe(error)}");
    }

    private static string Mark(IReadOnlyList<PanelPathStep> steps) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            string.Join('\n', steps.Select(s => $"{s.ControlTypeId}|{s.ClassName}|{s.AutomationId}")))))[..16];
}
