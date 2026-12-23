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
/// 歌词条背景板的投影必须在窗口那圈 6px 透明留白（<see cref="BarLayout.PlateInset"/>）里淡到零。
///
/// 窗口边就是裁刀：投影没淡完就被直着切断，白底上是一圈外缘发硬的灰框 ——
/// 用户反馈「这个浮窗周边有一串灰色的部分，不好看」。
/// 原来的 BlurRadius 16 / ShadowDepth 3 / Opacity 0.42 在窗口最外一圈还剩 α 33（13% 的灰），
/// 与截图里窗口边 221 对 255 的那一下台阶对得上。深色桌面上看不出来，所以一直没人发现。
///
/// 两条一起断言：最外一圈 ≤ 2（没有硬边），板外 1px 处 ≥ 30（投影还在 ——
/// 否则把投影整个删掉这条也是绿的，而深色桌面上的卡片就没了层次）。
/// 做过变异：参数改回 16 / 3 / 0.42，最外一圈 α 30–33，红。
/// </summary>
public class PlateShadowTests
{
    [Theory]
    [InlineData(96.0)]
    [InlineData(144.0)]
    [InlineData(192.0)]
    public void 投影在窗口最外一圈淡到零而且还在(double dpi)
    {
        var error = StaThread.Run(() =>
        {
            var (window, root) = Build();
            var (pixels, pw, ph) = Render(root, dpi);
            int Alpha(int x, int y) => pixels[((y * pw) + x) * 4 + 3];

            var ring = 0;
            for (var x = 0; x < pw; x++) ring = Math.Max(ring, Math.Max(Alpha(x, 0), Alpha(x, ph - 1)));
            for (var y = 0; y < ph; y++) ring = Math.Max(ring, Math.Max(Alpha(0, y), Alpha(pw - 1, y)));

            // 板的下边在 (高 - 6) DIP 处；往外 1 个像素（投影往下偏，底边最浓）。
            var belowPlate = Alpha(pw / 2, ph - (int)Math.Round(BarLayout.PlateInset * dpi / 96));

            window.Close();

            Assert.True(ring <= 2, $"{dpi} DPI：窗口最外一圈还剩 α {ring} —— 投影在窗口边被切出一条硬边");
            Assert.True(belowPlate >= 30, $"{dpi} DPI：板外 1px 处 α 只有 {belowPlate} —— 投影没了");
        });

        Assert.Null(error);
    }

    /// <summary>离屏目检：设 <c>LYRICGLOSS_SHOT=1</c> 才画，白底 / 浅灰底 / 深底各一张，写到 <c>%TEMP%\lyricgloss-plate-shadow</c>。</summary>
    [Fact]
    public void 画投影()
    {
        if (Environment.GetEnvironmentVariable("LYRICGLOSS_SHOT") != "1") return;

        var directory = Path.Combine(Path.GetTempPath(), "lyricgloss-plate-shadow");
        Directory.CreateDirectory(directory);

        var error = StaThread.Run(() =>
        {
            var (window, root) = Build();
            var shot = new RenderTargetBitmap((int)(Width * 2), (int)(Height * 2), 192, 192, PixelFormats.Pbgra32);
            shot.Render(root);

            foreach (var (background, tag) in new[]
            {
                (Color.FromRgb(0xFF, 0xFF, 0xFF), "white"),
                (Color.FromRgb(0xF3, 0xF3, 0xF3), "light"),
                (Color.FromRgb(0x1E, 0x1E, 0x1E), "dark"),
            })
            {
                // 窗口外面那圈是桌面：底色铺满，窗口只贴它自己那块（RenderTargetBitmap 本身就裁到窗口矩形）。
                const double Pad = 20;
                var bitmap = new RenderTargetBitmap((int)((Width + (Pad * 2)) * 2), (int)((Height + (Pad * 2)) * 2), 192, 192, PixelFormats.Pbgra32);
                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen())
                {
                    dc.DrawRectangle(new SolidColorBrush(background), null, new Rect(0, 0, Width + (Pad * 2), Height + (Pad * 2)));
                    dc.DrawImage(shot, new Rect(Pad, Pad, Width, Height));
                }

                bitmap.Render(visual);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = File.Create(Path.Combine(directory, $"plate-{tag}.png"));
                encoder.Save(stream);
            }

            window.Close();
        }, timeoutSeconds: 120);

        Assert.Null(error);
    }

    private const double Width = 640;
    private const double Height = 134;

    private static (LyricBarWindow Window, FrameworkElement Root) Build()
    {
        var window = new LyricBarWindow { Width = Width, Height = Height };
        window.SetColors(CoverColors.Neutral, animate: false);
        window.Render(new LyricFrame(
            new TrackInfo("Porch Light", "Placeholder Artist", "Placeholder Album"),
            "Hold on, hold on", "等一下，再等一下", 3, LyricSourceKind.Live, TimelineConfidence.Anchored, IsPlaying: true),
            new AppSettings { BarInstrumentalShow = false });
        window.EndFavoritePeek();

        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(Width, Height));
        root.Arrange(new Rect(0, 0, Width, Height));
        root.UpdateLayout();
        return (window, root);
    }

    private static (byte[] Pixels, int Width, int Height) Render(FrameworkElement root, double dpi)
    {
        var pw = (int)Math.Ceiling(Width * dpi / 96);
        var ph = (int)Math.Ceiling(Height * dpi / 96);
        var bitmap = new RenderTargetBitmap(pw, ph, dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var pixels = new byte[pw * ph * 4];
        bitmap.CopyPixels(pixels, pw * 4, 0);
        return (pixels, pw, ph);
    }
}
