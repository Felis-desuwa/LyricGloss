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
/// 离屏目检用：「喜爱」星在几种尺寸与状态下的样子，写到 <c>%TEMP%\lyricgloss-favorite</c>。
/// 只在设了环境变量 <c>LYRICGLOSS_SHOT=1</c> 时才画。歌词用占位句，不是任何歌的歌词。
/// 644×134 / 字号 20 是用户报「星有时候看不到」时那条歌词条的尺寸。
/// </summary>
public class FavoriteShot
{
    [Fact]
    public void 画几种星()
    {
        if (Environment.GetEnvironmentVariable("LYRICGLOSS_SHOT") != "1") return;

        var directory = Path.Combine(Path.GetTempPath(), "lyricgloss-favorite");
        Directory.CreateDirectory(directory);

        var error = StaThread.Run(() =>
        {
            Shoot(directory, "01-font20-liked", 20, FavoriteState.Yes, peek: false, "walking down the road tonight under the lights");
            Shoot(directory, "02-font20-not-liked-peek", 20, FavoriteState.No, peek: true, "walking down the road tonight under the lights");
            Shoot(directory, "04-font20-liked-long", 20, FavoriteState.Yes, peek: false,
                "a very long placeholder line that keeps going and going well past the right edge of the lyric column");
            Shoot(directory, "05-font17-liked-title", 17, FavoriteState.Yes, peek: false, "walking down the road tonight under the lights");
        }, timeoutSeconds: 120);

        Assert.Null(error);
    }

    private static void Shoot(string directory, string name, double font, FavoriteState state, bool peek, string original)
    {
        const double width = 644;
        const double height = 134;

        var window = new LyricBarWindow { Width = width, Height = height };
        window.SetColors(CoverColors.Neutral, animate: false);
        window.Render(new LyricFrame(
            new TrackInfo("Nowhere Elevator", "Placeholder Artist", "Placeholder Album"),
            original, "占位译文，长度适中的一句", 3, LyricSourceKind.Live, TimelineConfidence.Anchored, IsPlaying: true),
            new AppSettings { BarFontSize = font, BarSpectrum = false, BarInstrumentalShow = false });
        if (!peek) window.EndFavoritePeek();
        window.SetFavorite(state, bloom: false);

        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();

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
