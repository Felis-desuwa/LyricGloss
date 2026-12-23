using LyricGloss.Core.Lyrics;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// Apple 缓存里的逐字时刻（<see cref="AppleWordTiming"/> / <see cref="LineWordTiming"/>）：从 TTML 的 span 读出来、
/// 换成相对这一行起点、按文本元素平分。副歌灯管跟着逐字走只靠它定「哪个字该亮了」。
///
/// 这一批守的都是「错了不报错」的：下标错一位就亮在别的字上，时刻没换成相对的就整句永远暗着或者一出来就全亮，
/// 词与词之间的空格没算进去下标就整句往左错一截 —— 这些在歌词条上只是「看起来不太跟拍」，没人会去报。
/// 行文本都是抽象记号，不是任何歌的歌词。
/// </summary>
public class AppleWordTimingTests
{
    private const string Tt = "http://www.w3.org/ns/ttml";

    private static AppleTtmlDocument Parse(string ttml)
    {
        var document = AppleTtml.ParseTtml(ttml, "AP_test_1", out var status);
        Assert.NotNull(document);
        Assert.Equal(AppleTtmlStatus.Ok, status);
        return document!;
    }

    /// <summary>手写一份逐词计时的 TTML（一个 div），每行是 p 里面的原样 XML。</summary>
    private static string WordTtml(params (long Begin, long End, string Inner)[] lines)
    {
        var body = string.Concat(lines.Select((l, i) =>
            $"<p begin=\"{Clock(l.Begin)}\" end=\"{Clock(l.End)}\" itunes:key=\"L{i + 1}\" ttm:agent=\"v1\">{l.Inner}</p>"));
        return $"<tt xmlns=\"{Tt}\" xmlns:itunes=\"{AppleTtml.InternalNamespace}\" xmlns:ttm=\"http://www.w3.org/ns/ttml#metadata\" "
               + "itunes:timing=\"Word\" xml:lang=\"ja\"><head><metadata><ttm:agent type=\"person\" xml:id=\"v1\"/></metadata></head>"
               + $"<body dur=\"1:00.000\"><div itunes:songPart=\"Chorus\">{body}</div></body></tt>";
    }

    private static string Span(long begin, long end, string text) => $"<span begin=\"{Clock(begin)}\" end=\"{Clock(end)}\">{text}</span>";

    private static string Clock(long ms) => $"{ms / 60000:00}:{ms / 1000 % 60:00}.{ms % 1000:000}";

    /// <summary>
    /// 合成的逐词计时文件（与本机 syllable-lyrics 同一个形状）：每个字的起止是**相对 p 的起点**的，
    /// 一个 span 的时长平分给它里面的字，词与词之间那个空格不在任何 span 里、跟着前一个字唱完。
    /// 行文本照旧是所有文本节点原样拼起来 —— 指纹靠它，逐字时刻也按它的下标。
    /// </summary>
    [Fact]
    public void 逐词计时的span换成相对这一行起点的逐字时刻()
    {
        var divs = new[] { new TtmlFixture.Div("Chorus", "tok a1", "tok bb22") };
        var document = Parse(TtmlFixture.Ttml(divs, words: true));

        Assert.Equal(["tok a1", "tok bb22"], document.Lines);
        Assert.NotNull(document.Words);
        Assert.Equal(2, document.Words!.Count);
        Assert.Equal(2, document.Words.Present);

        // 第 0 行：p 从 500ms 起，「tok」[500, 1750)、「a1」[1750, 3000) —— 换成相对的：tok 0–1250，a1 1250–2500。
        var first = document.Words[0]!;
        Assert.Equal(6, first.TextLength);
        Assert.Equal(6, first.ElementCount);
        Assert.Equal((0, 417), first.ElementTime(0));      // t
        Assert.Equal((417, 833), first.ElementTime(1));    // o
        Assert.Equal((833, 1250), first.ElementTime(2));   // k
        Assert.Equal((1250, 1250), first.ElementTime(3));  // 空格：跟着 k 唱完
        Assert.Equal((1250, 1875), first.ElementTime(4));  // a
        Assert.Equal((1875, 2500), first.ElementTime(5));  // 1
        Assert.Equal(2500, first.EndMs);

        // 第 1 行从 3500ms 起，同样换成相对的 —— 没换的话每个字都要等 3.5 秒才开始亮。
        var second = document.Words[1]!;
        Assert.Equal((0, 417), second.ElementTime(0));
        Assert.Equal(2500, second.EndMs);
    }

    /// <summary>逐行计时的歌（本机大多数）没有逐字时刻：整首是 null，歌词条照原来整句一起亮。</summary>
    [Fact]
    public void 逐行计时的歌没有逐字时刻()
    {
        var document = Parse(TtmlFixture.Ttml([new TtmlFixture.Div("Chorus", "tok a1", "tok a2")]));
        Assert.Null(document.Words);
    }

    /// <summary>
    /// 和声那一段：<c>span(ttm:role="x-bg")</c> 套着一串计时的 span（外面那一层自己也带着起止）。按叶子 span 认 ——
    /// 认外面那层的话，夹在里面两个词之间的空格会拿到整段和声的起止（从和声开头就算在唱），或者被里外算两遍。
    /// 本机 18 个起点倒序的 span 都在这种地方。
    /// </summary>
    [Fact]
    public void 和声那一段按叶子span认()
    {
        var inner = Span(1000, 2000, "ab") + " "
                    + "<span ttm:role=\"x-bg\" begin=\"" + Clock(1500) + "\" end=\"" + Clock(1900) + "\">"
                    + Span(1500, 1700, "(cd") + " " + Span(1700, 1900, "e)") + "</span>";
        var document = Parse(WordTtml((1000, 2000, inner)));
        Assert.Equal("ab (cd e)", document.Lines[0]);

        var words = document.Words![0]!;
        Assert.Equal(9, words.ElementCount);
        Assert.Equal((0, 500), words.ElementTime(0));       // a
        Assert.Equal((500, 1000), words.ElementTime(1));    // b
        Assert.Equal((1000, 1000), words.ElementTime(2));   // 空格跟着 b
        Assert.Equal((500, 567), words.ElementTime(3));     // (  —— 和声比主唱早结束：倒序照样各算各的
        Assert.Equal((567, 633), words.ElementTime(4));     // c
        Assert.Equal((633, 700), words.ElementTime(5));     // d
        Assert.Equal((700, 700), words.ElementTime(6));     // 和声里的空格：跟着 d，不拿外面那层的起止
        Assert.Equal((700, 800), words.ElementTime(7));     // e
        Assert.Equal((800, 900), words.ElementTime(8));     // )
    }

    /// <summary>
    /// 一个字是一个文本元素：代理对（表情符号、扩展区的汉字）算一个字，不能拆成两半各占一份时长 ——
    /// 拆了的话后面每个字的下标都错一位。下标照旧按 UTF-16 算（字的位置是按 UTF-16 量的）。
    /// </summary>
    [Fact]
    public void 代理对算一个字()
    {
        var emoji = char.ConvertFromUtf32(0x1F600);
        var document = Parse(WordTtml((0, 3000, Span(0, 3000, "a" + emoji + "b"))));
        var words = document.Words![0]!;

        Assert.Equal(4, words.TextLength);
        Assert.Equal(3, words.ElementCount);
        Assert.Equal((1, 2), (words.ElementStart(1), words.ElementLength(1)));
        Assert.Equal((3, 1), (words.ElementStart(2), words.ElementLength(2)));
        Assert.Equal((1000, 2000), words.ElementTime(1));
    }

    /// <summary>
    /// 第一个 span 比 p 晚开始（本机 6 行，最多晚 2.1 秒）：时刻照样相对 p 的起点 —— 歌词条在 p 的起点那一刻换到这一行，
    /// 那 2 秒里一个字都不该亮。span 前面不计时的那个括号跟着第一个字的起点。
    /// </summary>
    [Fact]
    public void 第一个span晚于这一行的起点时前面那段先暗着()
    {
        var document = Parse(WordTtml((10_000, 14_000, "(" + Span(12_000, 13_000, "ab") + ")")));
        var words = document.Words![0]!;

        Assert.Equal((2000, 2000), words.ElementTime(0));   // (
        Assert.Equal((2000, 2500), words.ElementTime(1));
        Assert.Equal((2500, 3000), words.ElementTime(2));
        Assert.Equal((3000, 3000), words.ElementTime(3));   // ) 跟着 b
        Assert.Equal(0, words.Fill(1, 1999));
    }

    /// <summary>同一首里有的行没有 span（逐词计时的歌里也会有）：那一行是 null，别的行照样有。</summary>
    [Fact]
    public void 没有span的那一行没有逐字时刻()
    {
        var document = Parse(WordTtml((0, 3000, Span(0, 3000, "ab")), (3000, 6000, "cd")));
        Assert.NotNull(document.Words![0]);
        Assert.Null(document.Words[1]);
        Assert.Equal(1, document.Words.Present);
        Assert.Equal(2, document.Words.Count);
    }

    [Fact]
    public void 唱到多少按起止线性_起止相同的到点就满()
    {
        var words = LineWordTiming.Build("ab c", [(0, 2, 1000, 2000), (3, 1, 2000, 2000)], 1000)!;

        Assert.Equal(0, words.Fill(0, -5));
        Assert.Equal(0, words.Fill(0, 0));
        Assert.Equal(0.5, words.Fill(0, 250), 9);
        Assert.Equal(1, words.Fill(0, 500));
        Assert.Equal(0, words.Fill(1, 499));
        Assert.Equal(1, words.Fill(1, 1000));
        Assert.Equal(0, words.Fill(3, 999.9));
        Assert.Equal(1, words.Fill(3, 1000));                 // 起止相同：到点就满
        Assert.Equal(1, words.Fill(2, 1000));                 // 空格跟着 b
        Assert.Equal(1000, words.EndMs);
    }

    /// <summary>
    /// 认不出 p 的起点（-1）时按最早的 span 起点算；越界、负数、倒挂的 span 不用；一个能用的都没有就是 null。
    /// 坏数据只会让这一行不分字（整句一起亮），不会让它亮错字。
    /// </summary>
    [Fact]
    public void 坏的span不用_一个都不能用时没有逐字时刻()
    {
        var noBegin = LineWordTiming.Build("ab", [(0, 2, 5000, 6000)], -1)!;
        Assert.Equal((0, 500), noBegin.ElementTime(0));

        Assert.Null(LineWordTiming.Build("ab", [(0, 3, 0, 100)], 0));        // 越过行尾
        Assert.Null(LineWordTiming.Build("ab", [(0, 2, 200, 100)], 0));      // 倒挂
        Assert.Null(LineWordTiming.Build("ab", [(0, 2, -1, 100)], 0));       // 负数
        Assert.Null(LineWordTiming.Build("ab", [], 0));
        Assert.Null(LineWordTiming.Build("", [(0, 0, 0, 100)], 0));

        // 离谱的时刻夹在 10 分钟以内（一行通常 2–8 秒），不会溢出成负数。
        var far = LineWordTiming.Build("ab", [(0, 2, 0, long.MaxValue / 2)], 0)!;
        Assert.Equal(LineWordTiming.MaxOffsetMs, far.EndMs);
    }

    /// <summary>
    /// 值相等：它挂在 <see cref="LyricFrame.Words"/> 上，帧的记录相等就是 BarFrameGate 的判重 ——
    /// 按引用比的话，换一份内容相同的（重读缓存、换宿主）每拍都判成变了；内容不同却判成相等的话，新时刻永远到不了窗口。
    /// </summary>
    [Fact]
    public void 内容相同就相等_帧的判重照样成立()
    {
        LineWordTiming Make(long end) => LineWordTiming.Build("ab cd", [(0, 2, 0, 500), (3, 2, 500, end)], 0)!;

        var a = Make(1000);
        var b = Make(1000);
        var c = Make(1200);
        Assert.NotSame(a, b);
        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, c);

        var track = new LyricGloss.Core.Interop.TrackInfo("Placeholder", "Placeholder Artist", "Placeholder Album");
        LyricFrame Frame(LineWordTiming? words) => new(
            track, "ab cd", "", 3, LyricSourceKind.Live, TimelineConfidence.Anchored, IsPlaying: true, IsChorus: true, Words: words);

        Assert.Equal(Frame(a), Frame(b));
        Assert.NotEqual(Frame(a), Frame(c));
        Assert.NotEqual(Frame(a), Frame(null));
        Assert.Null(Frame(a).WithoutLyric().Words);
    }

    /// <summary>
    /// 按行取的时候长度对不上就不给：整首已经过了指纹 + 行数那道闸，这一道防的是调用方把行号与文本配错 ——
    /// 下标错一行，亮的就是别的字。越界、那一行没有时刻都是 null。
    /// </summary>
    [Fact]
    public void 按行取时长度对不上就不给()
    {
        var words = AppleWordTiming.Create([LineWordTiming.Build("ab", [(0, 2, 0, 100)], 0), null])!;

        Assert.NotNull(words.ForLine(0, "xy"));
        Assert.Null(words.ForLine(0, "xyz"));
        Assert.Null(words.ForLine(1, "ab"));
        Assert.Null(words.ForLine(2, "ab"));
        Assert.Null(words.ForLine(-1, "ab"));
        Assert.Null(AppleWordTiming.Create([null, null]));
    }
}
