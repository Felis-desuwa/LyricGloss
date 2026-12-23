using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LyricGloss.Bar;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Rendering;
using LyricGloss.Settings;
using Xunit;
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;
using Size = System.Windows.Size;

namespace LyricGloss.Tests;

/// <summary>
/// 歌词条上一行放不下时滚动（「读完停住」）—— 窗口这一层：什么时候滚、滚的时候字怎么排、
/// 与粒子消散 / 副歌光 / 行高等式怎么配合。节奏本身在 <see cref="MarqueeMathTests"/>。
///
/// 748×134 / 字号 20 是实际碰到问题的那条歌词条：这个尺寸下曲名收了，原文只给一行，译文给两行。
/// 歌词都是自己写的占位句，不是任何歌的歌词。
/// </summary>
public class MarqueeWindowTests
{
    private const double Width = 748;
    private const double Height = 134;
    private const double Font = 20;

    private const string LongOriginal = "I kept the porch light burning every single night you said that you would come back home";
    private const string ShortTranslation = "你说会回家的每一个夜晚，我都让门廊的灯亮着";

    private static readonly TrackInfo Song = new("Porch Light", "Placeholder Artist", "Placeholder Album");

    private static LyricFrame Line(string original, string translation, bool chorus = false) => new(
        Song, original, translation, 3, LyricSourceKind.Live, TimelineConfidence.Anchored,
        IsPlaying: true, IsChorus: chorus);

    private static LyricBarWindow NewWindow(bool animations = true)
    {
        var window = new LyricBarWindow { Width = Width, Height = Height, MarqueeAnimationsOverride = animations };
        window.GlowLayer.AnimationsOverride = false;
        window.SetColors(CoverColors.Neutral, animate: false);
        window.SetArtwork(null);
        return window;
    }

    private static AppSettings Settings() => new() { BarFontSize = Font, BarInstrumentalShow = false };

    /// <summary>两轮排版：第一轮之后才生成辉光位图，第二轮把贴图的尺寸排上。</summary>
    private static FrameworkElement LayOut(LyricBarWindow window)
    {
        var root = (FrameworkElement)window.Content;
        for (var i = 0; i < 2; i++)
        {
            root.Measure(new Size(Width, Height));
            root.Arrange(new Rect(0, 0, Width, Height));
            root.UpdateLayout();
        }

        return root;
    }

    private static Rect Bounds(FrameworkElement element, FrameworkElement root) =>
        element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));

    [Fact]
    public void 前提_这个尺寸下原文给一行译文给两行()
    {
        var layout = BarLayout.For(Width, Height, Font);
        Assert.Equal(1, layout.OriginalMaxLines);
        Assert.Equal(2, layout.TranslationMaxLines);
        Assert.False(layout.ShowTitle);
    }

    /// <summary>放得下的一句一点不变：不裁、不挪、不渐隐，折行与省略号还是 XAML 里写的那样。</summary>
    [Fact]
    public void 放得下时不滚也不裁()
    {
        var error = StaThread.Run(() =>
        {
            var window = NewWindow();
            window.Render(Line("Hold on, hold on", "等一下，再等一下"), Settings());
            LayOut(window);

            foreach (var lane in new[] { window.OriginalLane, window.TranslationLane })
            {
                Assert.False(lane.Scrolls);
                Assert.Null(lane.Clip);
                Assert.Null(lane.OpacityMask);
            }

            Assert.Equal(TextWrapping.Wrap, window.OriginalText.TextWrapping);
            Assert.Equal(TextTrimming.CharacterEllipsis, window.OriginalText.TextTrimming);
            Assert.False(window.MarqueeMoving);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 放不下的原文：单行、按整句的宽排、不加省略号，这一行只露栏那么宽；
    /// 这一行的高度还是一行（BarLayout 的行高等式：多一分下面的译文就被切掉半行）。
    /// </summary>
    [Fact]
    public void 放不下时单行滚动而不是省略号()
    {
        var error = StaThread.Run(() =>
        {
            var window = NewWindow();
            window.Render(Line(LongOriginal, ShortTranslation), Settings());
            var root = LayOut(window);

            var lane = window.OriginalLane;
            Assert.True(lane.Scrolls);
            Assert.Equal(TextWrapping.NoWrap, window.OriginalText.TextWrapping);
            Assert.Equal(TextTrimming.None, window.OriginalText.TextTrimming);
            Assert.True(window.OriginalText.ActualWidth > lane.ActualWidth + 50, $"字 {window.OriginalText.ActualWidth:F0}，行 {lane.ActualWidth:F0}");
            Assert.Equal(window.OriginalText.ActualWidth - lane.ActualWidth, lane.Overflow, 0);

            var column = Bounds(window.TextColumn, root);
            Assert.True(Bounds(lane, root).Right <= column.Right + 0.5);

            var line = BarLayout.Line(window.OriginalText.FontSize);
            Assert.Equal(line, window.OriginalText.ActualHeight, 3);
            Assert.Equal(line, window.OriginalRow.ActualHeight, 3);

            // 译文放得下：不动。
            Assert.False(window.TranslationLane.Scrolls);
            Assert.True(window.MarqueeMoving);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 排版给译文两行：折两行放得下就照旧折行，一个字都不动；两行也放不下才改成单行滚动。
    /// </summary>
    [Fact]
    public void 排版给两行时两行放得下照旧折行_放不下才滚()
    {
        var error = StaThread.Run(() =>
        {
            var window = NewWindow();
            var twoLines = string.Concat(Enumerable.Repeat("一边数着窗外摇晃的灯火，", 4));
            window.Render(Line("Hold on", twoLines), Settings());
            LayOut(window);

            var text = window.TranslationText;
            Assert.False(window.TranslationLane.Scrolls);
            Assert.Equal(TextWrapping.Wrap, text.TextWrapping);
            Assert.True(
                Math.Abs((2 * BarLayout.Line(text.FontSize)) - text.ActualHeight) < 0.5,
                $"译文高 {text.ActualHeight:F2}（宽 {text.ActualWidth:F1}，行 {window.TranslationLane.ActualWidth:F1}，上限 {text.MaxHeight:F2}，给 {window.TranslationLane.MaxLines} 行，字号 {text.FontSize:F2}）");

            var tooLong = string.Concat(Enumerable.Repeat("一边数着窗外摇晃的灯火，", 9));
            window.Render(Line("Hold on", tooLong), Settings());
            LayOut(window);

            Assert.True(window.TranslationLane.Scrolls);
            Assert.Equal(TextWrapping.NoWrap, text.TextWrapping);

            // 一行高（24.08，布局取整成 24）：滚的时候只占一行，比排版给的两行只少不多。
            Assert.True(Math.Abs(BarLayout.Line(text.FontSize) - text.ActualHeight) < 0.5, $"译文高 {text.ActualHeight:F2}");
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>系统关了「动画效果」：那是使用者明确说过不要动的，照旧折行 + 省略号，不裁不挪。</summary>
    [Fact]
    public void 关了动画效果时照旧省略号()
    {
        var error = StaThread.Run(() =>
        {
            var window = NewWindow(animations: false);
            window.Render(Line(LongOriginal, ShortTranslation), Settings());
            LayOut(window);

            Assert.False(window.OriginalLane.Scrolls);
            Assert.Null(window.OriginalLane.Clip);
            Assert.Equal(TextWrapping.Wrap, window.OriginalText.TextWrapping);
            Assert.Equal(TextTrimming.CharacterEllipsis, window.OriginalText.TextTrimming);
            Assert.False(window.MarqueeMoving);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 「读完停住」：句首停一秒，走到句尾时字的右边正好对上这一行的右边，之后不再动、不再要帧；
    /// 换一句从句首重新来。
    /// </summary>
    [Fact]
    public void 读完停住_换一句从句首重新来()
    {
        var error = StaThread.Run(() =>
        {
            var window = NewWindow();
            window.Render(Line(LongOriginal, ShortTranslation), Settings());
            var root = LayOut(window);
            var lane = window.OriginalLane;
            var laneBounds = Bounds(lane, root);

            window.AdvanceMarqueeForTest(0.9);
            Assert.Equal(0, lane.Offset);
            Assert.Equal(laneBounds.Left, Bounds(window.OriginalText, root).Left, 1);

            window.AdvanceMarqueeForTest(60);
            Assert.Equal(lane.Overflow, lane.Offset, 6);
            Assert.Equal(laneBounds.Right, Bounds(window.OriginalText, root).Right, 1);
            Assert.False(window.MarqueeMoving);

            // 停住之后：左边还在渐隐（句首那截被遮着），右边不隐（句尾露全了）。
            Assert.NotNull(lane.OpacityMask);
            Assert.Equal((MarqueeMath.Fade, 0d), MarqueeMath.Fades(lane.Overflow, lane.Offset));

            window.Render(Line(LongOriginal + " again", ShortTranslation), Settings());
            LayOut(window);
            Assert.Equal(0, lane.Offset);
            Assert.True(window.MarqueeMoving);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 换行时的粒子消散按旧的一句**此刻滚到的位置**拍照：消散刚开始（进度 0）的那一帧，
    /// 歌词带上看到的与换行前一刻（滚到句尾）一样，而不是跳回句首那个样子。
    /// </summary>
    [Fact]
    public void 消散拍的是滚到的位置()
    {
        var error = StaThread.Run(() =>
        {
            if (!SystemParameters.ClientAreaAnimation) return;

            var start = NewWindow();
            start.Render(Line(LongOriginal, ShortTranslation), Settings());
            var startRoot = LayOut(start);
            var band = Bounds(start.OriginalLane, startRoot);
            var atStart = Shoot(startRoot);
            start.Close();

            var window = NewWindow();
            window.Render(Line(LongOriginal, ShortTranslation), Settings());
            var root = LayOut(window);
            window.AdvanceMarqueeForTest(60);
            LayOut(window);
            var atEnd = Shoot(root);

            window.Render(Line(string.Empty, string.Empty), Settings());
            LayOut(window);
            Assert.True(window.Dissolve.IsRunning);
            window.Dissolve.ElapsedOverride = 0;
            window.Dissolve.InvalidateVisual();
            LayOut(window);
            var dissolving = Shoot(root);

            var sameAsEnd = Difference(dissolving, atEnd, band);
            var sameAsStart = Difference(dissolving, atStart, band);
            Assert.True(sameAsEnd * 3 < sameAsStart, $"和滚到句尾那一帧差 {sameAsEnd:F2}，和句首那一帧差 {sameAsStart:F2}");
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 副歌光照整句算（贴图比这一行宽），跟着字平移、在被遮住的那一侧挂遮罩；滚的时候只平移、一次都不重算。
    /// 放得下的那一行（译文）不挂遮罩，光照旧往外晕开。
    /// </summary>
    [Fact]
    public void 副歌光跟着字走_在行边收住_不重算()
    {
        var error = StaThread.Run(() =>
        {
            var window = NewWindow();
            window.Render(Line(LongOriginal, ShortTranslation, chorus: true), Settings());
            LayOut(window);

            var glow = window.GlowLayer;
            var before = glow.ImageBounds(original: true, GlowPart.Far)!.Value;
            var generations = glow.GenerationCount;
            Assert.True(before.Width > window.OriginalLane.ActualWidth + 40, $"光 {before.Width:F0} 宽，行 {window.OriginalLane.ActualWidth:F0}：没照整句算");
            Assert.NotNull(glow.ImageMask(original: true, GlowPart.Far));
            Assert.Null(glow.ImageMask(original: false, GlowPart.Far));

            window.AdvanceMarqueeForTest(60);
            var after = glow.ImageBounds(original: true, GlowPart.Far)!.Value;

            Assert.Equal(before.X - window.OriginalLane.Overflow, after.X, 1);
            Assert.Equal(before.Y, after.Y, 3);
            Assert.Equal(generations, glow.GenerationCount);
            window.Close();
        });

        Assert.Null(error);
    }

    private static (byte[] Pixels, int Width, int Height) Shoot(FrameworkElement root)
    {
        var bitmap = new RenderTargetBitmap((int)Width, (int)Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var pixels = new byte[(int)Width * (int)Height * 4];
        bitmap.CopyPixels(pixels, (int)Width * 4, 0);
        return (pixels, (int)Width, (int)Height);
    }

    /// <summary>两张图在 <paramref name="area"/>（Root 坐标）里逐像素亮度差的平均。</summary>
    private static double Difference((byte[] Pixels, int Width, int Height) a, (byte[] Pixels, int Width, int Height) b, Rect area)
    {
        var offset = BarLayout.PlateInset;
        var sum = 0.0;
        var count = 0;
        for (var y = (int)(area.Top + offset); y < (int)(area.Bottom + offset); y++)
        {
            for (var x = (int)(area.Left + offset); x < (int)(area.Right + offset); x++)
            {
                if (x < 0 || y < 0 || x >= a.Width || y >= a.Height) continue;
                var i = ((y * a.Width) + x) * 4;
                sum += Math.Abs(a.Pixels[i + 2] - b.Pixels[i + 2]) + Math.Abs(a.Pixels[i + 1] - b.Pixels[i + 1]) + Math.Abs(a.Pixels[i] - b.Pixels[i]);
                count++;
            }
        }

        return count == 0 ? 0 : sum / count;
    }
}
