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
using FlowDirection = System.Windows.FlowDirection;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Rect = System.Windows.Rect;
using Size = System.Windows.Size;

namespace LyricGloss.Tests;

/// <summary>
/// 从右到左的歌词（阿拉伯语、希伯来语）在歌词条上：方向、标点、靠哪边、滚动、副歌光、逐字灯管。
///
/// WPF 把从右到左的元素整个镜像，它自己的坐标从右边量起，拍出来的像素却从左边量起（见 <see cref="LeftBased"/>）；
/// 混着用不会报错，只是光亮在离字几百像素远的地方、灯管从句尾往句首亮。所以这里一律在渲出来的像素上量，
/// 期望的位置从「左四分之一 / 右四分之一」这种看得见的地方说，不借被测的换算。
/// 句子都是自己写的占位句，不是任何歌的歌词。
/// </summary>
public class RightToLeftWindowTests
{
    private const string Hebrew = "השארתי את האור במרפסת דולק.";
    private const string HebrewLong =
        "השארתי את האור במרפסת דולק בכל לילה שאמרת שתחזור הביתה, ואז השארתי אותו דולק עוד שנה אחת כי לא האמנתי שהלכת.";
    private const string Arabic = "تركت ضوء الشرفة مشتعلاً، يا صديقي.";
    private const string Translation = "你说会回家的每一个夜晚，我都让门廊的灯亮着";

    private static LyricFrame Line(
        string original, string translation = Translation, bool chorus = false, LineWordTiming? words = null, string title = "Porch Light") => new(
        new TrackInfo(title, "Placeholder Artist", "Placeholder Album"), original, translation, 3,
        LyricSourceKind.Live, TimelineConfidence.Anchored, IsPlaying: true, IsChorus: chorus, Words: words);

    /// <summary>每个词 300ms，词后的空格跟着它。</summary>
    private static LineWordTiming WordsOf(string text)
    {
        var spans = new List<(int, int, long, long)>();
        var start = 0;
        foreach (var word in text.Split(' '))
        {
            spans.Add((start, word.Length, spans.Count * 300L, (spans.Count + 1) * 300L));
            start += word.Length + 1;
        }

        return LineWordTiming.Build(text, spans, 0)!;
    }

    /// <param name="clock">给了就开着光的动画、按这个钟走。</param>
    private static LyricBarWindow Open(double width, double height, double font, LyricFrame frame, Func<double>? clock = null)
    {
        var window = new LyricBarWindow { Width = width, Height = height, MarqueeAnimationsOverride = true };
        window.GlowLayer.AnimationsOverride = clock is not null;
        if (clock is not null) window.GlowLayer.Clock = clock;
        window.SetColors(CoverColors.Neutral, animate: false);
        window.SetArtwork(null);
        Show(window, font, frame);
        return window;
    }

    private static void Show(LyricBarWindow window, double font, LyricFrame frame)
    {
        window.Render(frame, new AppSettings { BarFontSize = font, BarInstrumentalShow = false, BarSpectrum = false });
        window.Dissolve.Cancel();
        LayOut(window);
        LayOut(window);
    }

    private static void LayOut(LyricBarWindow window)
    {
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(window.Width, window.Height));
        root.Arrange(new Rect(0, 0, window.Width, window.Height));
        root.UpdateLayout();
    }

    private static Rect Bounds(LyricBarWindow window, FrameworkElement element) =>
        element.TransformToAncestor(window.Root).TransformBounds(new Rect(element.RenderSize));

    /// <summary>96 DPI 离屏一张，按 Root 坐标取像素。整窗渲时 Root 外面有 6px 边距；单独渲光那一层时没有（它铺满 Root）。</summary>
    private sealed class Shot
    {
        private readonly byte[] _pixels;
        private readonly int _width;
        private readonly int _height;
        private readonly int _inset;

        public Shot(LyricBarWindow window, Visual? only = null)
        {
            _width = (int)window.Width;
            _height = (int)window.Height;
            _inset = only is null ? 6 : 0;
            var bitmap = new RenderTargetBitmap(_width, _height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(only ?? (Visual)window.Content);
            _pixels = new byte[_width * _height * 4];
            bitmap.CopyPixels(_pixels, _width * 4, 0);
        }

        public (int B, int G, int R, int A) At(double x, double y)
        {
            var i = ((((int)y + _inset) * _width) + (int)x + _inset) * 4;
            return (_pixels[i], _pixels[i + 1], _pixels[i + 2], _pixels[i + 3]);
        }

        private IEnumerable<(int B, int G, int R, int A)> In(Rect area)
        {
            for (var y = Math.Max(0, Math.Floor(area.Top)); y < Math.Min(_height - 12, area.Bottom); y++)
            {
                for (var x = Math.Max(0, Math.Floor(area.Left)); x < Math.Min(_width - 12, area.Right); x++) yield return At(x, y);
            }
        }

        /// <summary>最亮的那个像素：笔画正中就是字本身的颜色。</summary>
        public int Brightest(Rect area) => In(area).Select(p => p.R + p.G + p.B).DefaultIfEmpty(0).Max();

        /// <summary>平均红得多出来多少：光。</summary>
        public double Red(Rect area) => In(area).Select(p => (double)Math.Max(0, p.R - Math.Max(p.G, p.B))).DefaultIfEmpty(0).Average();
    }

    /// <summary>原文、译文、曲名、艺人各按自己的内容定方向；换成从左到右的一句就全部还原成原来的样子。</summary>
    [Fact]
    public void 每段字按自己的内容定方向() => Assert.Null(StaThread.Run(() =>
    {
        static (FlowDirection, HorizontalAlignment) Of(TextBlock text) => (text.FlowDirection, text.HorizontalAlignment);
        var rightToLeft = (FlowDirection.RightToLeft, HorizontalAlignment.Left);
        var leftToRight = (FlowDirection.LeftToRight, HorizontalAlignment.Stretch);

        var window = Open(760, 160, 17, Line(Arabic, title: "ضوء الشرفة"));
        Assert.Equal(rightToLeft, Of(window.OriginalText));
        Assert.Equal(leftToRight, Of(window.TranslationText));
        Assert.Equal(rightToLeft, Of(window.TitleText));
        Assert.Equal(leftToRight, Of(window.MetaText));

        Show(window, 17, Line("We light the whole sky", "أضأنا السماء") with { Previous = Hebrew });
        Assert.Equal(leftToRight, Of(window.OriginalText));
        Assert.Equal(rightToLeft, Of(window.TranslationText));
        Assert.Equal(leftToRight, Of(window.TitleText));
        Assert.Equal(rightToLeft, Of(window.PreviousText));
        window.Close();
    }));

    /// <summary>
    /// 句末的句号在最左边，句首在最右边。按从左到右的段落排的话字母次序照样是对的，只有句号跑到右边 ——
    /// 量两头的墨迹：左头是一个只有几像素高的点，右头是一个整字。
    /// </summary>
    [Fact]
    public void 句末标点在左边() => Assert.Null(StaThread.Run(() =>
    {
        var window = Open(760, 160, 17, Line(Hebrew));
        var shot = ElementSnapshot.Capture(window.OriginalText, 1)!;

        int InkHeight(int from, int to)
        {
            int top = int.MaxValue, bottom = -1;
            for (var y = 0; y < shot.PixelHeight; y++)
            {
                for (var x = from; x < to; x++)
                {
                    if (shot.Pixels[(((y * shot.PixelWidth) + x) * 4) + 3] < 96) continue;
                    top = Math.Min(top, y);
                    bottom = Math.Max(bottom, y);
                }
            }

            return bottom < 0 ? 0 : bottom - top + 1;
        }

        Assert.InRange(InkHeight(0, 4), 1, 4);
        Assert.True(InkHeight(shot.PixelWidth - 6, shot.PixelWidth) > 7);
        window.Close();
    }));

    /// <summary>从右到左的一块贴着这一栏的左边、与译文对齐，字有多宽就占多宽；折成两行时两行在块里靠右对齐。</summary>
    [Fact]
    public void 整块靠左_块里靠右() => Assert.Null(StaThread.Run(() =>
    {
        var window = Open(760, 160, 17, Line(Hebrew, title: "ضوء الشرفة"));
        var left = Bounds(window, window.TranslationText).Left;
        Assert.Equal(left, Bounds(window, window.OriginalText).Left, 3);
        Assert.Equal(left, Bounds(window, window.TitleText).Left, 3);
        Assert.True(window.OriginalText.ActualWidth < 300, $"没按字宽收住：{window.OriginalText.ActualWidth}");
        window.Close();

        // 两行：短的那一行（第二行）右边齐，左边空着。
        const string TwoLines = "השארתי את האור במרפסת דולק בכל לילה שאמרת שתחזור הביתה, ואז הלכת.";
        window = Open(560, 200, 14, Line(TwoLines));
        var shot = ElementSnapshot.Capture(window.OriginalText, 1)!;
        var lineHeight = BarLayout.Line(window.OriginalText.FontSize);
        Assert.True(shot.PixelHeight > lineHeight * 1.5, "前提：折了两行");

        (int First, int Last) Ink(double from, double to)
        {
            int first = int.MaxValue, last = -1;
            for (var y = (int)from; y < Math.Min(shot.PixelHeight, (int)to); y++)
            {
                for (var x = 0; x < shot.PixelWidth; x++)
                {
                    if (shot.Pixels[(((y * shot.PixelWidth) + x) * 4) + 3] < 96) continue;
                    first = Math.Min(first, x);
                    last = Math.Max(last, x);
                }
            }

            return (first, last);
        }

        var one = Ink(0, lineHeight);
        var two = Ink(lineHeight, lineHeight * 2);
        Assert.Equal(one.Last, two.Last, 3.0);
        Assert.True(two.First > one.First + 50, $"第二行 {two}，第一行 {one}");
        window.Close();
    }));

    /// <summary>
    /// 滚动：一开始露的是句子的右端（句首），走完露的是左端，中途字往右走。直接拿露出来的像素与整句的快照比。
    /// </summary>
    [Fact]
    public void 滚动从句首右端开始往左边的内容走() => Assert.Null(StaThread.Run(() =>
    {
        var window = Open(748, 134, 20, Line(HebrewLong));
        var lane = window.OriginalLane;
        Assert.True(lane.Scrolls);
        Assert.True(lane.Overflow > 200);

        // 露出来的这一段是整句快照从 x 起的那一截吗（两头渐隐的不比）：返回对不上的墨迹占几成。
        double Mismatch(double x)
        {
            var sentence = ElementSnapshot.Capture(window.OriginalText, 1)!;
            var shot = new Shot(window);
            var area = Bounds(window, lane);
            int ink = 0, wrong = 0;
            for (var y = 0; y < sentence.PixelHeight; y++)
            {
                for (var column = 24; column < (int)area.Width - 24; column++)
                {
                    var alpha = sentence.Pixels[(((y * sentence.PixelWidth) + column + (int)Math.Round(x)) * 4) + 3];
                    var lit = shot.At(area.Left + column, area.Top + y).G;
                    if (alpha > 200) ink++;
                    if ((alpha > 200 && lit < 140) || (alpha == 0 && lit > 140)) wrong++;
                }
            }

            return wrong / (double)Math.Max(1, ink);
        }

        Assert.True(Mismatch(lane.Overflow) < 0.02, "一开始露的不是右端");
        Assert.True(Mismatch(0) > 0.5, "前提：左右两端认得出来");

        window.AdvanceMarqueeForTest(1.0);
        var before = Bounds(window, window.OriginalText).Left;
        window.AdvanceMarqueeForTest(1.0);
        Assert.True(Bounds(window, window.OriginalText).Left > before + 20, "没往右走");

        window.AdvanceMarqueeForTest(60);
        Assert.True(Mismatch(0) < 0.02, "走完露的不是左端");
        window.Close();
    }));

    /// <summary>被遮住的是哪一侧就在哪一侧渐隐：开始时只有左边淡，走完只有右边淡。</summary>
    [Fact]
    public void 渐隐在被遮住的那一侧() => Assert.Null(StaThread.Run(() =>
    {
        var window = Open(748, 134, 20, Line(HebrewLong));
        var lane = window.OriginalLane;

        (double Left, double Right) Fades()
        {
            var mask = Assert.IsType<LinearGradientBrush>(lane.OpacityMask);
            return (mask.GradientStops[1].Offset * lane.ActualWidth, (1 - mask.GradientStops[2].Offset) * lane.ActualWidth);
        }

        var (left, right) = Fades();
        Assert.Equal((20, 0), (Math.Round(left, 3), Math.Round(right, 3)));
        window.AdvanceMarqueeForTest(60);
        (left, right) = Fades();
        Assert.Equal((0, 20), (Math.Round(left, 3), Math.Round(right, 3)));
        window.Close();
    }));

    /// <summary>
    /// 光贴着字：短句的光左右各伸出一样多。镜像的坐标没换过来时整圈光会偏出去一整句那么远。
    /// </summary>
    [Theory]
    [InlineData(760, 160, 17)]
    [InlineData(2000, 134, 20)]
    [InlineData(2000, 100, 17)]
    public void 副歌光贴着字(double width, double height, double font) => Assert.Null(StaThread.Run(() =>
    {
        var window = Open(width, height, font, Line(Hebrew, chorus: true));
        var text = Bounds(window, window.OriginalText);
        foreach (var part in new[] { GlowPart.Near, GlowPart.Far, GlowPart.Wall })
        {
            var glow = window.GlowLayer.ImageBounds(original: true, part)!.Value;
            Assert.Equal(text.Left - glow.Left, glow.Right - text.Right, 3.0);
            Assert.True(glow.Left < text.Left);
        }

        var shot = new Shot(window, window.ChorusGlow);
        Assert.True(shot.Red(new Rect(text.Left + 5, text.Top, text.Width - 10, text.Height)) > 30);
        window.Close();
    }));

    /// <summary>滚的时候光跟着字往右走，只平移不重算；一开始右边（句首）整圈光露着、左边收在行边，走完反过来。</summary>
    [Fact]
    public void 滚动时光跟着走不重算() => Assert.Null(StaThread.Run(() =>
    {
        // 不给译文：译文贴着同一条左边，它自己的光会晕到要量的地方。
        var window = Open(748, 134, 20, Line(HebrewLong, string.Empty, chorus: true));
        var glow = window.GlowLayer;
        var lane = Bounds(window, window.OriginalLane);
        var generations = glow.GenerationCount;
        var start = glow.ImageBounds(original: true, GlowPart.Far)!.Value;
        Assert.Equal(Bounds(window, window.OriginalText).Left - start.Left, start.Right - Bounds(window, window.OriginalText).Right, 3.0);

        // 行边外面 6 DIP 那一条：有光 / 没光。
        double Outside(bool right)
        {
            var x = right ? lane.Right : lane.Left - 6;
            return new Shot(window, window.ChorusGlow).Red(new Rect(x, lane.Top, 6, lane.Height));
        }

        Assert.True(Outside(right: true) > 5, $"句首外面没有光：{Outside(right: true):F1}");
        Assert.True(Outside(right: false) < 1.5, $"被遮住的那一侧漏光：{Outside(right: false):F1}");

        window.AdvanceMarqueeForTest(60);
        LayOut(window);
        glow.OnLayoutUpdated();
        Assert.Equal(start.Left + window.OriginalLane.Overflow, glow.ImageBounds(original: true, GlowPart.Far)!.Value.Left, 1);
        Assert.Equal(generations, glow.GenerationCount);
        Assert.True(Outside(right: false) > 5, $"句尾外面没有光：{Outside(right: false):F1}");
        Assert.True(Outside(right: true) < 1.5, $"被遮住的那一侧漏光：{Outside(right: true):F1}");
        window.Close();
    }));

    /// <summary>
    /// 逐字灯管从右往左亮：唱到一半时右边四分之一与整句一起亮时一样，左边四分之一压着；字上方的光也是。
    /// </summary>
    [Theory]
    [InlineData(Hebrew)]
    [InlineData(Arabic)]
    public void 逐字从右往左亮(string text) => Assert.Null(StaThread.Run(() =>
    {
        var clock = 10_000.0;
        var window = Open(760, 160, 17, Line(text, chorus: true, words: WordsOf(text)), () => clock);
        var whole = WordsOf(text).EndMs;
        clock += whole / 2;
        window.GlowLayer.Tick();
        Assert.True(window.GlowLayer.WordMode);
        var half = new Shot(window);
        var bounds = Bounds(window, window.OriginalText);

        Show(window, 17, Line(text, chorus: true));
        clock += 5000;
        window.GlowLayer.Tick();
        Assert.False(window.GlowLayer.WordMode);
        var full = new Shot(window);

        var rightQuarter = new Rect(bounds.Left + (bounds.Width * 0.75), bounds.Top, bounds.Width * 0.25, bounds.Height);
        var leftQuarter = new Rect(bounds.Left, bounds.Top, bounds.Width * 0.25, bounds.Height);
        Assert.True(Math.Abs(half.Brightest(rightQuarter) - full.Brightest(rightQuarter)) <= 12, "右边（先唱的）没亮满");
        Assert.True(full.Brightest(leftQuarter) - half.Brightest(leftQuarter) > 60, "左边（还没唱的）没压暗");

        var above = new Rect(rightQuarter.Left + 10, bounds.Top - 4, rightQuarter.Width - 10, 6);
        Assert.Equal(full.Red(above), half.Red(above), full.Red(above) * 0.12);
        above = new Rect(leftQuarter.Left, bounds.Top - 4, leftQuarter.Width - 10, 6);
        Assert.True(half.Red(above) < full.Red(above) * 0.7, $"左边上方的光：{half.Red(above):F1}，满的 {full.Red(above):F1}");
        window.Close();
    }));

    /// <summary>折成两行、唱到第二行一半：第一行全亮，第二行右半亮、左半压着。</summary>
    [Fact]
    public void 折行的逐字也从右往左() => Assert.Null(StaThread.Run(() =>
    {
        const string TwoLines = "השארתי את האור במרפסת דולק בכל לילה שאמרת שתחזור הביתה, ואז השארתי אותו דולק עוד שנה אחת כי לא האמנתי.";
        var clock = 10_000.0;
        var window = Open(560, 200, 14, Line(TwoLines, chorus: true, words: WordsOf(TwoLines)), () => clock);
        var rows = window.GlowLayer.WordGeometryForTest!.Rows;
        Assert.Equal(2, rows.Count);

        // 第二行有几个词，唱到它们的一半。
        var secondLine = rows[1].Elements.Min();
        var wordsBefore = TwoLines[..secondLine].Count(c => c == ' ');
        var wordsAll = TwoLines.Split(' ').Length;
        clock += 300.0 * (wordsBefore + ((wordsAll - wordsBefore) / 2.0));
        window.GlowLayer.Tick();
        var half = new Shot(window);
        var bounds = Bounds(window, window.OriginalText);

        Show(window, 14, Line(TwoLines, chorus: true));
        clock += 5000;
        window.GlowLayer.Tick();
        var full = new Shot(window);

        var lineHeight = bounds.Height / 2;
        Rect Part(int line, double from, double to) =>
            new(bounds.Left + (bounds.Width * from), bounds.Top + (line * lineHeight), bounds.Width * (to - from), lineHeight);

        foreach (var lit in new[] { Part(0, 0, 0.2), Part(0, 0.8, 1), Part(1, 0.8, 1) })
        {
            Assert.True(Math.Abs(half.Brightest(lit) - full.Brightest(lit)) <= 14, $"{lit} 唱过了却没亮满");
        }

        var dim = Part(1, 0, 0.2);
        Assert.True(full.Brightest(dim) - half.Brightest(dim) > 60, "第二行左边还没唱到，却亮着");
        window.Close();
    }));

    /// <summary>
    /// 并排档里长句超出歌词区是从右边硬切的，从右到左的句子切掉的正好是开头：改成从句首滚。从左到右的照旧硬切。
    /// </summary>
    [Fact]
    public void 并排档里长句从句首滚() => Assert.Null(StaThread.Run(() =>
    {
        var text = HebrewLong + " " + HebrewLong;
        var window = Open(2000, 100, 17, Line(text));
        Assert.True(BarLayout.For(2000, 100, 17).SideBySide);
        Assert.True(window.OriginalLane.Scrolls);
        var lane = Bounds(window, window.OriginalLane);
        Assert.Equal(lane.Right, Bounds(window, window.OriginalText).Right, 1.0);
        Assert.True(lane.Right <= Bounds(window, window.LyricZone).Right + 1);

        Show(window, 17, Line("I kept the porch light burning every single night you said that you would come back home and then "
            + "I kept it burning for another year, and another one, and one more after that, because I never quite believed you had gone"));
        Assert.False(window.OriginalLane.Scrolls);
        Assert.Equal(double.PositiveInfinity, window.OriginalRow.MaxWidth);
        window.Close();
    }));

    /// <summary>并排档里译文是从右到左的、被切掉一截：看不见的那截（右边）周围没有光。</summary>
    [Fact]
    public void 被裁掉的那截不发光() => Assert.Null(StaThread.Run(() =>
    {
        var window = Open(2000, 100, 17, Line("I kept the porch light burning every single night you said", HebrewLong + " " + HebrewLong, chorus: true));
        var text = Bounds(window, window.TranslationText);
        var zone = window.LyricZone.TransformToAncestor(window.Root).TransformBounds(VisualTreeHelper.GetClip(window.LyricZone)!.Bounds);
        Assert.True(text.Right > zone.Right + 300, "前提：切掉的那截够长");
        Assert.False(window.TranslationLane.Scrolls);

        var shot = new Shot(window, window.ChorusGlow);
        Assert.True(shot.Red(new Rect(zone.Right - 200, text.Top, 190, text.Height)) > 5, "前提：看得见的那截在发光");
        Assert.Equal(0, shot.Red(new Rect(zone.Right + 125, 0, window.Root.ActualWidth - zone.Right - 126, 80)));
        window.Close();
    }));

    /// <summary>换行的扫描线按新旧两句的左右边走：上一句是从右到左的，右边界也要按看得见的那一头算，不能多算出一整句。</summary>
    [Fact]
    public void 换行扫描的右边界不多算一句() => Assert.Null(StaThread.Run(() =>
    {
        var window = Open(2000, 200, 20, Line("Short line", "短") with { Previous = Hebrew });
        Assert.Equal(Visibility.Visible, window.PreviousText.Visibility);
        var expected = Bounds(window, window.PreviousText).Right - Bounds(window, window.LyricZone).Left;
        var right = (double)typeof(LyricBarWindow)
            .GetMethod("LyricContentRight", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(window, null)!;
        Assert.Equal(expected, right, 1.0);
        window.Close();
    }));

    /// <summary>从左到右的句子这一套什么都不碰：滚动仍从左端开始，行宽不封顶。</summary>
    [Fact]
    public void 从左到右的照旧() => Assert.Null(StaThread.Run(() =>
    {
        var window = Open(748, 134, 20, Line("I kept the porch light burning every single night you said that you would come back home"));
        Assert.True(window.OriginalLane.Scrolls);
        Assert.Equal(0, window.OriginalLane.HiddenLeft);
        window.AdvanceMarqueeForTest(2);
        Assert.Equal(window.OriginalLane.Offset, window.OriginalLane.HiddenLeft);
        Assert.Equal(double.PositiveInfinity, window.OriginalRow.MaxWidth);
        window.Close();
    }));
}
