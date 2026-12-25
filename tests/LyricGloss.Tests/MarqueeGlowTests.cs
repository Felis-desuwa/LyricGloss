using System.Windows;
using System.Windows.Media;
using LyricGloss.Bar;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Rendering;
using LyricGloss.Settings;
using Xunit;
using Rect = System.Windows.Rect;
using Size = System.Windows.Size;

namespace LyricGloss.Tests;

/// <summary>
/// 副歌那一句放不下在滚时，光只跟着平移、不重算 —— 在各种高度与字号上。
///
/// 重算一次要拍一遍字、模糊六张图（几毫秒，2 倍 DPI），滚动是 30ms 一拍：每拍都重算的话画面照样是对的，
/// 只是一条看着没事的歌词条一直占着 CPU，还每拍写一行日志。
/// 句子都是占位句，不是任何歌的歌词。
/// </summary>
public class MarqueeGlowTests
{
    private const string Long =
        "I kept the porch light burning every single night you said that you would come back home and then I kept it burning for another year";

    private const string Translation = "你说会回家的每一个夜晚，我都让门廊的灯亮着";

    private static readonly TrackInfo Song = new("Porch Light", "Placeholder Artist", "Placeholder Album");

    private static LyricBarWindow NewWindow(double width, double height, double font, string translation = Translation)
    {
        var window = new LyricBarWindow { Width = width, Height = height, MarqueeAnimationsOverride = true };
        window.GlowLayer.AnimationsOverride = false;
        window.SetColors(CoverColors.Neutral, animate: false);
        window.SetArtwork(null);
        window.Render(
            new LyricFrame(Song, Long, translation, 3, LyricSourceKind.Live, TimelineConfidence.Anchored, IsPlaying: true, IsChorus: true),
            new AppSettings { BarFontSize = font, BarInstrumentalShow = false });
        LayOut(window);
        LayOut(window);
        return window;
    }

    private static void LayOut(LyricBarWindow window)
    {
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(window.Width, window.Height));
        root.Arrange(new Rect(0, 0, window.Width, window.Height));
        root.UpdateLayout();
    }

    /// <summary>这一行外面（不算它自己）有没有哪一层被布局裁了一刀。</summary>
    private static Rect? OuterClip(LyricBarWindow window)
    {
        for (var node = VisualTreeHelper.GetParent(window.OriginalLane); node is Visual visual; node = VisualTreeHelper.GetParent(node))
        {
            if (VisualTreeHelper.GetClip(visual) is { } clip) return clip.Bounds;
            if (ReferenceEquals(node, window.Content)) break;
        }

        return null;
    }

    /// <summary>
    /// 748×133 / 14 那一种，几行的高各自取整之后仍然比这一栏高 1 DIP、外面被布局裁了一刀；另外几种原来是多算了一个行距。
    /// </summary>
    [Theory]
    [InlineData(748, 134, 20)]
    [InlineData(748, 100, 17)]
    [InlineData(1400, 134, 22)]
    [InlineData(748, 133, 14)]
    public void 滚动时光只平移不重算(double width, double height, double font) => Assert.Null(StaThread.Run(() =>
    {
        var window = NewWindow(width, height, font);
        var glow = window.GlowLayer;
        Assert.True(window.OriginalLane.Scrolls, "前提：这一句放不下");
        if (height == 133) Assert.NotNull(OuterClip(window));

        var generations = glow.GenerationCount;
        var start = glow.ImageBounds(original: true, GlowPart.Far)!.Value;
        Assert.True(start.Width > window.OriginalLane.ActualWidth + 40, "光没照整句算");

        while (window.MarqueeMoving)
        {
            window.AdvanceMarqueeForTest(0.4);

            // 出帧时别处也在动（频谱、时间轴小标），每帧都会来一轮排版。
            window.Root.InvalidateArrange();
            LayOut(window);
            glow.OnLayoutUpdated();
        }

        Assert.True(window.OriginalLane.Offset > 40);
        Assert.Equal(generations, glow.GenerationCount);
        Assert.Equal(start.X - window.OriginalLane.Offset, glow.ImageBounds(original: true, GlowPart.Far)!.Value.X, 1);
        window.Close();
    }));

    /// <summary>
    /// 并排档里长句超出歌词区的那截是被布局硬切掉的（那里不滚），看不见的字周围不许有光：
    /// 离切口一圈光晕（墙上那层 3σ = 120 DIP）以外，光层上什么都没有。
    /// </summary>
    [Fact]
    public void 并排档里被裁掉的字不发光() => Assert.Null(StaThread.Run(() =>
    {
        var window = new LyricBarWindow { Width = 2000, Height = 100, MarqueeAnimationsOverride = true };
        window.GlowLayer.AnimationsOverride = false;
        window.SetArtwork(null);
        window.Render(
            new LyricFrame(Song, Long + " " + Long, Translation, 3, LyricSourceKind.Live, TimelineConfidence.Anchored, IsPlaying: true, IsChorus: true),
            new AppSettings { BarFontSize = 17, BarInstrumentalShow = false });
        LayOut(window);
        LayOut(window);
        Assert.True(BarLayout.For(2000, 100, 17).SideBySide);
        Assert.False(window.OriginalLane.Scrolls);

        var zone = window.LyricZone.TransformToAncestor(window.Root).TransformBounds(VisualTreeHelper.GetClip(window.LyricZone)!.Bounds);
        var text = window.OriginalText.TransformToAncestor(window.Root).TransformBounds(new Rect(window.OriginalText.RenderSize));
        Assert.True(text.Right > zone.Right + 300, "前提：切掉的那截够长");

        var root = window.Root;
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)root.ActualWidth + 6, (int)root.ActualHeight + 6, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window.ChorusGlow);
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);

        int Brightest(double from, double to)
        {
            var most = 0;
            for (var y = 0; y < bitmap.PixelHeight; y++)
            {
                for (var x = (int)from; x < Math.Min(to, bitmap.PixelWidth); x++) most = Math.Max(most, pixels[(((y * bitmap.PixelWidth) + x) * 4) + 3]);
            }

            return most;
        }

        Assert.True(Brightest(zone.Right - 200, zone.Right) > 60, "前提：看得见的那截在发光");
        Assert.Equal(0, Brightest(zone.Right + 125, root.ActualWidth));
        window.Close();
    }));

    /// <summary>
    /// 曲名被挤掉之后歌词是这一栏的第一行，上面不该还留着行距：<c>BarLayout</c> 没算它，画的时候留了，
    /// 整栏就比算出来的高一个行距，译文的底被布局裁掉一截。
    /// </summary>
    [Theory]
    [InlineData(748, 134, 20, true)]
    [InlineData(748, 100, 17, false)]
    [InlineData(1400, 134, 22, false)]
    [InlineData(2000, 134, 20, false)]
    public void 曲名收掉之后不多出一截行距(double width, double height, double font, bool twoLines) => Assert.Null(StaThread.Run(() =>
    {
        var window = NewWindow(width, height, font, twoLines ? string.Concat(Enumerable.Repeat(Translation, 2)) : Translation);
        var layout = BarLayout.For(width, height, font);
        Assert.False(layout.ShowTitle && !layout.ThreeZone, "前提：曲名不在歌词上面");
        if (twoLines) Assert.True(window.TranslationText.ActualHeight > BarLayout.Line(layout.TranslationSize) * 1.5, "前提：译文折了两行");

        Assert.Null(OuterClip(window));

        var body = (FrameworkElement)window.Body;
        var original = window.OriginalLane.TransformToAncestor(body).TransformBounds(new Rect(window.OriginalLane.RenderSize));
        var translation = window.TranslationText.TransformToAncestor(body).TransformBounds(new Rect(window.TranslationText.RenderSize));
        Assert.Equal(layout.RowGap, translation.Top - original.Bottom, 0.6);
        Assert.Equal(original.Top, body.ActualHeight - translation.Bottom, 1.01);
        window.Close();
    }));

    /// <summary>又窄又矮、字号又大时原文也被挤掉，只剩译文：它就是第一行，上面同样不留行距，正好居中。</summary>
    [Fact]
    public void 只剩译文时也居中() => Assert.Null(StaThread.Run(() =>
    {
        var layout = BarLayout.For(260, 100, 26);
        Assert.False(layout.ShowOriginal || layout.ShowTitle || layout.SideBySide, "前提：只剩译文");

        var window = NewWindow(260, 100, 26, "短句");
        Assert.Equal(0, window.TranslationRow.Margin.Top);
        var body = (FrameworkElement)window.Body;
        var translation = window.TranslationText.TransformToAncestor(body).TransformBounds(new Rect(window.TranslationText.RenderSize));
        Assert.Equal(translation.Top, body.ActualHeight - translation.Bottom, 1.01);
        window.Close();
    }));

    /// <summary>曲名在的时候行距一个不少。</summary>
    [Fact]
    public void 曲名在上面时行距照旧() => Assert.Null(StaThread.Run(() =>
    {
        var window = NewWindow(748, 160, 14);
        var layout = BarLayout.For(748, 160, 14);
        Assert.True(layout.ShowTitle && layout.ShowMeta);
        Assert.Equal(layout.RowGap, window.OriginalRow.Margin.Top);
        Assert.Equal(layout.RowGap, window.TranslationRow.Margin.Top);
        window.Close();
    }));
}
