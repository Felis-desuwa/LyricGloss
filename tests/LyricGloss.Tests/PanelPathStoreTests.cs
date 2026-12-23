using System.IO;
using LyricGloss.Core.Interop;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 歌词面板路径的存取。
///
/// 路径是为「刚启动、歌词页还没开」那一刻准备的 —— 那时候内存里什么都没有，
/// 只能靠盘上这一份。它坏掉的后果不是报错，而是主窗口永远找不到面板、
/// 实时歌词再也不出现，而且因为不再允许整窗搜索，没有任何兜底会把它救回来。
/// </summary>
public class PanelPathStoreTests
{
    private static string TempFile() =>
        Path.Combine(Path.GetTempPath(), "panel-paths-" + Guid.NewGuid().ToString("N") + ".json");

    [Fact]
    public void 主窗口永远有内置路径()
    {
        // 主窗口没有路径时 PanelLocator 直接放弃（不允许整窗搜索），
        // 所以内置路径一旦被误删，主窗口就再也找不到歌词面板。
        var path = PanelLocator.BuiltInPaths[HostKind.MainWindow];

        Assert.NotEmpty(path);
        Assert.Equal("TimeBasedLyrics", path[^1].AutomationId);
        Assert.True(LyricGloss.Core.Lyrics.LyricSelectors.Default.IsPanelId(path[^1].AutomationId));
    }

    [Fact]
    public void 没有文件时用内置路径()
    {
        var store = new PanelPathStore(TempFile(), PanelLocator.BuiltInPaths);

        Assert.Equal(PanelLocator.BuiltInPaths[HostKind.MainWindow], store.Get(HostKind.MainWindow));
        Assert.Null(store.Get(HostKind.MiniPlayer));
    }

    [Fact]
    public void 记下的路径重启之后还在()
    {
        var file = TempFile();
        try
        {
            PanelPathStep[] mini =
            [
                new(50033, "Microsoft.UI.Content.DesktopChildSiteBridge", ""),
                new(50033, "ScrollViewer", "TimeBasedLyrics"),
            ];

            new PanelPathStore(file, PanelLocator.BuiltInPaths).Put(HostKind.MiniPlayer, mini);

            var reloaded = new PanelPathStore(file, PanelLocator.BuiltInPaths);
            Assert.Equal(mini, reloaded.Get(HostKind.MiniPlayer));

            // 迷你播放器那一条写进去之后，主窗口的内置路径不能被冲掉。
            Assert.Equal(PanelLocator.BuiltInPaths[HostKind.MainWindow], reloaded.Get(HostKind.MainWindow));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void 文件坏了也不影响启动而是退回内置路径()
    {
        var file = TempFile();
        try
        {
            File.WriteAllText(file, "{ 这不是 json");
            var store = new PanelPathStore(file, PanelLocator.BuiltInPaths);

            Assert.Equal(PanelLocator.BuiltInPaths[HostKind.MainWindow], store.Get(HostKind.MainWindow));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void 和已有的一样就不写盘()
    {
        // 面板每被找到一次都会调 Put；每次都写盘的话，歌词页开着时每拍一次磁盘 IO。
        var file = TempFile();
        var store = new PanelPathStore(file, PanelLocator.BuiltInPaths);

        store.Put(HostKind.MainWindow, PanelLocator.BuiltInPaths[HostKind.MainWindow]);

        Assert.False(File.Exists(file));
    }
}
