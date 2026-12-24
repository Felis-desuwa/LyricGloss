using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Interop;
using LyricGloss.Bar;
using LyricGloss.Core.Interop;
using LyricGloss.Settings;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 拖动歌词条不许触发 Windows 贴靠：2026-12-23 用户拖到左上角，整条被撑成四分之一屏（990x555），
/// 里面的字和封面还是原来那么大，剩下一大片空白。错了不会报错，而且只有真的拿鼠标拖到屏幕边上才看得见。
/// </summary>
public class BarDragTests
{
    /// <summary>屏幕外很远的地方：这几条要真的 Show（没 Show 过就没有 OnSourceInitialized 那一套），不能在用户屏幕上闪。</summary>
    private const int Far = -20000;

    private static LyricBarWindow Create(BarBackdrop backdrop, out nint hwnd)
    {
        var window = new LyricBarWindow(backdrop) { Left = Far, Top = Far, Width = 604, Height = 134 };
        window.Show();
        hwnd = new WindowInteropHelper(window).Handle;
        return window;
    }

    private static Win32.RECT RectOf(nint hwnd)
    {
        Assert.True(Win32.GetWindowRect(hwnd, out var rect));
        return rect;
    }

    /// <summary>拖到哪儿都只挪位置。</summary>
    [Theory]
    [InlineData(BarBackdrop.CoverGradient)]
    [InlineData(BarBackdrop.Acrylic)]
    public void 拖动只挪位置不改大小(BarBackdrop backdrop) => Assert.Null(StaThread.Run(() =>
    {
        var window = Create(backdrop, out var hwnd);
        var start = RectOf(hwnd);
        window.BeginDrag(start.Left + 40, start.Top + 20);

        foreach (var (x, y) in new[] { (Far + 900, Far + 500), (Far, Far), (Far - 700, Far), (Far + 640, Far + 480) })
        {
            window.DragTo(x, y);
            var now = RectOf(hwnd);
            Assert.Equal((x - 40, y - 20), (now.Left, now.Top));
            Assert.Equal((start.Width, start.Height), (now.Width, now.Height));
        }

        // 松手之后光标再动就不跟了。
        var saved = 0;
        window.GeometryChanged += () => saved++;
        window.EndDrag();
        Assert.Equal(1, saved);
        window.DragTo(Far, Far);
        Assert.Equal(Far + 600, RectOf(hwnd).Left);
        window.Close();
    }));

    /// <summary>系统或别的窗口管理工具直接改 HWND 大小时，高度越不过上限；宽度不受影响。</summary>
    [Theory]
    [InlineData(BarBackdrop.CoverGradient)]
    [InlineData(BarBackdrop.Acrylic)]
    public void 从外面也撑不高歌词条(BarBackdrop backdrop) => Assert.Null(StaThread.Run(() =>
    {
        var window = Create(backdrop, out var hwnd);
        var scale = HwndSource.FromHwnd(hwnd)!.CompositionTarget.TransformToDevice.M11;

        Win32.SetWindowPos(hwnd, nint.Zero, Far, Far, (int)(990 * scale), (int)(555 * scale),
            Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);

        var rect = RectOf(hwnd);
        Assert.InRange(rect.Height, 1, (int)Math.Ceiling(AppSettings.MaxBarHeight * scale));
        Assert.Equal((int)(990 * scale), rect.Width);
        window.Close();
    }));

    /// <summary>缩放不同的屏幕之间拖：抓住的那一点跟着缩放走，仍然贴着光标。</summary>
    [Fact]
    public void 换到缩放不同的屏幕抓点不滑开()
    {
        var grab = new Vector(40, 20);
        Assert.Equal((960, 480), BarGeometry.DragTarget(1000, 500, grab, 1.0));
        Assert.Equal((940, 470), BarGeometry.DragTarget(1000, 500, grab, 1.5));
        Assert.Equal((-1080, -40), BarGeometry.DragTarget(-1000, 0, grab, 2.0));
    }

    /// <summary>
    /// 贴靠长在系统的移动循环里，进了那个循环就拦不住。上面几条直接调挪窗口的方法，
    /// 有人把鼠标按下那一处改回 DragMove 它们照样绿，所以按源码守一遍。
    /// </summary>
    [Fact]
    public void 拖动不许走系统的移动循环()
    {
        var code = File.ReadAllLines(BarWindowSource())
            .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal));
        Assert.DoesNotContain(code, line => line.Contains("DragMove(", StringComparison.Ordinal)
                                            && !line.Contains("OnDragMove(", StringComparison.Ordinal));
        Assert.DoesNotContain(code, line => line.Contains("HTCAPTION", StringComparison.Ordinal));
    }

    private static string BarWindowSource([CallerFilePath] string here = "") =>
        Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "LyricGloss", "Bar", "LyricBarWindow.xaml.cs");
}
