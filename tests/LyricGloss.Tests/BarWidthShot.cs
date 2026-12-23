using System.IO;
using System.Text;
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
/// 离屏目检用：门槛（1100）两侧、以及分三区那一下前后，歌词条给歌词多宽，写到 <c>%TEMP%\lyricgloss-bar-width</c>。
/// 只在设了环境变量 <c>LYRICGLOSS_SHOT=1</c> 时才画。歌词是自己写的占位句，不是任何歌的歌词。
/// 1122×134 / 字号 20 是用户报「显示区域自适应怎么失效了」时那条歌词条的尺寸。
/// 另写一份 <c>widths.txt</c>：每个宽度下 BarLayout 给歌词的宽度、是否分三区。
/// </summary>
public class BarWidthShot
{
    private const string LongLine = "I kept the porch light burning every single night you said that you would come back home";
    private const string LongTranslation = "你说会回家的每一个夜晚，我都让门廊的灯一直亮着";

    [Fact]
    public void 画门槛两侧()
    {
        if (Environment.GetEnvironmentVariable("LYRICGLOSS_SHOT") != "1") return;

        var directory = Path.Combine(Path.GetTempPath(), "lyricgloss-bar-width");
        Directory.CreateDirectory(directory);

        var table = new StringBuilder();
        table.AppendLine("宽 x 高  字号  三区  给歌词的宽度  停住");
        foreach (var (w, h) in new[] { (1099.0, 134.0), (1100, 134), (1122, 134), (1400, 134), (1590, 134), (1591, 134), (1800, 134), (1099, 200), (1702, 200), (1703, 200) })
        {
            var layout = BarLayout.For(w, h, 20);
            table.AppendLine($"{w,5} x {h,3}  20    {(layout.ThreeZone ? "是" : "否")}    {layout.LyricWidth,8:F1}      {(layout.LyricHeld ? "是" : "否")}");
        }

        File.WriteAllText(Path.Combine(directory, "widths.txt"), table.ToString(), new UTF8Encoding(false));

        var error = StaThread.Run(() =>
        {
            foreach (var w in new[] { 1099.0, 1122, 1400, 1590, 1591, 1800 })
            {
                Shoot(directory, $"{w:0000}x134-long", w, 134, LongLine, LongTranslation);
            }

            Shoot(directory, "1122x134-short", 1122, 134, "Hold on, hold on", "等一下，再等一下");
            Shoot(directory, "1800x134-short", 1800, 134, "Hold on, hold on", "等一下，再等一下");
        }, timeoutSeconds: 180);

        Assert.Null(error);
    }

    private static void Shoot(string directory, string name, double width, double height, string original, string translation)
    {
        var window = new LyricBarWindow { Width = width, Height = height };
        window.SetColors(CoverColors.Neutral, animate: false);
        window.Render(new LyricFrame(
            new TrackInfo("Porch Light", "Placeholder Artist", "Placeholder Album"),
            original, translation, 3, LyricSourceKind.Live, TimelineConfidence.Anchored, IsPlaying: true),
            new AppSettings { BarFontSize = 20, BarInstrumentalShow = false });
        window.EndFavoritePeek();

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
