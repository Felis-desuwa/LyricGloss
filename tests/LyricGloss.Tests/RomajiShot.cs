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
using Color = System.Windows.Media.Color;
using Rect = System.Windows.Rect;
using Size = System.Windows.Size;

namespace LyricGloss.Tests;

/// <summary>
/// 离屏目检用：罗马音（「逐词对齐」）在几种尺寸下的样子，写到 <c>%TEMP%\lyricgloss-romaji</c>。
/// 只在设了环境变量 <c>LYRICGLOSS_SHOT=1</c> 时才画。读音用系统自带的分词器现算；句子与「Apple 的罗马音」都是自己写的占位句，不是任何歌的歌词。
/// </summary>
public class RomajiShot
{
    [Fact]
    public void 画几种尺寸()
    {
        if (Environment.GetEnvironmentVariable("LYRICGLOSS_SHOT") != "1") return;

        var directory = Path.Combine(Path.GetTempPath(), "lyricgloss-romaji");
        Directory.CreateDirectory(directory);

        const string line = "夜明け前の街を歩いて";
        const string longLine = "「ねぇ、聞いて？」もう一度だけ笑ってよ、遠く光る星を数えた夜";
        var ruby = RubyBuilder.Build(line, JapanesePhonetics.Analyze(line)!)!;
        var longRuby = RubyBuilder.Build(longLine, JapanesePhonetics.Analyze(longLine)!)!;

        // Apple 的罗马音（格式照 Apple 的写法：词间空格、助词单独、を 写 o、「・」原样留着），分到词典切出的词上；
        // 分不开时整句放（09 是整句、10 是整句放不下）。
        const string dotted = "星・夢・光・現";
        var appleDotted = AppleRomajiAligner.Align(dotted, RubyBuilder.Build(dotted, JapanesePhonetics.Analyze(dotted)!), "hoshi・yume・hikari・gen")!;
        var whole = RubyLine.Whole(line, "yoake mae no machi o aruite");
        var wholeLong = RubyLine.Whole(longLine, "\"nee, kiite?\" mou ichido dake waratte yo, tooku hikaru hoshi o kazoeta yoru");

        var error = StaThread.Run(() =>
        {
            Shoot(directory, "01-644x134-font20", 644, 134, 20, ruby, chorus: false);
            Shoot(directory, "02-641x134-font17", 641, 134, 17, ruby, chorus: false);
            Shoot(directory, "03-641x134-font17-plain", 641, 134, 17, null, chorus: false);
            Shoot(directory, "04-644x134-font20-long", 644, 134, 20, longRuby, chorus: false);
            Shoot(directory, "05-1600x200-font17", 1600, 200, 17, ruby, chorus: false);
            Shoot(directory, "06-644x134-font20-chorus", 644, 134, 20, ruby, chorus: true);
            Shoot(directory, "07-380x120-font17", 380, 120, 17, ruby, chorus: false);
            Shoot(directory, "08-644x134-font20-apple-dotted", 644, 134, 20, appleDotted, chorus: false);
            Shoot(directory, "09-644x134-font20-apple-whole", 644, 134, 20, whole, chorus: false);
            Shoot(directory, "10-644x134-font20-apple-whole-long", 644, 134, 20, wholeLong, chorus: false);
            Shoot(directory, "11-644x134-font20-apple-whole-chorus", 644, 134, 20, whole, chorus: true);
        }, timeoutSeconds: 120);

        Assert.Null(error);
    }

    private static void Shoot(string directory, string name, double width, double height, double font, RubyLine? ruby, bool chorus)
    {
        var window = new LyricBarWindow { Width = width, Height = height };
        window.GlowLayer.AnimationsOverride = false;
        window.SetColors(CoverColors.Neutral, animate: false);
        window.Render(new LyricFrame(
            new TrackInfo("Nowhere Elevator", "Placeholder Artist", "Placeholder Album"),
            ruby?.Text ?? "夜明け前の街を歩いて", "在黎明前的街上走着", 3, LyricSourceKind.Live, TimelineConfidence.Anchored,
            IsPlaying: true, Previous: "君の声がまだ聞こえる", IsChorus: chorus, Ruby: ruby),
            new AppSettings { BarFontSize = font, BarSpectrum = false, BarInstrumentalShow = false });
        window.Dissolve.Cancel();
        window.EndFavoritePeek();

        var root = (FrameworkElement)window.Content;
        for (var i = 0; i < 2; i++)
        {
            root.Measure(new Size(width, height));
            root.Arrange(new Rect(0, 0, width, height));
            root.UpdateLayout();
        }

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
        using (var stream = File.Create(Path.Combine(directory, name + ".png"))) encoder.Save(stream);

        window.Close();
    }
}
