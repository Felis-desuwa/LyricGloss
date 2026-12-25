using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using LyricGloss.Bar;
using LyricGloss.Core.Interop;
using LyricGloss.Settings;
using Xunit;
using Rect = System.Windows.Rect;

namespace LyricGloss.Tests;

/// <summary>
/// 歌词条第一次打开、升级之后第一次打开落在哪。
///
/// 错了的样子是「装好了、开着，屏幕上什么都没有」，而且只在主屏缩放大于 100% 的机器上出现 ——
/// 开发机是 100% 单屏，永远看不到，只能靠把屏幕列表当参数传进来。
/// </summary>
public class BarPlacementTests
{
    private static BarScreen Screen(double left, double top, double width, double height, double scale, bool primary = false, double taskbar = 48) =>
        new(new Rect(left, top, width, height), new Rect(left, top, width, height - (taskbar * scale)), scale, primary);

    private static Rect Pixels(BarPlacement p) => new(p.X, p.Y, p.PixelWidth, p.PixelHeight);

    /// <summary>没存过位置：各种缩放下都整条落在主屏工作区里、贴着右下角（离边 24 个逻辑单位）。</summary>
    [Theory]
    [InlineData(1920, 1080, 1.0)]
    [InlineData(1920, 1080, 1.25)]
    [InlineData(3840, 2160, 1.5)]
    [InlineData(3840, 2160, 2.0)]
    [InlineData(2880, 1800, 2.25)]
    public void 第一次打开落在主屏右下角(double width, double height, double scale)
    {
        var screen = Screen(0, 0, width, height, scale, primary: true);
        var placed = BarGeometry.Place(double.NaN, double.NaN, 460, 148, [screen]);

        Assert.True(screen.WorkArea.Contains(Pixels(placed)), $"{Pixels(placed)} 不在 {screen.WorkArea} 里");
        Assert.Equal(scale, placed.Scale);
        Assert.Equal((460, 148), (placed.Width, placed.Height));
        Assert.Equal(screen.WorkArea.Right - (24 * scale), Pixels(placed).Right, 1.0);
        Assert.Equal(screen.WorkArea.Bottom - (24 * scale), Pixels(placed).Bottom, 1.0);
    }

    /// <summary>
    /// 旧版本在 4K 150% 上算错的那个位置（把物理像素当成逻辑单位存了下来，约 (3356, 1964)）：
    /// 乘回缩放在屏幕外，升级后第一次打开要拉回来。旁边还接着一块 100% 的副屏时也一样。
    /// </summary>
    [Theory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void 旧版本存成屏外的位置拉回来(double scale)
    {
        var primary = Screen(0, 0, 3840, 2160, scale, primary: true);
        var (left, top) = (3840 - 460 - 24, primary.WorkArea.Bottom - 148 - 24);

        foreach (var screens in new[] { new[] { primary }, [primary, Screen(3840, 0, 1920, 1080, 1.0)] })
        {
            var placed = BarGeometry.Place(left, top, 460, 148, screens);
            Assert.True(primary.WorkArea.Contains(Pixels(placed)), $"{Pixels(placed)} 不在主屏里");
            Assert.Equal(BarGeometry.Default(460, 148, screens), placed);
        }
    }

    public static TheoryData<string, BarScreen[], int> Layouts()
    {
        var data = new TheoryData<string, BarScreen[], int>();
        BarScreen Primary(double scale) => Screen(0, 0, 3840, 2160, scale, primary: true);
        data.Add("单屏 150%", [Primary(1.5)], 0);
        data.Add("副屏在左、缩放小", [Primary(1.5), Screen(-1920, 200, 1920, 1080, 1.0)], 1);
        data.Add("副屏在左、缩放大", [Primary(1.0), Screen(-3840, -300, 3840, 2160, 2.0)], 1);
        data.Add("副屏在上", [Primary(1.25), Screen(500, -1440, 2560, 1440, 1.0)], 1);
        data.Add("副屏在上、缩放大", [Primary(1.0), Screen(0, -2160, 3840, 2160, 1.75)], 1);
        data.Add("副屏在右、缩放小", [Primary(2.0), Screen(3840, 0, 1920, 1080, 1.0)], 1);

        // 列表顺序由系统定，主屏不一定排第一。
        data.Add("主屏排在后面", [Screen(-1920, 0, 1920, 1080, 1.0), Primary(1.5)], 0);
        return data;
    }

    /// <summary>
    /// 存过的位置原样回来：存的是「物理坐标 ÷ 那块屏幕的缩放」，还原出来的物理坐标要一个像素都不差。
    /// 每块屏幕上取几个点，包括故意挂在边上露一多半的。
    /// </summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public void 存过的位置原样恢复(string name, BarScreen[] screens, int home)
    {
        var screen = screens[home];
        foreach (var (fx, fy) in new[] { (0.02, 0.05), (0.3, 0.4), (0.6, 0.8), (0.72, 0.5) })
        {
            var x = (int)(screen.WorkArea.Left + (screen.WorkArea.Width * fx));
            var y = (int)(screen.WorkArea.Top + (screen.WorkArea.Height * fy));

            var placed = BarGeometry.Place(x / screen.Scale, y / screen.Scale, 604, 134, screens);

            Assert.True((x, y) == (placed.X, placed.Y), $"{name}：存的 ({x}, {y})，还原成 ({placed.X}, {placed.Y})");
            Assert.Equal(screen.Scale, placed.Scale);
            Assert.Equal((604, 134), (placed.Width, placed.Height));
        }
    }

    /// <summary>
    /// 两块屏幕都说得通的那种坐标：记了存的时候是哪个缩放就按它，没记过先认主屏（两种都看得见）。
    /// </summary>
    [Fact]
    public void 两块屏幕都说得通时按存的时候的缩放()
    {
        BarScreen[] screens = [Screen(0, 0, 1920, 1080, 1.0, primary: true), Screen(1920, 0, 3840, 2160, 1.5)];

        // 副屏上物理 (1950, 300) 存成逻辑 (1300, 200)；主屏上的 (1300, 200) 存出来是同一个数。
        Assert.Equal((1950, 300, 1.5), Corner(BarGeometry.Place(1300, 200, 460, 148, screens, savedScale: 1.5)));
        Assert.Equal((1300, 200, 1.0), Corner(BarGeometry.Place(1300, 200, 460, 148, screens, savedScale: 1.0)));
        Assert.Equal((1300, 200, 1.0), Corner(BarGeometry.Place(1300, 200, 460, 148, screens)));

        // 系统列屏幕的次序不保证主屏在前。
        Assert.Equal((1300, 200, 1.0), Corner(BarGeometry.Place(1300, 200, 460, 148, [screens[1], screens[0]])));

        // 那块屏幕换过缩放：记的那个对不上了，照样要落在看得见的地方。
        Assert.Equal((1300, 200, 1.0), Corner(BarGeometry.Place(1300, 200, 460, 148, screens, savedScale: 2.0)));

        static (int, int, double) Corner(BarPlacement p) => (p.X, p.Y, p.Scale);
    }

    /// <summary>副屏拔掉了、在大屏上拉得比现在这块屏幕还宽：回主屏，收窄到放得下。</summary>
    [Fact]
    public void 副屏拔掉之后回到主屏_太宽就收窄()
    {
        var primary = Screen(0, 0, 2560, 1600, 1.5, primary: true);
        var placed = BarGeometry.Place(-1500, 300, 2200, 134, [primary]);

        Assert.True(primary.WorkArea.Contains(Pixels(placed)), $"{Pixels(placed)} 不在主屏里");
        Assert.True(placed.Width > 1600, $"收得太窄：{placed.Width}");
    }

    [Fact]
    public void 一块屏幕都报不上来时也给得出有限的位置()
    {
        var placed = BarGeometry.Place(double.NaN, double.NaN, double.NaN, double.NaN, []);
        Assert.Equal((0, 0, 1.0), (placed.X, placed.Y, placed.Scale));
        Assert.True(placed.Width >= BarGeometry.MinWidth && placed.Height >= BarGeometry.MinHeight);
    }

    /// <summary>本机真枚举一遍：主屏恰好一块、矩形与 WinForms 报的一致、缩放是正数。</summary>
    [Fact]
    public void 枚举得到本机的屏幕()
    {
        var screens = BarScreens.Current();
        var primary = Assert.Single(screens, s => s.IsPrimary);
        var forms = System.Windows.Forms.Screen.PrimaryScreen!;
        Assert.Equal(new Rect(forms.Bounds.X, forms.Bounds.Y, forms.Bounds.Width, forms.Bounds.Height), primary.Bounds);
        Assert.Equal(new Rect(forms.WorkingArea.X, forms.WorkingArea.Y, forms.WorkingArea.Width, forms.WorkingArea.Height), primary.WorkArea);
        Assert.All(screens, s => Assert.InRange(s.Scale, 1.0, 5.0));
    }
}

/// <summary>
/// 歌词条窗口自己：真的 <c>Show</c> 出来之后落在哪，以及位置 / 尺寸什么时候报出去存盘。
///
/// 屏幕列表换成放在桌面以外很远处的假屏幕（<c>LyricBarWindow.Screens</c>），窗口不在用户屏幕上出现。
/// 本机只有 100% 的屏：跨缩放时 WPF 收到 WM_DPICHANGED 之后那一段在这里跑不到，守的是「最后的物理位置由我们说了算」。
/// </summary>
public class BarGeometrySaveTests
{
    private const int Far = -20000;

    private static BarScreen FarScreen(double scale, int left = Far, int width = 3840, int height = 2160, bool primary = true) =>
        new(new Rect(left, Far, width, height), new Rect(left, Far, width, height - 72), scale, primary);

    private static Win32.RECT RectOf(LyricBarWindow window)
    {
        Assert.True(Win32.GetWindowRect(new WindowInteropHelper(window).Handle, out var rect));
        return rect;
    }

    private static void Pump(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    /// <summary>App 里的次序：构造 → RestoreGeometry → Show。落点按屏幕自己的缩放算，显示出来就在那儿。</summary>
    [Theory]
    [InlineData(BarBackdrop.CoverGradient, 1.0)]
    [InlineData(BarBackdrop.CoverGradient, 1.5)]
    [InlineData(BarBackdrop.Acrylic, 1.0)]
    [InlineData(BarBackdrop.Acrylic, 1.5)]
    public void 第一次打开就在主屏右下角(BarBackdrop backdrop, double scale) => Assert.Null(StaThread.Run(() =>
    {
        // 高取 120：窗口的高度上限按真实缩放（这里是 100%）夹在 200，150% 的 148 会被它夹住。
        var screen = FarScreen(scale);
        var window = new LyricBarWindow(backdrop) { Screens = () => [screen] };
        window.RestoreGeometry(new AppSettings { BarHeight = 120 });
        window.Show();

        var expected = BarGeometry.Default(460, 120, [screen]);
        var rect = RectOf(window);
        Assert.Equal((expected.X, expected.Y), (rect.Left, rect.Top));
        Assert.Equal((expected.PixelWidth, expected.PixelHeight), (rect.Width, rect.Height));

        // 之后 WPF 自己的几轮排版、显示流程不许把它挪走。
        Pump(100);
        Assert.Equal((expected.X, expected.Y), (RectOf(window).Left, RectOf(window).Top));
        window.Close();
    }));

    /// <summary>
    /// 两块屏缩放不同时，有的位置按两块屏的缩放换算都说得通，只能靠存位置时记下的缩放认是哪块。
    /// 漏了存、漏了读都不会报错，只是每次重启歌词条都跳到主屏上。
    /// </summary>
    [Fact]
    public void 两块屏缩放不同_重新打开还在原来那块上() => Assert.Null(StaThread.Run(() =>
    {
        // 副屏必须是 100%：跑测试的机器真实缩放是 100%，存下来的是窗口真实的缩放。
        BarScreen[] screens =
        [
            new(new Rect(-30100, -30100, 3840, 2160), new Rect(-30100, -30100, 3840, 2160), 1.5, true),
            new(new Rect(-20100, -20100, 3840, 2160), new Rect(-20100, -20100, 3840, 2160), 1.0, false),
        ];
        var settings = new AppSettings { BarLeft = Far, BarTop = Far, BarScale = 1.0, BarWidth = 604, BarHeight = 120 };

        var rects = new List<(int, int, int, int)>();
        for (var i = 0; i < 2; i++)
        {
            var window = new LyricBarWindow { Screens = () => screens };
            window.RestoreGeometry(settings);
            window.Show();
            Pump(50);
            var rect = RectOf(window);
            rects.Add((rect.Left, rect.Top, rect.Width, rect.Height));

            settings = new AppSettings();   // 只留 SaveGeometry 写进去的
            window.SaveGeometry(settings);
            window.Close();
        }

        Assert.Equal((Far, Far), (rects[0].Item1, rects[0].Item2));
        Assert.Equal(rects[0], rects[1]);
    }));

    /// <summary>存一次再还原，一个像素都不差；还原本身不算用户改了位置，不写盘。</summary>
    [Fact]
    public void 存过的位置重新打开还在原处() => Assert.Null(StaThread.Run(() =>
    {
        BarScreen[] screens = [FarScreen(1.0), FarScreen(1.0, left: Far - 1920, width: 1920, height: 1080, primary: false)];
        var settings = new AppSettings();

        var first = new LyricBarWindow { Screens = () => screens };
        first.RestoreGeometry(settings);
        first.Show();
        first.BeginDrag(0, 0);
        var start = RectOf(first);
        first.DragTo(Far - 1200 - start.Left, Far + 333 - start.Top);
        first.EndDrag();
        first.SaveGeometry(settings);
        var left = RectOf(first);
        first.Close();

        var second = new LyricBarWindow { Screens = () => screens };
        var reported = 0;
        second.GeometryChanged += () => reported++;
        second.RestoreGeometry(settings);
        second.Show();
        Pump(50);
        Assert.Equal((Far - 1200, Far + 333), (left.Left, left.Top));
        Assert.Equal(left, RectOf(second));
        Assert.Equal(0, reported);
        second.Close();
        Assert.Equal(0, reported);
    }));

    /// <summary>托盘上的「摆回右下角」：宽度不变，存一次。锁着、藏着都照样挪。</summary>
    [Fact]
    public void 摆回默认位置保留宽度并存一次() => Assert.Null(StaThread.Run(() =>
    {
        var screen = FarScreen(1.0);
        var window = new LyricBarWindow { Screens = () => [screen] };
        window.RestoreGeometry(new AppSettings { BarLeft = Far + 100, BarTop = Far + 100, BarWidth = 905, BarHeight = 134 });
        window.Show();
        window.ApplyLock(true);
        window.SetVisible(true, new AppSettings());
        window.SetVisible(false, new AppSettings());
        Pump(500);
        Assert.False(window.IsVisible);
        Assert.Equal((Far + 100, Far + 100), (RectOf(window).Left, RectOf(window).Top));

        var reported = 0;
        window.GeometryChanged += () => reported++;
        window.ResetPosition();

        var expected = BarGeometry.Default(905, 134, [screen]);
        var rect = RectOf(window);
        Assert.Equal((expected.X, expected.Y, 905, 134), (rect.Left, rect.Top, rect.Width, rect.Height));
        Assert.Equal(1, reported);
        window.Close();
    }));

    /// <summary>拖两百步只存一次（原来 201 次，每次都是整份配置写盘），存下来的是松手那一刻的位置。</summary>
    [Fact]
    public void 拖动途中不存_松手存一次() => Assert.Null(StaThread.Run(() =>
    {
        var window = Shown(out var log);
        var start = RectOf(window);
        window.BeginDrag(start.Left + 40, start.Top + 20);
        for (var i = 1; i <= 200; i++) window.DragTo(start.Left + 40 + (i * 3), start.Top + 20 + i);
        Assert.Empty(log);

        window.EndDrag();
        Assert.Equal([(Far + 600.0 + 100, Far + 200.0 + 100, 604.0)], log);

        // 只点了一下、没挪：没什么可存的。
        window.BeginDrag(start.Left + 40, start.Top + 20);
        window.EndDrag();
        Assert.Single(log);
        window.Close();
        Assert.Single(log);
    }));

    /// <summary>
    /// 只拉宽、不挪位置：原来位置没变就没有任何人去存，下次启动又是原来那么宽。
    /// 走真的窗口消息：WM_ENTERSIZEMOVE → WM_SIZING + 改大小 → WM_EXITSIZEMOVE。
    /// </summary>
    [Fact]
    public void 只改宽度也存一次() => Assert.Null(StaThread.Run(() =>
    {
        var window = Shown(out var log);
        Resize(window, [640, 700, 760]);
        Assert.Empty(log);

        Send(window, Win32.WM_EXITSIZEMOVE);
        Assert.Equal([(Far + 100.0, Far + 100.0, 760.0)], log);
        window.Close();
        Assert.Single(log);
    }));

    public enum Interruption
    {
        LostCapture,
        Hidden,
        Closed,
        Watchdog,
    }

    /// <summary>拖到一半松手的消息没来：停下来的那个位置照样要存下来，而且只存一次。</summary>
    [Theory]
    [InlineData(Interruption.LostCapture)]
    [InlineData(Interruption.Hidden)]
    [InlineData(Interruption.Closed)]
    [InlineData(Interruption.Watchdog)]
    public void 拖动被打断也不漏存(Interruption how) => Assert.Null(StaThread.Run(() =>
    {
        var window = Shown(out var log);
        window.SetVisible(true, new AppSettings());
        var start = RectOf(window);
        window.BeginDrag(start.Left, start.Top);
        window.DragTo(start.Left + 250, start.Top + 30);
        Assert.Empty(log);

        Interrupt(window, how);
        Assert.Equal([(Far + 350.0, Far + 130.0, 604.0)], log);

        if (how != Interruption.Closed) window.Close();
        Assert.Single(log);
    }));

    /// <summary>正拖着时被藏起来（按着鼠标，歌暂停了）：当场收尾，之后鼠标再动不许还拖着一个看不见的窗口跑。</summary>
    [Fact]
    public void 拖着时被藏起来就不再跟着鼠标() => Assert.Null(StaThread.Run(() =>
    {
        var window = Shown(out var log);
        window.SetVisible(true, new AppSettings());
        var start = RectOf(window);
        window.BeginDrag(start.Left, start.Top);
        window.DragTo(start.Left + 250, start.Top + 30);
        window.SetVisible(false, new AppSettings());
        Assert.Single(log);

        window.DragTo(start.Left + 600, start.Top + 90);
        Assert.Equal(start.Left + 250, RectOf(window).Left);
        window.Close();
        Assert.Single(log);
    }));

    /// <summary>缩放到一半被打断（WM_EXITSIZEMOVE 没来）同样。</summary>
    [Theory]
    [InlineData(Interruption.Hidden)]
    [InlineData(Interruption.Closed)]
    [InlineData(Interruption.Watchdog)]
    public void 缩放被打断也不漏存(Interruption how) => Assert.Null(StaThread.Run(() =>
    {
        var window = Shown(out var log);
        window.SetVisible(true, new AppSettings());
        Resize(window, [650]);
        Assert.Empty(log);

        Interrupt(window, how);
        Assert.Equal([(Far + 100.0, Far + 100.0, 650.0)], log);
        if (how != Interruption.Closed) window.Close();
        Assert.Single(log);
    }));

    /// <summary>不是用户挪的（系统换缩放、拔显示器时挪窗口，这里直接改窗口位置）：不存，那不是用户选的位置。</summary>
    [Fact]
    public void 系统替它挪的不存() => Assert.Null(StaThread.Run(() =>
    {
        var window = Shown(out var log);
        Win32.SetWindowPos(new WindowInteropHelper(window).Handle, nint.Zero, Far + 900, Far + 50, 0, 0,
            Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
        Assert.Equal(Far + 900, window.Left);
        Assert.Empty(log);
        window.Close();
        Assert.Empty(log);
    }));

    /// <summary>604×134，摆在 (Far + 100, Far + 100)。<paramref name="saved"/> 记下每次报出来那一刻的位置与宽度。</summary>
    private static LyricBarWindow Shown(out List<(double Left, double Top, double Width)> saved)
    {
        var window = new LyricBarWindow { Screens = () => [FarScreen(1.0)] };
        window.RestoreGeometry(new AppSettings { BarLeft = Far + 100, BarTop = Far + 100, BarWidth = 604, BarHeight = 134 });
        window.Show();

        List<(double, double, double)> log = [];
        window.GeometryChanged += () =>
        {
            var settings = new AppSettings();
            window.SaveGeometry(settings);
            log.Add((settings.BarLeft!.Value, settings.BarTop!.Value, settings.BarWidth));
        };
        saved = log;
        return window;
    }

    private static void Interrupt(LyricBarWindow window, Interruption how)
    {
        switch (how)
        {
            case Interruption.LostCapture:
                window.RaiseEvent(new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount)
                {
                    RoutedEvent = System.Windows.Input.Mouse.LostMouseCaptureEvent,
                });
                break;
            case Interruption.Hidden:
                window.SetVisible(false, new AppSettings());
                Pump(500);
                Assert.False(window.IsVisible);
                break;
            case Interruption.Closed:
                window.Close();
                break;
            case Interruption.Watchdog:
                Pump(LyricBarWindow.SizingWatchdogMs + 400);
                break;
        }
    }

    private static void Resize(LyricBarWindow window, int[] widths)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        Send(window, Win32.WM_ENTERSIZEMOVE);
        var start = RectOf(window);
        var memory = Marshal.AllocHGlobal(Marshal.SizeOf<Win32.RECT>());
        try
        {
            foreach (var width in widths)
            {
                Marshal.StructureToPtr(
                    new Win32.RECT { Left = start.Left, Top = start.Top, Right = start.Left + width, Bottom = start.Bottom }, memory, false);
                SendMessage(hwnd, Win32.WM_SIZING, 2, memory);
                Win32.SetWindowPos(hwnd, nint.Zero, 0, 0, width, start.Height,
                    Win32.SWP_NOMOVE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(memory);
        }
    }

    private static void Send(LyricBarWindow window, int message) =>
        SendMessage(new WindowInteropHelper(window).Handle, message, nint.Zero, nint.Zero);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint hwnd, int message, nint wParam, nint lParam);
}
