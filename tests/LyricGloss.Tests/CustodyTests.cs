using LyricGloss.Core.Interop;
using LyricGloss.Settings;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 后台托管：什么时候替用户点开歌词页。
///
/// 错了都不报错：点早了（Apple Music 还没因为最小化把歌词页关掉）白点一次，
/// 之后它自己关了就没人再开；点个没完则是一直在动别人的界面 —— 而用户根本看不见它在干什么。
/// </summary>
public class LyricsPageKeeperTests
{
    [Fact]
    public void 没有托管时从不动手()
    {
        var keeper = new LyricsPageKeeper();
        Assert.False(keeper.TryBegin(hasLiveHost: false, nowMs: 10_000));
    }

    [Fact]
    public void 刚接管时先等一会儿()
    {
        // 实测：最小化会让 Apple Music 自己把歌词页关掉。太早去点可能点在它关之前。
        var keeper = new LyricsPageKeeper();
        keeper.Activate(1_000);

        Assert.False(keeper.TryBegin(false, 1_000 + LyricsPageKeeper.SettleMs - 1));
        Assert.True(keeper.TryBegin(false, 1_000 + LyricsPageKeeper.SettleMs));
    }

    [Fact]
    public void 点过之后隔一阵再看而且最多点几次()
    {
        var keeper = new LyricsPageKeeper();
        keeper.Activate(0);

        var now = LyricsPageKeeper.SettleMs;
        var attempts = 0;
        for (var i = 0; i < 100; i++, now += 500)
        {
            if (keeper.TryBegin(false, now)) attempts++;
        }

        // 点不开的原因（界面改了、布局换了）不会自己变好，一直点只是一直在动别人的界面。
        Assert.Equal(LyricsPageKeeper.MaxAttempts, attempts);
    }

    [Fact]
    public void 有实时歌词了就不点而且次数清零()
    {
        var keeper = new LyricsPageKeeper();
        keeper.Activate(0);

        long now = LyricsPageKeeper.SettleMs;
        for (var i = 0; i < LyricsPageKeeper.MaxAttempts; i++, now += LyricsPageKeeper.RetryMs)
        {
            Assert.True(keeper.TryBegin(false, now));
        }

        Assert.False(keeper.TryBegin(false, now + LyricsPageKeeper.RetryMs));

        // 接上了：清零。之后 Apple Music 又把歌词页关了（比如切歌时它重建界面），还能再点。
        Assert.False(keeper.TryBegin(true, now));
        Assert.True(keeper.TryBegin(false, now + LyricsPageKeeper.RetryMs * 2));
    }

    [Fact]
    public void 还给用户之后不再动手()
    {
        var keeper = new LyricsPageKeeper();
        keeper.Activate(0);
        keeper.Deactivate();

        Assert.False(keeper.IsActive);
        Assert.False(keeper.TryBegin(false, 100_000));
    }
}

/// <summary>藏窗口时的两个几何小算式。</summary>
public class CustodyParkingTests
{
    [Fact]
    public void 太窄的窗口藏着时放宽()
    {
        // 实测 366px 宽时歌词不在侧栏里，沿路径找不到面板。
        var narrow = new ParkedRect(2202, 0, 366, 640);
        var parked = WindowParking.CustodySize(narrow, 1000, 640);

        Assert.Equal(1000, parked.Width);
        Assert.Equal(640, parked.Height);
        Assert.Equal(narrow.Top, parked.Top);
    }

    [Fact]
    public void 够大的窗口原样不动()
    {
        var wide = new ParkedRect(595, 300, 1178, 707);
        Assert.Equal(wide, WindowParking.CustodySize(wide, 1000, 640));
    }

    [Theory]
    [InlineData(0, 1178)]
    [InlineData(-1920, 1000)]
    public void 从最小化还原时只露一像素(int virtualLeft, int width)
    {
        // 完全在屏幕外的话 SetWindowPlacement 会把它拉回屏幕里（实测落到 x=0）。
        var left = WindowParking.SliverLeft(virtualLeft, width);
        Assert.Equal(virtualLeft + 1, left + width);
    }

    [Fact]
    public void 托管默认关着()
    {
        // 这是在改另一个程序的窗口行为，必须由用户自己打开。
        Assert.False(new AppSettings().AppleMusicCustody);
    }
}

/// <summary>
/// 有界搜索不往列表里走。
///
/// 实测 2026-09-18 22:04：用户在迷你播放器里关掉歌词、那块换成待播清单，我们在父节点下补找面板时
/// 走进了清单，UIA 调用卡了 60 秒，Apple Music 界面线程满核空转、只能结束重开。
/// 「超过 150 个子节点才当列表」挡不住几十首的清单，要按控件类型挡 —— 而且不能误伤面板的上级。
/// </summary>
public class PanelSearchListGuardTests
{
    [Theory]
    [InlineData("List")]
    [InlineData("ListItem")]
    [InlineData("Tree")]
    [InlineData("TreeItem")]
    [InlineData("DataGrid")]
    [InlineData("DataItem")]
    [InlineData("Table")]
    public void 列表类控件一律不往里走(string name) =>
        Assert.True(PanelLocator.IsListLike(TypeNamed(name)));

    [Theory]
    [InlineData("Pane")]
    [InlineData("Custom")]
    [InlineData("Window")]
    [InlineData("Group")]
    public void 歌词面板的上级都照常往下走(string name) =>
        // 面板路径实测：Pane(DesktopChildSiteBridge) → Pane(InputSite) → Custom(NavView)
        // → Window(PaneRoot) → Pane(ScrollViewer)；歌词按钮多一层 Group(TransportBar)。
        Assert.False(PanelLocator.IsListLike(TypeNamed(name)));

    private static System.Windows.Automation.ControlType TypeNamed(string name) =>
        (System.Windows.Automation.ControlType)typeof(System.Windows.Automation.ControlType)
            .GetField(name)!.GetValue(null)!;
}
