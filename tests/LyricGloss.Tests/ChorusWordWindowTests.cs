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
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;
using Size = System.Windows.Size;

namespace LyricGloss.Tests;

/// <summary>
/// 副歌灯管跟着逐字走（「B 先亮一半，唱到全亮」，选定）在歌词条上的样子：离屏渲染量像素，按假时钟走。
///
/// 像素一律跟「同一帧、不给逐字时刻」（原来整句一起亮）那张比：唱过的字与它逐位相同，没唱到的字比它暗 ——
/// 只看一张图的话，字形不同（粗笔画、细笔画）的亮度差会比明暗之差还大。
///
/// 守的是「错了不报错」的：渐变的坐标系错了，分界整体偏到别的字上；多行时只用一支横向渐变，第二行开头的字跟着第一行亮；
/// 译文晚到一拍就从头计时，已经唱了一半的句子又从第一个字暗下去；暂停了还在往前走；没有逐字时刻的歌被改了样子。
/// 行文本都是占位句，不是任何歌的歌词。
/// </summary>
public class ChorusWordWindowTests
{
    private readonly ITestOutputHelper _output;

    public ChorusWordWindowTests(ITestOutputHelper output) => _output = output;

    private static readonly TrackInfo Song = new("Nowhere Elevator", "Placeholder Artist", "Placeholder Album");

    // 占位句（与 ChorusGlowWindowTests 同一句），不是任何真实歌曲的歌词。
    private const string Chorus = "We light the whole sky when the chorus comes";
    private const string Translation = "副歌一来，我们把整片天空点亮";
    private const int WordMs = 300;

    /// <summary>每个词一个 span、各 300ms（相对这一行的起点）；词与词之间的空格跟着前一个词。</summary>
    private static LineWordTiming WordsOf(string text, int wordMs = WordMs)
    {
        var spans = new List<(int, int, long, long)>();
        var start = 0;
        var k = 0;
        foreach (var word in text.Split(' '))
        {
            spans.Add((start, word.Length, k * (long)wordMs, (k + 1) * (long)wordMs));
            start += word.Length + 1;
            k++;
        }

        return LineWordTiming.Build(text, spans, 0)!;
    }

    private static LyricFrame Line(
        string original, LineWordTiming? words, bool chorus = true, string translation = Translation, int index = 3,
        bool playing = true, RubyLine? ruby = null, double onset = double.NaN) => new(
        Song, original, translation, index, LyricSourceKind.Live, TimelineConfidence.Anchored,
        IsPlaying: playing, IsChorus: chorus, Ruby: ruby, Words: words, WordOnsetMs: onset);

    private static LyricBarWindow NewWindow(int width, int height, bool animations = true, bool marquee = false)
    {
        var window = new LyricBarWindow { Width = width, Height = height, MarqueeAnimationsOverride = marquee };
        window.GlowLayer.AnimationsOverride = animations;
        window.SetColors(CoverColors.Neutral, animate: false);
        window.SetArtwork(null);
        return window;
    }

    private static void Show(LyricBarWindow window, LyricFrame frame, int width, int height)
    {
        window.Render(frame, new AppSettings { BarFontSize = 17 });
        var root = (FrameworkElement)window.Content;
        for (var i = 0; i < 2; i++)
        {
            root.Measure(new Size(width, height));
            root.Arrange(new Rect(0, 0, width, height));
            root.UpdateLayout();
        }
    }

    /// <summary>96 DPI 离屏一张；按 Root 坐标取像素（Root 有 6px 边距）。</summary>
    private sealed class Pixels
    {
        private readonly byte[] _pixels;
        private readonly int _width;
        private readonly int _height;
        private readonly Vector _offset;

        public Pixels(LyricBarWindow window, int width, int height)
        {
            var root = (FrameworkElement)window.Content;
            _offset = VisualTreeHelper.GetOffset(root);
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(root);
            _pixels = new byte[width * height * 4];
            bitmap.CopyPixels(_pixels, width * 4, 0);
            _width = width;
            _height = height;
        }

        private IEnumerable<int> Indices(Rect r)
        {
            var x0 = Math.Max(0, (int)Math.Floor(r.Left + _offset.X));
            var x1 = Math.Min(_width, (int)Math.Ceiling(r.Right + _offset.X));
            var y0 = Math.Max(0, (int)Math.Floor(r.Top + _offset.Y));
            var y1 = Math.Min(_height, (int)Math.Ceiling(r.Bottom + _offset.Y));
            for (var y = y0; y < y1; y++)
            {
                for (var x = x0; x < x1; x++) yield return ((y * _width) + x) * 4;
            }
        }

        /// <summary>这块里最亮的那个像素（R + G + B）。笔画正中那个像素就是字本身的颜色。</summary>
        public int Brightest(Rect r) => Indices(r).Select(i => _pixels[i] + _pixels[i + 1] + _pixels[i + 2]).DefaultIfEmpty(0).Max();

        /// <summary>这块里平均红得多出来多少（R − max(G, B)）：光。</summary>
        public double Red(Rect r) =>
            Indices(r).Select(i => (double)Math.Max(0, _pixels[i + 2] - Math.Max(_pixels[i + 1], _pixels[i]))).DefaultIfEmpty(0).Average();
    }

    /// <summary>第 <paramref name="element"/> 个字在 Root 坐标里的框（从光层量好的位置换过去，往里收 0.5 DIP 不碰邻字）。</summary>
    private static Rect ElementRect(LyricBarWindow window, FrameworkElement source, WordGeometry geometry, int element)
    {
        foreach (var row in geometry.Rows)
        {
            for (var i = 0; i < row.Elements.Length; i++)
            {
                if (row.Elements[i] != element) continue;
                var box = new Rect(row.Boxes[i].X0 + 0.5, row.Top, Math.Max(0.5, row.Boxes[i].X1 - row.Boxes[i].X0 - 1), row.Bottom - row.Top);
                return source.TransformToAncestor((Visual)window.Content).TransformBounds(box);
            }
        }

        throw new InvalidOperationException($"第 {element} 个字没量到");
    }

    /// <summary>一段下标里不是空格的字。</summary>
    private static IEnumerable<int> Letters(string text, int from, int to) =>
        Enumerable.Range(from, to - from + 1).Where(i => text[i] != ' ');

    private static int Sum(Rgb rgb) => rgb.R + rgb.G + rgb.B;

    /// <summary>
    /// 唱到第 5 个词（sky）一半：前四个词与整句一起亮时逐位一样亮，后四个词明显暗 —— 分界落在 sky 上。
    /// 渐变是按 TextBlock 本地坐标给的（Absolute）；坐标系错了（比如按字形的外框、按窗口）分界会整体偏走，
    /// 一侧的字就对不上了。做过变异：字的渐变 x 整体挪 40 DIP、换成 RelativeToBoundingBox，都会红。
    /// </summary>
    [Fact]
    public void 唱到的字与整句亮时一样_没唱到的字压暗()
    {
        var error = StaThread.Run(() =>
        {
            const int W = 760, H = 148;
            var window = NewWindow(W, H);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;

            Show(window, Line(Chorus, WordsOf(Chorus)), W, H);
            window.Dissolve.Cancel();
            clock += 1350;   // 通电（290ms）早走完了；第 5 个词唱到一半
            window.GlowLayer.Tick();
            Assert.True(window.GlowLayer.WordMode);
            var geometry = window.GlowLayer.WordGeometryForTest!;
            Assert.Single(geometry.Rows);
            Assert.IsType<LinearGradientBrush>(window.OriginalText.Foreground);
            var words = new Pixels(window, W, H);
            var widthWithWords = window.OriginalText.ActualWidth;

            Show(window, Line(Chorus, null), W, H);
            Assert.False(window.GlowLayer.WordMode);
            Assert.Same(window.GlowLayer.OriginalBrush, window.OriginalText.Foreground);
            Assert.Equal(widthWithWords, window.OriginalText.ActualWidth);   // 换画刷不动排版
            var whole = new Pixels(window, W, H);

            var expected = Sum(ChorusNeon.TubeRgb(0.72)) - Sum(ChorusNeon.WordFill(new Rgb(255, 255, 255), 0.72, 1, 0));
            foreach (var e in Letters(Chorus, 0, 17))   // We light the whole
            {
                var rect = ElementRect(window, window.OriginalText, geometry, e);
                var diff = whole.Brightest(rect) - words.Brightest(rect);
                Assert.True(Math.Abs(diff) <= 12, $"唱过的第 {e} 个字与整句亮时差了 {diff}");
            }

            foreach (var e in Letters(Chorus, 23, Chorus.Length - 1))   // when the chorus comes
            {
                var rect = ElementRect(window, window.OriginalText, geometry, e);
                var diff = whole.Brightest(rect) - words.Brightest(rect);
                _output.WriteLine($"字 {e}：{diff}（预期约 {expected}）");
                Assert.True(diff >= expected * 0.5, $"还没唱到的第 {e} 个字只暗了 {diff}（满的是 {expected}）");
            }

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 光也跟着字走：唱过的那几个词上方的红光与整句亮时一样浓，没唱到的那几个词上方淡得多（灯管光 0.35·0.3/L、墙上 0.4）。
    /// 量字上方那条（字的墨迹不在里面，只有光）。
    /// </summary>
    [Fact]
    public void 唱过的字周围的光与整句亮时一样_没唱到的淡()
    {
        var error = StaThread.Run(() =>
        {
            const int W = 760, H = 148;
            var window = NewWindow(W, H);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;

            Show(window, Line(Chorus, WordsOf(Chorus)), W, H);
            window.Dissolve.Cancel();
            clock += 1350;
            window.GlowLayer.Tick();
            var geometry = window.GlowLayer.WordGeometryForTest!;
            var words = new Pixels(window, W, H);

            Show(window, Line(Chorus, null), W, H);
            var whole = new Pixels(window, W, H);

            Rect Band(int from, int to)
            {
                var a = ElementRect(window, window.OriginalText, geometry, from);
                var b = ElementRect(window, window.OriginalText, geometry, to);
                return new Rect(a.Left, a.Top - 8, b.Right - a.Left, 6);
            }

            var sung = Band(3, 17);      // light the whole（离分界 sky 至少一个词）
            var unsung = Band(28, 43);   // the chorus comes
            var (sungWords, sungWhole) = (words.Red(sung), whole.Red(sung));
            var (unsungWords, unsungWhole) = (words.Red(unsung), whole.Red(unsung));
            _output.WriteLine($"唱过 {sungWords:F2} / {sungWhole:F2}，没唱到 {unsungWords:F2} / {unsungWhole:F2}");

            Assert.True(sungWhole > 4, $"这张图上字上方本来就没光（{sungWhole:F2}），量不了");
            Assert.True(sungWords >= sungWhole * 0.85, $"唱过的字周围的光只剩 {sungWords:F2} / {sungWhole:F2}");
            Assert.True(unsungWords <= unsungWhole * 0.7, $"没唱到的字周围的光还有 {unsungWords:F2} / {unsungWhole:F2}");

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 逐字往前走时每一帧都要（分层窗口的定时器靠它决定停不停）；整句唱完就不再要，字的画刷换回整句那支 ——
    /// 唱完与不分字时逐位相同，之后的底鼓涌亮就不用每帧重建渐变。
    /// </summary>
    [Fact]
    public void 唱的时候要帧_唱完换回整句那支()
    {
        var error = StaThread.Run(() =>
        {
            const int W = 760, H = 148;
            var window = NewWindow(W, H);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;
            var timing = WordsOf(Chorus);

            Show(window, Line(Chorus, timing), W, H);
            clock += 400;
            window.GlowLayer.Tick();
            Assert.True(window.GlowLayer.WordMode);
            Assert.True(window.GlowLayer.NeedsFrames);
            Assert.Equal(1, window.GlowLayer.WordFill[0]);                 // W
            Assert.Equal(1, window.GlowLayer.WordFill[3]);                 // l：light 的 5 个字平分 300ms（各 60ms），300–360
            Assert.Equal(2.0 / 3, window.GlowLayer.WordFill[4], 6);        // i：360–420，唱到三分之二
            Assert.Equal(0, window.GlowLayer.WordFill[5]);                 // g：420 才开始
            Assert.Equal(0, window.GlowLayer.WordFill[9]);                 // the
            Assert.IsType<LinearGradientBrush>(window.GlowLayer.OriginalMask(GlowPart.Near));

            clock += timing.EndMs;
            window.GlowLayer.Tick();
            Assert.False(window.GlowLayer.WordMode);
            Assert.False(window.GlowLayer.NeedsFrames);
            Assert.Same(window.GlowLayer.OriginalBrush, window.OriginalText.Foreground);
            Assert.Null(window.GlowLayer.OriginalMask(GlowPart.Near));
            Assert.Null(window.GlowLayer.OriginalMask(GlowPart.Wall));
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 实时链路估得出 Apple Music 换句的那一刻时，这一句的逐字从那一刻算起（2026-12-06，用户「逐字这个红色的有点慢」：
    /// 像素认出新的一句平均晚约 290ms，原来从出现在歌词条上的那一刻算，就一直慢这么一截）。
    /// 只在换了一句（从头计时）时用：同一句后面的帧带着别的时刻也不改 —— 那会让字来回跳。
    /// </summary>
    [Fact]
    public void 估出了换句的时刻就从那一刻算起_同一句里不再改()
    {
        var error = StaThread.Run(() =>
        {
            const int W = 760, H = 148;
            var window = NewWindow(W, H);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;
            var timing = WordsOf(Chorus);

            Show(window, Line(Chorus, timing, onset: 9_700), W, H);
            Assert.Equal(300, window.GlowLayer.WordElapsedMs, 6);

            clock += 100;
            Show(window, Line(Chorus, timing, onset: 9_000), W, H);
            Assert.Equal(400, window.GlowLayer.WordElapsedMs, 6);

            // 下一句：照它自己的时刻；不知道（NaN）就照原来从出现的这一刻算。
            Show(window, Line(Chorus, timing, index: 4, onset: clock - 120), W, H);
            Assert.Equal(120, window.GlowLayer.WordElapsedMs, 6);
            Show(window, Line(Chorus, timing, index: 5), W, H);
            Assert.Equal(0, window.GlowLayer.WordElapsedMs, 6);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 往回补有上限（时基出错也不会整句一直提前满）；时刻在「将来」（不该发生）当 0；暂停着换的句不补 —— 停着的钟没在走。
    /// </summary>
    [Fact]
    public void 往回补有上限_将来的时刻当零_暂停时不补()
    {
        var error = StaThread.Run(() =>
        {
            const int W = 760, H = 148;
            var window = NewWindow(W, H);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;
            var timing = WordsOf(Chorus);

            Show(window, Line(Chorus, timing, onset: clock - 60_000), W, H);
            Assert.Equal(ChorusGlowLayer.MaxOnsetAgeMs, window.GlowLayer.WordElapsedMs, 6);

            Show(window, Line(Chorus, timing, index: 4, onset: clock + 500), W, H);
            Assert.Equal(0, window.GlowLayer.WordElapsedMs, 6);

            Show(window, Line(Chorus, timing, index: 5, playing: false, onset: clock - 300), W, H);
            Assert.Equal(0, window.GlowLayer.WordElapsedMs, 6);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>暂停时停在原处（Apple Music 的逐字填色也停）、不要帧；继续放从停下的地方接着走。</summary>
    [Fact]
    public void 暂停时停在原处_继续放接着走()
    {
        var error = StaThread.Run(() =>
        {
            const int W = 760, H = 148;
            var window = NewWindow(W, H);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;
            var timing = WordsOf(Chorus);

            Show(window, Line(Chorus, timing), W, H);
            clock += 500;
            Show(window, Line(Chorus, timing, playing: false), W, H);
            Assert.Equal(500, window.GlowLayer.WordElapsedMs, 6);

            clock += 5000;
            window.GlowLayer.Tick();
            Assert.Equal(500, window.GlowLayer.WordElapsedMs, 6);
            Assert.True(window.GlowLayer.WordMode);
            Assert.False(window.GlowLayer.NeedsFrames);

            Show(window, Line(Chorus, timing), W, H);
            clock += 100;
            Assert.Equal(600, window.GlowLayer.WordElapsedMs, 6);
            Assert.True(window.GlowLayer.NeedsFrames);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 歌词条藏着的时候暂停：开着「暂停时自动隐藏」时，暂停那一帧恰恰是藏起来的那一帧，不会画（BarFrameGate），
    /// 原来停表只靠出帧带来的 IsPlaying，窗口永远看不到暂停 —— 继续放时整段暂停都算成「已经唱了」，那一句一露出来就全亮
    /// （代码审查查出来的）。现在藏起来就停表，露出来的第一帧（同一句）在放就接着走。做过变异：SetVisible 里不停表，会红。
    /// </summary>
    [Fact]
    public void 藏着的时候钟停住_露出来接着走()
    {
        var error = StaThread.Run(() =>
        {
            const int W = 760, H = 148;
            var window = NewWindow(W, H);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;
            var timing = WordsOf(Chorus);

            Show(window, Line(Chorus, timing), W, H);
            clock += 500;
            window.SetVisible(false, new AppSettings());
            clock += 10_000;
            Assert.Equal(500, window.GlowLayer.WordElapsedMs, 6);
            Assert.False(window.GlowLayer.NeedsFrames);

            // 藏着的时候每拍都会再来一次：幂等。
            window.SetVisible(false, new AppSettings());
            Assert.Equal(500, window.GlowLayer.WordElapsedMs, 6);

            Show(window, Line(Chorus, timing), W, H);
            clock += 100;
            Assert.Equal(600, window.GlowLayer.WordElapsedMs, 6);
            Assert.True(window.GlowLayer.WordMode);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// Apple Music 里跳过一次（点正在唱的那一句、在这一句里往回拖几秒）：跳完还在同一句时帧被判重、不会再画，
    /// 控制器调 RestartWords 把钟拨回这一句开头 —— 原来钟接着按跳之前的进度走，跑在 Apple Music 前面（代码审查查出来的）。
    /// 整句唱完、已经退回整句那支画刷之后再跳，要回到按字画、要帧；停着时跳，清零、仍停着，继续放从开头走。
    /// 做过变异：不清基数、不当场 Apply，各自都会红。
    /// </summary>
    [Fact]
    public void 跳转之后这一句从头计时()
    {
        var error = StaThread.Run(() =>
        {
            const int W = 760, H = 148;
            var window = NewWindow(W, H);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;
            var timing = WordsOf(Chorus);

            Show(window, Line(Chorus, timing), W, H);
            clock += 1500;
            window.GlowLayer.Tick();
            Assert.Equal(1500, window.GlowLayer.WordElapsedMs, 6);
            Assert.Equal(1, window.GlowLayer.WordFill[0]);

            window.RestartWords();
            Assert.Equal(0, window.GlowLayer.WordElapsedMs, 6);
            Assert.Equal(0, window.GlowLayer.WordFill[0]);
            clock += 200;
            Assert.Equal(200, window.GlowLayer.WordElapsedMs, 6);

            clock += 5000;   // 9 个词 × 300ms：唱完
            window.GlowLayer.Tick();
            Assert.False(window.GlowLayer.WordMode);
            window.RestartWords();
            Assert.True(window.GlowLayer.WordMode);
            Assert.True(window.GlowLayer.NeedsFrames);

            clock += 400;
            Show(window, Line(Chorus, timing, playing: false), W, H);   // 停在 400：攒进基数里了
            Assert.Equal(400, window.GlowLayer.WordElapsedMs, 6);
            clock += 300;
            window.RestartWords();
            clock += 1000;
            Assert.Equal(0, window.GlowLayer.WordElapsedMs, 6);
            Show(window, Line(Chorus, timing), W, H);
            clock += 100;
            Assert.Equal(100, window.GlowLayer.WordElapsedMs, 6);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 从 Apple Music 外面暂停（系统媒体浮窗、媒体键、耳机按键）：它当场停，SMTC 却要晚约 10 秒才报，这段时间帧上一直说「在放」。
    /// 原来钟照走、一句副歌整句提前亮满，SMTC 最后报暂停时多走的那段也扣不回来（代码审查查出来的）。现在按进程捕获看见
    /// Apple Music 出声的进程全是 0 过了门槛，钟往回扣到开始静的那一刻、停住；又出声了（帧上一直说在放）接着走；
    /// SMTC 晚到的暂停报上来之后照常停、不再要帧。做过变异：不往回扣（停在过门槛那一刻）、停着时不要帧、又出声了不接着走、
    /// Tick 里不看，各自都会红。
    /// </summary>
    [Fact]
    public void 外面暂停时没出声就停表往回扣_又出声接着走()
    {
        var error = StaThread.Run(() =>
        {
            const int W = 760, H = 148;
            var window = NewWindow(W, H);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;
            long silent = -1;
            window.AttachSilence(() => silent);
            var timing = WordsOf(Chorus);

            Show(window, Line(Chorus, timing), W, H);
            clock += 1000;
            window.GlowLayer.Tick();
            Assert.Equal(1000, window.GlowLayer.WordElapsedMs, 6);

            // 11000 那一刻停了出声。还没过门槛：照走。
            clock += 150;
            silent = 150;
            window.GlowLayer.Tick();
            Assert.Equal(1150, window.GlowLayer.WordElapsedMs, 6);

            // 过了门槛：往回扣到开始静的那一刻。
            clock += 100;
            silent = 250;
            window.GlowLayer.Tick();
            Assert.Equal(1000, window.GlowLayer.WordElapsedMs, 6);
            Assert.True(window.GlowLayer.NeedsFrames, "停着等它又出声，也要帧（帧上一直说在放，不会有一帧来叫醒它）");

            // SMTC 还报着在放：帧照样来，钟不动。
            clock += 8000;
            silent += 8000;
            Show(window, Line(Chorus, timing), W, H);
            window.GlowLayer.Tick();
            Assert.Equal(1000, window.GlowLayer.WordElapsedMs, 6);
            Assert.True(window.GlowLayer.WordMode);
            Assert.Equal(0, window.GlowLayer.WordFill[^1]);

            // 外面又接着放（SMTC 一直说在放）：又出声了，接着走。
            silent = -1;
            window.GlowLayer.Tick();
            clock += 100;
            Assert.Equal(1100, window.GlowLayer.WordElapsedMs, 6);

            // 再停一次，这回 SMTC 晚 10 秒报了暂停：停在开始静的那一刻，不再要帧。
            clock += 400;
            silent = 400;
            window.GlowLayer.Tick();
            Assert.Equal(1100, window.GlowLayer.WordElapsedMs, 6);
            clock += 10_000;
            silent += 10_000;
            Show(window, Line(Chorus, timing, playing: false), W, H);
            Assert.Equal(1100, window.GlowLayer.WordElapsedMs, 6);
            Assert.False(window.GlowLayer.NeedsFrames);

            // 在 Apple Music 里继续放（SMTC 当场报）：接着走。
            silent = -1;
            Show(window, Line(Chorus, timing), W, H);
            clock += 100;
            Assert.Equal(1200, window.GlowLayer.WordElapsedMs, 6);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 静着的时候换到下一句（推算那一路照样按 SMTC 外推换行）：从头计时、但不走；藏起来之后又出声也不走 —— 要等露出来的第一帧。
    /// 不知道 Apple Music 出没出声（没接静音探针、读的是系统混音）时与原来一样。做过变异：藏起来时不清「因为静音停着」，会红。
    /// </summary>
    [Fact]
    public void 静着换句不走_藏着又出声也不走()
    {
        var error = StaThread.Run(() =>
        {
            const int W = 760, H = 148;
            var window = NewWindow(W, H);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;
            long silent = 5000;
            window.AttachSilence(() => silent);

            Show(window, Line(Chorus, WordsOf(Chorus), index: 3), W, H);
            clock += 700;
            window.GlowLayer.Tick();
            Assert.Equal(0, window.GlowLayer.WordElapsedMs, 6);

            silent = -1;
            window.GlowLayer.Tick();
            clock += 500;
            Assert.Equal(500, window.GlowLayer.WordElapsedMs, 6);

            silent = 300;
            window.GlowLayer.Tick();
            Assert.Equal(200, window.GlowLayer.WordElapsedMs, 6);
            window.SetVisible(false, new AppSettings());
            silent = -1;
            window.GlowLayer.Tick();
            clock += 1000;
            Assert.Equal(200, window.GlowLayer.WordElapsedMs, 6);

            Show(window, Line(Chorus, WordsOf(Chorus), index: 3), W, H);
            clock += 100;
            Assert.Equal(300, window.GlowLayer.WordElapsedMs, 6);

            // 摘掉探针：不知道 → 不停。
            window.AttachSilence(null);
            clock += 400;
            window.GlowLayer.Tick();
            Assert.Equal(700, window.GlowLayer.WordElapsedMs, 6);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 点歌词面板那条路：低级鼠标钩子比 Apple Music 先收到这次抬起，清零那一刻它还没跳过去 —— 原来这一句剩下的时间里
    /// 一直比它早一个「点击 → 定位」的延迟（代码审查查出来的）。现在从这一句开头、再多等一会儿才开始填（基数记成负的），
    /// 等的时候每个字都是 0、照样要帧。控制器传的那个数（ClickLeadInMs）没量过，这里只守「多等的这段真的不填」。
    /// </summary>
    [Fact]
    public void 点歌词面板之后多等一会儿才开始填()
    {
        var error = StaThread.Run(() =>
        {
            const int W = 760, H = 148;
            var window = NewWindow(W, H);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;
            var timing = WordsOf(Chorus);

            Show(window, Line(Chorus, timing), W, H);
            clock += 1500;
            window.GlowLayer.Tick();
            Assert.Equal(1, window.GlowLayer.WordFill[0]);

            window.RestartWords(300);
            Assert.Equal(-300, window.GlowLayer.WordElapsedMs, 6);
            Assert.All(window.GlowLayer.WordFill, f => Assert.Equal(0, f));
            Assert.True(window.GlowLayer.NeedsFrames);

            clock += 300;
            window.GlowLayer.Tick();
            Assert.All(window.GlowLayer.WordFill, f => Assert.Equal(0, f));
            clock += WordMs / 4.0;   // "We" 两个字平分 300ms：W 占 0–150，此刻正好一半
            window.GlowLayer.Tick();
            Assert.Equal(0.5, window.GlowLayer.WordFill[0], 6);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 相邻两句一模一样（原文、译文、逐字的相对时刻都一样，只是行号变了）：从头计时，字的位置照样对，当场就按字画。
    /// 原来从头计时把字的位置清掉、逐字时刻又相同就提前返回、没人要排版 —— 默认设置下频谱 / 动效每拍都排版、只差一拍，
    /// 两样都关着时这一句整句提前亮满（代码审查查出来的）。这里 Render 之后不排版，直接看。做过变异：从头计时时清掉字的位置，会红。
    /// </summary>
    [Fact]
    public void 相邻两句一模一样_后一句当场按字画()
    {
        var error = StaThread.Run(() =>
        {
            const int W = 760, H = 148;
            var window = NewWindow(W, H);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;

            Show(window, Line(Chorus, WordsOf(Chorus), index: 3), W, H);
            clock += 5000;   // 9 个词 × 300ms：唱完，退回整句那支
            window.GlowLayer.Tick();
            Assert.False(window.GlowLayer.WordMode);

            window.Render(Line(Chorus, WordsOf(Chorus), index: 4), new AppSettings { BarFontSize = 17 });
            Assert.Equal(0, window.GlowLayer.WordElapsedMs, 6);
            Assert.True(window.GlowLayer.WordMode, "后一句没按字画（整句提前亮满）");
            Assert.All(window.GlowLayer.WordFill, f => Assert.Equal(0, f));
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 拖着缩放（光藏着）时折成两行的那句换了折行：字的颜色照样跟着走，光的遮罩不重建（贴图还是拖之前的，算了也白算；
    /// 宽窗口上墙上那张能进大对象堆）；放开之后按新的折行重建。做过变异：缩放中照样重建，会红。
    /// </summary>
    [Fact]
    public void 缩放中不重建光的遮罩_放开之后按新折行重建()
    {
        var error = StaThread.Run(() =>
        {
            const int W = 470, H = 196, Narrow = 420;
            const string Long = "We light the whole sky when the chorus comes and the long night is finally gone";
            var window = NewWindow(W, H);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;
            var timing = WordsOf(Long);

            Show(window, Line(Long, timing), W, H);
            window.Dissolve.Cancel();
            clock += 1000;
            window.GlowLayer.Tick();
            var before = window.GlowLayer.WordGeometryForTest!;
            Assert.True(before.Rows.Count > 1);
            var mask = window.GlowLayer.OriginalMask(GlowPart.Wall);
            Assert.NotNull(window.GlowLayer.MaskAlphaAt(GlowPart.Wall, before.Rows[1].Boxes[0].X1, (before.Rows[1].Top + before.Rows[1].Bottom) / 2));

            window.GlowLayer.Suspend();
            Show(window, Line(Long, timing), Narrow, H);
            clock += 30;
            window.GlowLayer.Tick();
            var during = window.GlowLayer.WordGeometryForTest!;
            Assert.NotSame(before, during);
            Assert.True(during.Rows.Count > 1);
            Assert.True(window.GlowLayer.WordMode);
            Assert.Same(mask, window.GlowLayer.OriginalMask(GlowPart.Wall));

            window.GlowLayer.Resume();
            Show(window, Line(Long, timing), Narrow, H);
            window.GlowLayer.Tick();
            Assert.NotSame(mask, window.GlowLayer.OriginalMask(GlowPart.Wall));
            var row = window.GlowLayer.WordGeometryForTest!.Rows[1];
            Assert.NotNull(window.GlowLayer.MaskAlphaAt(GlowPart.Wall, row.Boxes[0].X1, (row.Top + row.Bottom) / 2));
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 这一句的起点 = 它出现在歌词条上的那一刻。译文晚到一拍（光要重拍，算一次换行）**不从头计时** ——
    /// 从头的话已经唱了一半的句子又从第一个字暗下去；同一句原文、行号变了（副歌重复的那几遍）才从头。
    /// 做过变异：从头计时的条件里加上译文会红。
    /// </summary>
    [Fact]
    public void 译文晚到不从头计时_换了一句才从头()
    {
        var error = StaThread.Run(() =>
        {
            const int W = 760, H = 148;
            var window = NewWindow(W, H);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;
            var timing = WordsOf(Chorus);

            Show(window, Line(Chorus, timing, translation: ""), W, H);
            clock += 800;
            Show(window, Line(Chorus, timing), W, H);
            Assert.Equal(800, window.GlowLayer.WordElapsedMs, 6);

            clock += 100;
            Show(window, Line(Chorus, timing, index: 4), W, H);
            Assert.Equal(0, window.GlowLayer.WordElapsedMs, 6);

            clock += 100;
            const string Next = "Placeholder words for another line";
            Show(window, Line(Next, WordsOf(Next), index: 5), W, H);
            Assert.Equal(0, window.GlowLayer.WordElapsedMs, 6);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>逐字时刻晚到（后台刚读完缓存）：从这一句出现那一刻算，不从时刻到的那一刻算 —— 那样就比 Apple Music 晚一截。</summary>
    [Fact]
    public void 逐字时刻晚到时从这一句出现那一刻算()
    {
        var error = StaThread.Run(() =>
        {
            const int W = 760, H = 148;
            var window = NewWindow(W, H);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;

            Show(window, Line(Chorus, null), W, H);
            clock += 600;
            Show(window, Line(Chorus, WordsOf(Chorus)), W, H);
            Assert.Equal(600, window.GlowLayer.WordElapsedMs, 6);
            Assert.True(window.GlowLayer.WordMode);
            Assert.Equal(1, window.GlowLayer.WordFill[7]);    // light 的最后一个字
            Assert.Equal(0, window.GlowLayer.WordFill[9]);    // the
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 不按字画的几种情形，样子与原来逐位相同：没有逐字时刻（大多数歌）、不是副歌（主歌不因为有时刻而变暗；
    /// 同一句上从副歌翻成不是也一样）、系统关了动画（直接落到终点 = 整句全亮）、时刻与显示的字对不上（长度不同：下标会错位，宁可不分）。
    /// 做过变异：判「要不要按字画」时不看是不是副歌，「同一句翻成主歌」那段会红（只看换句的话测不出来：换句时字的位置本来就作废了）。
    /// </summary>
    [Fact]
    public void 不该按字画时与原来一样()
    {
        var error = StaThread.Run(() =>
        {
            const int W = 760, H = 148;

            void Check(LyricBarWindow window, string why)
            {
                Assert.False(window.GlowLayer.WordMode, why);
                Assert.Same(window.GlowLayer.OriginalBrush, window.OriginalText.Foreground);
                foreach (var part in new[] { GlowPart.Near, GlowPart.Far, GlowPart.Wall })
                {
                    Assert.Null(window.GlowLayer.OriginalMask(part));
                }
            }

            var window = NewWindow(W, H);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;
            Show(window, Line(Chorus, null), W, H);
            clock += 500;
            window.GlowLayer.Tick();
            Check(window, "没有逐字时刻");

            Show(window, Line(Chorus, WordsOf(Chorus), chorus: false, index: 4), W, H);
            clock += 800;   // 余温 700ms 走完
            window.GlowLayer.Tick();
            Check(window, "主歌");
            Assert.Equal(Colors.White, window.GlowLayer.OriginalFill);
            window.Close();

            var still = NewWindow(W, H, animations: false);
            Show(still, Line(Chorus, WordsOf(Chorus)), W, H);
            Check(still, "关了动画");
            Assert.False(still.GlowLayer.NeedsFrames);
            still.Close();

            // 同一句上从副歌翻成不是（设置开关、检测结果晚到）：不从头计时、字的位置也还在，照样要退回整句画法，也不再为它要帧。
            var flipped = NewWindow(W, H);
            flipped.GlowLayer.Clock = () => clock;
            Show(flipped, Line(Chorus, WordsOf(Chorus)), W, H);
            clock += 300;
            flipped.GlowLayer.Tick();
            Assert.True(flipped.GlowLayer.WordMode);
            Show(flipped, Line(Chorus, WordsOf(Chorus), chorus: false), W, H);
            clock += 800;
            flipped.GlowLayer.Tick();
            Check(flipped, "同一句翻成主歌");
            Assert.False(flipped.GlowLayer.NeedsFrames);   // 还没唱完（1100 < 2700），但不是副歌了
            flipped.Close();

            var mismatch = NewWindow(W, H);
            mismatch.GlowLayer.Clock = () => clock;
            Show(mismatch, Line(Chorus, WordsOf(Chorus + " extra")), W, H);
            clock += 500;
            mismatch.GlowLayer.Tick();
            Check(mismatch, "长度对不上");
            mismatch.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 折成两行的长句：第一行唱完、第二行刚开始时，第二行开头的字是暗的 —— 只用一支横向渐变的话，
    /// 第二行开头（x 小）会跟着第一行开头一起亮。做过变异：多行时也只用第一行那支渐变，会红。
    /// </summary>
    [Fact]
    public void 折成两行时按行分色()
    {
        var error = StaThread.Run(() =>
        {
            const int W = 470, H = 196;
            const string Long = "We light the whole sky when the chorus comes and the long night is finally gone";
            var window = NewWindow(W, H);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;
            var timing = WordsOf(Long);

            Show(window, Line(Long, timing), W, H);
            window.Dissolve.Cancel();
            var geometry = window.GlowLayer.WordGeometryForTest!;
            Assert.False(window.OriginalLane.Scrolls);
            Assert.Equal(2, geometry.Rows.Count);

            var firstRow = geometry.Rows[0].Elements;
            var lastOfFirst = firstRow.Max();
            clock += timing.ElementTime(lastOfFirst).End + 1;
            window.GlowLayer.Tick();
            Assert.IsType<DrawingBrush>(window.OriginalText.Foreground);
            var words = new Pixels(window, W, H);

            Show(window, Line(Long, null), W, H);
            var whole = new Pixels(window, W, H);

            var secondRow = geometry.Rows[1].Elements.Where(e => Long[e] != ' ').ToArray();
            foreach (var e in firstRow.Where(e => Long[e] != ' '))
            {
                var rect = ElementRect(window, window.OriginalText, geometry, e);
                Assert.True(Math.Abs(whole.Brightest(rect) - words.Brightest(rect)) <= 12, $"第一行第 {e} 个字没亮满");
            }

            // 第二行最左边那几个字：x 与第一行开头差不多，却还没唱到。
            foreach (var e in secondRow.Take(4))
            {
                var rect = ElementRect(window, window.OriginalText, geometry, e);
                var diff = whole.Brightest(rect) - words.Brightest(rect);
                Assert.True(diff >= 40, $"第二行开头第 {e} 个字只暗了 {diff}");
            }

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 折成两行、第一行唱完而第二行还没唱：光的遮罩在两行之间平滑过渡，不是一刀切。原来与字的颜色一样按行切条，
    /// 第一行往下晕的光过了分界线就乘上第二行的遮罩，横贯整行一道水平台阶（代码审查查出来的）。
    /// 两样都量：渲染出来的光（字弄成透明，第二行几个字正上方一排一排看红多少，分界线附近没有台阶），
    /// 以及遮罩本身（两行中线上各是那一行的值、中间单调、每 0.5 DIP 的变化不超过均匀过渡的 1.5 倍）。
    /// 做过变异：换回按行切条，会红。位图改成最近邻拉伸在离屏渲染上量不出来（软件光栅化看样子不理遮罩画刷上的这个设置），
    /// 真机走硬件合成，那一行（`BitmapScalingMode.Linear`）别删。
    /// </summary>
    [Fact]
    public void 折成两行时光在两行之间平滑过渡()
    {
        var error = StaThread.Run(() =>
        {
            const int W = 470, H = 196;
            const string Long = "We light the whole sky when the chorus comes and the long night is finally gone";
            var window = NewWindow(W, H);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;
            var timing = WordsOf(Long);

            Show(window, Line(Long, timing), W, H);
            window.Dissolve.Cancel();
            var geometry = window.GlowLayer.WordGeometryForTest!;
            Assert.Equal(2, geometry.Rows.Count);
            clock += timing.ElementTime(geometry.Rows[0].Elements.Max()).End + 1;
            window.GlowLayer.Tick();
            Assert.True(window.GlowLayer.WordMode);

            var r0 = geometry.Rows[0];
            var r1 = geometry.Rows[1];
            var c0 = (r0.Top + r0.Bottom) / 2;
            var c1 = (r1.Top + r1.Bottom) / 2;

            // 渲染出来的光：把字本身弄成透明（光的贴图早就拍好了，不受影响；换 Foreground 要等下一轮排版重画才生效，
            // Opacity 是合成时乘的），在第二行第 2–5 个字的正上方一排一排看平均红多少 —— 上面是第一行唱完的字，
            // 下面是第二行没唱到的字，原来那道台阶就横在这中间。只看分界线（两行字框的交界）上下 2.5 DIP：
            // 再往上是第一行笔画底下的光往下落，本来就一排差到 8。量过（96 DPI）：现在分界附近最多一排差 3.3，
            // 按行切条时分界那一排从 34.3 掉到 9.9（差 24.5）。
            window.OriginalText.Opacity = 0;
            var pixels = new Pixels(window, W, H);
            var toRoot = window.OriginalText.TransformToAncestor((Visual)window.Content);
            var from = toRoot.Transform(new Point(r1.Boxes[1].X0, c0));
            var to = toRoot.Transform(new Point(r1.Boxes[4].X1, c1));
            var boundary = toRoot.Transform(new Point(0, (r0.Bottom + r1.Top) / 2)).Y;
            var reds = new List<(double Y, double Red)>();
            for (var y = Math.Ceiling(from.Y); y <= Math.Floor(to.Y); y++) reds.Add((y + 0.5, pixels.Red(new Rect(from.X, y, to.X - from.X, 1))));
            var near = reds.Zip(reds.Skip(1), (a, b) => (Y: (a.Y + b.Y) / 2, Jump: Math.Abs(b.Red - a.Red)))
                .Where(j => Math.Abs(j.Y - boundary) <= 2.5).Select(j => j.Jump).ToList();
            _output.WriteLine($"两行之间 x={from.X:F1}–{to.X:F1} y={from.Y:F1}–{to.Y:F1} 分界 y={boundary:F1}");
            _output.WriteLine($"红：{string.Join(" ", reds.Select(r => r.Red.ToString("F1")))}");
            _output.WriteLine($"分界附近每排的变化：{string.Join(" ", near.Select(j => j.ToString("F1")))}");
            Assert.True(reds.Max(r => r.Red) > 15, "这一截应该有光（量不到光的话台阶也量不出来）");
            Assert.True(near.Count >= 4, $"分界附近只取到 {near.Count} 排");
            Assert.True(near.Max() <= 6, $"分界线上有台阶：附近最大一排变化 {near.Max():F1}");

            // 遮罩本身：第二行第 3 个字（还没唱到）的正中，正上方是第一行唱完的字。
            var x = (r1.Boxes[2].X0 + r1.Boxes[2].X1) / 2;
            foreach (var part in new[] { GlowPart.Near, GlowPart.Far, GlowPart.Wall })
            {
                var top = window.GlowLayer.MaskAlphaAt(part, x, c0)!.Value;
                var bottom = window.GlowLayer.MaskAlphaAt(part, x, c1)!.Value;
                var unsung = part == GlowPart.Wall ? 0.4 : ChorusNeon.WordTubeMask(0.72, 0);
                Assert.InRange(top, 0.98, 1.0001);
                Assert.InRange(Math.Abs(bottom - unsung), 0, 0.02);

                var limit = ((top - bottom) / (c1 - c0) * 0.5 * 1.5) + 0.005;
                var previous = top;
                for (var y = c0 + 0.5; y <= c1 + 1e-9; y += 0.5)
                {
                    var v = window.GlowLayer.MaskAlphaAt(part, x, y)!.Value;
                    Assert.True(v <= previous + 1e-3, $"{part} y={y:F1}：{previous:F3} → {v:F3} 往回涨了");
                    Assert.True(previous - v <= limit, $"{part} y={y:F1}：{previous:F3} → {v:F3}，一步掉了 {previous - v:F3}（上限 {limit:F3}）");
                    previous = v;
                }
            }

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 放不下、在滚的那一行：光的遮罩 = 行边的渐隐 × 逐字的明暗。露出来的、唱过的字周围是满的，露出来的、没唱到的字周围压暗，
    /// 被遮住那截字周围一点光都没有 —— 两样只挂一样的话，要么光照到了行外，要么没唱到的字照样亮。
    /// </summary>
    [Fact]
    public void 字在滚时遮罩是行边渐隐乘逐字明暗()
    {
        var error = StaThread.Run(() =>
        {
            const int W = 420, H = 104;
            const string Long = "We light the whole sky when the chorus comes and the long night is finally gone for good";
            var window = NewWindow(W, H, marquee: true);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;

            Show(window, Line(Long, WordsOf(Long)), W, H);
            window.Dissolve.Cancel();
            Assert.True(window.OriginalLane.Scrolls);
            clock += 400;   // We 唱完、light 唱到三分之一
            window.GlowLayer.Tick();
            Assert.True(window.GlowLayer.WordMode);

            var geometry = window.GlowLayer.WordGeometryForTest!;
            var row = geometry.Rows.Single();
            double Center(int e) => (row.Boxes[Array.IndexOf(row.Elements, e)].X0 + row.Boxes[Array.IndexOf(row.Elements, e)].X1) / 2;
            var lane = window.OriginalLane.ActualWidth;

            var sung = Center(0);              // W
            var unsung = Center(10);           // the 的 h（露着）
            var hidden = Center(Long.Length - 2);
            Assert.True(unsung < lane - 30 && hidden > lane + 30, $"行宽 {lane:F1}：{unsung:F1} / {hidden:F1}");

            Assert.Equal(1, window.GlowLayer.MaskAlphaAt(GlowPart.Near, sung)!.Value, 1);
            Assert.Equal(ChorusNeon.WordTubeMask(0.72, 0), window.GlowLayer.MaskAlphaAt(GlowPart.Near, unsung)!.Value, 1);
            Assert.Equal(0.4, window.GlowLayer.MaskAlphaAt(GlowPart.Wall, Center(20))!.Value, 1);
            Assert.Equal(0, window.GlowLayer.MaskAlphaAt(GlowPart.Near, hidden)!.Value, 2);
            Assert.Equal(0, window.GlowLayer.MaskAlphaAt(GlowPart.Wall, hidden)!.Value, 2);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 按字画时每一帧的开销（字的那支 + 三张遮罩逐个改色标），一句满宽的长句、堆叠档与两行两种。
    /// 数字记在 docs/DEVELOPMENT.md「副歌灯管跟着逐字走」一节；上限给得很宽，只挡数量级的退化（比如又改回每帧建一支新画刷）。
    /// </summary>
    [Fact]
    public void 按字画每帧的耗时()
    {
        var error = StaThread.Run(() =>
        {
            const string Long = "We light the whole sky when the chorus comes and the long night is finally gone";
            foreach (var (name, w, h) in new[] { ("一行", 900, 148), ("两行", 470, 196) })
            {
                var window = NewWindow(w, h);
                var clock = 10_000.0;
                window.GlowLayer.Clock = () => clock;
                Show(window, Line(Long, WordsOf(Long)), w, h);   // 16 个词 × 300ms：量的 120 帧（3.6 秒）一直在逐字往前走
                window.Dissolve.Cancel();
                clock += 300;
                window.GlowLayer.Tick();
                Assert.True(window.GlowLayer.WordMode);

                var watch = System.Diagnostics.Stopwatch.StartNew();
                var frames = 0;
                for (; frames < 120; frames++)
                {
                    clock += 30;
                    window.GlowLayer.Tick();
                }

                Assert.True(window.GlowLayer.WordMode);   // 量的全程都在按字画（唱完退回整句那支就不算数了）

                var perFrame = watch.Elapsed.TotalMilliseconds / frames;
                _output.WriteLine($"{name} {w}x{h}：每帧 {perFrame:F3}ms（{frames} 帧，{window.GlowLayer.WordGeometryForTest!.Rows.Count} 行）");
                Assert.True(perFrame < 20, $"{name} 每帧 {perFrame:F2}ms");
                window.Close();
            }
        });

        Assert.Null(error);
    }

    /// <summary>罗马音那种画法（逐词对齐，<see cref="RubyLineView"/>）：底下的原文同样按字分色，头上的音跟着它那个词。</summary>
    [Fact]
    public void 罗马音那种画法也按字分色()
    {
        var error = StaThread.Run(() =>
        {
            const int W = 644, H = 134;
            var ruby = new RubyLine(
            [
                new RubyChunk("夜明け", "yoake"), new RubyChunk("前の", "mae no"),
                new RubyChunk("街を", "machi wo"), new RubyChunk("歩いて", "aruite"),
            ]);
            var text = ruby.Text;
            var spans = new List<(int, int, long, long)>();
            var start = 0;
            for (var k = 0; k < ruby.Chunks.Count; k++)
            {
                spans.Add((start, ruby.Chunks[k].Base.Length, k * 300L, (k + 1) * 300L));
                start += ruby.Chunks[k].Base.Length;
            }

            var timing = LineWordTiming.Build(text, spans, 0)!;
            var window = NewWindow(W, H);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;

            Show(window, Line(text, timing, ruby: ruby), W, H);
            window.Dissolve.Cancel();
            clock += 650;   // 夜明け、前の唱完；街を刚开始
            window.GlowLayer.Tick();
            Assert.True(window.GlowLayer.WordMode);
            Assert.IsType<LinearGradientBrush>(window.OriginalRuby.Foreground);
            Assert.Same(window.GlowLayer.OriginalBrush, window.OriginalText.Foreground);   // 藏着的那种画法照旧
            var geometry = window.GlowLayer.WordGeometryForTest!;
            var words = new Pixels(window, W, H);

            Show(window, Line(text, null, ruby: ruby), W, H);
            Assert.Same(window.GlowLayer.OriginalBrush, window.OriginalRuby.Foreground);
            var whole = new Pixels(window, W, H);

            foreach (var e in Enumerable.Range(0, 5))   // 夜明け前の
            {
                var rect = ElementRect(window, window.OriginalRuby, geometry, e);
                Assert.True(Math.Abs(whole.Brightest(rect) - words.Brightest(rect)) <= 12, $"唱过的第 {e} 个字没亮满");
            }

            foreach (var e in Enumerable.Range(7, 3))   // 歩いて
            {
                var rect = ElementRect(window, window.OriginalRuby, geometry, e);
                var diff = whole.Brightest(rect) - words.Brightest(rect);
                Assert.True(diff >= 40, $"还没唱到的第 {e} 个字只暗了 {diff}");
            }

            window.Close();
        });

        Assert.Null(error);
    }
}
