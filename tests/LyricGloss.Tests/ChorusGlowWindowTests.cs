using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LyricGloss.Bar;
using LyricGloss.Core.Audio;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Rendering;
using LyricGloss.Settings;
using Xunit;
using Xunit.Abstractions;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;
using Size = System.Windows.Size;

namespace LyricGloss.Tests;

/// <summary>
/// 歌词条上的副歌霓虹灯管（<see cref="ChorusGlowLayer"/>）：离屏渲染量像素，外加按假时钟逐帧量节奏。
///
/// 量的是「红得多出来的那一截」：每个像素 <c>R − max(G, B)</c>。主歌的字是白 / 灰（三个通道相等），
/// 默认底色偏蓝，所以这个量只在光上不为 0 —— 用它把光从字与底色里单独拎出来。副歌时字本身就是灯管色
/// （粉白，R 比 G、B 高 30 来个色阶），也算进这个量；量「这里有没有光」的地方要么本来就该亮，要么离字够远。
///
/// 这一批钉的都是「错了不报错」的：光亮在上一句上、亮在 ≈ 上、换行时旧光整块硬切或者擦完又冒回来、
/// 三区档里光留在上一句的位置上、系统关了动画还在闪、底鼓来了外出那句跟着亮、标题被一起染红。
/// 像素测试是在「B 灯丝」那一版上做的变异检查（把实现故意改坏，确认它会红）；换成灯管之后重做过的见各条注释。
/// </summary>
public class ChorusGlowWindowTests
{
    private readonly ITestOutputHelper _output;

    public ChorusGlowWindowTests(ITestOutputHelper output) => _output = output;

    private static readonly TrackInfo Song = new("Nowhere Elevator", "Placeholder Artist", "Placeholder Album");

    // 占位句（设计稿上那两句的写法），不是任何真实歌曲的歌词。
    private const string LongOriginal = "We light the whole sky when the chorus comes";
    private const string LongTranslation = "副歌一来，我们把整片天空点亮";

    private static LyricFrame Line(
        string original, string translation, bool chorus, string previous = "", bool inferred = false) => new(
        Song, original, translation, 3,
        inferred ? LyricSourceKind.Archive : LyricSourceKind.Live,
        TimelineConfidence.Anchored, IsPlaying: true, Previous: previous, IsChorus: chorus);

    private static LyricBarWindow NewWindow(int width, int height, bool animations = false)
    {
        var window = new LyricBarWindow { Width = width, Height = height };
        window.GlowLayer.AnimationsOverride = animations;
        window.SetColors(CoverColors.Neutral, animate: false);
        window.SetArtwork(null);
        return window;
    }

    /// <summary>两轮排版：第一轮之后才生成辉光位图，第二轮把贴图的尺寸排上。</summary>
    private static void LayOut(LyricBarWindow window, double width, double height)
    {
        var root = (FrameworkElement)window.Content;
        for (var i = 0; i < 2; i++)
        {
            root.Measure(new Size(width, height));
            root.Arrange(new Rect(0, 0, width, height));
            root.UpdateLayout();
        }
    }

    private static void Show(LyricBarWindow window, LyricFrame frame, int width, int height)
    {
        window.Render(frame, new AppSettings());
        LayOut(window, width, height);
    }

    /// <summary>96 DPI 离屏一张。像素 (x, y) 对应 Root 坐标 (x − 偏移, y − 偏移)，偏移就是 Root 的 6px 边距。</summary>
    private sealed class Shot
    {
        private readonly byte[] _pixels;
        private readonly int _width;
        private readonly int _height;
        private readonly Vector _offset;

        public Shot(LyricBarWindow window, int width, int height)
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

        /// <summary>Root 坐标里一块矩形的平均红光超出量。</summary>
        public double Red(Rect rootRect)
        {
            var x0 = (int)Math.Floor(rootRect.Left + _offset.X);
            var x1 = (int)Math.Ceiling(rootRect.Right + _offset.X);
            var y0 = (int)Math.Floor(rootRect.Top + _offset.Y);
            var y1 = (int)Math.Ceiling(rootRect.Bottom + _offset.Y);

            double sum = 0;
            var count = 0;
            for (var y = Math.Max(0, y0); y < Math.Min(_height, y1); y++)
            {
                for (var x = Math.Max(0, x0); x < Math.Min(_width, x1); x++)
                {
                    var i = ((y * _width) + x) * 4;
                    sum += Math.Max(0, _pixels[i + 2] - Math.Max(_pixels[i + 1], _pixels[i]));
                    count++;
                }
            }

            return count == 0 ? 0 : sum / count;
        }

        /// <summary>
        /// 同一块矩形上 (R − G) 比另一张多了多少（平均）。量淡光用：R − max(G,B) 在偏蓝的底色上有一段死区，
        /// 很淡的光（alpha 百分之几）会被底色那几个色阶的蓝吃掉；两张图相减没有这个问题。
        /// </summary>
        public double RedGainOver(Shot before, Rect rootRect)
        {
            var x0 = (int)Math.Floor(rootRect.Left + _offset.X);
            var x1 = (int)Math.Ceiling(rootRect.Right + _offset.X);
            var y0 = (int)Math.Floor(rootRect.Top + _offset.Y);
            var y1 = (int)Math.Ceiling(rootRect.Bottom + _offset.Y);

            double sum = 0;
            var count = 0;
            for (var y = Math.Max(0, y0); y < Math.Min(_height, y1); y++)
            {
                for (var x = Math.Max(0, x0); x < Math.Min(_width, x1); x++)
                {
                    var i = ((y * _width) + x) * 4;
                    sum += (_pixels[i + 2] - _pixels[i + 1]) - (before._pixels[i + 2] - before._pixels[i + 1]);
                    count++;
                }
            }

            return count == 0 ? 0 : sum / count;
        }
    }

    private static Rect Bounds(FrameworkElement element, LyricBarWindow window)
    {
        var root = (FrameworkElement)window.Content;
        return element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));
    }

    /// <summary>
    /// 这段文字真正有墨迹的横向范围（Root 坐标），从**根元素的离屏图**里差分量出来：
    /// 同一帧渲两张，第二张把这段字的 Opacity 临时设成 0，两张相减、有差的像素算墨迹。
    ///
    /// 不经过 <see cref="ElementSnapshot"/>、也不借 TransformToAncestor 那套取原点的办法 ——
    /// 光层自己就是用这两样拍字、摆图的。原来这里也借了它们，于是快照的裁剪或偏移哪天错了，
    /// 光和这里量到的「墨迹」会一起偏同样多，对齐测试照样落在 ±1 以内，真机上光却整块偏到字的一侧。
    /// Opacity 不触发排版，光层的 GlowKey 也不变，所以两张图里除了这段字逐像素相同（底色抖动的种子是固定的）。
    /// 消散的揭示遮罩挂在歌词区上：量之前调用方要先把正在播的消散取消掉，否则新字还藏着。
    /// </summary>
    private static (double Left, double Right) Ink(System.Windows.Controls.TextBlock text, LyricBarWindow window)
    {
        var root = (FrameworkElement)window.Content;
        var offset = VisualTreeHelper.GetOffset(root);
        var width = (int)Math.Ceiling(root.ActualWidth + (2 * offset.X));
        var height = (int)Math.Ceiling(root.ActualHeight + (2 * offset.Y));

        byte[] Render()
        {
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(root);
            var pixels = new byte[width * height * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);
            return pixels;
        }

        var with = Render();
        var local = text.ReadLocalValue(UIElement.OpacityProperty);
        text.Opacity = 0;
        var without = Render();
        if (local == DependencyProperty.UnsetValue) text.ClearValue(UIElement.OpacityProperty);
        else text.SetValue(UIElement.OpacityProperty, local);

        // 只在这段字的排版框（往外多 2px，给字形的出头留余量）里找，别的地方就算有差也不归它。
        var box = Inflate(Bounds(text, window), 2, 2);
        var x0 = Math.Max(0, (int)Math.Floor(box.Left + offset.X));
        var x1 = Math.Min(width, (int)Math.Ceiling(box.Right + offset.X));
        var y0 = Math.Max(0, (int)Math.Floor(box.Top + offset.Y));
        var y1 = Math.Min(height, (int)Math.Ceiling(box.Bottom + offset.Y));

        int left = int.MaxValue, right = -1;
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var i = ((y * width) + x) * 4;
                var diff = Math.Max(
                    Math.Abs(with[i] - without[i]),
                    Math.Max(Math.Abs(with[i + 1] - without[i + 1]), Math.Abs(with[i + 2] - without[i + 2])));
                if (diff < 1) continue;
                left = Math.Min(left, x);
                right = Math.Max(right, x);
            }
        }

        Assert.True(right >= 0, "两张图没有差别 —— 这段字不在图上（被遮罩藏着？），量不到墨迹");
        return (left - offset.X, right + 1 - offset.X);
    }

    private static Rect Inflate(Rect rect, double x, double y)
    {
        rect.Inflate(x, y);
        return rect;
    }

    // ==================== 亮不亮、亮在哪 ====================

    /// <summary>
    /// 副歌行原文与译文周围有红光；同一句不是副歌时一点红都没有。**两次都量** ——
    /// 只量副歌那次的话，哪天底色本身偏红了这条会永远绿。
    /// </summary>
    [Fact]
    public void 副歌行原文与译文周围有红光非副歌没有()
    {
        var error = RunOnStaThread(() =>
        {
            const int W = 620, H = 148;
            var window = NewWindow(W, H);

            Show(window, Line(LongOriginal, LongTranslation, chorus: true), W, H);
            Assert.True(window.GlowLayer.HasContent);
            var original = Inflate(Bounds(window.OriginalText, window), 6, 4);
            var translation = Inflate(Bounds(window.TranslationText, window), 6, 3);
            var lit = new Shot(window, W, H);
            var litOriginal = lit.Red(original);
            var litTranslation = lit.Red(translation);

            Show(window, Line(LongOriginal, LongTranslation, chorus: false), W, H);
            var dark = new Shot(window, W, H);
            var darkOriginal = dark.Red(original);
            var darkTranslation = dark.Red(translation);

            _output.WriteLine($"原文 {litOriginal:F2} → {darkOriginal:F2}，译文 {litTranslation:F2} → {darkTranslation:F2}");
            Assert.True(litOriginal > 8, $"副歌行原文周围红光只有 {litOriginal:F2}");
            Assert.True(litTranslation > 4, $"副歌行译文周围红光只有 {litTranslation:F2}");
            Assert.True(darkOriginal < 0.2, $"非副歌行原文周围还有红光 {darkOriginal:F2}");
            Assert.True(darkTranslation < 0.2, $"非副歌行译文周围还有红光 {darkTranslation:F2}");

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 上一句永远不发光。三区档（高 195 时宽 ≥ 1690 左右才分）又高（≥ 190）时出现上一句；让上一句很长、当前句很短，
    /// 量上一句那一行里、当前句的光够不着的那一段 —— 一点红都不许有。
    /// 对照：同一张图里当前句自己周围是亮的（证明这张图里确实有光）。
    /// </summary>
    [Fact]
    public void 上一句永远不发光()
    {
        var error = RunOnStaThread(() =>
        {
            const int W = 2000, H = 195;  // 三区档（高 195 时约 1690 起分）才有上一句
            var window = NewWindow(W, H);

            Show(window, Line("ab cd", "甲乙", chorus: true, previous: LongOriginal + " and all the roads were dark"), W, H);
            Assert.Equal(Visibility.Visible, window.PreviousText.Visibility);

            var shot = new Shot(window, W, H);
            var previous = Bounds(window.PreviousText, window);
            var (_, prevInkRight) = Ink(window.PreviousText, window);

            // 当前句的光最远能到哪：两段字的墨迹右边 + 最宽那层（墙上的漫光，σ 40）的 3σ。独立算，不借光层自己报的矩形 ——
            // 光层要是真给上一句也生成了光，它报的矩形会把那段一起圈进去，测试就量了个寂寞。
            var reach = Math.Max(Ink(window.OriginalText, window).Right, Ink(window.TranslationText, window).Right)
                        + TextGlowMath.Reach(ChorusNeon.OriginalWall);

            Assert.True(prevInkRight - reach > 150, "上一句不够长，量不到当前句的光之外");
            var beyond = shot.Red(new Rect(reach + 4, previous.Top, prevInkRight - reach - 4, previous.Height));
            var current = shot.Red(Inflate(Bounds(window.OriginalText, window), 4, 2) with { Width = 60 });

            _output.WriteLine($"上一句光外那段 {beyond:F3}，当前句 {current:F2}");
            Assert.True(beyond < 0.05, $"上一句那一行在当前句的光之外还有红光 {beyond:F3}");
            Assert.True(current > 5, $"当前句自己都不亮（{current:F2}）—— 这张图里没有光，测试不成立");
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 「≈」不发光。它自己是朱红（红得本来就多），所以量的是**副歌减非副歌**的 (R − G) 增量；
    /// 对照是译文另一侧、到墨迹同样距离的一块：≈ 那块得到的只能是译文的余晖，不能比对照多出一截。
    /// 原文留空，免得原文的外圈光晕罩下来。
    /// </summary>
    [Fact]
    public void 推算标记不发光()
    {
        var error = RunOnStaThread(() =>
        {
            const int W = 620, H = 148;
            var window = NewWindow(W, H);
            const string Text = "甲乙丙丁戊己庚辛";

            Show(window, Line(string.Empty, Text, chorus: false, inferred: true), W, H);
            Assert.Equal(Visibility.Visible, window.InferredMark.Visibility);
            var mark = Bounds(window.InferredMark, window);
            var (inkLeft, inkRight) = Ink(window.TranslationText, window);
            var gap = inkLeft - mark.Right;
            var mirror = new Rect(inkRight + gap, mark.Top, mark.Width, mark.Height);
            var before = new Shot(window, W, H);

            Show(window, Line(string.Empty, Text, chorus: true, inferred: true), W, H);
            var after = new Shot(window, W, H);

            var markGain = after.RedGainOver(before, mark);
            var mirrorGain = after.RedGainOver(before, mirror);
            _output.WriteLine($"≈ 那块增量 {markGain:F2}，对照 {mirrorGain:F2}（间距 {gap:F1}）");

            Assert.True(mirrorGain > 1, $"对照那块没有余晖（{mirrorGain:F2}）—— 译文没亮，测试不成立");
            Assert.True(markGain < mirrorGain * 1.25, $"≈ 那块的红光增量 {markGain:F2} 比对照 {mirrorGain:F2} 多出一截 —— ≈ 自己在发光");
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 三区档每句居中，位置随句长变：换成一句短的之后，光必须跟着字挪过去，
    /// 贴着笔画那两层的左右边（扣掉外扩的 3σ）与字的墨迹左右边对齐到 1.5 DIP 以内。
    /// </summary>
    [Fact]
    public void 三区档换句之后光跟着字居中()
    {
        var error = RunOnStaThread(() =>
        {
            const int W = 2000, H = 150;  // 三区档（高 150 时 1607 起分，BarLayout.SplitsAt）
            var window = NewWindow(W, H);

            Show(window, Line(LongOriginal, LongTranslation, chorus: true), W, H);
            var first = window.GlowLayer.ImageBounds(original: true, GlowPart.Near)!.Value;

            Show(window, Line("Short line", "短句", chorus: true), W, H);

            // 换行的消散正在播，新字被揭示遮罩藏着：取消它（只撤旧光、摘遮罩，当前这份光原地不动）再量墨迹。
            window.Dissolve.Cancel();
            LayOut(window, W, H);

            var core = window.GlowLayer.ImageBounds(original: true, GlowPart.Near)!.Value;
            var (inkLeft, inkRight) = Ink(window.OriginalText, window);
            var reach = TextGlowMath.Reach(ChorusNeon.OriginalTubeNear);

            _output.WriteLine($"长句光 {first.Left:F1}–{first.Right:F1}，短句光 {core.Left:F1}–{core.Right:F1}，短句墨迹 {inkLeft:F1}–{inkRight:F1}");
            Assert.True(Math.Abs(core.Left - first.Left) > 20, "两句的位置一样 —— 三区档没有居中，测试不成立");

            // 1.5 而不是 1：墨迹是从合成后的图里差分量的，抗锯齿最外圈 alpha 只有一两级的像素
            // 在深色底上可能差不出一个色阶，光层按快照 alpha ≥ 1 算，两边能差一个像素。
            Assert.InRange(core.Left + reach - inkLeft, -1.5, 1.5);
            Assert.InRange(core.Right - reach - inkRight, -1.5, 1.5);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 光不许改变任何排版尺寸：同一句副歌与非副歌，歌词区与原文、译文的位置尺寸逐位相同。
    /// 行距全部来自 layout.RowGap（docs/DEVELOPMENT.md），光层要是撑大了 Root，整个歌词条都会挪。
    /// </summary>
    [Fact]
    public void 光不改变排版()
    {
        var error = RunOnStaThread(() =>
        {
            // 三区档、三区档 + 并排各一种。原来是 1400 宽：分三区的门槛改成「中列追上堆叠档在 1100 处给的宽度」之后
            // （BarLayout.SplitsAt，高 150 时 1607），1400 宽两种都退成了停住的堆叠档，这条测试悄悄只剩堆叠档（代码审查查出来的）。
            foreach (var (w, h) in new[] { (620, 148), (2000, 150), (2000, 110) })
            {
                var expect = BarLayout.For(w, h, 17);
                if (w >= 2000)
                {
                    Assert.True(expect.ThreeZone, $"{w}x{h} 不是三区档，这条测试不成立");
                    Assert.Equal(h < BarLayout.ShortHeight, expect.SideBySide);
                }

                var window = NewWindow(w, h);
                Show(window, Line(LongOriginal, LongTranslation, chorus: false), w, h);
                var zone = Bounds(window.LyricZone, window);
                var original = Bounds(window.OriginalText, window);
                var translation = Bounds(window.TranslationText, window);
                var desired = window.Root.DesiredSize;

                Show(window, Line(LongOriginal, LongTranslation, chorus: true), w, h);
                Assert.True(window.GlowLayer.HasContent);
                Assert.Equal(zone, Bounds(window.LyricZone, window));
                Assert.Equal(original, Bounds(window.OriginalText, window));
                Assert.Equal(translation, Bounds(window.TranslationText, window));
                Assert.Equal(desired, window.Root.DesiredSize);
                window.Close();
            }
        });

        Assert.Null(error);
    }

    // ==================== 换行：同一条扫描线 ====================

    /// <summary>
    /// 副歌 → 副歌（换成一句很短的）：旧光由扫描线擦掉 —— 扫描线左边的旧光没了、右边的还在。
    /// **跟自己的进度 0 比**，不拿左右两边互相比（照「消散时扫描线左边的旧字已经擦掉右边还在」那条的写法）。
    /// 新的一句很短，它自己的光够不着量的那两段。
    /// </summary>
    [Fact]
    public void 换行时扫描线左边的旧光擦掉右边还在()
    {
        var error = RunOnStaThread(() =>
        {
            if (!SystemParameters.ClientAreaAnimation) return;

            const int W = 620, H = 148;
            var window = NewWindow(W, H);
            Show(window, Line(LongOriginal, LongTranslation, chorus: true), W, H);
            var band = Inflate(Bounds(window.OriginalText, window), 0, 6);

            Show(window, Line("ab", string.Empty, chorus: true), W, H);
            var dissolve = window.Dissolve;
            Assert.True(dissolve.IsRunning);

            var newGlowRight = window.GlowLayer.ImageBounds(original: true, GlowPart.Wall)!.Value.Right;
            var later = dissolve.SweepMilliseconds * 0.6;
            var root = (FrameworkElement)window.Content;
            var front = dissolve.TransformToAncestor(root).Transform(new Point(dissolve.FrontAt(later), 0)).X;

            const double Gap = 24, Span = 50;
            var left = new Rect(front - Gap - Span, band.Top, Span, band.Height);
            var right = new Rect(front + Gap, band.Top, Span, band.Height);
            Assert.True(left.Left > newGlowRight, "新句的光伸进了左边那一段，量不准");

            (double Left, double Right) Measure(double ms)
            {
                dissolve.ElapsedOverride = ms;
                dissolve.ApplyReveal(ms);
                dissolve.InvalidateVisual();
                LayOut(window, W, H);
                var shot = new Shot(window, W, H);
                return (shot.Red(left), shot.Red(right));
            }

            var before = Measure(0);
            var during = Measure(later);
            _output.WriteLine($"左 {before.Left:F2} → {during.Left:F2}，右 {before.Right:F2} → {during.Right:F2}");

            Assert.True(before.Left > 3 && before.Right > 3, "进度 0 时两段都没有旧光 —— 取样位置不对");
            Assert.True(during.Left < before.Left * 0.25, $"扫描线左边的旧光没擦掉：{before.Left:F2} → {during.Left:F2}");
            Assert.True(during.Right > before.Right * 0.9, $"扫描线右边的旧光被提前擦了：{before.Right:F2} → {during.Right:F2}");
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 主歌 → 副歌：新光由同一条扫描线揭示 —— 进度 0 时一点都没露，0.6 时扫描线左边亮了、右边还藏着。
    /// </summary>
    [Fact]
    public void 换行时新光随扫描线露出()
    {
        var error = RunOnStaThread(() =>
        {
            if (!SystemParameters.ClientAreaAnimation) return;

            const int W = 620, H = 148;
            var window = NewWindow(W, H);
            Show(window, Line("Every road was dark before tonight", "今夜之前每条路都是黑的", chorus: false), W, H);

            Show(window, Line(LongOriginal, LongTranslation, chorus: true), W, H);
            var dissolve = window.Dissolve;
            Assert.True(dissolve.IsRunning);
            Assert.True(window.GlowLayer.HasContent);

            var band = Inflate(Bounds(window.OriginalText, window), 0, 6);
            var later = dissolve.SweepMilliseconds * 0.6;
            var root = (FrameworkElement)window.Content;
            var front = dissolve.TransformToAncestor(root).Transform(new Point(dissolve.FrontAt(later), 0)).X;

            const double Gap = 24, Span = 50;
            var left = new Rect(front - Gap - Span, band.Top, Span, band.Height);
            var right = new Rect(front + Gap, band.Top, Span, band.Height);

            (double Left, double Right) Measure(double ms)
            {
                dissolve.ElapsedOverride = ms;
                dissolve.ApplyReveal(ms);
                dissolve.InvalidateVisual();
                LayOut(window, W, H);
                var shot = new Shot(window, W, H);
                return (shot.Red(left), shot.Red(right));
            }

            var before = Measure(0);
            var during = Measure(later);
            _output.WriteLine($"左 {before.Left:F2} → {during.Left:F2}，右 {before.Right:F2} → {during.Right:F2}");

            Assert.True(before.Left < 0.2 && before.Right < 0.2, "进度 0 时新光已经露出来了");
            Assert.True(during.Left > 3, $"扫描线左边的新光没露出来：{during.Left:F2}");
            Assert.True(during.Right < 0.2, $"扫描线右边的新光提前露了：{during.Right:F2}");
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 消散被取消（换行途中又换行、缩放、关窗）之后，旧光**不许整块冒回来**。
    /// 只摘遮罩不藏的话正是这个样子 —— 这是整套交接里最容易写错的一处。
    /// </summary>
    [Fact]
    public void 取消消散之后旧光不会重新冒出来()
    {
        var error = RunOnStaThread(() =>
        {
            if (!SystemParameters.ClientAreaAnimation) return;

            const int W = 620, H = 148;
            var window = NewWindow(W, H);
            Show(window, Line(LongOriginal, LongTranslation, chorus: true), W, H);
            var band = Inflate(Bounds(window.OriginalText, window), 0, 6);

            Show(window, Line("ab", string.Empty, chorus: true), W, H);
            Assert.True(window.Dissolve.IsRunning);
            var newGlowRight = window.GlowLayer.ImageBounds(original: true, GlowPart.Wall)!.Value.Right;
            var tail = new Rect(newGlowRight + 10, band.Top, band.Right - newGlowRight - 20, band.Height);

            var running = new Shot(window, W, H).Red(tail);

            window.Dissolve.Cancel();
            LayOut(window, W, H);
            var cancelled = new Shot(window, W, H).Red(tail);

            _output.WriteLine($"取消前（进度 0）{running:F2}，取消后 {cancelled:F2}");
            Assert.True(running > 3, "进度 0 时旧光就不在 —— 取样位置不对");
            Assert.False(window.GlowLayer.OutgoingState.Visible);
            Assert.Null(window.GlowLayer.OutgoingElement.OpacityMask);
            Assert.True(cancelled < 0.2, $"取消之后旧光冒回来了：{cancelled:F2}");

            // 新句的光还在（只撤旧的）。
            Assert.True(window.GlowLayer.HasContent);
            window.Close();
        });

        Assert.Null(error);
    }

    // ==================== 节奏：通电、余温、底鼓（假时钟逐帧量） ====================

    private const string Verse = "Every road was dark before tonight";
    private const string VerseTranslation = "今夜之前每条路都是黑的";

    /// <summary>
    /// 主歌 → 副歌：从 0 起通电，闪两下再亮稳（画布 <c>IGNITE</c>）。逐帧拨钟量 on 与两组光的不透明度 ——
    /// 没有底鼓时灯管光 = on × 0.72、墙上 = on × 0.5；亮稳之后字就是平时亮度的灯管色，而且一帧都不再要。
    /// 原来那一版（灯丝）用 WPF 动画，离屏没有动画时钟，只能读「目标是什么、用的哪条曲线」，中间帧一张都看不到。
    /// </summary>
    [Fact]
    public void 主歌到副歌通电闪两下再亮稳()
    {
        var error = RunOnStaThread(() =>
        {
            const int W = 620, H = 148;
            var window = NewWindow(W, H, animations: true);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;

            Show(window, Line(Verse, VerseTranslation, chorus: false), W, H);
            Assert.False(window.GlowLayer.HasContent);   // 一直暗着的主歌句不拍不算
            Assert.Equal(Colors.White, window.GlowLayer.OriginalFill);

            Show(window, Line(LongOriginal, LongTranslation, chorus: true), W, H);
            Assert.Equal(1, window.GlowLayer.CurrentTarget);
            Assert.True(window.GlowLayer.HasContent);
            Assert.True(window.GlowLayer.NeedsFrames);

            var start = clock;
            foreach (var (ms, on) in new[] { (0.0, 0.0), (45.0, 0.7), (90.0, 0.1), (150.0, 0.85), (200.0, 0.3), (290.0, 1.0), (1000.0, 1.0) })
            {
                clock = start + ms;
                window.GlowLayer.Tick();
                Assert.Equal(on, window.GlowLayer.CurrentOn, 9);
                var (tube, wall) = window.GlowLayer.CurrentLevels;
                Assert.Equal(on * 0.72, tube, 4);
                Assert.Equal(on * 0.5, wall, 4);
            }

            Assert.Equal(Color.FromRgb(242, 188, 185), window.GlowLayer.OriginalFill);      // tubeRgb(0.72)
            Assert.Equal(Color.FromRgb(222, 173, 170), window.GlowLayer.TranslationFill);   // tTubeRgb(0.72)
            Assert.False(window.GlowLayer.NeedsFrames);   // 亮稳了、没有底鼓：分层窗口一帧都不用重推
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 副歌 → 主歌（有意的设计）：新的主歌那句带着副歌此刻的亮度出来，按余温 (1 − u)² 在 700ms 里熄掉；
    /// 外出那份（副歌那句）**同步**暗下去、逐帧与进入那份一样亮 —— 冻着等扫描线擦的话交界处有台阶：
    /// 扫描线右边是满亮的旧光，左边是正在变暗的新光。熄完之后字逐位回到配色给的颜色。
    /// </summary>
    [Fact]
    public void 副歌到主歌带着余温出来与外出那份同步熄()
    {
        var error = RunOnStaThread(() =>
        {
            const int W = 620, H = 148;
            var window = NewWindow(W, H, animations: true);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;
            Show(window, Line(LongOriginal, LongTranslation, chorus: true), W, H);
            clock += 400;
            window.GlowLayer.Tick();
            var starts = window.GlowLayer.TransitionStarts;

            Show(window, Line(Verse, VerseTranslation, chorus: false), W, H);
            Assert.Equal(0, window.GlowLayer.CurrentTarget);
            Assert.Equal(1, window.GlowLayer.CurrentOn, 9);            // 不是从 0 起
            Assert.True(window.GlowLayer.HasContent);                    // 余温要有图可亮：主歌这句也拍了、算了
            Assert.Equal(starts + 1, window.GlowLayer.TransitionStarts); // 只数进入那份；外出那份跟着走不另算

            var dissolving = SystemParameters.ClientAreaAnimation;
            if (dissolving)
            {
                Assert.True(window.Dissolve.IsRunning);
                Assert.True(window.GlowLayer.OutgoingState.Visible);
                Assert.Equal(0.0, window.GlowLayer.OutgoingTarget);
            }

            var start = clock;
            foreach (var (ms, on) in new[] { (0.0, 1.0), (175.0, 0.5625), (350.0, 0.25), (525.0, 0.0625), (700.0, 0.0) })
            {
                clock = start + ms;
                window.GlowLayer.Tick();
                Assert.Equal(on, window.GlowLayer.CurrentOn, 9);
                var (tube, wall) = window.GlowLayer.CurrentLevels;
                Assert.Equal(on * 0.72, tube, 4);
                Assert.Equal(on * 0.5, wall, 4);

                if (dissolving)
                {
                    var outgoing = window.GlowLayer.OutgoingState;
                    Assert.Equal(tube, outgoing.Tube, 4);
                    Assert.Equal(wall, outgoing.Wall, 4);
                }
            }

            Assert.Equal(Colors.White, window.GlowLayer.OriginalFill);
            Assert.Equal(Color.FromRgb(0xB4, 0xB4, 0xBA), window.GlowLayer.TranslationFill);
            Assert.False(window.GlowLayer.NeedsFrames);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 副歌 → 副歌：已经亮着，原样交接 —— 不会每一句重新通一次电（那会让副歌里每换一句都闪两下）。
    /// </summary>
    [Fact]
    public void 副歌到副歌不重新通电()
    {
        var error = RunOnStaThread(() =>
        {
            const int W = 620, H = 148;
            var window = NewWindow(W, H, animations: true);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;
            Show(window, Line(LongOriginal, LongTranslation, chorus: true), W, H);
            clock += 400;
            var starts = window.GlowLayer.TransitionStarts;

            Show(window, Line("And the night will never end", "夜晚永远不会结束", chorus: true), W, H);
            Assert.Equal(starts, window.GlowLayer.TransitionStarts);

            var start = clock;
            foreach (var ms in new[] { 0.0, 45, 90, 200, 290 })
            {
                clock = start + ms;
                window.GlowLayer.Tick();
                Assert.Equal(1, window.GlowLayer.CurrentOn, 9);
            }

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 副歌的第一句还在通电半路（闪两下还没闪完）就换到下一句副歌 —— 译文晚到也算一次换行、极短的一句、推算 250ms 一拍都会这样：
    /// 进入那份接着同一段走，不从此刻的亮度再闪一遍。原来从 90ms 那个谷底（0.1）重新起步，150ms 时是 0.595 而不是 0.85，
    /// 一共闪三四下才稳（代码审查查出来的）。
    /// </summary>
    [Fact]
    public void 副歌通电途中换到下一句副歌接着走不重新闪()
    {
        var error = RunOnStaThread(() =>
        {
            const int W = 620, H = 148;
            var window = NewWindow(W, H, animations: true);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;
            Show(window, Line(LongOriginal, LongTranslation, chorus: true), W, H);
            var start = clock;
            var starts = window.GlowLayer.TransitionStarts;

            clock = start + 90;
            window.GlowLayer.Tick();
            Assert.Equal(ChorusNeon.IgniteAt(90, 0), window.GlowLayer.CurrentOn, 9);

            Show(window, Line("And the night will never end", "夜晚永远不会结束", chorus: true), W, H);
            Assert.Equal(starts, window.GlowLayer.TransitionStarts);
            Assert.Equal(ChorusNeon.IgniteAt(90, 0), window.GlowLayer.CurrentOn, 9);

            foreach (var ms in new[] { 150.0, 200, 290, 400 })
            {
                clock = start + ms;
                window.GlowLayer.Tick();
                Assert.Equal(ChorusNeon.IgniteAt(ms, 0), window.GlowLayer.CurrentOn, 9);
            }

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 副歌 → 主歌 → 副歌，主歌那句的余温还没熄完就又换到副歌：外出那份（主歌那句，on 0.25）
    /// **原地冻住等扫描线擦掉，永远不变亮** —— 这时来一下底鼓，进入那份涌上去，外出那份一点都不许跟着亮：
    /// 它装的是已经唱过的那句。进入那份从 0.25 起往 1 通电，不先跳回 0。
    ///
    /// 这条同时是「换行途中又换行」：第二次换行时上一次的消散还在播，<c>Start</c> 先取消它，
    /// 而取消会把即将被复用成进入那份的缓冲（第一句副歌那份）藏起来 —— 要靠 CompleteLineChange 重新显示。
    /// </summary>
    [Fact]
    public void 副歌主歌副歌时外出那份原地冻住不变亮()
    {
        var error = RunOnStaThread(() =>
        {
            if (!SystemParameters.ClientAreaAnimation) return;

            const int W = 620, H = 148;
            var window = NewWindow(W, H, animations: true);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;
            Show(window, Line(LongOriginal, LongTranslation, chorus: true), W, H);
            clock += 400;

            Show(window, Line(Verse, VerseTranslation, chorus: false), W, H);
            Assert.True(window.Dissolve.IsRunning);
            clock += 350;   // 余温熄到 0.25
            window.GlowLayer.Tick();
            var handoff = window.GlowLayer.CurrentLevels;
            Assert.Equal(0.25 * 0.72, handoff.Tube, 4);
            var starts = window.GlowLayer.TransitionStarts;

            Show(window, Line("And the night will never end", "夜晚永远不会结束", chorus: true), W, H);
            Assert.True(window.Dissolve.IsRunning);

            var outgoing = window.GlowLayer.OutgoingState;
            Assert.True(outgoing.Visible);
            Assert.Equal(handoff.Tube, outgoing.Tube, 4);
            Assert.Equal(handoff.Wall, outgoing.Wall, 4);
            Assert.Null(window.GlowLayer.OutgoingTarget);
            Assert.Equal(starts + 1, window.GlowLayer.TransitionStarts);   // 只有进入那份

            Assert.Equal(1, window.GlowLayer.CurrentTarget);
            Assert.Equal(0.25, window.GlowLayer.CurrentOn, 9);

            // 一下满强度的底鼓，过 50ms（灯管正到顶）。
            window.GlowLayer.AddKick(clock, 1);
            var start = clock;
            for (var ms = 10; ms <= 300; ms += 10)
            {
                clock = start + ms;
                window.GlowLayer.Tick();
                outgoing = window.GlowLayer.OutgoingState;
                Assert.True(outgoing.Tube <= handoff.Tube + 1e-4, $"{ms}ms 外出那份灯管光 {outgoing.Tube:F4} 超过交接时的 {handoff.Tube:F4}");
                Assert.True(outgoing.Wall <= handoff.Wall + 1e-4, $"{ms}ms 外出那份墙上的光 {outgoing.Wall:F4} 超过交接时的 {handoff.Wall:F4}");
                Assert.True(window.GlowLayer.CurrentOn >= 0.25 - 1e-9, $"{ms}ms 进入那份跌到起点以下");
            }

            clock = start + 50;
            window.GlowLayer.Tick();
            Assert.Equal(window.GlowLayer.CurrentOn * 1.0, window.GlowLayer.CurrentLevels.Tube, 4);   // L 涌到 1

            // 被取消藏起来的那份缓冲重新显示了，而且挂着这一次的揭示遮罩（跟着新的扫描线露出来）。
            Assert.Equal(Visibility.Visible, window.GlowLayer.CurrentElement.Visibility);
            Assert.NotNull(window.GlowLayer.CurrentElement.OpacityMask);
            Assert.True(window.GlowLayer.HasContent);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 系统关了「动画效果」：直接落到终点，不闪、不慢慢熄，也不跟底鼓涌亮（画布 intensity 0 的「只亮着不颤」，
    /// L = W = 1）—— 那是用户在系统里明确说过不要动的。同一句上翻转（设置开关）也一样。
    /// </summary>
    [Fact]
    public void 关了动画时直接落到终点也不跟底鼓颤()
    {
        var error = RunOnStaThread(() =>
        {
            const int W = 620, H = 148;
            var window = NewWindow(W, H, animations: false);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;
            Show(window, Line(Verse, VerseTranslation, chorus: false), W, H);

            Show(window, Line(LongOriginal, LongTranslation, chorus: true), W, H);
            Assert.Equal((1.0, 1.0), window.GlowLayer.CurrentLevels);
            Assert.Equal(Color.FromRgb(255, 228, 224), window.GlowLayer.OriginalFill);   // tubeRgb(1)

            window.GlowLayer.AddKick(clock, 1);
            clock += 50;
            window.GlowLayer.Tick();
            Assert.Equal((1.0, 1.0), window.GlowLayer.CurrentLevels);
            Assert.False(window.GlowLayer.NeedsFrames);

            Show(window, Line(LongOriginal, LongTranslation, chorus: false), W, H);
            Assert.Equal((0.0, 0.0), window.GlowLayer.CurrentLevels);
            Assert.Equal(Colors.White, window.GlowLayer.OriginalFill);
            Assert.Equal(0, window.GlowLayer.TransitionStarts);
            Assert.False(window.GlowLayer.NeedsFrames);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 每一拍都会 Render 同一帧（控制器只在帧变了时才画，但设置、看门狗、藏了又露都会再来一遍）：
    /// 目标没变就不许重新开始 —— 重新开始的话通电永远停在开头那一闪，余温永远熄不完。
    /// 同一句上翻转时才开始新的一段，而且是从此刻的亮度朝新目标走。
    /// </summary>
    [Fact]
    public void 同一帧重复渲染不重新开始()
    {
        var error = RunOnStaThread(() =>
        {
            const int W = 620, H = 148;
            var window = NewWindow(W, H, animations: true);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;
            var chorus = Line(LongOriginal, LongTranslation, chorus: true);

            Show(window, chorus, W, H);
            var starts = window.GlowLayer.TransitionStarts;
            Assert.Equal(1, starts);

            var start = clock;
            clock = start + 100;
            for (var i = 0; i < 5; i++) Show(window, chorus, W, H);
            Assert.Equal(starts, window.GlowLayer.TransitionStarts);
            Assert.Equal(0.1 + (0.75 * (1 - Math.Cos(Math.PI * 10 / 60)) / 2), window.GlowLayer.CurrentOn, 9);   // 90→150ms 那一段的 1/6

            clock = start + 400;
            Show(window, chorus with { IsChorus = false }, W, H);
            Assert.Equal(0, window.GlowLayer.CurrentTarget);
            Assert.Equal(starts + 1, window.GlowLayer.TransitionStarts);
            Assert.Equal(1, window.GlowLayer.CurrentOn, 9);

            clock = start + 500;
            for (var i = 0; i < 5; i++) Show(window, chorus with { IsChorus = false }, W, H);
            Assert.Equal(starts + 1, window.GlowLayer.TransitionStarts);
            Assert.Equal((1 - (100.0 / 700)) * (1 - (100.0 / 700)), window.GlowLayer.CurrentOn, 9);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 副歌亮稳之后来一下底鼓：灯管 50ms 涌到 1、墙上慢半拍（50ms 时 0.93，80ms 才到顶），之后按 320 / 450ms 落回来；
    /// 字的颜色跟着 L 走（到顶时是 tubeRgb(1) 那个粉白）。2.6 秒后这一下不再算数、也不再要帧。
    /// 起音时刻可以比此刻早（KickFeed 按起音倒推）：晚到 20ms 的那一下按 20ms 的年龄算，不是从此刻起涌。
    /// 主歌（灯没通）时底鼓什么都不改、也不要帧。
    /// </summary>
    [Fact]
    public void 底鼓上灯管涌亮墙上慢半拍()
    {
        var error = RunOnStaThread(() =>
        {
            const int W = 620, H = 148;
            var window = NewWindow(W, H, animations: true);
            var clock = 10_000.0;
            window.GlowLayer.Clock = () => clock;
            Show(window, Line(LongOriginal, LongTranslation, chorus: true), W, H);
            clock += 400;
            window.GlowLayer.Tick();
            Assert.Equal((0.72, 0.5), window.GlowLayer.CurrentLevels);
            Assert.False(window.GlowLayer.NeedsFrames);

            var kick = clock;
            window.GlowLayer.AddKick(kick, 1);
            Assert.True(window.GlowLayer.NeedsFrames);

            clock = kick + 50;
            window.GlowLayer.Tick();
            var (tube, wall) = window.GlowLayer.CurrentLevels;
            Assert.Equal(1, tube, 4);
            Assert.Equal(0.9296875, wall, 4);
            Assert.Equal(Color.FromRgb(255, 228, 224), window.GlowLayer.OriginalFill);
            Assert.Equal(Color.FromRgb(242, 204, 200), window.GlowLayer.TranslationFill);

            clock = kick + 80;
            window.GlowLayer.Tick();
            (tube, wall) = window.GlowLayer.CurrentLevels;
            Assert.Equal(0.72 + (0.28 * Math.Exp(-30.0 / 320)), tube, 4);
            Assert.Equal(1, wall, 4);

            clock = kick + 370;
            window.GlowLayer.Tick();
            Assert.Equal(0.72 + (0.28 * Math.Exp(-1)), window.GlowLayer.CurrentLevels.Tube, 4);
            Assert.True(window.GlowLayer.NeedsFrames);

            clock = kick + ChorusNeon.KickLifeMs;
            window.GlowLayer.Tick();
            Assert.Equal((0.72, 0.5), window.GlowLayer.CurrentLevels);
            Assert.False(window.GlowLayer.NeedsFrames);

            window.GlowLayer.AddKick(clock - 20, 1);
            window.GlowLayer.Tick();
            Assert.Equal(0.72 + (0.28 * 0.64), window.GlowLayer.CurrentLevels.Tube, 4);   // swell(20ms) = 1 − 0.6²

            // 回到主歌、余温熄完：底鼓不再改任何东西。
            Show(window, Line(Verse, VerseTranslation, chorus: false), W, H);
            clock += 800;
            window.GlowLayer.Tick();
            window.GlowLayer.AddKick(clock, 1);
            clock += 50;
            window.GlowLayer.Tick();
            Assert.Equal((0.0, 0.0), window.GlowLayer.CurrentLevels);
            Assert.Equal(Colors.White, window.GlowLayer.OriginalFill);
            Assert.False(window.GlowLayer.NeedsFrames);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 整条链：捕获线程上认出一下底鼓 → 窗口当场把它交给灯管（不等定时器）→ 灯管涌亮、定时器开起来接着推。
    /// 灯稳稳亮着、没有底鼓时那条 30ms 定时器是停着的，所以「底鼓来了谁把它叫醒」这一环断了不报错，
    /// 只是副歌里灯一直不颤。这里用真的钟（KickFeed 给的起音时刻是 Stopwatch 时基），只比「涌没涌」不比多少。
    /// </summary>
    [Fact]
    public void 认出底鼓之后灯管当场涌亮并要帧()
    {
        var error = RunOnStaThread(() =>
        {
            const int W = 620, H = 148;
            var window = NewWindow(W, H, animations: true);
            window.MarqueeAnimationsOverride = false;
            // 「跟着音乐的动效」关掉：它开着时舞台的淡入没走完、自己就要帧，会替灯管把定时器开着，这条就守不住「只有灯管要帧」那条路了。
            window.Render(Line(LongOriginal, LongTranslation, chorus: true), new AppSettings { BarInstrumentalShow = false, BarSpectrum = false });
            LayOut(window, W, H);
            window.GlowLayer.PinForTest(1);   // 当作已经通电亮稳（真的钟不好等 290ms）
            window.GlowLayer.Tick();
            Assert.Equal(0.72, window.GlowLayer.CurrentLevels.Tube, 4);
            Assert.False(window.Stage.NeedsFrames);

            var timerField = typeof(LyricBarWindow).GetField("_spectrumTimer", BindingFlags.Instance | BindingFlags.NonPublic)!;
            (timerField.GetValue(window) as System.Windows.Threading.DispatcherTimer)?.Stop();

            var feed = new KickFeed();
            window.AttachKicks(feed);
            var (samples, _) = KickSynth.FourOnTheFloor(48_000, 1.2, first: 0.6);
            var events = 0;
            feed.Kicked += () => events++;
            for (var start = 0; start < samples.Length && events == 0; start += 480)
            {
                feed.OnSamples(samples.AsSpan(start, Math.Min(480, samples.Length - start)), 48_000, discontinuity: false);
            }

            Assert.Equal(1, events);

            // 捕获线程投的是一个 Render 优先级的活：让 Dispatcher 跑到比它低的优先级，它就跑过了。
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(static () => { }, System.Windows.Threading.DispatcherPriority.Background);

            var tube = window.GlowLayer.CurrentLevels.Tube;
            Assert.True(tube > 0.75, $"灯管该涌上去了，实际 {tube:F3}");
            Assert.True(window.GlowLayer.NeedsFrames);
            var timer = timerField.GetValue(window) as System.Windows.Threading.DispatcherTimer;
            Assert.True(timer is { IsEnabled: true }, "灯管要帧，定时器却没开 —— 涌上去之后不会落回来");
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 为认底鼓开捕获：系统关了动画一律不要；动效与副歌光有一个开着就要（副歌光单独开着也要 —— 灯管跟底鼓涌亮）。
    /// </summary>
    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    public void 认底鼓在动效或副歌光开着时要_关了动画不要(bool animations, bool instrumental, bool chorus, bool expected)
    {
        var settings = new AppSettings { BarInstrumentalShow = instrumental, BarChorusGlow = chorus };
        Assert.Equal(expected, LyricGloss.Overlay.LyricsOverlayController.WantsKicks(settings, animations));
    }

    // ==================== 字的颜色 ====================

    /// <summary>
    /// 字本身就是灯管：原文、罗马音、译文的画刷是光层自己的三支，每一帧改颜色。
    /// 标题、上一句、按钮的画刷**不许**是这几支 —— 原来它们与原文共用配色给的那一支，灯管每帧改色会把它们一起染红。
    /// 换配色之后主歌的字逐位就是新配色的字色；浅色配色上灯管走深红那一套（没有设计稿，见 <see cref="ChorusNeon.TubeRgb"/>）、
    /// 墙上的漫光压到 0.7。
    /// </summary>
    [Fact]
    public void 字的颜色只改原文与译文不碰标题()
    {
        var error = RunOnStaThread(() =>
        {
            const int W = 620, H = 148;
            var window = NewWindow(W, H, animations: false);
            Show(window, Line(LongOriginal, LongTranslation, chorus: true, previous: Verse), W, H);

            Assert.Same(window.GlowLayer.OriginalBrush, window.OriginalText.Foreground);
            Assert.Same(window.GlowLayer.OriginalBrush, window.OriginalRuby.Foreground);
            Assert.Same(window.GlowLayer.TranslationBrush, window.TranslationText.Foreground);
            foreach (var other in new[] { window.TitleText.Foreground, window.PreviousText.Foreground })
            {
                Assert.NotSame(window.GlowLayer.OriginalBrush, other);
                Assert.NotSame(window.GlowLayer.TranslationBrush, other);
            }

            Assert.Equal(Colors.White, ((SolidColorBrush)window.TitleText.Foreground).Color);
            Assert.Equal(Color.FromRgb(255, 228, 224), window.GlowLayer.OriginalFill);

            var light = ChorusGlowShot.LightPalette();
            Assert.False(light.IsDark);
            window.SetColors(light, animate: false);
            Assert.Equal(Color.FromRgb(232, 72, 70), window.GlowLayer.OriginalFill);     // 浅色灯管最亮那一头
            Assert.Equal(Color.FromRgb(214, 82, 78), window.GlowLayer.TranslationFill);

            Show(window, Line(LongOriginal, LongTranslation, chorus: false), W, H);
            Assert.Equal(Color.FromRgb(light.Text.R, light.Text.G, light.Text.B), window.GlowLayer.OriginalFill);
            Assert.Equal(Color.FromRgb(light.TextSecondary.R, light.TextSecondary.G, light.TextSecondary.B), window.GlowLayer.TranslationFill);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 浅色配色上墙上的漫光压到 0.7（同样的红雾在浅底上读起来是一层粉）；换回深色恢复 1。
    /// 改的是贴图的 Opacity，两份缓冲都要改 —— 只改当前那份的话下一句换过去又是满的。
    /// </summary>
    [Fact]
    public void 浅色配色上墙上的漫光压一档()
    {
        var error = RunOnStaThread(() =>
        {
            const int W = 620, H = 148;
            var window = NewWindow(W, H, animations: false);
            Show(window, Line(LongOriginal, LongTranslation, chorus: true), W, H);
            var dark = new Shot(window, W, H);

            window.SetColors(ChorusGlowShot.LightPalette(), animate: false);
            foreach (var original in new[] { true, false })
            {
                Assert.Equal(ChorusGlowLayer.LightWallScale, window.GlowLayer.WallImageOpacity(current: true, original));
                Assert.Equal(ChorusGlowLayer.LightWallScale, window.GlowLayer.WallImageOpacity(current: false, original));
            }

            window.SetColors(CoverColors.Neutral, animate: false);
            foreach (var original in new[] { true, false })
            {
                Assert.Equal(1, window.GlowLayer.WallImageOpacity(current: true, original));
                Assert.Equal(1, window.GlowLayer.WallImageOpacity(current: false, original));
            }
            LayOut(window, W, H);
            var again = new Shot(window, W, H);

            // 换一圈配色回来，光逐位一样（没有哪一层被留在 0.7）。
            var band = Inflate(Bounds(window.OriginalText, window), 60, 20);
            Assert.Equal(dark.Red(band), again.Red(band), 6);
            window.Close();
        });

        Assert.Null(error);
    }

    // ==================== 缩放 ====================

    /// <summary>
    /// 缩放循环里第一次 WM_SIZING 才藏光；只进了循环（拖着移动也会发 WM_ENTERSIZEMOVE）不藏 ——
    /// 否则每拖一下窗口光就闪没一次。退出循环时光回来、按新尺寸重算。
    /// </summary>
    [Fact]
    public void 缩放期间光藏起来移动时不藏()
    {
        var error = RunOnStaThread(() =>
        {
            const int W = 620, H = 148;
            var window = NewWindow(W, H);
            Show(window, Line(LongOriginal, LongTranslation, chorus: true), W, H);

            var hook = typeof(LyricBarWindow).GetMethod("SizingHook", BindingFlags.Instance | BindingFlags.NonPublic)!;
            nint Send(int msg, nint lParam = 0)
            {
                object[] args = [nint.Zero, msg, nint.Zero, lParam, false];
                return (nint)hook.Invoke(window, args)!;
            }

            Send(Win32.WM_ENTERSIZEMOVE);
            Assert.Equal(Visibility.Visible, window.ChorusGlow.Visibility);   // 只是开始拖：不藏

            var rect = Marshal.AllocHGlobal(Marshal.SizeOf<Win32.RECT>());
            try
            {
                Marshal.StructureToPtr(new Win32.RECT { Left = 0, Top = 0, Right = 700, Bottom = 148 }, rect, false);
                Send(Win32.WM_SIZING, rect);
            }
            finally
            {
                Marshal.FreeHGlobal(rect);
            }

            Assert.Equal(Visibility.Hidden, window.ChorusGlow.Visibility);    // 真的在改尺寸：藏

            Send(Win32.WM_EXITSIZEMOVE);
            Assert.Equal(Visibility.Visible, window.ChorusGlow.Visibility);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 拖动超过 0.7 秒光也一直藏着。缩放看门狗是「多久没动静」的计时：原来它只在 WM_ENTERSIZEMOVE 时
    /// 拨一次 700ms 的闹钟，模态循环里 DispatcherTimer 照样走，于是任何超过 0.7 秒的拖动都在**半路**收尾 ——
    /// 光重新显示，之后每一步缩放都重拍重算一遍辉光、写一行日志，圆角区域与减负也一起卸掉。
    ///
    /// 这里真的跑 Dispatcher（计时器要走起来）：每 200ms 一步，一共 1.4 秒。
    /// 再停住不动：看门狗照样兜底收尾（Alt+Tab / ESC 打断循环时靠它）。收尾之后接着拖，
    /// 下一条 WM_SIZING 要把缩放状态重新挂上 —— WM_SIZING 只在模态循环里发。
    /// </summary>
    [Fact]
    public void 拖动超过看门狗时长光仍然藏着()
    {
        var error = RunOnStaThread(() =>
        {
            const int W = 620, H = 148;
            var window = NewWindow(W, H);
            Show(window, Line(LongOriginal, LongTranslation, chorus: true), W, H);

            var hook = typeof(LyricBarWindow).GetMethod("SizingHook", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var sizing = typeof(LyricBarWindow).GetField("_sizing", BindingFlags.Instance | BindingFlags.NonPublic)!;
            void Send(int msg, nint lParam = 0)
            {
                object[] args = [nint.Zero, msg, nint.Zero, lParam, false];
                hook.Invoke(window, args);
            }

            var rect = Marshal.AllocHGlobal(Marshal.SizeOf<Win32.RECT>());
            try
            {
                void Resize(int width)
                {
                    Marshal.StructureToPtr(new Win32.RECT { Left = 0, Top = 0, Right = width, Bottom = H }, rect, false);
                    Send(Win32.WM_SIZING, rect);
                }

                Send(Win32.WM_ENTERSIZEMOVE);
                Resize(630);
                for (var i = 0; i < 7; i++)
                {
                    Pump(200);
                    Resize(640 + (i * 10));
                }

                Assert.True((bool)sizing.GetValue(window)!, "拖到一半缩放状态被看门狗收掉了");
                Assert.Equal(Visibility.Hidden, window.ChorusGlow.Visibility);

                // 停住不动（或者循环被打断、WM_EXITSIZEMOVE 没来）：看门狗兜底收尾。
                Pump(LyricBarWindow.SizingWatchdogMs + 500);
                Assert.False((bool)sizing.GetValue(window)!, "没有动静了看门狗也不收尾");
                Assert.Equal(Visibility.Visible, window.ChorusGlow.Visibility);

                // 接着拖：重新进入缩放状态，光再藏起来。
                Resize(720);
                Assert.True((bool)sizing.GetValue(window)!);
                Assert.Equal(Visibility.Hidden, window.ChorusGlow.Visibility);

                Send(Win32.WM_EXITSIZEMOVE);
                Assert.Equal(Visibility.Visible, window.ChorusGlow.Visibility);
            }
            finally
            {
                Marshal.FreeHGlobal(rect);
            }

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>在当前 STA 线程上跑 Dispatcher 这么多毫秒（计时器、排版都照常走）。</summary>
    private static void Pump(int ms)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Send)
        {
            Interval = TimeSpan.FromMilliseconds(ms),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    // ==================== 换行：外扩不拖慢换字 ====================

    /// <summary>
    /// 副歌句换行时扫描线两头各外扩 48 DIP（辉光比字宽一圈），外扩那两截是固定的短时长：
    /// 扫描线最多晚 <see cref="LyricDissolveMath.MaxBleedRollMs"/> 碰到字，字那一段的时长与不外扩时逐位相同。
    /// 原来按 (跨度 + 2·bleed) / 跨度 同比拉长，这一对短句（跨度约 20 DIP）要先空走一秒多才开始换字，
    /// 下一次换行往往比新句露出来还早。
    /// </summary>
    [Fact]
    public void 副歌短句换行外扩不拖慢换字()
    {
        var error = RunOnStaThread(() =>
        {
            if (!SystemParameters.ClientAreaAnimation) return;

            const int W = 620, H = 148;
            var window = NewWindow(W, H);
            Show(window, Line("ab", string.Empty, chorus: true), W, H);
            Show(window, Line("cd", string.Empty, chorus: true), W, H);

            var dissolve = window.Dissolve;
            Assert.True(dissolve.IsRunning);

            var plan = dissolve.Plan;
            Assert.Equal(ChorusGlowLayer.Bleed, plan.Bleed);
            Assert.True(plan.End - plan.Start < 60, $"跨度 {plan.End - plan.Start:F1} —— 不是短句，测试不成立");

            var reachesText = plan.ReachedAt(plan.Start);
            _output.WriteLine($"跨度 {plan.End - plan.Start:F1}，字那一段 {plan.TextMs:F0}ms，碰到字 {reachesText:F0}ms，整段 {dissolve.SweepMilliseconds:F0}ms");
            Assert.True(reachesText <= LyricDissolveMath.MaxBleedRollMs, $"扫描线 {reachesText:F0}ms 才碰到字");
            Assert.Equal(LyricDissolveMath.ShortSweepMs, plan.TextMs);
            Assert.True(dissolve.SweepMilliseconds <= plan.TextMs + (2 * LyricDissolveMath.MaxBleedRollMs));

            // 同一条扫描线：到达字左端的那一刻 front 正好在字左端。
            Assert.Equal(plan.Start, dissolve.FrontAt(reachesText), 6);
            window.Close();
        });

        Assert.Null(error);
    }

    // ==================== 耗时 ====================

    /// <summary>
    /// 换到一句副歌时 UI 线程上的一次性开销（拍两段字 + CPU 模糊），2 倍 DPI 下量。
    /// 数字记在 docs/DEVELOPMENT.md「副歌检测与发光」一节；上限给得很宽，只挡数量级的退化。
    /// </summary>
    [Fact]
    public void 生成辉光的耗时()
    {
        var error = RunOnStaThread(() =>
        {
            foreach (var (name, w, h, text) in new[]
                     {
                         ("堆叠档", 900, 148, LongOriginal + " and the night will never end"),
                         ("三区档", 2000, 150, LongOriginal + " and the night will never end"),
                     })
            {
                // 原来是 1600×150：分栏门槛改了之后那是停住的堆叠档（高 150 时 1607 才分），docs/DEVELOPMENT.md 里那个「三区档」的数其实不是三区档的。
                Assert.Equal(name == "三区档", BarLayout.For(w, h, 17).ThreeZone);
                var window = NewWindow(w, h);
                window.GlowLayer.DpiOverride = 2;
                var samples = new List<double>();
                for (var i = 0; i < 6; i++)
                {
                    // 每次换一句（多一个字），逼它重拍重算。
                    Show(window, Line(text + new string('!', i), LongTranslation + new string('！', i), chorus: true), w, h);
                    samples.Add(window.GlowLayer.LastGenerationMs);
                }

                samples.RemoveAt(0);   // 第一次含 JIT
                samples.Sort();
                var median = samples[samples.Count / 2];
                var (pw, ph) = window.GlowLayer.LastGenerationPixels;
                _output.WriteLine($"{name} {w}x{h} 2 倍 DPI：中位 {median:F1}ms（{string.Join(" / ", samples.Select(s => s.ToString("F1")))}），原文快照 {pw}x{ph}");
                Assert.True(median < 150, $"{name} 生成一次要 {median:F1}ms");
                window.Close();
            }
        });

        Assert.Null(error);
    }

    // 超时算失败而不是悄悄通过：见 StaThread。
    private static Exception? RunOnStaThread(Action action) => StaThread.Run(action);
}
