using System.IO;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using Xunit;
using AutomationProperties = System.Windows.Automation.AutomationProperties;

namespace LyricGloss.Tests;

/// <summary>
/// 盘上记的路径不能永远压过程序内置的新路径，失效了要换得回来。
///
/// 原来写盘时把**所有**路径一起写进去，包括当时的内置路径。于是用户只要用过一次迷你播放器，
/// 主窗口那条旧的内置路径就固化在他的机器上：Apple Music 改了结构、我们发新版更新了内置路径，
/// 对他一点用都没有，实时歌词再也不出现，而且没有整窗搜索兜底。
/// </summary>
public class PanelPathRotationTests
{
    private const HostKind Main = HostKind.MainWindow;
    private const HostKind Mini = HostKind.MiniPlayer;

    private static PanelPathStep Step(string id) => new(50033, "Pane", id);

    private static readonly PanelPathStep[] OldBuiltIn = [Step("Old"), Step("TimeBasedLyrics")];
    private static readonly PanelPathStep[] NewBuiltIn = [Step("New"), Step("Side"), Step("TimeBasedLyrics")];
    private static readonly PanelPathStep[] LearnedMain = [Step("New"), Step("Side"), Step("Wrap"), Step("TimeBasedLyrics")];
    private static readonly PanelPathStep[] LearnedMini = [Step("Root"), Step("TimeBasedLyrics")];

    private static Dictionary<HostKind, IReadOnlyList<PanelPathStep>> BuiltIn(PanelPathStep[] main) => new() { [Main] = main };

    /// <summary>2.x 以前写出来的样子：顶层直接是宿主名，主窗口那一条是当时的内置路径。</summary>
    private const string LegacyFile = """
        {
          "MainWindow": [
            { "ControlTypeId": 50033, "ClassName": "Pane", "AutomationId": "Old" },
            { "ControlTypeId": 50033, "ClassName": "Pane", "AutomationId": "TimeBasedLyrics" }
          ],
          "MiniPlayer": [
            { "ControlTypeId": 50033, "ClassName": "Pane", "AutomationId": "Root" },
            { "ControlTypeId": 50033, "ClassName": "Pane", "AutomationId": "TimeBasedLyrics" }
          ]
        }
        """;

    private sealed class TempFile : IDisposable
    {
        public readonly string Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "panel-paths-" + Guid.NewGuid().ToString("N") + ".json");

        public PanelPathStore Open(PanelPathStep[] main) => new(Path, BuiltIn(main));

        public void Dispose() => File.Delete(Path);
    }

    /// <summary>走一次：这次用的是哪条。</summary>
    private static IReadOnlyList<PanelPathStep>? Try(PanelPathStore store, HostKind kind, Func<IReadOnlyList<PanelPathStep>, PanelPathResult> look)
    {
        var path = store.Next(kind, out var other);
        if (path is not null) store.Report(kind, other, look(path));
        return path;
    }

    [Fact]
    public void 发新版更新了内置路径_老用户立刻用上_迷你播放器学到的还在()
    {
        using var file = new TempFile();
        File.WriteAllText(file.Path, LegacyFile);

        var store = file.Open(NewBuiltIn);

        Assert.Equal(NewBuiltIn, store.Get(Main));
        Assert.Equal(LearnedMini, store.Get(Mini));
    }

    [Fact]
    public void 新格式同样_内置更新之后先用内置的()
    {
        using var file = new TempFile();
        file.Open(OldBuiltIn).Put(Main, LearnedMain);

        // 内置没变过：学到的那条是在这条内置不好使的时候学的，接着用它。
        Assert.Equal(LearnedMain, file.Open(OldBuiltIn).Get(Main));

        // 内置变了：先用新的。
        Assert.Equal(NewBuiltIn, file.Open(NewBuiltIn).Get(Main));
    }

    [Fact]
    public void 记迷你播放器那条时_不把主窗口的内置路径写进文件()
    {
        using var file = new TempFile();
        file.Open(OldBuiltIn).Put(Mini, LearnedMini);

        Assert.DoesNotContain("Old", File.ReadAllText(file.Path));
        Assert.DoesNotContain(Main.ToString(), File.ReadAllText(file.Path));
    }

    [Fact]
    public void 内置的走不通_自己换成学到的_重启之后还是它()
    {
        // 旧格式里主窗口那条可能真是学到的，而新的内置路径恰好不对。
        using var file = new TempFile();
        File.WriteAllText(file.Path, LegacyFile);
        var store = file.Open(NewBuiltIn);

        static PanelPathResult Look(IReadOnlyList<PanelPathStep> path) =>
            path[0].AutomationId == "Old" ? PanelPathResult.Found : PanelPathResult.Broken;

        Assert.Equal(NewBuiltIn, Try(store, Main, Look));
        Assert.Equal(OldBuiltIn, Try(store, Main, Look));
        Assert.Equal(OldBuiltIn, Try(store, Main, Look));

        Assert.Equal(OldBuiltIn, file.Open(NewBuiltIn).Get(Main));
        Assert.Equal(LearnedMini, file.Open(NewBuiltIn).Get(Mini));
    }

    [Fact]
    public void 学到的走不通了_换回内置的_重启之后还是内置的()
    {
        using var file = new TempFile();
        file.Open(NewBuiltIn).Put(Main, LearnedMain);
        var store = file.Open(NewBuiltIn);

        static PanelPathResult Look(IReadOnlyList<PanelPathStep> path) =>
            path.Count == NewBuiltIn.Length ? PanelPathResult.Found : PanelPathResult.Broken;

        Assert.Equal(LearnedMain, Try(store, Main, Look));
        Assert.Equal(NewBuiltIn, Try(store, Main, Look));
        Assert.Equal(NewBuiltIn, Try(store, Main, Look));
        Assert.Equal(NewBuiltIn, file.Open(NewBuiltIn).Get(Main));
    }

    [Fact]
    public void 走到了父节点但面板一直不在_也会偶尔看一眼另一条()
    {
        // 「走得到父节点、面板不在」多半只是歌词页没开，但也可能是面板搬了家。分不出来，所以隔几次看一眼。
        using var file = new TempFile();
        File.WriteAllText(file.Path, LegacyFile);
        var store = file.Open(NewBuiltIn);

        var tried = Enumerable.Range(0, 12).Select(_ => Try(store, Main, _ => PanelPathResult.NoPanel)!).ToList();

        Assert.Equal(3, tried.Count(p => p.SequenceEqual(OldBuiltIn)));
        Assert.Equal(NewBuiltIn, tried[0]);
        Assert.Equal(NewBuiltIn, store.Get(Main));
    }

    [Fact]
    public void 这次运行里找到过的那条_歌词页关着时不再去看另一条()
    {
        // 轮到看另一条的那一次等于白看，刚打开歌词页时会晚几秒接上。
        using var file = new TempFile();
        File.WriteAllText(file.Path, LegacyFile);
        var store = file.Open(NewBuiltIn);
        Try(store, Main, _ => PanelPathResult.Found);

        for (var i = 0; i < 20; i++) Assert.Equal(NewBuiltIn, Try(store, Main, _ => PanelPathResult.NoPanel));

        // Apple Music 更新、重开之后连父节点都走不到了：还是要看另一条。
        Try(store, Main, _ => PanelPathResult.Broken);
        Assert.Equal(OldBuiltIn, Try(store, Main, _ => PanelPathResult.Broken));
    }

    /// <summary>
    /// 程序一直开着、Apple Music 更新后重开：旧路径的父节点还在，面板搬到了够不着的地方。
    /// 每次都是「走得到、面板不在」，和歌词页关着分不出来 —— 原来旧路径这次运行里走通过，就再也不看新的那条，要重启才好。
    /// </summary>
    [Fact]
    public void 中途更新了AppleMusic_旧路径走得到却没有面板_会去看新的那条()
    {
        using var file = new TempFile();
        File.WriteAllText(file.Path, LegacyFile);
        var store = file.Open(NewBuiltIn);
        for (var i = 0; i < 3; i++) Try(store, Main, path => path[0].AutomationId == "Old" ? PanelPathResult.Found : PanelPathResult.Broken);
        Assert.Equal(OldBuiltIn, store.Get(Main));

        static PanelPathResult Updated(IReadOnlyList<PanelPathStep> path) =>
            path[0].AutomationId == "New" ? PanelPathResult.Found : PanelPathResult.NoPanel;

        for (var i = 0; i < 20; i++) Assert.Equal(OldBuiltIn, Try(store, Main, _ => PanelPathResult.NoPanel));

        store.OnAppleMusicRestarted();
        for (var i = 0; i < 4; i++) Try(store, Main, Updated);
        Assert.Equal(NewBuiltIn, store.Get(Main));

        // 换过去、找到了之后又回到「歌词页关着就不去看另一条」。
        for (var i = 0; i < 20; i++) Assert.Equal(NewBuiltIn, Try(store, Main, _ => PanelPathResult.NoPanel));
    }

    /// <summary>平常重开 Apple Music：界面没建好那一两次走断了，不许因此把对的那条换成过时的。</summary>
    [Fact]
    public void 重开AppleMusic时走断一两次_不换到过时的那条()
    {
        using var file = new TempFile();
        File.WriteAllText(file.Path, LegacyFile);
        var store = file.Open(NewBuiltIn);
        Try(store, Main, _ => PanelPathResult.Found);

        store.OnAppleMusicRestarted();
        static PanelPathResult Building(IReadOnlyList<PanelPathStep> path) =>
            path[0].AutomationId == "Old" ? PanelPathResult.NoPanel : PanelPathResult.Broken;
        for (var i = 0; i < 6; i++) Try(store, Main, Building);

        Assert.Equal(NewBuiltIn, store.Get(Main));
    }

    [Fact]
    public void 认到新的AppleMusic进程时会说一声()
    {
        // 真的 HostArbiter 要有 Apple Music 才走得到那一步，按源码守。
        var source = File.ReadAllText(Path.Combine(SourceRoot(), "src", "LyricGloss.Core", "Interop", "HostArbiter.cs"));
        var found = source.IndexOf("_processId = FindAppleMusicProcessId();", StringComparison.Ordinal);
        var told = source.IndexOf("PanelPathStore.Shared.OnAppleMusicRestarted();", StringComparison.Ordinal);
        Assert.InRange(told, found, found + 600);
    }

    private static string SourceRoot([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    [Fact]
    public void 一条连父节点都到不了_另一条到得了_换过去()
    {
        using var file = new TempFile();
        File.WriteAllText(file.Path, LegacyFile);
        var store = file.Open(NewBuiltIn);

        static PanelPathResult Look(IReadOnlyList<PanelPathStep> path) =>
            path[0].AutomationId == "Old" ? PanelPathResult.NoPanel : PanelPathResult.Broken;

        Try(store, Main, Look);
        Try(store, Main, Look);
        Assert.Equal(OldBuiltIn, store.Get(Main));

        // 还没真的找到过面板，不落盘。
        Assert.Equal(NewBuiltIn, file.Open(NewBuiltIn).Get(Main));
    }

    [Fact]
    public void 只有一条路时_每次都是它()
    {
        using var file = new TempFile();
        var store = file.Open(NewBuiltIn);
        store.Put(Mini, LearnedMini);

        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(NewBuiltIn, Try(store, Main, _ => PanelPathResult.Broken));
            Assert.Equal(LearnedMini, Try(store, Mini, _ => PanelPathResult.Broken));
        }
    }

    [Theory]
    [InlineData("""{ "version": 2, "learned": { "MiniPlayer": { "under": "", "steps": [ null ] } } }""")]
    [InlineData("""{ "version": 2, "learned": { "MiniPlayer": { "under": "", "steps": [ { "ControlTypeId": 1, "ClassName": null, "AutomationId": "x" } ] } } }""")]
    [InlineData("""{ "version": 2, "learned": { "MiniPlayer": 5, "别的": {} } }""")]
    [InlineData("""{ "version": 99, "以后的格式": [] }""")]
    [InlineData("""{ "MiniPlayer": [ null ], "MainWindow": "?" }""")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("")]
    public void 文件里的东西不对_当没有_不抛(string content)
    {
        using var file = new TempFile();
        File.WriteAllText(file.Path, content);

        var store = file.Open(NewBuiltIn);

        Assert.Equal(NewBuiltIn, store.Get(Main));
        Assert.Null(store.Get(Mini));
    }

    [Fact]
    public void 一条坏了不连累另一条()
    {
        using var file = new TempFile();
        File.WriteAllText(file.Path, LegacyFile.Replace("\"AutomationId\": \"Old\"", "\"AutomationId\": 7"));
        Assert.Equal(LearnedMini, file.Open(NewBuiltIn).Get(Mini));
    }

    // ==================== 真的走一遍 UIA（自己的窗口，不碰 Apple Music） ====================

    [Fact]
    public void 真的窗口上_内置的不对时用盘上那条找到_并且记住()
    {
        using var file = new TempFile();
        Assert.Null(StaThread.Run(() =>
        {
            using var tree = HiddenTree(wrapped: false);
            var hwnd = tree.Handle;
            var found = OnMta(() =>
            {
                var (root, real) = Locate(hwnd);
                Assert.Equal(2, real.Length);

                new PanelPathStore(file.Path, BuiltIn(OldBuiltIn)).Put(Main, real);
                var store = file.Open(NewBuiltIn);
                var hits = Look(root, store, 3);
                Assert.Equal(real, file.Open(NewBuiltIn).Get(Main));
                return hits;
            });
            Assert.Equal([false, true, true], found);
        }));
    }

    [Fact]
    public void 真的窗口上_看另一条的那一次只沿路径走_不补找()
    {
        // 补找是在父节点下面搜一片。平时只对「现在用的那条」做；换着看另一条时也做的话，
        // 就是每隔几次在一个说不准是什么的节点底下多搜一回 Apple Music。
        using var file = new TempFile();
        Assert.Null(StaThread.Run(() =>
        {
            using var tree = HiddenTree(wrapped: true);
            var hwnd = tree.Handle;
            var found = OnMta(() =>
            {
                var (root, real) = Locate(hwnd);
                Assert.Equal(3, real.Length);

                // 盘上那条少了中间一层：走得到父节点，面板不是它的直接子节点。
                new PanelPathStore(file.Path, BuiltIn(OldBuiltIn)).Put(Main, [real[0], real[2]]);
                return Look(root, file.Open(NewBuiltIn), 3);
            });

            // 内置的断了 → 看另一条，只走路径，没有 → 它到得了父节点，换过去，这时才补找。
            Assert.Equal([false, false, true], found);
        }));
    }

    /// <summary>
    /// 一棵真的能用 UIA 走的树：旁边那块 →（多包一层）→ 歌词面板。
    /// 挂在一个**从来不显示**的窗口上（样式里没有 WS_VISIBLE），跑测试的人什么都看不到。
    /// </summary>
    private static System.Windows.Interop.HwndSource HiddenTree(bool wrapped)
    {
        var panel = new ScrollViewer { Content = new TextBlock { Text = "x" } };
        AutomationProperties.SetAutomationId(panel, "TimeBasedLyrics");
        object content = panel;
        if (wrapped)
        {
            var wrap = new UserControl { Content = panel };
            AutomationProperties.SetAutomationId(wrap, "Wrap");
            content = wrap;
        }

        var side = new UserControl { Content = content };
        AutomationProperties.SetAutomationId(side, "Side");
        return new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("LyricGloss.Tests", 200, 100)
        {
            WindowStyle = unchecked((int)0x8000_0000),   // WS_POPUP
        })
        {
            RootVisual = new UserControl { Content = side },   // 根视觉自己就是 UIA 的根，外面要再套一层
        };
    }

    private static (AutomationElement Root, PanelPathStep[] Path) Locate(nint hwnd)
    {
        var root = AutomationElement.FromHandle(hwnd);
        var panel = root.FindFirst(
            TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "TimeBasedLyrics"));
        return (root, [.. PanelLocator.Record(root, panel)!]);
    }

    private static List<bool> Look(AutomationElement root, PanelPathStore store, int times)
    {
        var hits = new List<bool>();
        for (var i = 0; i < times; i++)
        {
            hits.Add(PanelLocator.Find(root, Main, LyricSelectors.Default, store, out _, out _) is not null);
        }

        return hits;
    }

    /// <summary>UIA 客户端要在另一条线程上调，这条线程得一直跑消息循环来答它。</summary>
    private static T OnMta<T>(Func<T> work)
    {
        var frame = new DispatcherFrame();
        var task = Task.Run(work);
        task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        return task.GetAwaiter().GetResult();
    }
}
