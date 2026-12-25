using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LyricGloss.Bar;
using LyricGloss.Core.Audio;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Rendering;
using LyricGloss.Settings;
using Xunit;
using Color = System.Windows.Media.Color;

namespace LyricGloss.Tests;

/// <summary>
/// 歌词条藏起来（「×」、关「显示译文」、暂停自动隐藏）之后不许再出帧。
///
/// 错了什么都看不出来 —— 窗口看不见，只是任务管理器里一直有占用：藏着的时候控制器不出帧，窗口记着的还是
/// 藏起来之前那一刻的「在放」，流动封面照样每秒画 15 张。反过来，露出来时没人把定时器接上，就是一张定住的画面。
///
/// 藏着时控制器每拍仍然照这个次序来：<c>ApplySettings</c> → <c>SetVisible(false)</c>，不调 <c>Render</c>；测试也照着来。
/// 句子都是占位句，不是任何歌的歌词。
/// </summary>
public class BarHiddenFramesTests
{
    private const int Far = -20000;
    private const string Long = "I kept the porch light burning every single night you said that you would come back home";

    private static readonly TrackInfo Song = new("Porch Light", "Placeholder Artist", "Placeholder Album");

    private static LyricFrame Line(string original, bool chorus = false, bool playing = true) => new(
        Song, original, "你说会回家的每一个夜晚", 3, LyricSourceKind.Live, TimelineConfidence.Anchored, playing, IsChorus: chorus);

    private static BitmapSource Cover(byte red)
    {
        var pixels = new byte[32 * 32 * 4];
        for (var i = 0; i < pixels.Length; i += 4) (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = (40, 90, red, 255);
        var bitmap = BitmapSource.Create(32, 32, 96, 96, PixelFormats.Bgra32, null, pixels, 32 * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static LyricBarWindow Shown(AppSettings settings, bool animations = true)
    {
        var window = new LyricBarWindow { Left = Far, Top = Far, Width = 748, Height = 134, MarqueeAnimationsOverride = animations };
        window.Stage.AnimationsEnabled = () => animations;
        window.GlowLayer.AnimationsOverride = animations;
        window.SetColors(CoverColors.Neutral, animate: false);
        window.SetArtwork(Cover(200));
        window.Show();
        window.ApplySettings(settings);
        window.SetVisible(true, settings);
        return window;
    }

    /// <summary>
    /// 在当前 STA 线程上跑 Dispatcher 大约这么久，每 50ms 照控制器藏着时的样子来一拍。
    ///
    /// 数拍数，不看墙钟：这条线程卡过一下的话（刚编译完第一次加载、别的测试抢着跑），醒来第一拍墙钟就到点了，
    /// 而窗口的定时器、淡出一拍都还没走 —— 看着像产品坏了。下一拍是从这一拍重新数 50ms 的，卡住只会让它变长。
    /// </summary>
    private static void Pump(int milliseconds, Action? tick = null)
    {
        var frame = new DispatcherFrame();
        var left = Math.Max(1, milliseconds / 50);
        var timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(50) };
        timer.Tick += (_, _) =>
        {
            tick?.Invoke();
            if (--left > 0) return;
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    /// <summary>藏起来并等淡出走完，期间控制器照常 50ms 一拍（急速档）：淡出不许被一拍一拍地重开而永远走不完。</summary>
    private static void Hide(LyricBarWindow window, AppSettings settings)
    {
        void Tick()
        {
            window.ApplySettings(settings);
            window.SetVisible(false, settings);
        }

        Tick();
        Pump(600, Tick);
        Assert.False(window.IsVisible, "控制器一拍一拍地来，淡出一直没走完");
    }

    [Fact]
    public void 藏好之后不再要帧也不再画流动封面() => Assert.Null(StaThread.Run(() =>
    {
        var settings = new AppSettings { BarFontSize = 20 };
        var window = Shown(settings);
        window.Render(Line(Long, chorus: true), settings);
        Pump(500);

        // 前提：露着、在放的时候这几样都在走。
        Assert.True(window.FramesRunning);
        Assert.True(window.Stage.NeedsFrames);
        Assert.True(window.MarqueeMoving);
        Assert.NotNull(window.Stage.FlowFrame);

        Hide(window, settings);
        Assert.False(window.FramesRunning);

        var flow = window.Stage.FlowFrame;
        var offset = window.OriginalLane.Offset;
        var drift = window.Stage.Drift;
        Pump(400, () =>
        {
            window.ApplySettings(settings);
            window.SetVisible(false, settings);
            Assert.False(window.FramesRunning, "藏着时每拍的 ApplySettings / SetVisible(false) 把定时器又点着了");
        });

        Assert.Same(flow, window.Stage.FlowFrame);
        Assert.Equal(drift, window.Stage.Drift);
        Assert.Equal(offset, window.OriginalLane.Offset);
        window.Close();
    }));

    /// <summary>藏着的时候别的入口（频谱、底鼓、跳转、换歌、换配色、拖动收尾）也不许把定时器点着、不许画流动封面。</summary>
    [Fact]
    public void 藏着时哪个入口都点不着定时器() => Assert.Null(StaThread.Run(() =>
    {
        var settings = new AppSettings { BarFontSize = 20 };
        var window = Shown(settings);
        window.Render(Line(Long, chorus: true), settings);
        Pump(300);
        using var spectrum = new SpectrumMonitor();
        window.AttachSpectrum(spectrum);
        Hide(window, settings);
        var flow = window.Stage.FlowFrame;

        void Quiet(string who, Action action)
        {
            action();
            Pump(60);
            Assert.False(window.FramesRunning, $"{who} 把定时器点着了");
            Assert.Same(flow, window.Stage.FlowFrame);
        }

        Quiet("暂停收频谱", () => window.AttachSpectrum(null, rest: true));
        Quiet("接上频谱", () => window.AttachSpectrum(spectrum));
        Quiet("跳转", () => window.RestartWords());
        Quiet("换封面", () => window.SetArtwork(Cover(90)));
        Quiet("换配色", () => window.SetColors(CoverColors.Neutral with { GradientTo = new Rgb(20, 40, 60) }, animate: false));
        Quiet("排版", () => window.Root.InvalidateMeasure());
        Quiet("一帧歌词", () => window.Render(Line(Long + " again", chorus: true), settings));

        var kicks = new KickFeed();
        window.AttachKicks(kicks);
        Quiet("底鼓", () => typeof(LyricBarWindow)
            .GetMethod("KickFrame", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(window, null));
        window.Close();
    }));

    /// <summary>重新露出来：同一句、同一帧，没有任何东西变过，滚动与动效也要接着走。</summary>
    [Fact]
    public void 露出来接着走() => Assert.Null(StaThread.Run(() =>
    {
        var settings = new AppSettings { BarFontSize = 20 };
        var window = Shown(settings);
        var frame = Line(Long, chorus: true);
        window.Render(frame, settings);
        Pump(300);
        Hide(window, settings);
        var drift = window.Stage.Drift;
        Assert.True(window.MarqueeMoving);

        window.ApplySettings(settings);
        window.SetVisible(true, settings);
        window.Render(frame, settings);
        Assert.True(window.FramesRunning, "露出来没人把定时器接上");

        Pump(1500);
        Assert.True(window.OriginalLane.Offset > 0, "歌词停在藏起来之前的地方");
        Assert.True(window.Stage.Drift > drift);
        window.Close();
    }));

    /// <summary>只有歌词在滚（动效、副歌光、频谱都关着）时，露出来也要接着滚 —— 那时没有别的入口会来开定时器。</summary>
    [Fact]
    public void 只有歌词在滚时露出来也接着滚() => Assert.Null(StaThread.Run(() =>
    {
        var settings = new AppSettings { BarFontSize = 20, BarInstrumentalShow = false, BarChorusGlow = false, BarSpectrum = false };
        var window = Shown(settings);
        var frame = Line(Long);
        window.Render(frame, settings);
        Pump(100);
        Assert.True(window.MarqueeMoving);
        Hide(window, settings);
        Assert.False(window.FramesRunning);
        Assert.True(window.MarqueeMoving);

        window.SetVisible(true, settings);
        window.Render(frame, settings);
        Assert.True(window.FramesRunning);
        window.Close();
    }));

    /// <summary>
    /// 藏着的时候换了歌：露出来的第一眼就是新封面，不是藏起来之前那张；藏着期间换几首都不画，露出来补一张。
    /// </summary>
    [Fact]
    public void 藏着时换了封面_露出来当场是新的() => Assert.Null(StaThread.Run(() =>
    {
        var settings = new AppSettings { BarFontSize = 20 };
        var window = Shown(settings);
        window.Render(Line(Long), settings);
        Pump(600);
        Hide(window, settings);
        var old = window.Stage.FlowFrame;
        Assert.NotNull(old);

        window.SetArtwork(Cover(90));
        window.SetArtwork(Cover(20));
        Assert.Same(old, window.Stage.FlowFrame);

        window.SetVisible(true, settings);
        Assert.NotNull(window.Stage.FlowFrame);
        Assert.NotSame(old, window.Stage.FlowFrame);
        Assert.True(AverageRed(window.Stage.FlowFrame!) < AverageRed(old!) - 5, "露出来那一眼还是旧封面的颜色");
        window.Close();
    }));

    /// <summary>控制器一拍一拍地来，淡出照样走到底才收窗口 —— 每拍重开一段的话收的时候还没褪完，看着是啪地一下没了。</summary>
    [Fact]
    public void 淡出走到底才收窗口() => Assert.Null(StaThread.Run(() =>
    {
        var settings = new AppSettings();
        var window = Shown(settings);
        Pump(400);
        var before = window.Opacity;
        var atHide = double.NaN;
        window.IsVisibleChanged += (_, _) => atHide = window.Opacity;

        Hide(window, settings);
        Assert.True(before > 0.5, $"前提：露着的时候不透明度 {before}");
        Assert.True(atHide < 0.02, $"收窗口那一刻还有 {atHide:F2}");
        window.Close();
    }));

    /// <summary>淡出途中又要露出来（暂停了马上继续）：不算藏过，帧一直在走。</summary>
    [Fact]
    public void 淡出途中又露出来不断帧() => Assert.Null(StaThread.Run(() =>
    {
        var settings = new AppSettings { BarFontSize = 20 };
        var window = Shown(settings);
        window.Render(Line(Long), settings);
        Pump(200);

        // 前提是淡出真的还在半路：这一拍要是卡过了 180ms，它已经走完了，露出来重来一次。
        for (var attempt = 0; attempt < 5; attempt++)
        {
            window.SetVisible(false, settings);
            Pump(50);
            if (window.IsVisible) break;
            window.SetVisible(true, settings);
            Pump(300);
        }

        Assert.True(window.IsVisible, "前提：五次都没赶在淡出走完之前");
        Assert.True(window.FramesRunning, "淡出还没走完就停了，画面会定住再消失");
        window.SetVisible(true, settings);
        Pump(500);
        Assert.True(window.IsVisible);
        Assert.True(window.FramesRunning);
        window.Close();
    }));

    private static double AverageRed(BitmapSource image)
    {
        var converted = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[converted.PixelWidth * converted.PixelHeight * 4];
        converted.CopyPixels(pixels, converted.PixelWidth * 4, 0);
        double sum = 0;
        for (var i = 2; i < pixels.Length; i += 4) sum += pixels[i];
        return sum / (pixels.Length / 4);
    }
}
