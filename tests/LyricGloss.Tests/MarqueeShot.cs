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
/// 离屏目检用：放不下时滚动（「读完停住」）在几个时刻、几种情形下的样子，写到 <c>%TEMP%\lyricgloss-marquee</c>。
/// 只在设了环境变量 <c>LYRICGLOSS_SHOT=1</c> 时才画。192 DPI。歌词都是自己写的占位句，不是任何歌的歌词。
/// 748×134 / 字号 20 是实际碰到问题的那条歌词条。
/// </summary>
public class MarqueeShot
{
    private const string LongOriginal = "I kept the porch light burning every single night you said that you would come back home";
    private const string Translation = "你说会回家的每一个夜晚，我都让门廊的灯亮着";
    private static readonly TrackInfo Song = new("Porch Light", "Placeholder Artist", "Placeholder Album");

    [Fact]
    public void 画几种滚法()
    {
        if (Environment.GetEnvironmentVariable("LYRICGLOSS_SHOT") != "1") return;

        var directory = Path.Combine(Path.GetTempPath(), "lyricgloss-marquee");
        Directory.CreateDirectory(directory);

        var error = StaThread.Run(() =>
        {
            // 同一句在 0 / 1.0 / 2.5 / 4 秒与走到头时。
            foreach (var t in new[] { 0.0, 1.0, 2.5, 4.0, 60.0 })
            {
                Shoot(directory, $"01-748x134-t{t:00.0}", 748, 134, 20, Line(LongOriginal, Translation), t);
            }

            // 关了「动画效果」：照旧省略号。
            Shoot(directory, "02-748x134-animations-off", 748, 134, 20, Line(LongOriginal, Translation), 0, animations: false);

            // 副歌：光跟着字走，在被遮住的那一侧收住。
            foreach (var t in new[] { 0.0, 2.5, 60.0 })
            {
                Shoot(directory, $"03-chorus-t{t:00.0}", 748, 134, 20, Line(LongOriginal, Translation, chorus: true), t);
            }

            // 默认尺寸 460×148 / 字号 17：原文译文都只给一行，两行各走各的。
            var longTranslation = "一边一盏一盏地数着窗外那些摇摇晃晃的城市灯火，一边安安静静地等着清晨来临";
            foreach (var t in new[] { 0.0, 3.0, 60.0 })
            {
                Shoot(directory, $"04-460x148-both-t{t:00.0}", 460, 148, 17, Line("窓の外で揺れている街の灯りをひとつずつ数えながら静かに朝を待っていた", longTranslation), t);
            }

            // 罗马音（逐词对齐）：连头上的音一起滚。
            var ruby = new RubyLine(Enumerable.Range(0, 6)
                .SelectMany(_ => new[] { new RubyChunk("夜明け", "yoake"), new RubyChunk("前の", "mae no"), new RubyChunk("街を", "machi wo") })
                .ToList());
            foreach (var t in new[] { 0.0, 60.0 })
            {
                Shoot(directory, $"05-ruby-t{t:00.0}", 644, 134, 17, Line("夜明け前の街を", "在黎明前的街上", ruby: ruby), t);
            }

            // 换行消散：滚到句尾之后换一句，扫描线走到 40% 那一刻 —— 旧的一句按滚到的位置化成粒子。
            ShootDissolve(directory, "06-dissolve-from-scrolled", 748, 134, 20);
        }, timeoutSeconds: 180);

        Assert.Null(error);
    }

    private static LyricFrame Line(string original, string translation, bool chorus = false, RubyLine? ruby = null) => new(
        Song, original, translation, 3, LyricSourceKind.Live, TimelineConfidence.Anchored,
        IsPlaying: true, IsChorus: chorus, Ruby: ruby);

    private static LyricBarWindow Open(double width, double height, bool animations)
    {
        var window = new LyricBarWindow { Width = width, Height = height, MarqueeAnimationsOverride = animations };
        window.GlowLayer.AnimationsOverride = false;
        window.SetColors(CoverColors.Neutral, animate: false);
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

    private static void Shoot(string directory, string name, double width, double height, double font, LyricFrame frame, double seconds, bool animations = true)
    {
        var window = Open(width, height, animations);
        window.Render(frame, new AppSettings { BarFontSize = font, BarInstrumentalShow = false, BarSpectrum = false });
        window.EndFavoritePeek();

        var root = (FrameworkElement)window.Content;
        LayOut(root, width, height);
        window.AdvanceMarqueeForTest(seconds);
        LayOut(root, width, height);

        Save(directory, name, root, width, height);
        window.Close();
    }

    private static void ShootDissolve(string directory, string name, double width, double height, double font)
    {
        var window = Open(width, height, animations: true);
        var settings = new AppSettings { BarFontSize = font, BarInstrumentalShow = false, BarSpectrum = false };
        window.Render(Line(LongOriginal, Translation), settings);
        window.EndFavoritePeek();

        var root = (FrameworkElement)window.Content;
        LayOut(root, width, height);
        window.AdvanceMarqueeForTest(60);
        LayOut(root, width, height);

        window.Render(Line("Hold on, hold on", "等一下，再等一下"), settings);
        LayOut(root, width, height);
        if (window.Dissolve.IsRunning)
        {
            window.Dissolve.ElapsedOverride = window.Dissolve.SweepMilliseconds * 0.4;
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
