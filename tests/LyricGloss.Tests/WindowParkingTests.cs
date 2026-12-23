using LyricGloss.Core.Interop;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 「假关闭」的坐标算术。
///
/// 这一批钉的是同一种失败：**桌面上留下一个找不回来的 Apple Music 窗口**。
/// 它不会报错、不会闪退，用户只会觉得 Apple Music 打不开了，
/// 而且完全不会想到是这个程序干的 —— 那是这一整套里最不能接受的失败形态。
/// </summary>
public class WindowParkingTests
{
    private static readonly ParkedRect Window = new(91, 129, 1129, 671);

    [Fact]
    public void 停放位置要让整扇窗都在虚拟桌面之外()
    {
        // 只藏一半等于没藏，而且更难看：屏幕边上挂着半个 Apple Music。
        var (x, _) = WindowParking.ParkPosition(virtualLeft: 0, Window);

        Assert.True(x + Window.Width <= 0, $"右边界 {x + Window.Width} 还在屏幕里");
    }

    [Fact]
    public void 停放位置不贴着边界()
    {
        // 正好卡在边界上时，系统在显示器配置变化时有可能把窗口"吸"回可见区域。
        var (x, _) = WindowParking.ParkPosition(virtualLeft: -1920, Window);

        Assert.Equal(-1920 - Window.Width - WindowParking.Margin, x);
    }

    [Fact]
    public void 停放只动横坐标()
    {
        // 纵向保持不动：还原时少一个可能出错的量，万一出了岔子、用户用系统的
        // 「移动」把窗口拽回来，纵向位置还是原来那个，找起来容易些。
        var (_, y) = WindowParking.ParkPosition(virtualLeft: 0, Window);

        Assert.Equal(Window.Top, y);
    }

    [Fact]
    public void 认得出已经藏起来的窗口()
    {
        // 认不出来的后果很具体：再藏一次会把"屏幕外"当成原始位置存下来，
        // 于是"还原"变成把窗口从屏幕外挪到屏幕外，永远拿不回来了。
        var parked = new ParkedRect(-2000, 129, 1129, 671);

        Assert.True(WindowParking.LooksParked(parked, virtualLeft: 0));
        Assert.False(WindowParking.LooksParked(Window, virtualLeft: 0));
    }

    [Fact]
    public void 窗口已经在屏幕外时不能把当前位置当原位记下()
    {
        // 触发路径是真实的：上次藏完被强杀 → 重启时还原找不到窗口（AM 已退出）→
        // 标志与矩形一起清掉，可 Apple Music 自己记住了那个位置，下次启动又回到屏幕外 →
        // 用户再点「藏起来」，此时读到的矩形就是屏幕外的。
        // 记下它，之后每一次"还原"都是把窗口从屏幕外挪到屏幕外。
        var parked = new ParkedRect(-2000, 129, 1129, 671);
        var fallback = new ParkedRect(80, 80, 1129, 671);

        Assert.Equal(fallback, WindowParking.OriginToRemember(parked, 0, fallback));
    }

    [Fact]
    public void 记下来的原位永远是个有效矩形()
    {
        // AppSettings.Normalize 里"矩形为 null 就把藏起来标志一起作废"。
        // 标志一没，托盘那个还原入口第一行就 return —— 用户再也拿不回窗口。
        // 所以这个函数**任何**入参下都不许返回无效矩形。
        var fallback = new ParkedRect(80, 80, 1129, 671);

        Assert.True(WindowParking.OriginToRemember(ParkedRect.None, 0, fallback).IsValid);
        Assert.True(WindowParking.OriginToRemember(new ParkedRect(0, 0, 0, 0), 0, fallback).IsValid);
        Assert.True(WindowParking.OriginToRemember(Window, 0, fallback).IsValid);
    }

    [Fact]
    public void 窗口在屏幕上时原样记下当前位置()
    {
        var fallback = new ParkedRect(80, 80, 800, 600);

        Assert.Equal(Window, WindowParking.OriginToRemember(Window, 0, fallback));
    }

    [Fact]
    public void 只露出一条边不算够得着()
    {
        // 露出 10 像素时窗口"在屏幕上"，但点不着、标题栏也拽不动 ——
        // 判成还原成功就等于骗了用户一次。
        var screens = new[] { new ParkedRect(0, 0, 1920, 1040) };
        var barely = new ParkedRect(-1119, 129, 1129, 671);   // 只剩 10px 在屏内

        var target = WindowParking.EnsureReachable(barely, screens, Window);

        Assert.Equal(Window, target);
    }

    [Fact]
    public void 存的位置还在屏幕上就原样还原()
    {
        var screens = new[] { new ParkedRect(0, 0, 1920, 1040) };

        Assert.Equal(Window, WindowParking.EnsureReachable(Window, screens, new ParkedRect(80, 80, 800, 600)));
    }

    [Fact]
    public void 副屏拔掉之后落回兜底位置()
    {
        // 上次窗口在右边那块副屏上，这次只剩主屏。照着还原就是又藏了一次。
        var screens = new[] { new ParkedRect(0, 0, 1920, 1040) };
        var onSecondScreen = new ParkedRect(2100, 200, 1129, 671);
        var fallback = new ParkedRect(80, 80, 1129, 671);

        Assert.Equal(fallback, WindowParking.EnsureReachable(onSecondScreen, screens, fallback));
    }

    [Fact]
    public void 没存过位置时直接用兜底()
    {
        var fallback = new ParkedRect(80, 80, 1129, 671);

        Assert.Equal(fallback, WindowParking.EnsureReachable(ParkedRect.None, [], fallback));
    }

    [Fact]
    public void 一块屏幕都枚举不到时不去改位置()
    {
        // 远程会话断开这类情况下 AllScreens 可能是空的。这时候"校正"没有依据，
        // 硬套兜底反而会把一个本来好好的位置改掉。
        Assert.Equal(Window, WindowParking.EnsureReachable(Window, [], new ParkedRect(0, 0, 800, 600)));
    }

    [Fact]
    public void 最小化的图标框落进兜底时尺寸不小于下限()
    {
        // Apple Music 最小化着时 GetWindowRect 是 -32000 附近、160×28 的图标框。它被判成「本来就在屏幕外」，
        // 原位换成兜底 —— 原来兜底照抄它的宽高，「拿回」就把 Apple Music 缩成左上角一小条；
        // EnsureReachable 判它够不着、退回兜底，兜底还是同一个 160×28，挡不住。
        var area = new ParkedRect(0, 0, 1920, 1040);
        var icon = new ParkedRect(-32000, -32000, 160, 28);

        var fallback = WindowParking.Fallback(icon, area);
        var remembered = WindowParking.OriginToRemember(icon, 0, fallback);
        var target = WindowParking.EnsureReachable(remembered, [area], WindowParking.Fallback(remembered, area));

        foreach (var rect in new[] { fallback, remembered, target })
        {
            Assert.True(rect.Width >= WindowParking.MinFallbackWidth, $"宽 {rect.Width}");
            Assert.True(rect.Height >= WindowParking.MinFallbackHeight, $"高 {rect.Height}");
        }
    }

    [Fact]
    public void 存着的小矩形够不着时兜底抬到下限()
    {
        var area = new ParkedRect(0, 0, 1920, 1040);
        var tiny = new ParkedRect(80, 80, 160, 28);

        var target = WindowParking.EnsureReachable(tiny, [area], WindowParking.Fallback(tiny, area));

        Assert.Equal(new ParkedRect(80, 80, WindowParking.MinFallbackWidth, WindowParking.MinFallbackHeight), target);
    }

    [Fact]
    public void 兜底沿用正常的尺寸_屏幕比下限还小时以屏幕为准()
    {
        // 下限只抬「不像窗口」的尺寸，用户自己的 1129×671 原样；一块 360 宽的屏幕上不能抬到 400 把窗口挤出屏幕。
        Assert.Equal(new ParkedRect(80, 80, 1129, 671),
            WindowParking.Fallback(Window, new ParkedRect(0, 0, 1920, 1040)));
        Assert.Equal(new ParkedRect(80, 80, 360, 300),
            WindowParking.Fallback(new ParkedRect(0, 0, 100, 50), new ParkedRect(0, 0, 360, 640)));
        Assert.Equal(new ParkedRect(100, 80, 1129, 671),
            WindowParking.Fallback(ParkedRect.None, new ParkedRect(20, 0, 1920, 1040)));
    }

    [Fact]
    public void 只露一像素不算够得着()
    {
        // 后台托管把常规位置设成只露 1 像素（SliverLeft）。「待还原」判 Apple Music 是不是又回到了屏幕外，
        // 只看 LooksParked（整个在左边界之外）会把它当成在屏幕上。
        var screens = new[] { new ParkedRect(0, 0, 1920, 1040) };
        var sliver = new ParkedRect(WindowParking.SliverLeft(0, Window.Width), 129, Window.Width, Window.Height);

        Assert.False(WindowParking.LooksParked(sliver, 0));
        Assert.False(WindowParking.IsReachable(sliver, screens));
        Assert.True(WindowParking.IsReachable(Window, screens));
        Assert.False(WindowParking.IsReachable(Window, []));
    }
}
