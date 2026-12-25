using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
/// 离屏目检用：从右到左的歌词（阿拉伯语、希伯来语）在歌词条上的样子，写到 <c>%TEMP%\lyricgloss-rtl</c>。
/// 只在设了环境变量 <c>LYRICGLOSS_SHOT=1</c> 时才画。192 DPI。句子都是自己写的占位句，不是任何歌的歌词。
/// </summary>
public class RightToLeftShot
{
    private const string Short = "تركت ضوء الشرفة مشتعلاً، يا صديقي.";
    private const string Mixed = "قلت لي hello again ثم رحلت (وحدك)!";
    private const string Long = "تركت ضوء الشرفة مشتعلاً كل ليلة قلت فيها إنك ستعود إلى البيت، ثم تركته مشتعلاً عاماً آخر لأنني لم أصدق أنك رحلت.";
    private const string Hebrew = "השארתי את האור במרפסת דולק בכל לילה שאמרת שתחזור הביתה, ואז השארתי אותו דולק עוד שנה אחת כי לא האמנתי.";
    private const string Translation = "你说会回家的每一个夜晚，我都让门廊的灯亮着。";
    private static readonly TrackInfo Song = new("ضوء الشرفة", "فنان تجريبي", "Placeholder Album");

    [Fact]
    public void 画从右到左的几种情形()
    {
        if (Environment.GetEnvironmentVariable("LYRICGLOSS_SHOT") != "1") return;

        var directory = Path.Combine(Path.GetTempPath(), "lyricgloss-rtl");
        Directory.CreateDirectory(directory);

        var error = StaThread.Run(() =>
        {
            Shoot(directory, "01-short", 760, 160, 17, Line(Short, Translation), 0);
            Shoot(directory, "02-mixed", 760, 160, 17, Line(Mixed, Translation), 0);
            Shoot(directory, "03-two-lines", 560, 200, 14, Line(Hebrew, Translation), 0);

            foreach (var t in new[] { 0.0, 3.0, 60.0 }) Shoot(directory, $"04-scroll-t{t:00}", 748, 134, 20, Line(Long, Translation), t);
            foreach (var t in new[] { 0.0, 3.0, 60.0 }) Shoot(directory, $"05-scroll-chorus-t{t:00}", 748, 134, 20, Line(Long, Translation, chorus: true), t);

            Shoot(directory, "06-animations-off", 748, 134, 20, Line(Long, Translation), 0, animations: false);
            Shoot(directory, "07-words", 760, 160, 17, Line(Short, Translation, chorus: true, words: true), 0, wordClock: 1050);
            Shoot(directory, "08-words-two-lines", 560, 200, 14, Line(Hebrew, Translation, chorus: true, words: true), 0, wordClock: 3750);
            Shoot(directory, "09-words-scroll", 748, 134, 20, Line(Long, Translation, chorus: true, words: true), 3, wordClock: 2250);

            Shoot(directory, "10-three-zone", 2000, 134, 20, Line(Short, Translation, chorus: true), 0);
            Shoot(directory, "11-three-zone-previous", 2000, 200, 20, Line(Short, Translation) with { Previous = Mixed }, 0);
            Shoot(directory, "12-side-by-side", 2000, 100, 17, Line(Short, Translation), 0);
            Shoot(directory, "13-english-then-arabic-title", 760, 160, 17, Line("We light the whole sky, my friend.", Translation), 0);
            ShootDissolve(directory, "14-dissolve", 760, 160, 17);
        }, timeoutSeconds: 180);

        Assert.Null(error);
    }

    private static LyricFrame Line(string original, string translation, bool chorus = false, bool words = false)
    {
        LineWordTiming? timing = null;
        if (words)
        {
            var spans = new List<(int, int, long, long)>();
            var start = 0;
            var k = 0;
            foreach (var word in original.Split(' '))
            {
                spans.Add((start, word.Length, k * 300L, (k + 1) * 300L));
                start += word.Length + 1;
                k++;
            }

            timing = LineWordTiming.Build(original, spans, 0);
        }

        return new(
            Song, original, translation, 3, LyricSourceKind.Live, TimelineConfidence.Anchored,
            IsPlaying: true, IsChorus: chorus, Words: timing);
    }

    private static LyricBarWindow Open(double width, double height, bool marquee, bool animations)
    {
        var window = new LyricBarWindow { Width = width, Height = height, MarqueeAnimationsOverride = marquee };
        window.GlowLayer.AnimationsOverride = animations;
        window.SetColors(CoverColors.Neutral, animate: false);
        window.SetFavorite(FavoriteState.Yes, bloom: false);
        return window;
    }

    private static void LayOut(FrameworkElement root, double width, double height)
    {
        for (var i = 0; i < 2; i++)
        {
            root.Measure(new Size(width, height));
            root.Arrange(new Rect(0, 0, width, height));
            root.UpdateLayout();
        }
    }

    private static void Shoot(
        string directory, string name, double width, double height, double font, LyricFrame frame, double seconds,
        bool animations = true, double wordClock = double.NaN)
    {
        var window = Open(width, height, animations, animations: !double.IsNaN(wordClock));
        var clock = 10_000.0;
        window.GlowLayer.Clock = () => clock;
        window.Render(frame, new AppSettings { BarFontSize = font, BarInstrumentalShow = false, BarSpectrum = false });

        var root = (FrameworkElement)window.Content;
        LayOut(root, width, height);
        window.AdvanceMarqueeForTest(seconds);
        if (!double.IsNaN(wordClock))
        {
            window.Dissolve.Cancel();
            clock += wordClock;
            window.GlowLayer.Tick();
        }

        LayOut(root, width, height);
        Save(directory, name, root, width, height);
        window.Close();
    }

    private static void ShootDissolve(string directory, string name, double width, double height, double font)
    {
        var window = Open(width, height, marquee: true, animations: false);
        var settings = new AppSettings { BarFontSize = font, BarInstrumentalShow = false, BarSpectrum = false };
        window.Render(Line(Mixed, Translation), settings);

        var root = (FrameworkElement)window.Content;
        LayOut(root, width, height);
        window.Render(Line(Short, "朋友，门廊的灯我一直没关"), settings);
        LayOut(root, width, height);
        if (window.Dissolve.IsRunning)
        {
            window.Dissolve.ElapsedOverride = window.Dissolve.SweepMilliseconds * 0.5;
            window.Dissolve.ApplyReveal(window.Dissolve.ElapsedOverride.Value);
            window.Dissolve.InvalidateVisual();
            LayOut(root, width, height);
        }

        Save(directory, name, root, width, height);
        window.Close();
    }

    private static void Save(string directory, string name, FrameworkElement root, double width, double height)
    {
        const double Dpi = 192;
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(width * Dpi / 96), (int)Math.Ceiling(height * Dpi / 96), Dpi, Dpi, PixelFormats.Pbgra32);
        var backdrop = new DrawingVisual();
        using (var dc = backdrop.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x3A, 0x6E, 0xA5)), null, new Rect(0, 0, width, height));
        }

        bitmap.Render(backdrop);
        bitmap.Render(root);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, name + ".png"));
        encoder.Save(stream);
    }
}
