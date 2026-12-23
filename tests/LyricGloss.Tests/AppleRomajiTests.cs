using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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

// 这个文件里的日文句子与罗马音都是自己写的占位句，不是任何歌的歌词。

/// <summary>
/// Apple Music 1.1792 起写的 <c>syllable-lyrics*.json</c>（新的 JSON 外壳）与里面那份 Apple 自己的罗马音（transliteration）。
///
/// 守的是两件「错了不会当场报错」的事：新外壳不认的话「读取 Apple Music 的段落标注」整个静默失效（2026-11-08 到 11-24 就是这样）；
/// 罗马音挂错行、或者混进指纹，译文与档案会整体错位。
/// </summary>
public class AppleSyllableLyricsTests
{
    private static readonly TtmlFixture.Div[] Song =
    [
        new("Verse", "tok a1", "tok a2"),
        new("Chorus", "tok c1", "tok c2"),
    ];

    private static readonly string?[] Romaji = ["roma a1", "roma a2", "roma c1", "roma c2"];

    private static AppleTtmlDocument ParseOk(byte[] json)
    {
        var doc = AppleTtml.Parse(json, out var status);
        Assert.Equal(AppleTtmlStatus.Ok, status);
        Assert.NotNull(doc);
        return doc;
    }

    /// <summary>新外壳里的 TTML 与旧外壳里的同一份逐字相同：行、指纹、段落、时刻都一样。</summary>
    [Fact]
    public void 新格式的外壳解析出与旧格式相同的结构()
    {
        var ttml = TtmlFixture.Ttml(Song);
        var legacy = ParseOk(TtmlFixture.Json(ttml));
        var syllable = ParseOk(TtmlFixture.SyllableJson(ttml, "1440000001"));

        Assert.Equal("1440000001", syllable.LyricsId);
        Assert.Equal(legacy.Lines, syllable.Lines);
        Assert.Equal(legacy.Structure.Fingerprint, syllable.Structure.Fingerprint);
        Assert.Equal(legacy.Structure.Parts, syllable.Structure.Parts);
        Assert.Equal(legacy.Structure.Begins, syllable.Structure.Begins);
        Assert.Equal(LyricSnapshot.ComputeFingerprint((IReadOnlyList<string>)TtmlFixture.LinesOf(Song)), syllable.Structure.Fingerprint);
    }

    [Theory]
    [InlineData("""{"data":[]}""")]
    [InlineData("""{"data":[{"id":"1","type":"syllable-lyrics"}]}""")]
    [InlineData("""{"data":[{"id":"1","attributes":null}]}""")]
    [InlineData("""{"data":[{"id":"1","attributes":{"ttmlLocalizations":null}}]}""")]
    [InlineData("""{"errors":[{"status":"404"}]}""")]
    public void 新格式里没有TTML算没有歌词(string json)
    {
        Assert.Null(AppleTtml.Parse(System.Text.Encoding.UTF8.GetBytes(json), out var status));
        Assert.Equal(AppleTtmlStatus.NoLyrics, status);
    }

    [Theory]
    [InlineData("""{"data":{"id":"1"}}""")]
    [InlineData("""{"data":["x"]}""")]
    [InlineData("""{"data":[{"attributes":[1]}]}""")]
    [InlineData("""{"data":[{"attributes":{"ttmlLocalizations":42}}]}""")]
    [InlineData("""{"data":[{"attributes":{"ttmlLocalizations":"<tt""")]
    public void 新格式的形状不对返回null不抛(string json)
    {
        Assert.Null(AppleTtml.Parse(System.Text.Encoding.UTF8.GetBytes(json), out var status));
        Assert.Equal(AppleTtmlStatus.Malformed, status);
    }

    /// <summary>
    /// ja-Latn 那份按 itunes:key 逐行对上；缺的行是 null。罗马音不进结构、不改指纹 —— 指纹只由原文决定。
    /// </summary>
    [Fact]
    public void 日文罗马字按key逐行对上_不进指纹()
    {
        string?[] partial = ["roma a1", null, "roma c1", "roma c2"];
        var with = ParseOk(TtmlFixture.SyllableJson(TtmlFixture.Ttml(Song, romaji: partial)));
        var without = ParseOk(TtmlFixture.SyllableJson(TtmlFixture.Ttml(Song)));

        Assert.NotNull(with.Romaji);
        Assert.Equal(partial, with.Romaji.Lines);
        Assert.Equal(3, with.Romaji.Present);
        Assert.Null(without.Romaji);
        Assert.Equal(without.Structure.Fingerprint, with.Structure.Fingerprint);
        Assert.Equal(without.Lines, with.Lines);
    }

    /// <summary>
    /// 本机见过的另外三种 transliteration（给英文歌标的片假名、日文片假名、拼音）都不要：歌词条上标的是日文的罗马音。
    /// 片假名那两种本身也过不了「是罗马字」那道。
    /// </summary>
    [Theory]
    [InlineData("en-Kana")]
    [InlineData("ja-Kana")]
    [InlineData("zh-Latn-pinyin")]
    [InlineData("ja")]
    public void 别的书写系统的transliteration不要(string lang)
    {
        var doc = ParseOk(TtmlFixture.SyllableJson(TtmlFixture.Ttml(Song, romaji: Romaji, romajiLang: lang)));
        Assert.Null(doc.Romaji);
    }

    [Theory]
    [InlineData("ja-Latn", true)]
    [InlineData("JA-latn", true)]
    [InlineData("ja-Latn-hepburn", true)]
    [InlineData("ja-JP", false)]
    [InlineData("en-Latn", false)]
    [InlineData(null, false)]
    public void 日文罗马字的语言标签(string? lang, bool expected) => Assert.Equal(expected, AppleTtml.IsRomajiLanguage(lang));

    /// <summary>p 上没有 key、或者 key 重了：不知道哪句对哪句，整份不要（不按位置猜）。</summary>
    [Fact]
    public void key缺了或者重了整份不要()
    {
        var ttml = TtmlFixture.Ttml(Song, romaji: Romaji);
        var missing = ttml.Replace(" itunes:key=\"L2\"", string.Empty, StringComparison.Ordinal);
        var duplicated = ttml.Replace("itunes:key=\"L2\"", "itunes:key=\"L1\"", StringComparison.Ordinal);

        Assert.NotEqual(ttml, missing);
        Assert.NotEqual(ttml, duplicated);
        Assert.Null(ParseOk(TtmlFixture.SyllableJson(missing)).Romaji);
        Assert.Null(ParseOk(TtmlFixture.SyllableJson(duplicated)).Romaji);
        Assert.NotNull(ParseOk(TtmlFixture.SyllableJson(ttml)).Romaji);
    }

    /// <summary>逐词计时的歌 text 里是一串 span：与 p 一样把文本节点拼起来。</summary>
    [Fact]
    public void 逐词计时的罗马音按span拼起来()
    {
        var ttml = TtmlFixture.Ttml(Song, romaji: Romaji).Replace(
            "<text for=\"L1\">roma a1</text>",
            "<text for=\"L1\"><span begin=\"00:00.500\" end=\"00:01.000\">roma</span> <span begin=\"00:01.000\" end=\"00:02.000\">a1</span></text>",
            StringComparison.Ordinal);

        var doc = ParseOk(TtmlFixture.SyllableJson(ttml));
        Assert.Equal("roma a1", doc.Romaji![0]);
    }
}

public class AppleRomajiTests
{
    [Theory]
    [InlineData("ai・jou・hyou・gen", true)]
    [InlineData("kon'ya kimi to", true)]
    [InlineData("[saa hayaku]", true)]
    [InlineData("きみのこえ", false)]
    [InlineData("キミノコエ", false)]
    [InlineData("kimi no 声", false)]
    [InlineData("？！", false)]
    [InlineData("", false)]
    public void 是不是一段罗马字(string text, bool expected) => Assert.Equal(expected, AppleRomaji.IsRomaji(text));

    [Fact]
    public void 不是罗马字的行当没有_一行都没有就是null()
    {
        var romaji = AppleRomaji.Create([" kimi no koe ", "きみ", null, "  "]);
        Assert.NotNull(romaji);
        Assert.Equal(["kimi no koe", null, null, null], romaji.Lines);
        Assert.Equal(1, romaji.Present);

        Assert.Null(AppleRomaji.Create(["きみ", null]));
        Assert.Null(AppleRomaji.Create([]));
    }

    /// <summary>缓存键用的 Stamp：同样的内容每次都一样（实时快照每拍造一份新的），换一行、挪一行都不一样。</summary>
    [Fact]
    public void 同样的内容Stamp相同_挪一行就不同()
    {
        var a = AppleRomaji.Create(["kimi", null, "mada"])!;
        var b = AppleRomaji.Create(["kimi", null, "mada"])!;
        var shifted = AppleRomaji.Create([null, "kimi", "mada"])!;
        var changed = AppleRomaji.Create(["kimi", null, "made"])!;

        Assert.Equal(a.Stamp, b.Stamp);
        Assert.NotEqual(0, a.Stamp);
        Assert.NotEqual(a.Stamp, shifted.Stamp);
        Assert.NotEqual(a.Stamp, changed.Stamp);
    }
}

/// <summary>
/// UIA 一次 FindAll 拿回来的元素（行与挂在行上的罗马音按文档顺序混在一起）怎么拼成快照（<see cref="LyricLineAssembler"/>）。
/// 罗马音挂错一行，或者被当成一行，行号就整体错位、译文贴错行 —— 而且什么都不报。
/// </summary>
public class LyricLineAssemblerTests
{
    private const string Line = "LineContainer";
    private const string Pron = "LinePronunciationTextBlock";

    private static readonly LyricSelectors Selectors = LyricSelectors.Default;

    private static LyricElement E(string id, string name, int row, bool below = true) =>
        new(id, name, id == Pron
            ? new Rect(100, (row * 50) + (below ? 26 : -14), 200, 14)
            : new Rect(100, row * 50, 300, 24));

    private static LyricSnapshot Assemble(IReadOnlyList<LyricElement> elements, out int issues) =>
        LyricLineAssembler.Assemble(elements, Selectors, new Rect(0, 0, 600, 800), DateTimeOffset.UtcNow, out issues);

    [Fact]
    public void 罗马音挂到前一行上_不算行_不进指纹也不送去翻译()
    {
        var snapshot = Assemble(
        [
            E(Line, "君の声", 0), E(Pron, "kimi no koe", 0),
            E(Line, "I love you", 1),
            E(Line, "まだ遠い", 2), E(Pron, "mada tooi", 2),
        ], out var issues);

        Assert.Equal(0, issues);
        Assert.Equal(["君の声", "I love you", "まだ遠い"], snapshot.Lines.Select(l => l.Text));
        Assert.Equal([0, 1, 2], snapshot.Lines.Select(l => l.Index));
        Assert.Equal(["君の声", "I love you", "まだ遠い"], snapshot.ToTextArray());
        Assert.Equal(LyricSnapshot.ComputeFingerprint((IReadOnlyList<string>)["君の声", "I love you", "まだ遠い"]), snapshot.DocFingerprint);

        Assert.NotNull(snapshot.Romaji);
        Assert.Equal(["kimi no koe", null, "mada tooi"], snapshot.Romaji.Lines);

        // 平移、换高亮行之后还带着（拖窗口的快路径、像素判高亮都会造新快照）。
        Assert.Same(snapshot.Romaji, snapshot.Translate(5, 5).Romaji);
        Assert.Same(snapshot.Romaji, snapshot.WithCurrentIndex(2).Romaji);
    }

    /// <summary>老版本（没有罗马音那个元素）：跟原来一模一样，没有罗马音。</summary>
    [Fact]
    public void 只有行的老版本照旧()
    {
        var snapshot = Assemble([new("Line", "君の声", new Rect(0, 0, 100, 20)), new("Line", "まだ遠い", new Rect(0, 30, 100, 20))], out var issues);

        Assert.Equal(0, issues);
        Assert.Equal(2, snapshot.Lines.Count);
        Assert.Null(snapshot.Romaji);
    }

    [Fact]
    public void 第一行之前的与同一行第二条罗马音丢掉()
    {
        var snapshot = Assemble(
        [
            E(Pron, "orphan", 0),
            E(Line, "君の声", 0), E(Pron, "kimi no koe", 0), E(Pron, "extra", 0),
            E(Line, "まだ遠い", 1),
        ], out var issues);

        Assert.Equal(2, issues);
        Assert.Equal(2, snapshot.Lines.Count);
        Assert.Equal(["kimi no koe", null], snapshot.Romaji!.Lines);
    }

    /// <summary>
    /// Apple Music 把罗马音画在原文底下。哪天顺序反过来（罗马音在前、行在后），「挂到前一行」挂上去的每一条都是下一行的 ——
    /// 只要有一对在屏幕上的位置不对，整份不要。
    /// </summary>
    [Fact]
    public void 罗马音画在原文上方时整份不要()
    {
        var snapshot = Assemble(
        [
            E(Line, "君の声", 0), E(Pron, "mada tooi", 0, below: false),
            E(Line, "まだ遠い", 1), E(Pron, "x", 1),
        ], out var issues);

        Assert.Null(snapshot.Romaji);
        Assert.Equal(2, issues);
        Assert.Equal(2, snapshot.Lines.Count);
    }

    /// <summary>滚出视区的行矩形是空的：判不了上下，不当成「顺序不对」。</summary>
    [Fact]
    public void 屏幕外的不拿来判上下()
    {
        var snapshot = Assemble(
        [
            new(Line, "君の声", Rect.Empty), new(Pron, "kimi no koe", new Rect(0, 0, 10, 10)),
            E(Line, "まだ遠い", 1), E(Pron, "mada tooi", 1),
        ], out _);

        Assert.Equal(["kimi no koe", "mada tooi"], snapshot.Romaji!.Lines);
    }

    /// <summary>不是罗马字的（片假名读音那种）当没有。</summary>
    [Fact]
    public void 不是罗马字的读音当没有()
    {
        var snapshot = Assemble([E(Line, "君の声", 0), E(Pron, "きみのこえ", 0), E(Line, "まだ遠い", 1), E(Pron, "mada tooi", 1)], out _);
        Assert.Equal([null, "mada tooi"], snapshot.Romaji!.Lines);
    }

    // ==================== 逐字歌词：行按钮底下没有 LineContainer（2026-12-05 实测） ====================

    private const string Trans = "TranslationContainer";

    /// <summary>行按钮：名字就是原文，矩形连着底下那行小字（高 50，小字从 30 开始）。</summary>
    private static LyricElement B(string name, int row) => new("", name, new Rect(100, row * 60, 300, 50), IsButton: true);

    /// <summary>按钮底下那行小字（罗马音或翻译），在按钮的下半截里。</summary>
    private static LyricElement U(string id, string text, int row) => new(id, text, new Rect(100, (row * 60) + 30, 200, 16));

    private static LyricSnapshot Assemble(IReadOnlyList<LyricElement> elements, out int issues, out LyricLayout layout) =>
        LyricLineAssembler.Assemble(elements, Selectors, new Rect(0, 0, 600, 800), DateTimeOffset.UtcNow, out issues, out layout);

    /// <summary>
    /// 逐字歌词：唱到哪个字哪个字变深。Apple Music 的行按钮底下没有 LineContainer，按行 id 一个都找不到 ——
    /// 日志「行数=0 高亮=-1 指纹=」，歌词条只剩曲名。现在按按钮的名字读；第一个名字是空的按钮是前奏的「•••」，不是行。
    /// 指纹按原文算，与逐行歌词同一个函数 —— 档案、译文表、Apple 缓存的采信闸都按它认。
    /// </summary>
    [Fact]
    public void 逐字歌词按行按钮的名字读_前奏的空按钮不是行()
    {
        var snapshot = Assemble(
        [
            B("", 0),
            B("君の声が聞こえる", 1), U(Trans, "kimi no koe ga kikoeru", 1),
            B("まだ遠い夜の中で", 2), U(Trans, "mada tooi yoru no naka de", 2),
            B("星が流れた", 3), U(Trans, "hoshi ga nagareta", 3),
        ], out var issues, out var layout);

        string[] texts = ["君の声が聞こえる", "まだ遠い夜の中で", "星が流れた"];
        Assert.Equal(LyricLayout.Buttons, layout);
        Assert.Equal(0, issues);
        Assert.Equal(texts, snapshot.Lines.Select(l => l.Text));
        Assert.Equal([0, 1, 2], snapshot.Lines.Select(l => l.Index));
        Assert.Equal(texts, snapshot.ToTextArray());
        Assert.Equal(LyricSnapshot.ComputeFingerprint((IReadOnlyList<string>)texts), snapshot.DocFingerprint);
        Assert.All(snapshot.Lines, l => Assert.False(l.IsCurrent));

        // 整首看起来是日文罗马字：当罗马音挂上去，不算行。
        Assert.NotNull(snapshot.Romaji);
        Assert.Equal(["kimi no koe ga kikoeru", "mada tooi yoru no naka de", "hoshi ga nagareta"], snapshot.Romaji.Lines);

        // 按钮的矩形连着底下那行小字：裁到小字上沿（像素判高亮量的是原文那一截）。
        Assert.Equal(new Rect(100, 60, 300, 30), snapshot.Lines[0].Rect);
    }

    /// <summary>
    /// 鼠标一放到歌词面板上，面板的滚动条就出来了，它的四个 RepeatButton 也是 Button、也在面板底下（2026-12-05 日志 + 档案：
    /// 58 行的歌读成 62 行，多出来的四行是「垂直小幅下降 / 垂直大幅下降 / 垂直大幅增长 / 垂直小幅增长」，接在最后一行后面）。
    /// 错了不报错：指纹换成另一份，副歌标注、逐字时刻、罗马音全对不上 —— 同一句在悬停时红白来回翻，时间轴学习器每次被重置，
    /// 还落一份带着这四个名字的档案。所以有 id 的、类名是 RepeatButton 的按钮都不是行，行、指纹、罗马音与没有滚动条时逐位相同。
    /// 两个判据各挡一次（滚动条按钮的 id 与类名没在真机上量过，只要有一样对得上就挡住）。
    /// </summary>
    [Fact]
    public void 悬停时冒出来的滚动条按钮不是行_指纹不变()
    {
        LyricElement[] lyric =
        [
            B("", 0),
            B("君の声が聞こえる", 1), U(Trans, "kimi no koe ga kikoeru", 1),
            B("まだ遠い夜の中で", 2), U(Trans, "mada tooi yoru no naka de", 2),
            B("星が流れた", 3), U(Trans, "hoshi ga nagareta", 3),
        ];
        var without = Assemble(lyric, out _, out _);

        static LyricElement Scroll(string id, string name, string className, int y) =>
            new(id, name, new Rect(580, y, 12, 40), IsButton: true, ClassName: className);

        // 只有 id（类名照抄行按钮的）/ 只有类名（id 是空的）/ 两样都有。
        LyricElement[][] scrollBars =
        [
            [
                Scroll("VerticalSmallDecrease", "垂直小幅下降", "Button", 0), Scroll("VerticalLargeDecrease", "垂直大幅下降", "Button", 40),
                Scroll("VerticalLargeIncrease", "垂直大幅增长", "Button", 80), Scroll("VerticalSmallIncrease", "垂直小幅增长", "Button", 120),
            ],
            [
                Scroll("", "垂直小幅下降", "RepeatButton", 0), Scroll("", "垂直大幅下降", "RepeatButton", 40),
                Scroll("", "垂直大幅增长", "RepeatButton", 80), Scroll("", "垂直小幅增长", "RepeatButton", 120),
            ],
            [
                Scroll("VerticalSmallDecrease", "垂直小幅下降", "RepeatButton", 0), Scroll("VerticalLargeDecrease", "垂直大幅下降", "RepeatButton", 40),
                Scroll("VerticalLargeIncrease", "垂直大幅增长", "RepeatButton", 80), Scroll("VerticalSmallIncrease", "垂直小幅增长", "RepeatButton", 120),
            ],
        ];

        foreach (var bar in scrollBars)
        {
            var with = Assemble([.. lyric, .. bar], out var issues, out var layout);
            Assert.Equal(LyricLayout.Buttons, layout);
            Assert.Equal(0, issues);
            Assert.Equal(without.Lines.Select(l => l.Text), with.Lines.Select(l => l.Text));
            Assert.Equal(without.DocFingerprint, with.DocFingerprint);
            Assert.Equal(without.Romaji!.Lines, with.Romaji!.Lines);
        }
    }

    /// <summary>
    /// 判「指针压着哪一行」要按整个行按钮：Apple Music 的悬停样式按整个按钮改，包括底下那行小字。
    /// 按裁过的矩形判的话，指针压在小字上时哪一行都不算被压着，被改了样式的那一行照样参加墨色深度的比较（代码审查查出来的）。
    /// 平移快路径也要把它一起挪走，否则拖动窗口之后命中区停在原地。
    /// </summary>
    [Fact]
    public void 逐字歌词判悬停按整个行按钮_平移时跟着走()
    {
        var snapshot = Assemble(
        [
            B("", 0),
            B("君の声", 1), U(Trans, "kimi no koe ga kikoeru", 1),
            B("まだ遠い", 2), U(Trans, "mada tooi yoru no naka de", 2),
        ], out _, out _);

        Assert.Equal(new Rect(100, 60, 300, 50), snapshot.Lines[0].HitRect);
        Assert.Equal(0, HighlightDetector.LineAt(snapshot, 250, 75));    // 原文那一截
        Assert.Equal(0, HighlightDetector.LineAt(snapshot, 250, 100));   // 底下那行小字上
        Assert.Equal(1, HighlightDetector.LineAt(snapshot, 250, 160));
        Assert.Equal(-1, HighlightDetector.LineAt(snapshot, 250, 115));  // 两个按钮之间的空隙

        var moved = snapshot.Translate(40, 20);
        Assert.Equal(new Rect(140, 80, 300, 50), moved.Lines[0].HitRect);
        Assert.Equal(new Rect(140, 80, 300, 30), moved.Lines[0].Rect);
        Assert.Equal(0, HighlightDetector.LineAt(moved, 290, 120));

        // 逐行读法不设，按行矩形判（逐位不变的那份输出不受影响）。
        var byLineIds = Assemble([E(Line, "君の声", 0)], out _);
        Assert.True(byLineIds.Lines[0].HitRect.IsEmpty);
    }

    /// <summary>
    /// 逐行歌词（有 LineContainer）里按钮也会被这一次 FindAll 取回来（名字与 LineContainer 逐字相同），
    /// 将来还可能多出 TranslationContainer。这些都必须跳过：行、矩形、指纹、罗马音与加按钮之前**逐位相同** ——
    /// 换了指纹，档案、译文表、时间轴一起对不上。
    /// </summary>
    [Fact]
    public void 逐行歌词里多出来的按钮与翻译容器不改变任何东西()
    {
        LyricElement[] before =
        [
            E(Line, "君の声", 0), E(Pron, "kimi no koe", 0),
            E(Line, "I love you", 1),
            E(Line, "まだ遠い", 2), E(Pron, "mada tooi", 2),
        ];
        LyricElement[] after =
        [
            new("", "", new Rect(100, -60, 300, 50), IsButton: true),
            new("", "君の声", new Rect(100, 0, 300, 50), IsButton: true), E(Line, "君の声", 0), E(Pron, "kimi no koe", 0), new(Trans, "Your voice", new Rect(100, 40, 200, 14)),
            new("", "I love you", new Rect(100, 50, 300, 50), IsButton: true), E(Line, "I love you", 1),
            new("", "まだ遠い", new Rect(100, 100, 300, 50), IsButton: true), E(Line, "まだ遠い", 2), E(Pron, "mada tooi", 2),
        ];

        var expected = Assemble(before, out var expectedIssues);
        var actual = Assemble(after, out var issues, out var layout);

        Assert.Equal(LyricLayout.LineIds, layout);
        Assert.Equal(expectedIssues, issues);
        Assert.Equal(expected.Lines, actual.Lines);
        Assert.Equal(expected.DocFingerprint, actual.DocFingerprint);
        Assert.Equal(expected.Romaji!.Lines, actual.Romaji!.Lines);
    }

    /// <summary>
    /// TranslationContainer 这个名字说明它也可能装着翻译（歌词页右下角的「文A」）。一份英文翻译全是拉丁字母，
    /// 只看「是不是罗马字」会被当成罗马音标在日文头上。整首拆不成日文音节就不用；行照样读、矩形照样裁。
    /// </summary>
    [Fact]
    public void 翻译容器装着英文翻译时不当罗马音()
    {
        var snapshot = Assemble(
        [
            B("君の声が聞こえる", 0), U(Trans, "I can hear your voice", 0),
            B("まだ遠い夜の中で", 1), U(Trans, "Still far away in the night", 1),
            B("星が流れた", 2), U(Trans, "A shooting star fell", 2),
        ], out var issues, out var layout);

        Assert.Equal(LyricLayout.Buttons, layout);
        Assert.Equal(3, snapshot.Lines.Count);
        Assert.Null(snapshot.Romaji);
        Assert.Equal(0, issues);
        Assert.Equal(30, snapshot.Lines[1].Rect.Height);
    }

    /// <summary>简体中文的翻译：不是罗马字，同样不用。</summary>
    [Fact]
    public void 翻译容器装着中文翻译时不当罗马音()
    {
        var snapshot = Assemble(
        [
            B("君の声が聞こえる", 0), U(Trans, "听见你的声音", 0),
            B("まだ遠い夜の中で", 1), U(Trans, "在仍然遥远的夜里", 1),
        ], out _, out _);

        Assert.Equal(2, snapshot.Lines.Count);
        Assert.Null(snapshot.Romaji);
    }

    /// <summary>
    /// 间奏的「•••」按钮（名字是空的）把前一行隔开：它底下冒出来的东西不许挂到间奏之前那一行上 ——
    /// 挂上去就是把别处的读音标在这一句头上。
    /// </summary>
    [Fact]
    public void 间奏按钮之后的小字不挂到前一行上()
    {
        var snapshot = Assemble(
        [
            B("君の声が聞こえる", 0), U(Trans, "kimi no koe ga kikoeru", 0),
            B("", 1), U(Pron, "mada tooi yoru", 1),
            B("まだ遠い夜の中で", 2), U(Trans, "mada tooi yoru no naka de", 2),
        ], out var issues, out _);

        Assert.Equal(2, snapshot.Lines.Count);
        Assert.Equal(1, issues);
        Assert.Equal(["kimi no koe ga kikoeru", "mada tooi yoru no naka de"], snapshot.Romaji!.Lines);
    }

    /// <summary>按钮底下明说是读音的那个（LinePronunciationTextBlock）优先，翻译容器不看。</summary>
    [Fact]
    public void 按钮底下有明说的读音时用它()
    {
        var snapshot = Assemble(
        [
            B("君の声", 0), U(Pron, "kimi no koe", 0), new(Trans, "Your voice", new Rect(100, 48, 200, 10)),
            B("まだ遠い", 1), U(Pron, "mada tooi", 1),
        ], out _, out _);

        Assert.Equal(["kimi no koe", "mada tooi"], snapshot.Romaji!.Lines);
    }

    /// <summary>小字画在原文上方（哪次更新把顺序反过来）：矩形不裁，罗马音整份不要。</summary>
    [Fact]
    public void 逐字歌词的小字在原文上方时不裁也不用()
    {
        var snapshot = Assemble(
        [
            B("君の声が聞こえる", 0), new(Trans, "kimi no koe ga kikoeru", new Rect(100, 2, 200, 14)),
            B("まだ遠い夜の中で", 1), new(Trans, "mada tooi yoru no naka de", new Rect(100, 62, 200, 14)),
        ], out var issues, out _);

        Assert.Null(snapshot.Romaji);
        Assert.Equal(2, issues);
        Assert.Equal(50, snapshot.Lines[0].Rect.Height);
    }

    /// <summary>
    /// 实测（2026-12-05）：逐词计时的歌，按钮名字比 TTML 多出来几个字符，正好在一个音节（span）里的字与字之间 ——
    /// Apple Music 为逐字动画插的分隔符。不去掉的话指纹对不上本机缓存里同一首的 TTML（段落标注、罗马音、补时间轴都按指纹认），
    /// 而且什么都不报。表情符号的零宽连字是字的一部分，留着；逐行歌词的 LineContainer 名字原样不动（档案与译文表按它的指纹认）。
    /// </summary>
    [Fact]
    public void 按钮名字里的零宽分隔符去掉_表情符号的连字留着()
    {
        Assert.Equal("君の声", LyricLineAssembler.ButtonText("君\u200Bの\u200B声"));
        Assert.Equal("まだ遠い", LyricLineAssembler.ButtonText("ま\u2060だ\u00AD遠\uFEFFい\u200C"));
        Assert.Equal("家族", LyricLineAssembler.ButtonText("家\u200D族"));
        var family = "\U0001F468\u200D\U0001F469\u200D\U0001F467";
        Assert.Equal("家族" + family, LyricLineAssembler.ButtonText("家\u200B族" + family));

        var snapshot = Assemble([B("君\u200Bの\u200B声", 0), B("まだ遠い", 1)], out _, out _);
        Assert.Equal(["君の声", "まだ遠い"], snapshot.Lines.Select(l => l.Text));
        Assert.Equal(LyricSnapshot.ComputeFingerprint((IReadOnlyList<string>)["君の声", "まだ遠い"]), snapshot.DocFingerprint);

        var byLineIds = Assemble([E(Line, "君\u200Bの声", 0)], out _);
        Assert.Equal("君\u200Bの声", byLineIds.Lines[0].Text);

        // 波斯语、僧伽罗语里 ZWNJ / ZWJ 是字的一部分（Apple 的 TTML 里也带着）：挨着这些文字时原样留着，
        // 同一个名字里日文字之间的分隔符照样去掉。
        const string persian = "\u0645\u06CC\u200C\u062E\u0648\u0627\u0647\u0645";
        const string sinhala = "\u0DC1\u0DCA\u200D\u0DBB\u0DD3";
        Assert.Equal(persian, LyricLineAssembler.ButtonText(persian));
        Assert.Equal(sinhala, LyricLineAssembler.ButtonText(sinhala));
        Assert.Equal("君の" + persian, LyricLineAssembler.ButtonText("君\u200Bの" + persian));
        Assert.Equal("家族" + sinhala, LyricLineAssembler.ButtonText("家\u200D族" + sinhala));
    }

    /// <summary>面板底下一个行都没有（只有前奏按钮）：没有行，不是一份空歌词的快照。</summary>
    [Fact]
    public void 只有前奏按钮时没有行()
    {
        var snapshot = Assemble([B("", 0), new("WritersTextBlock", "作词：x", new Rect(0, 0, 10, 10))], out _, out var layout);

        Assert.Equal(LyricLayout.None, layout);
        Assert.False(snapshot.HasLyrics);
    }
}

/// <summary>
/// 在这台机器上 Apple Music 本机缓存的真实 TTML 上量那道闸（<see cref="AppleRomaji.LooksLikeJapaneseRomaji"/>）。
/// **只在设了 <c>LYRICGLOSS_REAL_APPLE_CACHE=1</c> 时跑**，只读白名单里的歌词文件，输出只有计数。
///
/// 起因（2026-12-05）：逐字歌词那种结构里每一行按钮下面的 <c>TranslationContainer</c>，与缓存里同一首 <c>en-US</c> 翻译逐行哈希相同 ——
/// 装的是**英文翻译**，不是罗马音。要求：每一份拉丁字母写的翻译整首都过不了闸；<c>ja-Latn</c> 的罗马音绝大多数过得了
/// （过不了的退回缓存或词典的读音，错在安全的一侧）。
/// </summary>
public class JapaneseRomajiGateRealCacheTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public JapaneseRomajiGateRealCacheTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;

    [Fact]
    public void 真实缓存里的英文翻译一份都过不了闸()
    {
        if (Environment.GetEnvironmentVariable("LYRICGLOSS_REAL_APPLE_CACHE") != "1")
        {
            _output.WriteLine("跳过：未设 LYRICGLOSS_REAL_APPLE_CACHE=1");
            return;
        }

        var roots = AppleLyricsCache.FindCacheRoots();
        Assert.NotEmpty(roots);

        int translations = 0, translationsPassed = 0, romaji = 0, romajiPassed = 0;
        var langs = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in AppleLyricsCache.EnumerateLyricFiles(roots))
        {
            if (!AppleLyricsCache.IsLyricFileName(file.Name)) continue;
            var ttml = ReadTtml(file.FullName);
            if (ttml is null) continue;

            System.Xml.Linq.XDocument document;
            try
            {
                document = System.Xml.Linq.XDocument.Parse(ttml);
            }
            catch (System.Xml.XmlException)
            {
                continue;
            }

            foreach (var block in document.Descendants().Where(e => e.Name.LocalName is "translation" or "transliteration"))
            {
                var lang = block.Attributes().FirstOrDefault(a => a.Name.LocalName == "lang")?.Value ?? "";
                var lines = block.Elements().Where(e => e.Name.LocalName == "text").Select(e => (string?)string.Concat(e.DescendantNodes().OfType<System.Xml.Linq.XText>().Select(t => t.Value))).ToList();
                if (lines.Count == 0) continue;

                var passed = AppleRomaji.LooksLikeJapaneseRomaji(lines);
                var key = block.Name.LocalName + ":" + lang;
                langs[key] = langs.GetValueOrDefault(key) + 1;
                if (block.Name.LocalName == "transliteration")
                {
                    if (!AppleTtml.IsRomajiLanguage(lang)) continue;
                    romaji++;
                    if (passed) romajiPassed++;
                }
                else if (lines.Any(l => l is not null && AppleRomaji.IsRomaji(l)))
                {
                    translations++;
                    if (passed) translationsPassed++;
                }
            }
        }

        _output.WriteLine($"拉丁字母的翻译 {translations} 份，过闸 {translationsPassed}；ja-Latn 罗马音 {romaji} 份，过闸 {romajiPassed}");
        foreach (var (key, count) in langs) _output.WriteLine($"  {key} {count}");

        Assert.True(translations > 0, "缓存里一份拉丁字母的翻译都没有，这条什么也没量");
        Assert.Equal(0, translationsPassed);
        Assert.True(romaji == 0 || romajiPassed * 10 >= romaji * 8, $"罗马音过闸太少：{romajiPassed}/{romaji}");
    }

    private static string? ReadTtml(string path)
    {
        try
        {
            using var stream = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete);
            if (stream.Length > 1024 * 1024) return null;
            using var json = System.Text.Json.JsonDocument.Parse(stream);
            var root = json.RootElement;
            if (root.TryGetProperty("ttml", out var legacy)) return legacy.GetString();
            if (root.TryGetProperty("data", out var data) && data.ValueKind == System.Text.Json.JsonValueKind.Array && data.GetArrayLength() > 0
                && data[0].TryGetProperty("attributes", out var attributes)
                && attributes.TryGetProperty("ttmlLocalizations", out var localized))
            {
                return localized.GetString();
            }
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
        }

        return null;
    }
}

/// <summary>
/// 一整首的小字是日文罗马字，还是一份拉丁字母写的翻译（<see cref="AppleRomaji.LooksLikeJapaneseRomaji"/>）。
/// 分错了的后果不对称：把英文翻译当罗马音，是在日文头上标一串不相干的英文；把罗马音当翻译，只是退回本机缓存或词典的读音。
/// </summary>
public class JapaneseRomajiGateTests
{
    [Fact]
    public void 日文罗马字过()
    {
        Assert.True(AppleRomaji.LooksLikeJapaneseRomaji(
        [
            "kimi no koe ga kikoeru",
            "mada tooi yoru no naka de",
            null,
            "hoshi ga nagareta",
            "itsuka kitto shinjiteru",   // 促音
            "chotto matte tsubasa wo",   // ch / ts / wo
            "shimbun kyou mo",           // m 在 b 前、拗音
        ]));
    }

    [Fact]
    public void 长音的附加符号与中点不影响()
    {
        // 长音词占多数：不先按 FormD 拆掉附加符号的话 ō 会把词切断（ky / t / s / k / m / d 这些碎片拆不成音节），比例掉到 80% 以下。
        Assert.True(AppleRomaji.LooksLikeJapaneseRomaji(["kyō mo tōku", "sō dakara", "kōen de mō", "dōshite", "ai・jou no uta"]));
    }

    /// <summary>Apple 的罗马音里夹着几个英文词（照原样保留）：少数几个不碍事。</summary>
    [Fact]
    public void 夹着少数英文词照样过()
    {
        Assert.True(AppleRomaji.LooksLikeJapaneseRomaji(
        [
            "baby kimi no koe ga kikoeru",
            "mada tooi yoru no naka de",
            "hoshi ga nagareta sora ni",
            "itsumo soba ni ite",
        ]));
    }

    [Fact]
    public void 英文翻译不过()
    {
        Assert.False(AppleRomaji.LooksLikeJapaneseRomaji(
        [
            "I can hear your voice",
            "Still far away in the night",
            "A shooting star fell",
            "Do you remember me",
            "Go home and sleep",
        ]));
    }

    [Fact]
    public void 中文翻译与太短的不过()
    {
        // 罗马字那几行词数够、音节比例也够，只是只占一半的行：只能靠「≥ 90% 的行是罗马字」那道拦下。
        Assert.False(AppleRomaji.LooksLikeJapaneseRomaji(["听见你的声音", "在仍然遥远的夜里", "kimi no koe ga kikoeru", "mada tooi yoru"]));
        // 门槛上：9 行罗马字 + 1 行中文（正好 90%）过，8 + 2 不过。
        var romaji = Enumerable.Repeat("kimi no koe ga kikoeru", 9).ToList();
        Assert.True(AppleRomaji.LooksLikeJapaneseRomaji([.. romaji, "听见你的声音"]));
        Assert.False(AppleRomaji.LooksLikeJapaneseRomaji([.. romaji.Take(8), "听见你的声音", "在仍然遥远的夜里"]));

        // 太短（不到 6 个词）、空的不过。
        Assert.False(AppleRomaji.LooksLikeJapaneseRomaji(["kimi no koe"]));
        Assert.False(AppleRomaji.LooksLikeJapaneseRomaji([null, " "]));
    }

    /// <summary>
    /// 一行连写的拟声词（「Nanana…aah」）原来能把采集线程卡死：音节的正则里拨音 n 与「n + 元音」两种拆法重叠，
    /// 结尾对不上时回溯 2^k 次（k = 30 约 6 分钟），而这里每拍都跑。现在每个位置只有一种拆法，几十个「na」也是线性的。
    /// 20 行各带一个 k = 40 的词：改之前（哪怕挂着 50ms 的超时兜底）要 1 秒以上，改之后几毫秒。
    /// </summary>
    [Fact]
    public void 连写的拟声词不会让判断卡住()
    {
        var word = string.Concat(Enumerable.Repeat("na", 40));
        var lines = Enumerable.Range(0, 20).Select(_ => "Ah " + char.ToUpperInvariant(word[0]) + word[1..] + "aah yeah").ToList();

        AppleRomaji.IsMoraWord("warmup");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        AppleRomaji.LooksLikeJapaneseRomaji(lines);
        Assert.False(AppleRomaji.IsMoraWord(word + "h"));
        watch.Stop();

        Assert.True(watch.ElapsedMilliseconds < 300, $"用了 {watch.ElapsedMilliseconds}ms");
        Assert.True(AppleRomaji.IsMoraWord(word));
    }

    /// <summary>
    /// 去掉重叠之后认出来的词一个不变：拨音 n 在辅音前、在词尾、在 n 前，「n + 元音」「ny + 元音」都还认得。
    /// </summary>
    [Theory]
    [InlineData("kimi", true)]
    [InlineData("shimbun", true)]
    [InlineData("kitte", true)]
    [InlineData("matcha", true)]
    [InlineData("konnichiwa", true)]
    [InlineData("shinya", true)]
    [InlineData("hon", true)]
    [InlineData("kinen", true)]
    [InlineData("tsunagu", true)]
    [InlineData("nyan", true)]
    [InlineData("onna", true)]
    [InlineData("sanpo", true)]
    [InlineData("ninja", true)]
    [InlineData("minna", true)]
    [InlineData("zenin", true)]
    [InlineData("senpai", true)]
    [InlineData("ryokan", true)]
    [InlineData("hannya", true)]
    [InlineData("n", true)]
    [InlineData("the", false)]
    [InlineData("and", false)]
    [InlineData("love", false)]
    [InlineData("my", false)]
    [InlineData("nh", false)]
    public void 去掉重叠之后认出来的词不变(string word, bool expected)
    {
        Assert.Equal(expected, AppleRomaji.IsMoraWord(word));
    }
}

/// <summary>
/// 把 Apple 的整句罗马音分到词典切出的每个词头上（<see cref="AppleRomajiAligner"/>）。
/// 分对了：读音换成 Apple 的、位置照旧逐词；分不准：整句放（不显示词典猜的读音）；Apple 没给：调用方用词典。
/// </summary>
public class AppleRomajiAlignerTests
{
    private static RubyLine Dict(params (string Base, string Reading)[] chunks) =>
        new([.. chunks.Select(c => new RubyChunk(c.Base, c.Reading))]);

    private static string[] Readings(RubyLine line) => [.. line.Chunks.Select(c => c.Reading)];

    private static string[] Bases(RubyLine line) => [.. line.Chunks.Select(c => c.Base)];

    /// <summary>
    /// 四个汉字用「・」隔开，词典把最后一个字单独读成了训读；Apple 读的是音读。
    /// 读错的那个被两边读对的词夹着，归它的片段是定死的 —— 照样逐词放，换成 Apple 的。
    /// </summary>
    [Fact]
    public void 中点隔开的四个字_词典读错的那个换成Apple的()
    {
        var dictionary = Dict(("星・", "hoshi"), ("夢・", "yume"), ("光・", "hikari"), ("現", "utsutsu"));

        var aligned = AppleRomajiAligner.Align("星・夢・光・現", dictionary, "hoshi・yume・hikari・gen");

        Assert.NotNull(aligned);
        Assert.False(aligned.IsWhole);
        Assert.Equal(["星・", "夢・", "光・", "現"], Bases(aligned));
        Assert.Equal(["hoshi", "yume", "hikari", "gen"], Readings(aligned));
    }

    [Fact]
    public void 一个词里的几段连着放_助词跟着它的词()
    {
        var dictionary = Dict(("夜明け", "yoake"), ("前の", "mae no"), ("街を", "machi wo"), ("歩いて", "aruite"));

        var aligned = AppleRomajiAligner.Align("夜明け前の街を歩いて", dictionary, "yoake mae no machi o aruite");

        Assert.Equal(["yoake", "mae no", "machi o", "aruite"], Readings(aligned!));
    }

    /// <summary>
    /// 长音抹平之后「egao o｜oboete」与「egao｜o oboete」一样好（o 和 oboete 的 o 并成了一个）。
    /// 平局要按原样的字母打破：を 读的 o 跟着前一个词。
    /// </summary>
    [Fact]
    public void 助词o不会被挤到下一个词头上()
    {
        var dictionary = Dict(("笑顔を", "egao wo"), ("覚えて", "oboete"));

        var aligned = AppleRomajiAligner.Align("笑顔を覚えて", dictionary, "egao o oboete");

        Assert.Equal(["egao o", "oboete"], Readings(aligned!));
    }

    /// <summary>
    /// 相邻两个词都读错了（歌里的特殊读法），但它们之间有一个两边都认的助词（mo）：分界定得住，照样逐词放。
    /// </summary>
    [Fact]
    public void 相邻两个读错的词有助词隔着照样逐词放()
    {
        var dictionary = Dict(("空も", "sora mo"), ("剣も", "ken mo"), ("永久の", "eikyuu no"), ("夢も", "yume mo"));

        var aligned = AppleRomajiAligner.Align("空も剣も永久の夢も", dictionary, "sora mo tsurugi mo towa no yume mo");

        Assert.NotNull(aligned);
        Assert.False(aligned.IsWhole);
        Assert.Equal(["sora mo", "tsurugi mo", "towa no", "yume mo"], Readings(aligned));
    }

    /// <summary>相邻两个读错的词之间没有能认的东西：中间那几段怎么分是猜的 —— 整句放，不猜。</summary>
    [Fact]
    public void 相邻两个读错的词分不准时整句放()
    {
        var dictionary = Dict(("空も", "sora mo"), ("剣", "ken"), ("永久", "eikyuu"), ("夢も", "yume mo"));

        var aligned = AppleRomajiAligner.Align("空も剣永久夢も", dictionary, "sora mo tsuru gi to wa yume mo");

        Assert.NotNull(aligned);
        Assert.True(aligned.IsWhole);
        Assert.Equal("空も剣永久夢も", aligned.Text);
        Assert.Equal("sora mo tsuru gi to wa yume mo", aligned.Chunks[0].Reading);
    }

    /// <summary>整句对不上（比如 Apple 那句其实是另一句的读音）：整句放，不硬分。</summary>
    [Fact]
    public void 整句差太多时整句放()
    {
        var dictionary = Dict(("夜明け", "yoake"), ("前の", "mae no"), ("街を", "machi wo"), ("歩いて", "aruite"));

        var aligned = AppleRomajiAligner.Align("夜明け前の街を歩いて", dictionary, "kimi no koe ga mada kikoeru");

        Assert.True(aligned!.IsWhole);
    }

    /// <summary>Apple 一段跨了词典的两个词（词典切开了、Apple 写成一个词）：两个词并成一组。</summary>
    [Fact]
    public void Apple一段跨了两个词时并成一组()
    {
        var dictionary = Dict(("生き", "iki"), ("急いでも", "isoide mo"), ("いいよ", "ii yo"));

        var aligned = AppleRomajiAligner.Align("生き急いでもいいよ", dictionary, "ikiisoidemo ii yo");

        Assert.Equal(["生き急いでも", "いいよ"], Bases(aligned!));
        Assert.Equal(["ikiisoidemo", "ii yo"], Readings(aligned!));
    }

    /// <summary>句子里夹着的英文：Apple 原样照抄，配给那个英文词，但不在英文头上再写一遍。标点不写进读音。</summary>
    [Fact]
    public void 英文词不标_标点不进读音()
    {
        var dictionary = Dict(("Hello ", ""), ("夢の", "yume no"), ("中？", "naka"));

        var aligned = AppleRomajiAligner.Align("Hello 夢の中？", dictionary, "Hello yume no naka?");

        Assert.Equal(["", "yume no", "naka"], Readings(aligned!));
        Assert.Equal("Hello 夢の中？", aligned!.Text);
    }

    [Fact]
    public void 词典切不出时整句放()
    {
        var aligned = AppleRomajiAligner.Align("\"夢の中\"", null, "\"yume no naka\"");

        Assert.NotNull(aligned);
        Assert.True(aligned.IsWhole);
        Assert.Equal("\"夢の中\"", aligned.Text);
        Assert.Equal("\"yume no naka\"", aligned.Chunks[0].Reading);
    }

    /// <summary>Apple 这一句不是罗马字、或者没有：返回 null，调用方用词典。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ゆめのなか")]
    [InlineData("？")]
    public void Apple没给罗马字时返回null(string? apple) =>
        Assert.Null(AppleRomajiAligner.Align("夢の中", Dict(("夢の", "yume no"), ("中", "naka")), apple));

    [Fact]
    public void 整句那种与逐词那种不相等()
    {
        Assert.NotEqual(RubyLine.Whole("夢", "yume"), new RubyLine([new RubyChunk("夢", "yume")]));
        Assert.Equal(RubyLine.Whole("夢", "yume"), RubyLine.Whole("夢", "yume"));
    }

    /// <summary>
    /// 真的系统分词器 + Apple 格式的罗马音（端到端）：「・」隔开的四个字，不管词典把最后一个字读成什么，头上都是 Apple 的。
    /// 系统组件没了（Analyze 返回 null）时这条也成立：整句放。
    /// </summary>
    [Fact]
    public void 系统分词器加Apple罗马音_中点隔开的字照样逐词()
    {
        const string line = "星・夢・光・現";
        var words = JapanesePhonetics.Analyze(line);
        var dictionary = words is null ? null : RubyBuilder.Build(line, words);

        var aligned = AppleRomajiAligner.Align(line, dictionary, "hoshi・yume・hikari・gen");

        Assert.NotNull(aligned);
        Assert.Equal(line, aligned.Text);
        if (dictionary is not null && dictionary.Chunks.Count(c => c.Reading.Length > 0) == 4)
        {
            Assert.False(aligned.IsWhole);
            Assert.Equal("gen", aligned.Chunks.Last(c => c.Reading.Length > 0).Reading);
        }
    }
}

/// <summary>整首的罗马音（<see cref="RubySong.For"/>）：Apple 给了的句子用 Apple 的，没给的用词典，判不判日文歌不变。</summary>
public class RubySongAppleTests
{
    private static IReadOnlyList<PhoneticWord>? Fake(string line) => line switch
    {
        "君の声" => [new("君", "きみ", true), new("の", "の", false), new("声", "こえ", true)],
        "まだ遠い" => [new("まだ", "まだ", true), new("遠い", "とおい", true)],
        "星・現" => [new("星", "ほし", true), new("・", "・", false), new("現", "うつつ", true)],
        _ => null,
    };

    [Fact]
    public void Apple给了的句子用Apple的_没给的用词典_英文句不标()
    {
        string[] lines = ["星・現", "I love you", "君の声", "まだ遠い"];
        var apple = AppleRomaji.Create(["hoshi・gen", "I love you", null, "mada tooi"]);

        var song = RubySong.For(lines, Fake, apple);

        Assert.True(song.IsJapanese);
        Assert.Equal(["hoshi", "gen"], song.Lines[0]!.Chunks.Select(c => c.Reading));
        Assert.Equal(RubyLine.Plain("I love you"), song.Lines[1]);
        Assert.Equal(["kimi no", "koe"], song.Lines[2]!.Chunks.Select(c => c.Reading));
        Assert.Equal(["mada", "tooi"], song.Lines[3]!.Chunks.Select(c => c.Reading));
        Assert.Equal(2, song.FromApple);
        Assert.Equal(0, song.WholeLine);
    }

    /// <summary>分词器整个不可用、Apple 给了：这首照样标，每句整句放（原来这种歌整首不标）。</summary>
    [Fact]
    public void 分词器不可用而Apple给了时整句放()
    {
        string[] lines = ["君の声", "まだ遠い"];
        var song = RubySong.For(lines, _ => null, AppleRomaji.Create(["kimi no koe", "mada tooi"]));

        Assert.True(song.IsJapanese);
        Assert.All(song.Lines, l => Assert.True(l!.IsWhole));
        Assert.Equal(2, song.WholeLine);
        Assert.Equal("kimi no koe", song.Lines[0]!.Chunks[0].Reading);
    }

    /// <summary>判不判日文歌还按假名：中文歌哪怕带着罗马字（拼音）也不标。</summary>
    [Fact]
    public void 中文歌带着拼音也不标()
    {
        var song = RubySong.For(["我爱你", "天空很蓝"], Fake, AppleRomaji.Create(["wo ai ni", "tian kong hen lan"]));

        Assert.False(song.IsJapanese);
        Assert.All(song.Lines, Assert.Null);
    }

    [Fact]
    public void 行数对不上的罗马音不用()
    {
        var song = RubySong.For(["君の声", "まだ遠い"], Fake, AppleRomaji.Create(["x", "y", "z"]));

        Assert.Equal(0, song.FromApple);
        Assert.Equal(["kimi no", "koe"], song.Lines[0]!.Chunks.Select(c => c.Reading));
    }
}

/// <summary>
/// 罗马音表拿到 Apple 的罗马音之后怎么换（<see cref="BarRubyCache"/>）：先按词典的用着，Apple 的到了在后台重算一次；
/// 之后没带罗马音的一拍不降回词典（实时 ↔ 推算来回切时读音会来回跳）。
/// </summary>
public class BarRubyCacheAppleTests
{
    private static readonly string[] Song = ["君の声", "まだ遠い"];

    private static IReadOnlyList<PhoneticWord>? Fake(string line) => line switch
    {
        "君の声" => [new("君", "きみ", true), new("の", "の", false), new("声", "こえ", true)],
        "まだ遠い" => [new("まだ", "まだ", true), new("遠い", "とおい", true)],
        _ => null,
    };

    // 大写只是为了一眼分得出是谁的读音（比较时不分大小写，分到词上的还是同一个位置）。
    private static readonly AppleRomaji One = AppleRomaji.Create(["Kimi no Koe", null])!;
    private static readonly AppleRomaji Both = AppleRomaji.Create(["Kimi no Koe", "Mada Tooi"])!;

    /// <summary>没有（null）时是空数组：断言照样分得出「没标」和「标了什么」。</summary>
    private static string[] Readings(RubyLine? line) => line?.Chunks.Select(c => c.Reading).ToArray() ?? [];

    [Fact]
    public void 拿到Apple的之后重算一次_算完之前照旧显示词典的()
    {
        var pending = new List<Action>();
        var cache = new BarRubyCache(Fake, pending.Add, _ => { });

        cache.Lookup("FP", 2, Song, static s => s, 0);
        pending[0]();
        Assert.Equal(["kimi no", "koe"], Readings(cache.Lookup("FP", 2, Song, static s => s, 0)));

        // Apple 的到了：这一拍还是词典那份（头上那一条不空一拍），排一件重算。
        Assert.Equal(["kimi no", "koe"], Readings(cache.Lookup("FP", 2, Song, static s => s, 0, One)));
        Assert.Equal(2, pending.Count);
        Assert.Equal(["kimi no", "koe"], Readings(cache.Lookup("FP", 2, Song, static s => s, 0, One)));
        Assert.Equal(2, pending.Count);

        pending[1]();
        Assert.Equal(["Kimi no", "Koe"], Readings(cache.Lookup("FP", 2, Song, static s => s, 0, One)));
    }

    [Fact]
    public void 没带罗马音的一拍不降回词典()
    {
        var pending = new List<Action>();
        var cache = new BarRubyCache(Fake, pending.Add, _ => { });

        cache.Lookup("FP", 2, Song, static s => s, 0, One);
        pending[0]();

        Assert.Equal(["Kimi no", "Koe"], Readings(cache.Lookup("FP", 2, Song, static s => s, 0)));
        Assert.Single(pending);
    }

    /// <summary>只往「有罗马音的行更多」的方向升：同一份不重算，少的不换，多的换。</summary>
    [Fact]
    public void 有罗马音的行更多才再升一次()
    {
        var pending = new List<Action>();
        var cache = new BarRubyCache(Fake, pending.Add, _ => { });

        cache.Lookup("FP", 2, Song, static s => s, 1, One);
        pending[0]();
        Assert.Equal(["mada", "tooi"], Readings(cache.Lookup("FP", 2, Song, static s => s, 1, One)));
        Assert.Single(pending);

        Assert.Equal(["mada", "tooi"], Readings(cache.Lookup("FP", 2, Song, static s => s, 1, Both)));
        Assert.Equal(2, pending.Count);
        pending[1]();
        Assert.Equal(["Mada", "Tooi"], Readings(cache.Lookup("FP", 2, Song, static s => s, 1, One)));
        Assert.Equal(2, pending.Count);
    }

    /// <summary>排着的时候又来了一份更好的：先回来的旧那份作废，不把新的盖回去。</summary>
    [Fact]
    public void 排着的时候来了更好的_旧的那份作废()
    {
        var pending = new List<Action>();
        var cache = new BarRubyCache(Fake, pending.Add, _ => { });

        cache.Lookup("FP", 2, Song, static s => s, 1);
        pending[0]();
        cache.Lookup("FP", 2, Song, static s => s, 1, One);
        cache.Lookup("FP", 2, Song, static s => s, 1, Both);
        Assert.Equal(3, pending.Count);

        pending[2]();
        pending[1]();
        Assert.Equal(["Mada", "Tooi"], Readings(cache.Lookup("FP", 2, Song, static s => s, 1)));
    }

    /// <summary>日志只有数字：罗马音也是歌词派生的文字，不进日志。</summary>
    [Fact]
    public void 日志里没有歌词也没有罗马音()
    {
        var pending = new List<Action>();
        var logs = new List<string>();
        var cache = new BarRubyCache(Fake, pending.Add, logs.Add);

        cache.Lookup("0123456789ABCDEF", 2, Song, static s => s, 0, Both);
        pending[0]();

        var log = Assert.Single(logs);
        Assert.Contains("苹果=2", log);
        foreach (var text in Song.Concat(["kimi", "koe", "mada", "tooi", "Kimi", "Koe", "Mada", "Tooi"]))
        {
            Assert.DoesNotContain(text, log);
        }
    }
}

/// <summary>
/// 整句那种（Apple 的罗马音分不到词上）在歌词条上的画法：罗马音整条在上、原文在下，两行都贴左边；
/// 高度与逐词那种一样（BarLayout 的预算不分两种）；放不下各自截。
/// </summary>
public class RubyWholeLineViewTests
{
    private const double Width = 644;
    private const double Height = 134;
    private const string Text = "夜明け前の街を歩いて君の声を探した";

    private static LyricFrame Frame(RubyLine ruby, bool chorus = false) => new(
        new TrackInfo("Nowhere Elevator", "Placeholder Artist", "Placeholder Album"),
        ruby.Text,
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

    /// <summary>
    /// 一个元素里某几行像素最左边的墨迹在哪（离屏渲染，只看 alpha）。罗马音比原文短的时候，居中画的话它的墨迹会从中间开始 ——
    /// 贴左边画的话两行都从 0 附近开始。
    /// </summary>
    private static int LeftmostInk(FrameworkElement element, double top, double bottom)
    {
        var width = (int)Math.Ceiling(element.ActualWidth);
        var height = (int)Math.Ceiling(element.ActualHeight);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);

        var best = int.MaxValue;
        for (var y = Math.Max(0, (int)top); y < Math.Min(height, (int)bottom); y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (pixels[(y * width * 4) + (x * 4) + 3] > 40)
                {
                    best = Math.Min(best, x);
                    break;
                }
            }
        }

        return best;
    }

    [Fact]
    public void 整句那种两行都贴左边_高度与逐词那种一样()
    {
        var error = StaThread.Run(() =>
        {
            var window = new LyricBarWindow { Width = Width, Height = Height };
            window.SetColors(CoverColors.Neutral, animate: false);
            window.Render(Frame(RubyLine.Whole(Text, "yoake mae no machi")), new AppSettings { BarFontSize = 17 });
            LayOut(window);

            var view = window.OriginalRuby;
            Assert.Equal(Visibility.Visible, view.Visibility);
            Assert.Equal(Visibility.Collapsed, window.OriginalText.Visibility);

            var placed = Assert.Single(view.Layout);
            Assert.Equal(Text, placed.Base);
            Assert.Equal("yoake mae no machi", placed.Reading);
            Assert.Equal(0, placed.X);
            Assert.False(view.Trimmed);

            // 高度与逐词那种同一个式子（头上一条 + 原文行高），窗口开着布局取整，差不到一个像素。
            var expected = (17 * 0.56 * 1.2) + 1 + (17 * 1.4);
            Assert.InRange(view.ActualHeight, expected - 1, expected + 1);

            // 罗马音比原文短得多：贴左边画时两行的墨迹都从最左边开始；居中画的话罗马音会从中间开始。
            var rubyLeft = LeftmostInk(view, 0, view.RubyBand);
            var baseLeft = LeftmostInk(view, view.RubyBand, view.ActualHeight);
            Assert.InRange(rubyLeft, 0, 4);
            Assert.InRange(baseLeft, 0, 4);

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 放不下时：系统关了「动画效果」才走截断（两行各自截、不出这一栏）；开着时整句连罗马音一起滚（见下一条）。
    /// 这条与「放不下时滚动」那个分支是分头写的，合并时（2026-11-24）按那边的规矩把截断这条路限定在关了动画时。
    /// </summary>
    [Fact]
    public void 整句那种关了动画时放不下各自截_不出这一栏()
    {
        var error = StaThread.Run(() =>
        {
            var longText = string.Concat(Enumerable.Repeat(Text, 3));
            var longReading = string.Join(' ', Enumerable.Repeat("yoake mae no machi o aruite kimi no koe o sagashita", 3));
            var window = new LyricBarWindow { Width = Width, Height = Height, MarqueeAnimationsOverride = false };
            window.SetColors(CoverColors.Neutral, animate: false);
            window.Render(Frame(RubyLine.Whole(longText, longReading)), new AppSettings { BarFontSize = 17 });
            var root = LayOut(window);

            Assert.True(window.OriginalRuby.Trimmed);
            var text = Bounds(window.OriginalRuby, root);
            var column = Bounds(window.TextColumn, root);
            Assert.True(text.Right <= column.Right + 0.5, $"整句那一行到 {text.Right:F1}，这一栏到 {column.Right:F1}");

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 整句那种放不下时与逐词那种一样：原文与头上那条整句罗马音一起单行滚动（「读完停住」），一个字都不截；
    /// 露出来的只有这一栏那么宽，走到句尾时字的右边对上这一栏的右边。
    /// </summary>
    [Fact]
    public void 整句那种放不下时连音一起滚_不截()
    {
        var error = StaThread.Run(() =>
        {
            var longText = string.Concat(Enumerable.Repeat(Text, 3));
            var longReading = string.Join(' ', Enumerable.Repeat("yoake mae no machi o aruite kimi no koe o sagashita", 3));
            var window = new LyricBarWindow { Width = Width, Height = Height, MarqueeAnimationsOverride = true };
            window.SetColors(CoverColors.Neutral, animate: false);
            window.Render(Frame(RubyLine.Whole(longText, longReading)), new AppSettings { BarFontSize = 17 });
            var root = LayOut(window);

            Assert.False(window.OriginalRuby.Trimmed);
            Assert.True(window.OriginalLane.Scrolls);

            var lane = Bounds(window.OriginalLane, root);
            var column = Bounds(window.TextColumn, root);
            Assert.True(lane.Right <= column.Right + 0.5, $"这一行到 {lane.Right:F1}，这一栏到 {column.Right:F1}");

            window.AdvanceMarqueeForTest(60);
            var text = Bounds(window.OriginalRuby, root);
            Assert.Equal(lane.Right, text.Right, 1);
            Assert.False(window.MarqueeMoving);

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>副歌光照样拍得到整句那种（拍的是露着的 OriginalRuby）。</summary>
    [Fact]
    public void 副歌光拍得到整句那种()
    {
        var error = StaThread.Run(() =>
        {
            var window = new LyricBarWindow { Width = Width, Height = Height };
            window.GlowLayer.AnimationsOverride = false;
            window.SetColors(CoverColors.Neutral, animate: false);
            window.Render(Frame(RubyLine.Whole(Text, "yoake mae no machi"), chorus: true), new AppSettings { BarFontSize = 17 });
            window.Dissolve.Cancel();
            var root = LayOut(window);

            var glow = window.GlowLayer.ImageBounds(original: true, GlowPart.Near);
            Assert.NotNull(glow);
            var text = Bounds(window.OriginalRuby, root);
            Assert.True(glow.Value.Top <= text.Top + window.OriginalRuby.RubyBand, $"光的上沿 {glow.Value.Top:F1}，整句那一行 {text.Top:F1}");

            window.Close();
        });

        Assert.Null(error);
    }
}
