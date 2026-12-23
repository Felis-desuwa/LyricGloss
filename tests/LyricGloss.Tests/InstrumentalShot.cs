using System.Diagnostics;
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
using Xunit.Abstractions;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace LyricGloss.Tests;

/// <summary>
/// 离屏目检用：把纯音乐动效（E1 + E2 + C1）渲成 PNG 写到 <c>%TEMP%\lyricgloss-instrumental</c>，
/// 对着设计画布「纯音乐动效演出」看；顺带量一帧离屏渲染要多久（软件渲染，是上限，不是真机的数）。
///
/// 只在设了环境变量 <c>LYRICGLOSS_SHOT=1</c> 时才跑 —— 平时跑测试不该往盘上写文件。
/// 封面是按画布上「青蓝」那张占位图画的几团色块，不是任何真实专辑。
/// </summary>
public class InstrumentalShot(ITestOutputHelper output)
{
    private static readonly TrackInfo Song = new("Lantern Drift", "Placeholder Artist", "Placeholder Album");

    private static LyricFrame Silent(bool playing = true) => new(
        Song, string.Empty, string.Empty, -1, LyricSourceKind.None, TimelineConfidence.Unknown, playing,
        Notice: "此歌曲的歌词不可用。");

    /// <summary>有歌词的一帧：占位句（画布上那两句），不是任何真实歌曲。</summary>
    private static LyricFrame Line() => new(
        Song, "Morning leaks in through the blinds", "晨光从百叶窗的缝里漏进来", 3,
        LyricSourceKind.Live, TimelineConfidence.Anchored, IsPlaying: true);

    /// <summary>画布上「青蓝」那张占位封面：深底上几团色块，一道淡淡的地平线。</summary>
    private static BitmapSource Cover()
    {
        const int side = 256;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x0E, 0x1B, 0x24)), null, new Rect(0, 0, side, side));
            void Blob(double x, double y, double r, Color c, double a)
            {
                var brush = new RadialGradientBrush(
                    Color.FromArgb((byte)(a * 255), c.R, c.G, c.B), Color.FromArgb(0, c.R, c.G, c.B));
                dc.DrawEllipse(brush, null, new Point(x * side, y * side), r * side, r * side);
            }

            Blob(0.28, 0.72, 0.75, Color.FromRgb(0x1B, 0x4A, 0x66), 0.95);
            Blob(0.3, 0.3, 0.55, Color.FromRgb(0x3F, 0x96, 0xC4), 0.9);
            Blob(0.74, 0.3, 0.26, Color.FromRgb(0xE2, 0xB3, 0x5E), 0.95);
            Blob(0.78, 0.82, 0.4, Color.FromRgb(0x3F, 0x96, 0xC4), 0.5);
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(0x59, 0xE2, 0xB3, 0x5E)), null, new Rect(0, side * 0.62, side, 3));
        }

        var bitmap = new RenderTargetBitmap(side, side, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static CoverColors Palette(BitmapSource cover)
    {
        var converted = new FormatConvertedBitmap(cover, PixelFormats.Bgra32, null, 0);
        var stride = converted.PixelWidth * 4;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        return CoverPalette.Extract(pixels, converted.PixelWidth, converted.PixelHeight, stride);
    }

    /// <summary>画布合成音乐 B 段那样的一排：底子 + 起伏，底鼓每 0.6 秒一下、军鼓在二四拍、镲每八分一下。</summary>
    /// <summary>这一拍（t − 30ms, t] 里落了底鼓的话，交出那一下（按起音时刻算年龄）。底鼓在每拍开头，一拍 0.6 秒。</summary>
    private static KickPulse[]? Kicks(double t)
    {
        // 按「这一拍有没有跨过拍点」判，不按 t − 拍点 &lt; 0.03：t 是一路加 0.03 加出来的，浮点误差会让恰好落在拍点上的那一下漏掉。
        var beat = Math.Floor((t + 1e-9) / 0.6);
        var previous = Math.Floor((t - 0.03 + 1e-9) / 0.6);
        return beat != previous ? [new KickPulse(Math.Max(0, t - (beat * 0.6)), 1)] : null;
    }

    private static float[] Frame(int n, double t)
    {
        var values = new float[n];
        var beat = t / 0.6;
        var sinceBeat = (beat - Math.Floor(beat)) * 0.6;
        var kick = Math.Exp(-sinceBeat / 0.12);
        var snareBeat = ((int)Math.Floor(beat) % 2) == 1;
        var snare = snareBeat ? Math.Exp(-sinceBeat / 0.1) * 0.8 : 0;
        var eighth = (t / 0.3) - Math.Floor(t / 0.3);
        var hat = Math.Exp(-(eighth * 0.3) / 0.045) * 0.4;
        for (var j = 0; j < n; j++)
        {
            var x = j / (double)(n - 1);
            var r = 0.1 + (0.1 * (1 - x)) + (0.2 * (0.5 + (0.5 * Math.Sin((j * 1.7) + (t * 7.3)))));
            r += kick * 1.3 * Math.Exp(-x / 0.09);
            r += snare * 0.5 * (x > 0.12 && x < 0.9 ? 1 : 0.35);
            var hx = Math.Clamp((x - 0.68) / 0.25, 0, 1);
            r += hat * 0.7 * hx * hx;
            values[j] = (float)Math.Clamp(1 - Math.Exp(-2.4 * r * 0.9), 0, 1);
        }

        return values;
    }

    private static void LayOut(FrameworkElement root, double width, double height)
    {
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
    }

    private static Rect CoverRect(LyricBarWindow window)
    {
        var host = window.CoverHost;
        return new Rect(host.TranslatePoint(new Point(0, 0), window.Root), host.RenderSize);
    }

    private static void Save(FrameworkElement root, int width, int height, string path)
    {
        var bitmap = new RenderTargetBitmap(width * 2, height * 2, 192, 192, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    /// <summary>建一条、放到 <paramref name="seconds"/> 秒（按 30ms 一拍喂频谱与动效），返回窗口。</summary>
    private static LyricBarWindow Play(
        int width, int height, double seconds, bool show = true, bool animations = true, bool pause = false,
        BarBackdrop backdrop = BarBackdrop.CoverGradient, bool audio = true, bool lyric = false)
    {
        var cover = Cover();
        var window = new LyricBarWindow { Width = width, Height = height };
        window.Stage.AnimationsEnabled = () => animations;
        var settings = new AppSettings { BarInstrumentalShow = show, BarBackdrop = backdrop };

        window.SetColors(Palette(cover), animate: false);
        window.SetArtwork(cover);
        window.Render(lyric ? Line() : Silent(), settings);
        var root = (FrameworkElement)window.Content;
        LayOut(root, width, height);
        window.Spectrum.Opacity = 1;

        var n = window.DesiredSpectrumBands;
        for (var t = 0.0; t < seconds; t += 0.03)
        {
            var values = Frame(n, t);
            window.Spectrum.Update(values);
            window.Stage.Advance(0.03, audio ? values : null, window.Spectrum, CoverRect(window), 7, 18, 18, audio ? Kicks(t) : null);
        }

        if (pause)
        {
            window.Render(Silent(playing: false), settings);
            for (var i = 0; i < 40; i++) window.Stage.Advance(0.03, null, window.Spectrum, CoverRect(window), 7, 18, 18);
        }

        LayOut(root, width, height);
        return window;
    }

    [Fact]
    public void 画几张纯音乐动效的图并量一帧的耗时()
    {
        if (Environment.GetEnvironmentVariable("LYRICGLOSS_SHOT") != "1") return;

        var directory = Path.Combine(Path.GetTempPath(), "lyricgloss-instrumental");
        Directory.CreateDirectory(directory);
        var log = new List<string>();

        var error = StaThread.Run(() =>
        {
            // 第 3.05 秒：离上一下底鼓 0.05 秒 —— 封面正跳着、火星刚迸出来、细线荡到一半。
            foreach (var (w, h) in new[] { (641, 134), (380, 120), (1600, 200) })
            {
                var window = Play(w, h, 3.05);
                Save((FrameworkElement)window.Content, w, h, Path.Combine(directory, $"play-{w}x{h}.png"));
                window.Close();
            }

            var withLyric = Play(641, 134, 3.05, lyric: true);
            Save((FrameworkElement)withLyric.Content, 641, 134, Path.Combine(directory, "lyric-641x134.png"));
            withLyric.Close();

            var withLyricOff = Play(641, 134, 3.05, show: false, lyric: true);
            Save((FrameworkElement)withLyricOff.Content, 641, 134, Path.Combine(directory, "lyric-off-641x134.png"));
            withLyricOff.Close();

            var quiet = Play(641, 134, 3.35);
            Save((FrameworkElement)quiet.Content, 641, 134, Path.Combine(directory, "between-beats-641x134.png"));
            quiet.Close();

            var off = Play(641, 134, 3.05, show: false);
            Save((FrameworkElement)off.Content, 641, 134, Path.Combine(directory, "off-641x134.png"));
            off.Close();

            var reduced = Play(641, 134, 3.05, animations: false);
            Save((FrameworkElement)reduced.Content, 641, 134, Path.Combine(directory, "reduced-641x134.png"));
            reduced.Close();

            var paused = Play(641, 134, 3.05, pause: true);
            Save((FrameworkElement)paused.Content, 641, 134, Path.Combine(directory, "paused-641x134.png"));
            paused.Close();

            // 一帧离屏渲染（软件光栅化）要多久：开着 vs 关着，各 60 帧取中位数。真机走的是硬件合成，这是上限。
            var cases = new (string Name, bool Show, BarBackdrop Backdrop, bool Audio)[]
            {
                ("关", false, BarBackdrop.CoverGradient, true),
                ("开（E1+E2+C1）", true, BarBackdrop.CoverGradient, true),
                ("只有 E1（没声音）", true, BarBackdrop.CoverGradient, false),
                ("只有 E2+C1（纯色底）", true, BarBackdrop.Solid, true),
            };
            foreach (var (w, h) in new[] { (641, 134), (1600, 200) })
            {
                foreach (var (name, show, backdrop, audio) in cases)
                {
                    var window = Play(w, h, 2, show, backdrop: backdrop, audio: audio);
                    var root = (FrameworkElement)window.Content;
                    var n = window.DesiredSpectrumBands;
                    var render = new List<double>();
                    var advance = new List<double>();
                    var bitmap = new RenderTargetBitmap(w * 2, h * 2, 192, 192, PixelFormats.Pbgra32);
                    var t = 2.0;
                    for (var i = 0; i < 60; i++, t += 0.03)
                    {
                        var values = Frame(n, t);
                        var sw = Stopwatch.StartNew();
                        window.Spectrum.Update(values);
                        window.Stage.Advance(0.03, audio ? values : null, window.Spectrum, CoverRect(window), 7, 18, 18, audio ? Kicks(t) : null);
                        advance.Add(sw.Elapsed.TotalMilliseconds);

                        sw.Restart();
                        bitmap.Clear();
                        bitmap.Render(root);
                        render.Add(sw.Elapsed.TotalMilliseconds);
                    }

                    render.Sort();
                    advance.Sort();
                    log.Add($"{w}x{h} 2x DPI 动效{name}：离屏渲染中位 {render[30]:F2}ms（p90 {render[54]:F2}），推一步中位 {advance[30]:F3}ms，火星 {window.Stage.SparkCount}");
                    window.Close();
                }
            }
        });

        foreach (var line in log) output.WriteLine(line);
        File.WriteAllLines(Path.Combine(directory, "timing.txt"), log);
        Assert.Null(error);
    }
}
