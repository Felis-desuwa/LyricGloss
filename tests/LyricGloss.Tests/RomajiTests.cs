using System.Windows;
using LyricGloss.Bar;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Rendering;
using LyricGloss.Overlay;
using LyricGloss.Settings;
using Xunit;
using Rect = System.Windows.Rect;
using Size = System.Windows.Size;

namespace LyricGloss.Tests;

// 这个文件里的日文句子都是自己写的占位句，不是任何歌的歌词。

public class RomajiTests
{
    [Theory]
    [InlineData("よあけ", "yoake")]
    [InlineData("しんじつ", "shinjitsu")]
    [InlineData("きょう", "kyou")]
    [InlineData("ちゃんと", "chanto")]
    [InlineData("まって", "matte")]
    [InlineData("まっちゃ", "matcha")]
    [InlineData("らーめん", "raamen")]
    [InlineData("ラーメン", "raamen")]
    [InlineData("ファン", "fan")]
    [InlineData("ティー", "tii")]
    [InlineData("ヴァイオリン", "vaiorin")]
    [InlineData("じゅう", "juu")]
    [InlineData("ｶﾀｶﾅ", "katakana")]
    [InlineData("を", "wo")]
    [InlineData("ねぇ", "nee")]
    [InlineData("2にん", "2nin")]
    public void 假名转罗马音(string kana, string expected) => Assert.Equal(expected, Romaji.FromKana(kana));
}

public class RubyBuilderTests
{
    private static PhoneticWord W(string display, string yomi, bool phraseStart) => new(display, yomi, phraseStart);

    private static string[] Bases(RubyLine line) => line.Chunks.Select(chunk => chunk.Base).ToArray();

    private static string[] Readings(RubyLine line) => line.Chunks.Select(chunk => chunk.Reading).ToArray();

    [Fact]
    public void 按文节切开_每个词头上一段罗马音_拼回来逐字等于原文()
    {
        const string line = "夜明け前の街を歩いて";
        var ruby = RubyBuilder.Build(line,
        [
            W("夜明け", "よあけ", true), W("前", "まえ", true), W("の", "の", false),
            W("街", "まち", true), W("を", "を", false), W("歩", "ある", true), W("いて", "いて", false),
        ]);

        Assert.NotNull(ruby);
        Assert.Equal(["夜明け", "前の", "街を", "歩いて"], Bases(ruby));
        Assert.Equal(["yoake", "mae no", "machi wo", "aruite"], Readings(ruby));
        Assert.Equal(line, ruby.Text);
        Assert.True(ruby.HasReading);
    }

    /// <summary>は / へ 只有单独成词（助词）时读 wa / e；在词里面（はな）照字读。</summary>
    [Fact]
    public void 助词的は读wa_へ读e_词里面的照字读()
    {
        var ruby = RubyBuilder.Build("君は空へはなを",
        [
            W("君", "きみ", true), W("は", "は", false), W("空", "そら", true), W("へ", "へ", false),
            W("はな", "はな", true), W("を", "を", false),
        ]);

        Assert.NotNull(ruby);
        Assert.Equal(["kimi wa", "sora e", "hana wo"], Readings(ruby));
    }

    /// <summary>
    /// 实测：系统分词器把半角字母、空格吐成全角（"I love" → "Ｉ　ｌｏｖｅ"）。对回原文要按 NFKC 比，
    /// 显示的字必须是原文里的半角 —— 不然歌词条上那句英文就变成了全角。
    /// </summary>
    [Fact]
    public void 分词器把半角换成全角也对得回原文_英文不标音()
    {
        const string line = "I love you 君が好き";
        var ruby = RubyBuilder.Build(line,
        [
            W("Ｉ", "Ｉ", true), W("　", "　", true), W("ｌｏｖｅ", "ｌｏｖｅ", true), W("　", "　", true),
            W("ｙｏｕ", "ｙｏｕ", true), W("　", "　", true), W("君", "きみ", true), W("が", "が", false),
            W("好き", "すき", true),
        ]);

        Assert.NotNull(ruby);
        Assert.Equal(line, ruby.Text);
        Assert.Equal(["I ", "love ", "you ", "君が", "好き"], Bases(ruby));
        Assert.Equal(["", "", "", "kimi ga", "suki"], Readings(ruby));
    }

    /// <summary>标点不单独占一个词（那样前后各多一段词间距）：开括号挂到后一个词，别的并进前一个词。</summary>
    [Fact]
    public void 标点并进前一个词_开括号挂到后一个词()
    {
        const string line = "「ねぇ、聞いて？」";
        var ruby = RubyBuilder.Build(line,
        [
            W("「", "「", true), W("ねぇ", "ねぇ", true), W("、", "、", true), W("聞", "き", true),
            W("いて", "いて", false), W("？", "？", true), W("」", "」", true),
        ]);

        Assert.NotNull(ruby);
        Assert.Equal(["「ねぇ、", "聞いて？」"], Bases(ruby));
        Assert.Equal(["nee", "kiite"], Readings(ruby));
    }

    /// <summary>分词器改了字、多吐少吐：宁可这一句不标，也不显示一句跟 Apple Music 不一样的字。</summary>
    [Fact]
    public void 拼不回原文就不要()
    {
        Assert.Null(RubyBuilder.Build("君の声", [W("君", "きみ", true), W("の", "の", false), W("音", "おと", true)]));
        Assert.Null(RubyBuilder.Build("君の声です", [W("君", "きみ", true), W("の", "の", false), W("声", "こえ", true)]));
    }

    /// <summary>值相等：同一句每一拍重算出来的是不同实例，帧的判重（BarFrameGate）不能因此每拍都判成变了。</summary>
    [Fact]
    public void 同一句重算出来的两份相等()
    {
        PhoneticWord[] words = [W("君", "きみ", true), W("の", "の", false), W("声", "こえ", true)];
        var a = RubyBuilder.Build("君の声", words);
        var b = RubyBuilder.Build("君の声", words);

        Assert.NotSame(a, b);
        Assert.Equal(a, b);
        Assert.Equal(a!.GetHashCode(), b!.GetHashCode());

        var frame = new LyricFrame(TrackInfo.Unknown, "君の声", "", 0, LyricSourceKind.Live, TimelineConfidence.Anchored, true, Ruby: a);
        Assert.Equal(frame, frame with { Ruby = b });
    }

    /// <summary>
    /// 真的调一次系统自带的分词器（这台机器上实测过能用）。它按文节给开头标记 —— 正好是设计稿 C 的切法。
    /// 哪天这条红了，先看是不是系统组件没了（返回 null），而不是去改期望值。
    /// </summary>
    [Fact]
    public void 系统自带的分词器按文节切_读音对得上()
    {
        const string line = "夜明け前の街を歩いて";
        var words = JapanesePhonetics.Analyze(line);

        Assert.NotNull(words);
        var ruby = RubyBuilder.Build(line, words);
        Assert.NotNull(ruby);
        Assert.Equal(["夜明け", "前の", "街を", "歩いて"], Bases(ruby));
        Assert.Equal(["yoake", "mae no", "machi wo", "aruite"], Readings(ruby));
    }
}

public class RubySongTests
{
    private static IReadOnlyList<PhoneticWord>? Fake(string line) => line switch
    {
        "君の声" => [new("君", "きみ", true), new("の", "の", false), new("声", "こえ", true)],
        "まだ遠い" => [new("まだ", "まだ", true), new("遠い", "とおい", true)],
        _ => null,
    };

    /// <summary>
    /// 分词器会把纯汉字当日文读 —— 中文歌照样给你标一串罗马音。所以判据按整首、按假名，
    /// 中文歌连分词器都不叫。
    /// </summary>
    [Fact]
    public void 中文歌不标_连分词器都不叫()
    {
        var calls = 0;
        var song = RubySong.For(["我爱你", "你在哪里", "天空很蓝"], line => { calls++; return Fake(line); });

        Assert.False(song.IsJapanese);
        Assert.All(song.Lines, Assert.Null);
        Assert.Equal(0, calls);
    }

    /// <summary>标的那首里英文句也给一个（不带音的），歌词条按「这首在标」留着头上那一条，不会一句有一句没有地跳。</summary>
    [Fact]
    public void 日文歌里的英文句给不带音的_空行给null()
    {
        var song = RubySong.For(["君の声", "I love you", "", "まだ遠い"], Fake);

        Assert.True(song.IsJapanese);
        Assert.True(song.Lines[0]!.HasReading);
        Assert.Equal(RubyLine.Plain("I love you"), song.Lines[1]);
        Assert.Null(song.Lines[2]);
        Assert.Equal(["mada", "tooi"], song.Lines[3]!.Chunks.Select(chunk => chunk.Reading));
        Assert.Equal(2, song.WithReading);
    }

    [Fact]
    public void 分词器整个不可用_这首不标()
    {
        var song = RubySong.For(["君の声", "まだ遠い"], _ => null);

        Assert.False(song.IsJapanese);
        Assert.All(song.Lines, Assert.Null);
        Assert.Equal(2, song.Failed);
    }
}

public class BarRubyLayoutTests
{
    /// <summary>
    /// 独立地把排进去的行加起来（不复用实现的算式 —— docs/DEVELOPMENT.md 那条教训），一定放得下。
    /// </summary>
    [Theory]
    [InlineData(380, 120, 17)]
    [InlineData(641, 134, 17)]
    [InlineData(641, 134, 20)]
    [InlineData(641, 200, 17)]
    [InlineData(900, 160, 20)]
    [InlineData(1600, 200, 17)]
    [InlineData(1600, 260, 24)]
    public void 标罗马音时排进去的行加起来一定放得下(double width, double height, double font)
    {
        var layout = BarLayout.For(width, height, font, hasLyric: true, wantsRuby: true);
        var line = (double size) => size * 1.4;

        var used = line(layout.TranslationSize) * layout.TranslationMaxLines;
        if (layout.ShowOriginal) used += (line(layout.OriginalSize) * layout.OriginalMaxLines) + layout.RowGap;
        if (layout.ShowRuby) used += (layout.OriginalSize * 0.56 * 1.2) + 1;
        if (layout.ShowPrevious) used += line(layout.PreviousSize) + layout.RowGap;
        if (layout.ShowTitle) used += line(layout.TitleSize) + layout.RowGap;
        if (layout.ShowMeta) used += line(layout.MetaSize) + layout.RowGap;

        var available = height - 12 - (layout.Padding * 2);
        Assert.True(used <= available + 0.001, $"{width}x{height} 字号 {font}：排了 {used:F1}，只有 {available:F1}");
    }

    /// <summary>默认尺寸（641×134、字号 17）：罗马音排在曲名前面 —— 标的时候曲名先收（设计稿「各尺寸」那一页就是这样）。</summary>
    [Fact]
    public void 默认尺寸标罗马音时曲名先收()
    {
        var plain = BarLayout.For(641, 134, 17);
        var ruby = BarLayout.For(641, 134, 17, wantsRuby: true);

        Assert.True(plain.ShowTitle);
        Assert.False(plain.ShowRuby);
        Assert.Equal(0, plain.RubySize);

        Assert.True(ruby.ShowRuby);
        Assert.True(ruby.ShowOriginal);
        Assert.False(ruby.ShowTitle);
        Assert.Equal(17 * 0.56, ruby.RubySize, 6);
    }

    [Fact]
    public void 太矮时只收罗马音_原文照样在()
    {
        var layout = BarLayout.For(641, 104, 17, wantsRuby: true);

        Assert.True(layout.ShowOriginal);
        Assert.False(layout.ShowRuby);
    }

    /// <summary>并排档（三区、极矮）原文与译文挤在一行里，不标。</summary>
    [Fact]
    public void 并排档不标()
    {
        var layout = BarLayout.For(1700, 110, 17, wantsRuby: true);

        Assert.True(layout.SideBySide);
        Assert.False(layout.ShowRuby);
    }

    /// <summary>逐词那一条按一行排，原文折到第二行就对不上头上的音了。</summary>
    [Fact]
    public void 标罗马音时原文只排一行()
    {
        Assert.Equal(2, BarLayout.For(641, 260, 17).OriginalMaxLines);
        Assert.Equal(1, BarLayout.For(641, 260, 17, wantsRuby: true).OriginalMaxLines);
    }
}

public class BarRubyCacheTests
{
    private static readonly string[] Song = ["君の声", "I love you", "まだ遠い"];

    private static IReadOnlyList<PhoneticWord>? Fake(string line) => line switch
    {
        "君の声" => [new("君", "きみ", true), new("の", "の", false), new("声", "こえ", true)],
        "まだ遠い" => [new("まだ", "まだ", true), new("遠い", "とおい", true)],
        _ => null,
    };

    /// <summary>没命中时这一拍先不标、排一件后台的活；算完之后下一拍就有，不用谁来通知。</summary>
    [Fact]
    public void 没命中先返回null_后台算完下一拍就有()
    {
        var pending = new List<Action>();
        var cache = new BarRubyCache(Fake, pending.Add, _ => { });

        Assert.Null(cache.Lookup("FP", Song.Length, Song, static s => s, 0));
        Assert.Single(pending);

        // 还没算完时再问：不重复排活。
        Assert.Null(cache.Lookup("FP", Song.Length, Song, static s => s, 0));
        Assert.Single(pending);

        pending[0]();
        var ruby = cache.Lookup("FP", Song.Length, Song, static s => s, 0);
        Assert.NotNull(ruby);
        Assert.Equal(["kimi no", "koe"], ruby.Chunks.Select(chunk => chunk.Reading));
        Assert.Equal(RubyLine.Plain("I love you"), cache.Lookup("FP", Song.Length, Song, static s => s, 1));
        Assert.Single(pending);
    }

    /// <summary>清空（换歌、清档案）之后才回来的那件活不许填进去 —— 那是清空之前的歌。</summary>
    [Fact]
    public void 清空之后回来的结果不填()
    {
        var pending = new List<Action>();
        var cache = new BarRubyCache(Fake, pending.Add, _ => { });

        cache.Lookup("FP", Song.Length, Song, static s => s, 0);
        cache.Clear();
        pending[0]();

        Assert.Equal(0, cache.Count);
        Assert.Null(cache.Lookup("FP", Song.Length, Song, static s => s, 0));
        Assert.Equal(2, pending.Count);
    }

    /// <summary>行数对不上（调用方的数与文本不是同一份）：不认、不缓存、不排活。</summary>
    [Fact]
    public void 行数对不上不认()
    {
        var pending = new List<Action>();
        var cache = new BarRubyCache(Fake, pending.Add, _ => { });

        Assert.Null(cache.Lookup("FP", Song.Length + 1, Song, static s => s, 0));
        Assert.Empty(pending);
        Assert.Equal(0, cache.Count);
    }

    /// <summary>日志只有数字：Log 从不写歌词（docs/DEVELOPMENT.md）。</summary>
    [Fact]
    public void 日志里没有歌词()
    {
        var pending = new List<Action>();
        var logs = new List<string>();
        var cache = new BarRubyCache(Fake, pending.Add, logs.Add);

        cache.Lookup("0123456789ABCDEF", Song.Length, Song, static s => s, 0);
        pending[0]();

        var log = Assert.Single(logs);
        Assert.Contains("罗马音", log);
        foreach (var text in Song.Concat(["kimi", "koe", "mada", "tooi", "君", "声"]))
        {
            Assert.DoesNotContain(text, log);
        }
    }
}

public class RubyBarWindowTests
{
    private const double Width = 644;
    private const double Height = 134;

    private static readonly RubyLine Ruby = new(
    [
        new RubyChunk("夜明け", "yoake"), new RubyChunk("前の", "mae no"),
        new RubyChunk("街を", "machi wo"), new RubyChunk("歩いて", "aruite"),
    ]);

    private static LyricFrame Frame(RubyLine? ruby, bool chorus = false) => new(
        new TrackInfo("Nowhere Elevator", "Placeholder Artist", "Placeholder Album"),
        ruby?.Text ?? "夜明け前の街を歩いて",
        "在黎明前的街上走着",
        3,
        LyricSourceKind.Live,
        TimelineConfidence.Anchored,
        IsPlaying: true,
        IsChorus: chorus,
        Ruby: ruby);

    private static FrameworkElement LayOut(LyricBarWindow window, double width = Width, double height = Height)
    {
        var root = (FrameworkElement)window.Content;
        for (var i = 0; i < 2; i++)
        {
            root.Measure(new Size(width, height));
            root.Arrange(new Rect(0, 0, width, height));
            root.UpdateLayout();
        }

        return root;
    }

    private static Rect Bounds(FrameworkElement element, FrameworkElement root) =>
        element.TransformToAncestor(root).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    [Fact]
    public void 标罗马音时原文换成逐词那种_头上留一条_曲名先收()
    {
        var error = StaThread.Run(() =>
        {
            var window = new LyricBarWindow { Width = Width, Height = Height };
            var settings = new AppSettings { BarFontSize = 17 };
            window.SetColors(CoverColors.Neutral, animate: false);

            // 对照：不标时原文是 TextBlock、曲名在。
            window.Render(Frame(null), settings);
            LayOut(window);
            Assert.Equal(Visibility.Visible, window.OriginalText.Visibility);
            Assert.Equal(Visibility.Collapsed, window.OriginalRuby.Visibility);
            Assert.Equal(Visibility.Visible, window.TitleText.Visibility);

            window.Render(Frame(Ruby), settings);
            LayOut(window);
            Assert.Equal(Visibility.Collapsed, window.OriginalText.Visibility);
            Assert.Equal(Visibility.Visible, window.OriginalRuby.Visibility);
            Assert.Equal(Visibility.Collapsed, window.TitleText.Visibility);

            // 这一行的高度 = 头上那一条 + 原文行高，与 BarLayout 的预算同一个式子。
            // 窗口开着布局取整，差不到一个像素（TextBlock 的行高也是这么取整的）。
            var expected = (17 * 0.56 * 1.2) + 1 + (17 * 1.4);
            Assert.InRange(window.OriginalRuby.ActualHeight, expected - 1, expected + 1);
            Assert.Equal(window.OriginalRuby.ActualHeight, window.OriginalRow.ActualHeight, 3);

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>每个词占「字」与「音」里宽的那个，词与词之间空原文字号的 0.32 倍（设计稿 C 的 chunkGap）。</summary>
    [Fact]
    public void 词与词之间按设计稿空开_每个词不比它的音窄()
    {
        var error = StaThread.Run(() =>
        {
            var window = new LyricBarWindow { Width = Width, Height = Height };
            window.SetColors(CoverColors.Neutral, animate: false);
            window.Render(Frame(Ruby), new AppSettings { BarFontSize = 17 });
            LayOut(window);

            var placed = window.OriginalRuby.Layout;
            Assert.Equal(Ruby.Chunks.Select(chunk => chunk.Base), placed.Select(p => p.Base));
            Assert.Equal(Ruby.Chunks.Select(chunk => chunk.Reading), placed.Select(p => p.Reading));
            Assert.False(window.OriginalRuby.Trimmed);

            for (var i = 1; i < placed.Count; i++)
            {
                var gap = placed[i].X - (placed[i - 1].X + placed[i - 1].Width);
                Assert.Equal(17 * RubyLineView.ChunkGapScale, gap, 3);
            }

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 放不下的那一行现在是滚动（「读完停住」，2026-11-24）；系统关了「动画效果」时不滚，照旧截到词、接省略号。
    /// 截断这条路因此只在关了动画时走，这里守它。
    /// </summary>
    [Fact]
    public void 关了动画时放不下截到词_最后接省略号_不出这一栏()
    {
        var error = StaThread.Run(() =>
        {
            var chunks = Enumerable.Range(0, 14)
                .SelectMany(_ => new[] { new RubyChunk("夜明け", "yoake"), new RubyChunk("前の", "mae no") })
                .ToList();
            var ruby = new RubyLine(chunks);

            var window = new LyricBarWindow { Width = Width, Height = Height, MarqueeAnimationsOverride = false };
            window.SetColors(CoverColors.Neutral, animate: false);
            window.Render(Frame(ruby), new AppSettings { BarFontSize = 17 });
            var root = LayOut(window);

            Assert.True(window.OriginalRuby.Trimmed);
            Assert.EndsWith("…", window.OriginalRuby.Layout[^1].Base);
            Assert.Equal("", window.OriginalRuby.Layout[^1].Reading);

            var text = Bounds(window.OriginalRuby, root);
            var column = Bounds(window.TextColumn, root);
            Assert.True(text.Right <= column.Right + 0.5, $"逐词那一行到 {text.Right:F1}，这一栏到 {column.Right:F1}");

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 放不下时整句连头上的音一起滚：一个词都不截、不接省略号，字按全宽排、只露这一栏那么宽；
    /// 往前走到句尾时，最后一个词的右边正好对上这一栏的右边（「读完停住」）。
    /// </summary>
    [Fact]
    public void 放不下时整句连音一起滚_不截()
    {
        var error = StaThread.Run(() =>
        {
            var chunks = Enumerable.Range(0, 14)
                .SelectMany(_ => new[] { new RubyChunk("夜明け", "yoake"), new RubyChunk("前の", "mae no") })
                .ToList();
            var ruby = new RubyLine(chunks);

            var window = new LyricBarWindow { Width = Width, Height = Height, MarqueeAnimationsOverride = true };
            window.SetColors(CoverColors.Neutral, animate: false);
            window.Render(Frame(ruby), new AppSettings { BarFontSize = 17 });
            var root = LayOut(window);

            Assert.False(window.OriginalRuby.Trimmed);
            Assert.Equal(chunks.Count, window.OriginalRuby.Layout.Count);
            Assert.True(window.OriginalLane.Scrolls);

            var lane = Bounds(window.OriginalLane, root);
            var column = Bounds(window.TextColumn, root);
            Assert.True(lane.Right <= column.Right + 0.5, $"这一行到 {lane.Right:F1}，这一栏到 {column.Right:F1}");

            // 走到头：字的右边 = 这一行的右边。
            window.AdvanceMarqueeForTest(60);
            var text = Bounds(window.OriginalRuby, root);
            Assert.Equal(lane.Right, text.Right, 1);
            Assert.False(window.MarqueeMoving);

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>「喜爱」星挂在原文后面时对着字居中，不是对着「音 + 字」居中（不跳那一条它就比字高出半条音）。</summary>
    [Fact]
    public void 星挂在原文后面时对着字居中()
    {
        var error = StaThread.Run(() =>
        {
            var window = new LyricBarWindow { Width = Width, Height = Height };
            window.SetColors(CoverColors.Neutral, animate: false);
            window.Render(Frame(Ruby), new AppSettings { BarFontSize = 17 });
            window.SetFavorite(FavoriteState.Yes, bloom: false);
            var root = LayOut(window);

            Assert.Same(window.OriginalRow, window.FavoriteButton.Parent);
            var text = Bounds(window.OriginalRuby, root);
            var star = Bounds(window.FavoriteButton, root);
            var baseCenter = text.Top + window.OriginalRuby.RubyBand + (17 * 1.4 / 2);
            Assert.InRange((star.Top + star.Bottom) / 2, baseCenter - 1, baseCenter + 1);

            // 前提：不跳那一条时星比字高出半条音，这个差量得出来，这条才测得到东西。
            Assert.True(window.OriginalRuby.RubyBand / 2 > 2);

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 副歌光拍的是露着的那一种。标罗马音时 OriginalText 是收起来的 —— 还拍它的话原文那份光是空的，
    /// 副歌时只剩译文在亮。
    /// </summary>
    [Fact]
    public void 副歌光拍的是逐词那一行()
    {
        var error = StaThread.Run(() =>
        {
            var window = new LyricBarWindow { Width = Width, Height = Height };
            window.GlowLayer.AnimationsOverride = false;
            window.SetColors(CoverColors.Neutral, animate: false);
            window.Render(Frame(Ruby, chorus: true), new AppSettings { BarFontSize = 17 });
            window.Dissolve.Cancel();
            var root = LayOut(window);

            var glow = window.GlowLayer.ImageBounds(original: true, GlowPart.Near);
            Assert.NotNull(glow);

            // 贴字那圈从音的上沿往外扩，所以它的上边要高过原文那一行的字（音在字上面）。
            var text = Bounds(window.OriginalRuby, root);
            var reach = TextGlowMath.Reach(ChorusNeon.OriginalTubeNear);
            Assert.True(glow.Value.Top <= text.Top + window.OriginalRuby.RubyBand - reach + 0.5,
                $"光的上沿 {glow.Value.Top:F1}，逐词那一行 {text.Top:F1}（音高 {window.OriginalRuby.RubyBand:F1}）");

            window.Close();
        });

        Assert.Null(error);
    }
}
