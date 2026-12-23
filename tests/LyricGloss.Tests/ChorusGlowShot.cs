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
using Size = System.Windows.Size;

namespace LyricGloss.Tests;

/// <summary>
/// 离屏目检用：把副歌霓虹灯管的几种样子渲成 PNG 写到 <c>%TEMP%\lyricgloss-glow</c>，人眼对着设计稿
/// （Design 画布「歌词条 · 副歌红光跟着鼓点闪」第三版 B 与「灯管静帧」）看。
///
/// 只在设了环境变量 <c>LYRICGLOSS_SHOT=1</c> 时才画 —— 平时跑测试不该往盘上写文件。
/// 192 DPI，渲染 <c>window.Content</c>（不是未 Show 的 Window）；辉光位图也按 2 倍 DPI 生成。
/// 歌词一律是占位句（设计稿上那两句），不是任何真实歌曲。
/// </summary>
public class ChorusGlowShot
{
    private const string Original = "We light the whole sky when the chorus comes";
    private const string Translation = "副歌一来，我们把整片天空点亮";

    private static readonly TrackInfo Song = new("Nowhere Elevator", "Placeholder Artist", "Placeholder Album");

    private static LyricFrame Line(
        string original, string translation, bool chorus, string previous = "", bool inferred = false) => new(
        Song, original, translation, 3,
        inferred ? LyricSourceKind.Archive : LyricSourceKind.Live,
        TimelineConfidence.Anchored, IsPlaying: true, Previous: previous, IsChorus: chorus);

    /// <summary>一套浅色配色：从一张淡色封面按真实流程取出来的。</summary>
    internal static CoverColors LightPalette()
    {
        const int Size = 16;
        var pixels = new byte[Size * Size * 4];
        for (var i = 0; i < Size * Size; i++)
        {
            pixels[(i * 4) + 0] = 0xC8;   // B
            pixels[(i * 4) + 1] = 0xE6;   // G
            pixels[(i * 4) + 2] = 0xF6;   // R  —— 淡杏色
            pixels[(i * 4) + 3] = 0xFF;
        }

        return CoverPalette.Extract(pixels, Size, Size, Size * 4);
    }

    [Fact]
    public void 画几张副歌红光的图()
    {
        if (Environment.GetEnvironmentVariable("LYRICGLOSS_SHOT") != "1") return;

        var directory = Path.Combine(Path.GetTempPath(), "lyricgloss-glow");
        Directory.CreateDirectory(directory);

        var error = RunOnStaThread(() =>
        {
            var light = LightPalette();

            // 01 = 底鼓上涌到顶（L = W = 1）；01b = 平时（没有底鼓，L 0.72 / W 0.5）。
            Shoot(directory, "01-dark-stacked-chorus-kick", 620, 148, CoverColors.Neutral, Line(Original, Translation, chorus: true));
            Shoot(directory, "01b-dark-stacked-chorus-rest", 620, 148, CoverColors.Neutral, Line(Original, Translation, chorus: true),
                pin: (1, ChorusNeon.TubeRest, ChorusNeon.WallRest));
            Shoot(directory, "02-dark-stacked-verse", 620, 148, CoverColors.Neutral, Line(Original, Translation, chorus: false));
            Shoot(directory, "03-light-stacked-chorus-kick", 620, 148, light, Line(Original, Translation, chorus: true));
            Shoot(directory, "03b-light-stacked-chorus-rest", 620, 148, light, Line(Original, Translation, chorus: true),
                pin: (1, ChorusNeon.TubeRest, ChorusNeon.WallRest));
            Shoot(directory, "04-threezone-wide-chorus", 2000, 150, CoverColors.Neutral, Line(Original, Translation, chorus: true));
            Shoot(directory, "05-sidebyside-chorus", 2000, 110, CoverColors.Neutral,
                Line(Original + " and the night will never end", Translation + "，夜晚永远不会结束", chorus: true));
            Shoot(directory, "06-previous-line", 2000, 195, CoverColors.Neutral,
                Line(Original, Translation, chorus: true, previous: "Every road was dark before tonight"));
            Shoot(directory, "07-inferred-chorus", 620, 148, CoverColors.Neutral, Line(Original, Translation, chorus: true, inferred: true));
            // 通电那两闪里的两帧（45ms 亮到 0.7、90ms 暗回 0.1）与余温熄到一半（350ms，0.25）。
            Shoot(directory, "08-ignite-45ms", 620, 148, CoverColors.Neutral, Line(Original, Translation, chorus: true),
                pin: (ChorusNeon.IgniteAt(45, 0), ChorusNeon.TubeRest, ChorusNeon.WallRest));
            Shoot(directory, "08b-ignite-90ms", 620, 148, CoverColors.Neutral, Line(Original, Translation, chorus: true),
                pin: (ChorusNeon.IgniteAt(90, 0), ChorusNeon.TubeRest, ChorusNeon.WallRest));
            Shoot(directory, "09-afterglow-350ms", 620, 148, CoverColors.Neutral, Line(Original, Translation, chorus: true),
                pin: (ChorusNeon.AfterglowAt(350, 1), ChorusNeon.TubeRest, ChorusNeon.WallRest));
            Shoot(directory, "10-light-stacked-verse", 620, 148, light, Line(Original, Translation, chorus: false));
            ShootDissolve(directory, "11-chorus-to-verse-dissolve", 620, 148);
            Shoot(directory, "12-inferred-translation-only", 620, 148, CoverColors.Neutral,
                Line(string.Empty, "甲乙丙丁戊己庚辛", chorus: true, inferred: true));
        });

        Assert.Null(error);
    }

    private static LyricBarWindow Prepare(int width, int height, CoverColors colors)
    {
        var window = new LyricBarWindow { Width = width, Height = height };
        window.GlowLayer.AnimationsOverride = false;
        window.GlowLayer.DpiOverride = 2;
        window.SetColors(colors, animate: false);
        window.SetArtwork(null);
        return window;
    }

    private static void Shoot(
        string directory, string name, int width, int height, CoverColors colors, LyricFrame frame,
        (double On, double L, double W)? pin = null)
    {
        var window = Prepare(width, height, colors);
        var settings = new AppSettings { BarHeight = height };

        window.Render(frame, settings);
        LayOut(window, width, height);
        LayOut(window, width, height);

        if (pin is { } p) window.GlowLayer.PinForTest(p.On, p.L, p.W);

        Save(window, directory, name, width, height);
        window.Close();
    }

    private static void ShootDissolve(string directory, string name, int width, int height)
    {
        if (!SystemParameters.ClientAreaAnimation) return;

        var window = Prepare(width, height, CoverColors.Neutral);
        var settings = new AppSettings { BarHeight = height };

        // 钟停住：换行那一刻（余温刚开始，on 还是 1，灯管在平时亮度）。
        window.GlowLayer.Clock = static () => 10_000;
        window.GlowLayer.AnimationsOverride = false;
        window.Render(Line(Original, Translation, chorus: true), settings);
        LayOut(window, width, height);
        LayOut(window, width, height);

        // 副歌 → 主歌：新的主歌那句带着余光出来，旧的副歌那句被扫描线擦掉。
        // 钟是停住的：进入的那份停在起步亮度（= 副歌此刻的亮度），正是换行那一刻的样子。
        window.GlowLayer.AnimationsOverride = true;
        window.Render(Line("Every road was dark before tonight", "今夜之前每条路都是黑的", chorus: false), settings);
        LayOut(window, width, height);
        LayOut(window, width, height);

        var dissolve = window.Dissolve;
        var at = dissolve.SweepMilliseconds * 0.5;
        dissolve.ElapsedOverride = at;
        dissolve.ApplyReveal(at);
        dissolve.InvalidateVisual();
        LayOut(window, width, height);

        Save(window, directory, name, width, height);
        window.Close();
    }

    /// <summary>
    /// 副歌灯管跟着逐字走（「B 先亮一半，唱到全亮」）：同一句在几个时刻的样子，外加两行、浅色配色。
    /// 写到 <c>%TEMP%mlyrics-word-fill</c>。每个词 300ms，时刻是这一句出现之后多久。
    /// </summary>
    [Fact]
    public void 画几张副歌逐字的图()
    {
        if (Environment.GetEnvironmentVariable("LYRICGLOSS_SHOT") != "1") return;

        var directory = Path.Combine(Path.GetTempPath(), "lyricgloss-word-fill");
        Directory.CreateDirectory(directory);

        static LineWordTiming WordsOf(string text)
        {
            var spans = new List<(int, int, long, long)>();
            var start = 0;
            var k = 0;
            foreach (var word in text.Split(' '))
            {
                spans.Add((start, word.Length, k * 300L, (k + 1) * 300L));
                start += word.Length + 1;
                k++;
            }

            return LineWordTiming.Build(text, spans, 0)!;
        }

        var error = RunOnStaThread(() =>
        {
            void Shoot(string name, string text, int width, int height, double[] moments, CoverColors? palette = null)
            {
                var window = new LyricBarWindow { Width = width, Height = height, MarqueeAnimationsOverride = false };
                window.GlowLayer.AnimationsOverride = true;
                window.GlowLayer.DpiOverride = 2;
                window.SetColors(palette ?? CoverColors.Neutral, animate: false);
                window.SetArtwork(null);
                var clock = 10_000.0;
                window.GlowLayer.Clock = () => clock;

                var frame = Line(text, Translation, chorus: true) with { Words = WordsOf(text) };
                window.Render(frame, new AppSettings());
                LayOut(window, width, height);
                LayOut(window, width, height);
                window.Dissolve.Cancel();

                foreach (var ms in moments)
                {
                    clock = 10_000.0 + ms;
                    window.GlowLayer.Tick();
                    LayOut(window, width, height);
                    Save(window, directory, $"{name}-{ms:0000}ms", width, height);
                }

                window.Close();
            }

            Shoot("01-一行", Original, 900, 148, [400, 1350, 2100, 2800]);
            Shoot("02-两行", Original + " and the long night is finally gone", 470, 196, [1350, 3300]);
            Shoot("03-浅色", Original, 900, 148, [1350], LightPalette());
        });

        Assert.Null(error);
    }

    internal static void LayOut(LyricBarWindow window, double width, double height)
    {
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
    }

    private static void Save(LyricBarWindow window, string directory, string name, int width, int height)
    {
        var root = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap(width * 2, height * 2, 192, 192, PixelFormats.Pbgra32);
        bitmap.Render(root);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, name + ".png"));
        encoder.Save(stream);
    }

    /// <summary>
    /// 走 <see cref="StaThread"/>：它那把全进程的锁让这里与别的窗口测试不会同时读 BAML（见那边的注释）。
    /// 截图一次要画好几张，超时给宽一些；原来这里是不带超时的 <c>Join()</c>，卡住就永远等下去。
    /// </summary>
    private static Exception? RunOnStaThread(Action action) => StaThread.Run(action, timeoutSeconds: 300);
}
