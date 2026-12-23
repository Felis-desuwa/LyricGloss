using System.Windows;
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
/// Apple Music 那颗「喜爱」星是实心还是空心（<see cref="FavoriteStar"/>）。状态没有任何 UIA 属性可读，只能看画出来的样子，
/// 认错了不报错：歌词条上的星与 Apple Music 里的对不上，用户点一下反而把喜爱取消了。
/// 样子取自 2026-09-29 真机截图（100% 缩放，按钮 23×21）：# = 墨迹，+ = 半深（抗锯齿边），. = 底色。
/// </summary>
public class FavoriteStarTests
{
    private static readonly string[] Filled =
    [
        ".......................",
        ".......................",
        ".......................",
        ".......................",
        ".......................",
        "...........#...........",
        "..........+##..........",
        "..........###..........",
        ".......#########.......",
        ".......#########+......",
        "........+######........",
        ".........#####+........",
        "........+######........",
        "........###.+##........",
        ".........+....+........",
        ".......................",
        ".......................",
        ".......................",
        ".......................",
        ".......................",
        ".......................",
    ];

    private static readonly string[] Outline =
    [
        ".......................",
        ".......................",
        ".......................",
        ".......................",
        ".......................",
        "...........#...........",
        "..........+##..........",
        "..........###..........",
        ".......#########.......",
        ".......###+.++##+......",
        "........+##.+##........",
        ".........###+#+........",
        "........+######........",
        "........###.+##........",
        ".........+....+........",
        ".......................",
        ".......................",
        ".......................",
        ".......................",
        ".......................",
        ".......................",
    ];

    /// <summary>按字符画成 BGRA：浅色主题底色 248、墨迹 110、半深 225（截图里与底色差 15–40 的抗锯齿边）；深色主题反过来。可按整数倍放大（高 DPI）。</summary>
    private static (byte[] Pixels, int Width, int Height, int Stride) Paint(string[] map, bool dark = false, int scale = 1)
    {
        var width = map[0].Length * scale;
        var height = map.Length * scale;
        var stride = width * 4;
        var pixels = new byte[stride * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var c = map[y / scale][x / scale];
                byte v = c switch { '#' => 110, '+' => 225, _ => 248 };
                if (dark) v = (byte)(255 - v + 7);
                var i = (y * stride) + (x * 4);
                pixels[i] = v;
                pixels[i + 1] = v;
                pixels[i + 2] = v;
                pixels[i + 3] = 255;
            }
        }

        return (pixels, width, height, stride);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public void 实心星认成已喜爱_空心星认成没喜爱(bool dark, int scale)
    {
        var filled = Paint(Filled, dark, scale);
        var outline = Paint(Outline, dark, scale);

        Assert.Equal(FavoriteState.Yes, FavoriteStar.Classify(filled.Pixels, filled.Width, filled.Height, filled.Stride));
        Assert.Equal(FavoriteState.No, FavoriteStar.Classify(outline.Pixels, outline.Width, outline.Height, outline.Stride));
    }

    /// <summary>
    /// 窗口在最小化里、或者还没画出来时 PrintWindow 截出来是一片空白 —— 这时星心和底色一样，
    /// 不挡的话会被认成「空心 = 没喜爱」，用户一点就把喜爱加上了。
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(248)]
    public void 一片空白认成读不到(byte value)
    {
        var pixels = new byte[23 * 21 * 4];
        Array.Fill(pixels, value);

        Assert.Equal(FavoriteState.Unknown, FavoriteStar.Classify(pixels, 23, 21, 23 * 4));
    }

    [Fact]
    public void 太小的一块认成读不到()
    {
        Assert.Equal(FavoriteState.Unknown, FavoriteStar.Classify(new byte[4 * 4 * 4], 4, 4, 16));
    }
}

/// <summary>
/// 歌词条上的星该显示什么（<see cref="FavoriteTracker"/>）。错了的样子：换歌之后上一首的「已喜爱」挂在这一首上，
/// 点了之后星闪一下又变回去（没等 Apple Music 重画完就信了旧样子），或者读不到时替用户按了一下。
/// </summary>
public class FavoriteTrackerTests
{
    private static FavoriteReading Yes(string lcd = "Nowhere Elevator Artist — Album") => new(FavoriteState.Yes, lcd, string.Empty, 20);

    private static FavoriteReading No(string lcd = "Nowhere Elevator Artist — Album") => new(FavoriteState.No, lcd, string.Empty, 20);

    [Fact]
    public void 换歌之后先读不到_读到这首才显示()
    {
        var tracker = new FavoriteTracker();
        tracker.TrackChanged("Nowhere Elevator");
        Assert.Equal(FavoriteState.Unknown, tracker.Shown);

        Assert.Equal(FavoriteApply.Changed, tracker.Apply(Yes(), 0));
        Assert.Equal(FavoriteState.Yes, tracker.Shown);

        tracker.TrackChanged("Another Song");
        Assert.Equal(FavoriteState.Unknown, tracker.Shown);
    }

    /// <summary>换歌那一瞬 Apple Music 顶栏还是上一首：那是上一首的状态，不能贴到这一首上。</summary>
    [Fact]
    public void 顶栏还是上一首时不采信()
    {
        var tracker = new FavoriteTracker();
        tracker.TrackChanged("Another Song");

        Assert.Equal(FavoriteApply.Stale, tracker.Apply(Yes(), 0));
        Assert.Equal(FavoriteState.Unknown, tracker.Shown);

        Assert.Equal(FavoriteApply.Changed, tracker.Apply(No("Another Song Someone — Single"), 500));
        Assert.Equal(FavoriteState.No, tracker.Shown);
    }

    /// <summary>两边对曲名的写法本来就不同（不是还在换）时，同一个名字持续几秒就认了 —— 否则这首的星永远是灰的。</summary>
    [Fact]
    public void 同一个对不上的顶栏名字持续几秒就认了()
    {
        var tracker = new FavoriteTracker();
        tracker.TrackChanged("Song (feat. X)");

        Assert.Equal(FavoriteApply.Stale, tracker.Apply(Yes("Song Artist — Album"), 0));
        Assert.Equal(FavoriteApply.Stale, tracker.Apply(Yes("Song Artist — Album"), FavoriteTracker.StaleAcceptMs - 1));
        Assert.Equal(FavoriteApply.Changed, tracker.Apply(Yes("Song Artist — Album"), FavoriteTracker.StaleAcceptMs));
    }

    [Fact]
    public void 点了先翻_读到新样子算确认()
    {
        var tracker = new FavoriteTracker();
        tracker.TrackChanged("Nowhere Elevator");
        tracker.Apply(No(), 0);

        Assert.True(tracker.BeginToggle(1000));
        Assert.Equal(FavoriteState.Yes, tracker.Shown);
        Assert.True(tracker.Pending);

        Assert.Equal(FavoriteApply.Confirmed, tracker.Apply(Yes(), 1600));
        Assert.Equal(FavoriteState.Yes, tracker.Shown);
        Assert.False(tracker.Pending);
        Assert.Equal(600, tracker.LastConfirmMs);
    }

    /// <summary>
    /// 点完它要一会儿才重画（实测 1.5 秒内）。时限内读到旧样子不能信 —— 信了星就闪一下又变回去；
    /// 过了时限还是旧样子，这一下就是没生效，退回它画着的样子。
    /// </summary>
    [Fact]
    public void 点了之后读到旧样子_时限内不信_过了时限退回()
    {
        var tracker = new FavoriteTracker();
        tracker.TrackChanged("Nowhere Elevator");
        tracker.Apply(No(), 0);
        tracker.BeginToggle(1000);

        Assert.Equal(FavoriteApply.Waiting, tracker.Apply(No(), 1400));
        Assert.Equal(FavoriteState.Yes, tracker.Shown);

        Assert.Equal(FavoriteApply.Reverted, tracker.Apply(No(), 1000 + FavoriteTracker.ConfirmWindowMs));
        Assert.Equal(FavoriteState.No, tracker.Shown);
        Assert.False(tracker.Pending);
    }

    /// <summary>读不到时不知道这一下是喜爱还是取消，不能替用户按。</summary>
    [Fact]
    public void 读不到时不许点()
    {
        var tracker = new FavoriteTracker();
        tracker.TrackChanged("Nowhere Elevator");

        Assert.False(tracker.BeginToggle(0));
        Assert.Equal(FavoriteState.Unknown, tracker.Shown);
    }

    [Fact]
    public void 点没点出去_翻回来()
    {
        var tracker = new FavoriteTracker();
        tracker.TrackChanged("Nowhere Elevator");
        tracker.Apply(Yes(), 0);

        tracker.BeginToggle(100);
        Assert.Equal(FavoriteState.No, tracker.Shown);

        tracker.ToggleFailed();
        Assert.Equal(FavoriteState.Yes, tracker.Shown);
        Assert.False(tracker.Pending);
    }

    [Fact]
    public void 等确认时读不到了_显示读不到并且不再等()
    {
        var tracker = new FavoriteTracker();
        tracker.TrackChanged("Nowhere Elevator");
        tracker.Apply(No(), 0);
        tracker.BeginToggle(100);

        Assert.Equal(FavoriteApply.Changed, tracker.Apply(new FavoriteReading(FavoriteState.Unknown, string.Empty, "窗口最小化了", 1), 300));
        Assert.Equal(FavoriteState.Unknown, tracker.Shown);
        Assert.False(tracker.Pending);
    }
}

/// <summary>
/// 那颗星平时是什么样子（<see cref="FavoriteLook"/>）。设计稿 B + 白 + G2；平时都藏着：
/// 「鼠标放上去才显示淡空心，切歌也显示，3秒消失」「喜爱过的歌显示一秒就隐藏」「读不到就直接不显示得了」。
/// </summary>
public class FavoriteLookTests
{
    [Theory]
    // 已喜爱：平时藏着；悬停或切歌后那一下露实心星。
    [InlineData(FavoriteState.Yes, false, true, false, false, 0.0, true, false)]
    [InlineData(FavoriteState.Yes, true, true, false, false, 1.0, true, true)]
    [InlineData(FavoriteState.Yes, false, true, false, true, 1.0, true, true)]
    // 锁定（整条点击穿透）：悬停不算；切歌那一下照样露，但点不到。
    [InlineData(FavoriteState.Yes, true, true, true, false, 0.0, true, false)]
    [InlineData(FavoriteState.Yes, false, true, true, true, 1.0, true, false)]
    // 没喜爱：悬停或切歌后那一下露一颗淡的空心星。
    [InlineData(FavoriteState.No, false, true, false, false, 0.0, false, false)]
    [InlineData(FavoriteState.No, true, true, false, false, FavoriteLook.NotFavoriteOpacity, false, true)]
    [InlineData(FavoriteState.No, false, true, false, true, FavoriteLook.NotFavoriteOpacity, false, true)]
    [InlineData(FavoriteState.No, false, true, true, true, FavoriteLook.NotFavoriteOpacity, false, false)]
    // 用户关了「悬停才显示按钮」：控制条一直在，星也一直在。
    [InlineData(FavoriteState.Yes, false, false, false, false, 1.0, true, true)]
    [InlineData(FavoriteState.No, false, false, false, false, FavoriteLook.NotFavoriteOpacity, false, true)]
    // 读不到：什么时候都不出来。
    [InlineData(FavoriteState.Unknown, true, true, false, false, 0.0, false, false)]
    [InlineData(FavoriteState.Unknown, false, true, false, true, 0.0, false, false)]
    [InlineData(FavoriteState.Unknown, false, false, false, false, 0.0, false, false)]
    public void 各种状态下的样子(
        FavoriteState state, bool hovering, bool hoverControls, bool locked, bool peeking, double opacity, bool filled, bool clickable)
    {
        var look = FavoriteLook.For(state, hasTrack: true, hovering, hoverControls, locked, peeking);

        Assert.Equal(opacity, look.Opacity);
        Assert.Equal(filled, look.Filled);
        Assert.Equal(clickable, look.Clickable);
    }

    [Fact]
    public void 没在放歌时不出现()
    {
        Assert.Equal(0, FavoriteLook.For(FavoriteState.Yes, hasTrack: false, hovering: true, hoverControls: true, locked: false).Opacity);
        Assert.Equal(0, FavoriteLook.For(FavoriteState.No, hasTrack: false, hovering: false, hoverControls: true, locked: false, peeking: true).Opacity);
    }

    [Fact]
    public void 已喜爱露得比没喜爱短()
    {
        // 已喜爱只是确认一下，没喜爱是在提示「可以点这里喜爱」。
        Assert.Equal(TimeSpan.FromSeconds(1), FavoriteLook.PeekFor(FavoriteState.Yes));
        Assert.Equal(TimeSpan.FromSeconds(3), FavoriteLook.PeekFor(FavoriteState.No));
        Assert.True(FavoriteLook.NotFavoriteOpacity is > 0 and < 1, "没喜爱的星要淡，但不能淡到没有");
    }
}

/// <summary>
/// 曲名那一行加了星之后的排版（<see cref="TitleRowPanel"/>）。这一行的高度是 BarLayout 算好的，多一分下面的译文就被切掉半行；
/// 星要贴着曲名的末尾（设计稿 B），不能被推到这一栏的最右边，长曲名省略时也不能被挤出去。
/// </summary>
public class FavoriteTitleRowTests
{
    private static LyricFrame Frame(string title) => new(
        new TrackInfo(title, "Placeholder Artist", "Placeholder Album"),
        "We light the whole sky when the chorus comes",
        "副歌一来，我们把整片天空点亮",
        3,
        LyricSourceKind.Live,
        TimelineConfidence.Anchored,
        IsPlaying: true);

    private static (double Left, double Right, double Top, double Bottom) Bounds(FrameworkElement element, FrameworkElement root)
    {
        var box = element.TransformToAncestor(root).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        return (box.Left, box.Right, box.Top, box.Bottom);
    }

    [Theory]
    [InlineData("Nowhere Elevator")]
    [InlineData("A Very Long Song Title That Keeps Going And Going Past The Edge Of The Column")]
    public void 星贴着曲名末尾_这一行不变高_长曲名时星也不被挤出去(string title)
    {
        var error = StaThread.Run(() =>
        {
            const double width = 641;
            const double height = 134;
            var window = new LyricBarWindow { Width = width, Height = height };
            var settings = new AppSettings();

            window.SetColors(CoverColors.Neutral, animate: false);
            window.Render(Frame(title), settings);
            window.SetFavorite(FavoriteState.Yes, bloom: false);

            var root = (FrameworkElement)window.Content;
            root.Measure(new Size(width, height));
            root.Arrange(new Rect(0, 0, width, height));
            root.UpdateLayout();

            var titleBox = Bounds(window.TitleText, root);
            var starBox = Bounds(window.FavoriteButton, root);
            var columnBox = Bounds(window.TextColumn, root);

            // 行高：与只有曲名时逐位相同（BarLayout 按曲名的行高排整列）。窗口开着布局取整，
            // 所以跟曲名自己排出来的高度比，而不是跟 BarLayout.Line 的小数比 —— 星高出一点，这两个就不等。
            Assert.Equal(window.TitleText.ActualHeight, window.TitleRow.ActualHeight, 3);
            Assert.InRange(window.TitleText.ActualHeight, BarLayout.Line(window.TitleText.FontSize) - 0.5, BarLayout.Line(window.TitleText.FontSize) + 0.5);

            // 星紧跟曲名（中间只有星自己的左边距），不在这一栏的最右边。
            var gap = starBox.Left - titleBox.Right;
            Assert.InRange(gap, -0.5, window.FavoriteButton.Margin.Left + 0.5);

            // 长曲名时省略、星仍在这一栏里。
            Assert.True(starBox.Right <= columnBox.Right + 0.5, $"星到 {starBox.Right:F1}，这一栏到 {columnBox.Right:F1}");
            Assert.Equal(1.0, window.FavoriteButton.Opacity);

            window.Close();
        });

        if (error is not null) throw new Xunit.Sdk.XunitException(error.Message);
    }

    /// <summary>没喜爱、鼠标不在条上：星看不见，而且点不到 —— 看不见的星被误点一下，就是替用户喜爱了一首歌。</summary>
    [Fact]
    public void 看不见的星点不到()
    {
        var error = StaThread.Run(() =>
        {
            var window = new LyricBarWindow { Width = 641, Height = 134 };
            window.SetColors(CoverColors.Neutral, animate: false);
            window.Render(Frame("Nowhere Elevator"), new AppSettings());

            // 第一帧也算切歌：先让那 3 秒过去，再看「平时」的样子。
            window.EndFavoritePeek();
            window.SetFavorite(FavoriteState.No, bloom: false);
            Assert.Equal(0, window.FavoriteButton.Opacity);
            Assert.False(window.FavoriteButton.IsHitTestVisible);

            // 已喜爱平时也藏着，同样点不到。
            window.SetFavorite(FavoriteState.Yes, bloom: false);
            Assert.Equal(0, window.FavoriteButton.Opacity);
            Assert.False(window.FavoriteButton.IsHitTestVisible);

            // 鼠标移上去：出来、点得到（透明度在走 120ms 的动画，只看点不点得到）。
            window.FadeControls(true);
            Assert.True(window.FavoriteButton.IsHitTestVisible);
            Assert.True(window.FavoriteButton.IsEnabled);

            window.Close();
        });

        if (error is not null) throw new Xunit.Sdk.XunitException(error.Message);
    }
}

/// <summary>
/// 曲名被 <see cref="BarLayout"/> 挤掉时，星搬到原文那一行的末尾（选定的）。
///
/// 来历：用户的歌词条 644×134、字号 20，BarLayout 按 译文 → 原文 → 曲名 排，排完原文与译文只剩约 85px、曲名那一行要 89px，
/// 曲名整行收起，挂在曲名后面的星跟着没了 —— 一开唱就消失、前奏与句间又出现，用户看到的是「有时候有、有时候没有」，
/// 还以为是喜爱状态读错了。错了不报错，只会让这颗星在一部分尺寸上永远不出现。
/// </summary>
public class FavoriteOriginalRowTests
{
    private const double Width = 644;
    private const double Height = 134;

    private static LyricFrame Frame(string title, string original) => new(
        new TrackInfo(title, "Placeholder Artist", "Placeholder Album"),
        original,
        "占位译文，长度适中",
        3,
        LyricSourceKind.Live,
        TimelineConfidence.Anchored,
        IsPlaying: true);

    private static (double Left, double Right) Horizontal(FrameworkElement element, FrameworkElement root)
    {
        var box = element.TransformToAncestor(root).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        return (box.Left, box.Right);
    }

    private static FrameworkElement LayOut(LyricBarWindow window)
    {
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(Width, Height));
        root.Arrange(new Rect(0, 0, Width, Height));
        root.UpdateLayout();
        return root;
    }

    [Theory]
    [InlineData("walking down the road tonight")]
    [InlineData("a very long placeholder line that keeps going and going well past the right edge of the lyric column")]
    public void 曲名被挤掉时星跟在原文末尾_这一行不变高_长句时也不被挤出去(string original)
    {
        var error = StaThread.Run(() =>
        {
            var window = new LyricBarWindow { Width = Width, Height = Height };
            var settings = new AppSettings { BarFontSize = 20 };

            window.SetColors(CoverColors.Neutral, animate: false);
            window.Render(Frame("Nowhere Elevator", original), settings);
            window.SetFavorite(FavoriteState.Yes, bloom: false);
            var root = LayOut(window);

            // 前提：这个尺寸下曲名真的被挤掉了（否则这条测的不是那个情形）。
            Assert.Equal(Visibility.Collapsed, window.TitleText.Visibility);

            Assert.Same(window.OriginalRow, window.FavoriteButton.Parent);
            Assert.Equal(1.0, window.FavoriteButton.Opacity);

            // 这一行的高度与只有原文时逐位相同：BarLayout 按原文的行高排整列，多一分下面的译文就被切掉半行。
            Assert.Equal(window.OriginalText.ActualHeight, window.OriginalRow.ActualHeight, 3);

            // 紧跟原文**露出来的那一段**（中间只有星自己的左边距），长句时也还在这一栏里。
            // 长句放不下时那一行在滚（MarqueeLane）：字按全宽排、只露这一行那么宽，星跟的是这一行的右边，不是整句字的右边。
            var text = Horizontal(window.OriginalLane, root);
            var star = Horizontal(window.FavoriteButton, root);
            var column = Horizontal(window.TextColumn, root);
            Assert.InRange(star.Left - text.Right, -0.5, window.FavoriteButton.Margin.Left + 0.5);
            Assert.True(star.Right <= column.Right + 0.5, $"星到 {star.Right:F1}，这一栏到 {column.Right:F1}");

            // 星的边长跟着所在那一行（原文）走，不是曲名的。
            Assert.Equal(BarLayout.Line(window.OriginalText.FontSize), window.FavoriteButton.Height, 3);

            window.Close();
        });

        if (error is not null) throw new Xunit.Sdk.XunitException(error.Message);
    }

    [Fact]
    public void 曲名回来时星回到曲名后面()
    {
        var error = StaThread.Run(() =>
        {
            var window = new LyricBarWindow { Width = Width, Height = Height };
            window.SetColors(CoverColors.Neutral, animate: false);

            window.Render(Frame("Nowhere Elevator", "walking down the road tonight"), new AppSettings { BarFontSize = 20 });
            LayOut(window);
            Assert.Same(window.OriginalRow, window.FavoriteButton.Parent);

            // 字号调小、曲名排得下了：星回到曲名后面，原文那一行只剩原文一个孩子。
            window.Render(Frame("Nowhere Elevator", "walking down the road tonight"), new AppSettings { BarFontSize = 17 });
            LayOut(window);
            Assert.Equal(Visibility.Visible, window.TitleText.Visibility);
            Assert.Same(window.TitleRow, window.FavoriteButton.Parent);
            Assert.Single(window.OriginalRow.Children);

            window.Close();
        });

        if (error is not null) throw new Xunit.Sdk.XunitException(error.Message);
    }
}

/// <summary>
/// 切歌后星露一下再收：
/// 没喜爱 3 秒、已喜爱 1 秒，从读到状态那一刻算；读不到不露。
/// 看不见的星必须点不到 —— 收起之后还能点，就是一次看不见的误触替用户喜爱了一首歌。
/// </summary>
public class FavoritePeekTests
{
    private static LyricFrame Frame(string title) => new(
        new TrackInfo(title, "Placeholder Artist", "Placeholder Album"),
        "walking down the road tonight",
        "占位译文",
        3,
        LyricSourceKind.Live,
        TimelineConfidence.Anchored,
        IsPlaying: true);

    [Fact]
    public void 切歌后没喜爱的星露出来_时间到了收起_同一首不再露()
    {
        var error = StaThread.Run(() =>
        {
            var window = new LyricBarWindow { Width = 641, Height = 134 };
            var settings = new AppSettings();
            window.SetColors(CoverColors.Neutral, animate: false);

            // 换歌那一刻还没读到：读不到不出现（「读不到就直接不显示得了」）。
            window.Render(Frame("Song A"), settings);
            Assert.False(window.FavoriteButton.IsHitTestVisible);

            // 0.9 秒后读到「没喜爱」：从读到那一刻起露 3 秒，点得到。
            window.SetFavorite(FavoriteState.No, bloom: false);
            Assert.Equal(FavoriteLook.PeekDuration, window.FavoritePeekInterval);
            Assert.True(window.FavoriteButton.IsHitTestVisible, "切歌后那 3 秒里该露着、点得到");
            Assert.True(window.FavoriteButton.IsEnabled);

            window.EndFavoritePeek();
            Assert.False(window.FavoriteButton.IsHitTestVisible, "时间到了该收起、点不到");
            Assert.Null(window.FavoritePeekInterval);

            // 同一首再出一帧（换行、定位）：不算切歌，不再露。
            window.Render(Frame("Song A"), settings);
            Assert.False(window.FavoriteButton.IsHitTestVisible);

            // 换了一首、读到「已喜爱」：只露 1 秒（「喜爱过的歌显示一秒就隐藏」）。
            // 按换歌那一刻算的话，读到时只剩 0.1 秒、一闪就没 —— 所以读到时重新计时。
            window.SetFavorite(FavoriteState.Unknown, bloom: false);
            window.Render(Frame("Song B"), settings);
            window.SetFavorite(FavoriteState.Yes, bloom: false);
            Assert.Equal(FavoriteLook.FavoritePeekDuration, window.FavoritePeekInterval);
            Assert.True(window.FavoriteButton.IsHitTestVisible);

            // 定期重读到同一个状态不重新计时（否则每 8 秒一次的重读会让它一直露着）。
            window.EndFavoritePeek();
            window.SetFavorite(FavoriteState.Yes, bloom: false);
            Assert.Null(window.FavoritePeekInterval);
            Assert.False(window.FavoriteButton.IsHitTestVisible);

            window.Close();
        });

        if (error is not null) throw new Xunit.Sdk.XunitException(error.Message);
    }
}
