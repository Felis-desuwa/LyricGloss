using System.Text;
using System.Windows;
using LyricGloss.Core.Lyrics;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// Apple Music 本机歌词缓存（TTML）的纯解析。
///
/// 这一批守的是两件「错了不会当场报错」的事：
/// 一是**行文本必须与 UIA 读到的逐字节相同** —— 多 trim 一下、少拼一段 span，指纹就对不上，
/// 而那和「缓存里没有这首」在日志里一模一样，整个功能静默失效；
/// 二是**这是不可信输入**：格式没有公开文档，文件名谁都能起，坏的、超大的、带 DTD 的一律返回 null，绝不抛。
/// </summary>
public class AppleTtmlTests
{
    private static AppleTtmlDocument ParseOk(byte[] json)
    {
        var doc = AppleTtml.Parse(json, out var status);
        Assert.Equal(AppleTtmlStatus.Ok, status);
        Assert.NotNull(doc);
        return doc;
    }

    [Fact]
    public void 内部命名空间的驼峰写法逐行解析出段落与时刻()
    {
        var divs = TtmlFixture.LabeledSong();
        var doc = ParseOk(TtmlFixture.Json(divs, "AP_1234"));
        var s = doc.Structure;

        Assert.Equal("AP_1234", doc.LyricsId);
        Assert.Equal(TtmlFixture.LinesOf(divs), doc.Lines);
        Assert.Equal(14, s.LineCount);
        Assert.Equal(TtmlTiming.Line, s.Timing);
        Assert.True(s.IsLineTimed);

        Assert.Equal(
            [
                SongPart.Verse, SongPart.Verse, SongPart.Verse, SongPart.PreChorus, SongPart.PreChorus,
                SongPart.Chorus, SongPart.Chorus, SongPart.Chorus, SongPart.Verse, SongPart.Verse, SongPart.Verse,
                SongPart.Chorus, SongPart.Chorus, SongPart.Chorus,
            ],
            s.Parts);
        Assert.Equal([0, 0, 0, 1, 1, 2, 2, 2, 3, 3, 3, 4, 4, 4], s.Sections);
        Assert.Equal(5, s.SectionCount);
        Assert.Equal(2, s.ChorusSectionCount);
        Assert.Equal(6, s.ChorusLineCount);
        Assert.True(s.HasChorusLabels);

        for (var i = 0; i < s.LineCount; i++)
        {
            Assert.Equal(TtmlFixture.Begin(i), s.Begins[i]);
            Assert.Equal(TtmlFixture.Begin(i) + 2500, s.Ends[i]);
        }

        Assert.Equal(SongStructure.AppleTtmlSource, s.Source);
    }

    /// <summary>
    /// 指纹必须与 <see cref="LyricSnapshot.DocFingerprint"/> 是同一个函数。两边各写一份哈希的话，
    /// 哪天有人改了一边的分隔符，采信闸就整批对不上 —— 不报错，只是再也没有一首歌用得上 Apple 的标注。
    /// </summary>
    [Fact]
    public void 指纹与UIA快照的指纹是同一个函数()
    {
        var divs = TtmlFixture.LabeledSong();
        var doc = ParseOk(TtmlFixture.Json(divs));
        var lines = TtmlFixture.LinesOf(divs);

        var snapshot = new LyricSnapshot(
            [.. lines.Select((text, i) => new LyricLine(i, text, Rect.Empty, false))], Rect.Empty, DateTimeOffset.Now);

        Assert.Equal(snapshot.DocFingerprint, doc.Structure.Fingerprint);
        Assert.Equal(snapshot.DocFingerprint, LyricSnapshot.ComputeFingerprint((IReadOnlyList<string>)lines));
    }

    /// <summary>
    /// 交付规格（Asset Guide）用的是另一个命名空间和连字符写法 <c>itunes:song-part</c>。本机缓存里一份都没有，
    /// 但 Apple 哪天把交付版原样下发时，不认它就等于整个功能静默失效。
    /// </summary>
    [Fact]
    public void 交付命名空间的连字符写法也认()
    {
        var divs = TtmlFixture.LabeledSong();
        var doc = ParseOk(TtmlFixture.Json(TtmlFixture.Ttml(
            divs, ns: AppleTtml.ExtensionsNamespace, partAttribute: "song-part")));

        Assert.Equal(6, doc.Structure.ChorusLineCount);
        Assert.Equal(TtmlTiming.Line, doc.Structure.Timing);
        Assert.Equal(SongPart.PreChorus, doc.Structure.Parts[3]);
    }

    /// <summary>别的命名空间上同名的属性不是 Apple 的标注 —— 当它没标。</summary>
    [Fact]
    public void 别的命名空间上的songPart不算()
    {
        var doc = ParseOk(TtmlFixture.Json(TtmlFixture.Ttml(
            TtmlFixture.LabeledSong(), ns: "http://example.invalid/not-apple")));

        Assert.All(doc.Structure.Parts, p => Assert.Equal(SongPart.None, p));
        Assert.Equal(TtmlTiming.Unknown, doc.Structure.Timing);
        Assert.False(doc.Structure.HasChorusLabels);
    }

    /// <summary>本机 14 份不计时的文档一个时刻都没有：解析成 -1，不许编一个 0 出来（0 会被当成「第 0 毫秒开唱」）。</summary>
    [Fact]
    public void 不计时的文档所有时刻都是负一()
    {
        var doc = ParseOk(TtmlFixture.Json(TtmlFixture.Ttml(
            [new(null, "tok a1", "tok a2", "tok a3")], timing: "None", timed: false)));

        Assert.Equal(TtmlTiming.None, doc.Structure.Timing);
        Assert.All(doc.Structure.Begins, b => Assert.Equal(-1, b));
        Assert.All(doc.Structure.Ends, e => Assert.Equal(-1, e));
        Assert.False(doc.Structure.IsLineTimed);
        Assert.False(doc.Structure.HasAnyPart);
    }

    [Fact]
    public void 属性缺了就当没有()
    {
        const string ttml = """
            <tt xmlns="http://www.w3.org/ns/ttml"><body>
            <div><p end="1.0">tok a1</p><p begin="2.0">tok a2</p></div>
            <div><p>tok b1</p></div>
            </body></tt>
            """;
        var doc = ParseOk(TtmlFixture.Json(ttml));

        Assert.Equal(TtmlTiming.Unknown, doc.Structure.Timing);
        Assert.Equal(new long[] { -1, 2000, -1 }, doc.Structure.Begins);
        Assert.Equal(new long[] { 1000, -1, -1 }, doc.Structure.Ends);
        Assert.Equal([0, 0, 1], doc.Structure.Sections);
        Assert.All(doc.Structure.Parts, p => Assert.Equal(SongPart.None, p));
    }

    /// <summary>
    /// 行文本 = p 下面所有文本节点原样拼接（探查脚本的 <c>"".join(p.itertext())</c>），
    /// **不 trim、不合并空白**。两段 span 之间那个空格也是这一行的一部分；首尾的空白也照留 ——
    /// UIA 读到的是什么，这里就得是什么，否则指纹对不上。
    /// </summary>
    [Fact]
    public void p里的span与空白原样拼接不trim()
    {
        const string ttml = """
            <tt xmlns="http://www.w3.org/ns/ttml" xmlns:itunes="http://music.apple.com/lyric-ttml-internal" itunes:timing="Word">
              <body>
                <div itunes:songPart="Chorus">
                  <p begin="1.0" end="2.0"><span begin="1.0" end="1.5">tok</span> <span begin="1.5" end="2.0">a1</span></p>
                  <p>  tok b1 </p>
                  <p>tok &amp; c1<!-- 注释不算 --></p>
                </div>
              </body>
            </tt>
            """;
        var doc = ParseOk(TtmlFixture.Json(ttml));

        Assert.Equal(["tok a1", "  tok b1 ", "tok & c1"], doc.Lines);
        Assert.Equal(TtmlTiming.Word, doc.Structure.Timing);
        Assert.Equal(3, doc.Structure.ChorusLineCount);
    }

    /// <summary>规格没禁止 div 套 div。里面的行收进同一段（分段下标按 body 直接下面的 div 数），标注取最近那层有标注的。</summary>
    [Fact]
    public void 嵌套的div收进同一段()
    {
        const string ttml = """
            <tt xmlns="http://www.w3.org/ns/ttml" xmlns:itunes="http://music.apple.com/lyric-ttml-internal"><body>
            <div itunes:songPart="Verse"><p>tok a1</p><div itunes:songPart="Chorus"><p>tok c1</p></div><div><p>tok a2</p></div></div>
            <div itunes:songPart="Bridge"><p>tok d1</p></div>
            </body></tt>
            """;
        var doc = ParseOk(TtmlFixture.Json(ttml));

        Assert.Equal(["tok a1", "tok c1", "tok a2", "tok d1"], doc.Lines);
        Assert.Equal([SongPart.Verse, SongPart.Chorus, SongPart.Verse, SongPart.Bridge], doc.Structure.Parts);
        Assert.Equal([0, 0, 0, 1], doc.Structure.Sections);
    }

    /// <summary>WinINet 写到一半的文件、名字对内容不对的文件：返回 null、标成坏的，**绝不抛**（抛了就是后台工作者整个死掉）。</summary>
    [Theory]
    [InlineData("""{"lyricsId":"AP_1","status":"success","ttml":"<tt xmlns""")]
    [InlineData("""[1,2,3]""")]
    [InlineData("""{"lyricsId":"AP_1","ttml":42}""")]
    [InlineData("""{"lyricsId":"AP_1","ttml":"<tt><body><div><p>tok a1</p></div></body>"}""")]
    [InlineData("""{"lyricsId":"AP_1","ttml":"<html><body><div><p>tok a1</p></div></body></html>"}""")]
    [InlineData("""{"lyricsId":"AP_1","ttml":"<tt xmlns=\"http://www.w3.org/ns/ttml\"><head/></tt>"}""")]
    [InlineData("""not json at all""")]
    [InlineData("")]
    public void 坏的JSON与XML返回null不抛(string json)
    {
        var doc = AppleTtml.Parse(Encoding.UTF8.GetBytes(json), out var status);

        Assert.Null(doc);
        Assert.Equal(AppleTtmlStatus.Malformed, status);
    }

    /// <summary>「没有歌词」的空响应（本机 48 份）与一行都没有的 TTML 是正常结论，不算坏。</summary>
    [Fact]
    public void 空响应与没有行的文档算没有歌词()
    {
        Assert.Null(AppleTtml.Parse(TtmlFixture.Empty(), out var status));
        Assert.Equal(AppleTtmlStatus.NoLyrics, status);

        Assert.Null(AppleTtml.Parse(TtmlFixture.Json("""<tt xmlns="http://www.w3.org/ns/ttml"><body><div/></body></tt>"""), out status));
        Assert.Equal(AppleTtmlStatus.NoLyrics, status);

        Assert.Null(AppleTtml.Parse(Encoding.UTF8.GetBytes("""{"status":"success","ttml":null}"""), out status));
        Assert.Equal(AppleTtmlStatus.NoLyrics, status);
    }

    /// <summary>
    /// 不可信输入：带 DOCTYPE 的一律拒。内部实体能做「十亿笑声」式的膨胀，外部实体能去读本机任意文件 ——
    /// 这里拒掉的是整份文档，不是只忽略那个实体。
    /// </summary>
    [Theory]
    [InlineData("""<!DOCTYPE tt [<!ENTITY x "tok a1">]><tt xmlns="http://www.w3.org/ns/ttml"><body><div><p>&x;</p></div></body></tt>""")]
    [InlineData("""<!DOCTYPE tt [<!ENTITY x SYSTEM "file:///C:/Windows/win.ini">]><tt xmlns="http://www.w3.org/ns/ttml"><body><div><p>&x;</p></div></body></tt>""")]
    [InlineData("""<!DOCTYPE tt SYSTEM "http://example.invalid/tt.dtd"><tt xmlns="http://www.w3.org/ns/ttml"><body><div><p>tok a1</p></div></body></tt>""")]
    public void 带DTD或实体的文档被拒(string ttml)
    {
        var doc = AppleTtml.Parse(TtmlFixture.Json(ttml), out var status);

        Assert.Null(doc);
        Assert.Equal(AppleTtmlStatus.Malformed, status);
    }

    /// <summary>实测最大 12 KB；超过 1 MB 的不读。挡的是「名字对、内容不对」的大文件。</summary>
    [Fact]
    public void 超过上限的不解析()
    {
        var huge = new byte[AppleTtml.MaxBytes + 1];
        Array.Fill(huge, (byte)' ');

        Assert.Null(AppleTtml.Parse(huge, out var status));
        Assert.Equal(AppleTtmlStatus.TooLarge, status);

        Assert.Null(AppleTtml.ParseTtml(new string(' ', AppleTtml.MaxBytes + 1), string.Empty, out status));
        Assert.Equal(AppleTtmlStatus.TooLarge, status);
    }

    [Fact]
    public void 带BOM的文件照样解析()
    {
        var json = TtmlFixture.Json(TtmlFixture.LabeledSong());
        var withBom = new byte[json.Length + 3];
        withBom[0] = 0xEF;
        withBom[1] = 0xBB;
        withBom[2] = 0xBF;
        json.CopyTo(withBom, 3);

        Assert.Equal(14, ParseOk(withBom).Structure.LineCount);
    }

    /// <summary>
    /// 只有 Chorus 算副歌。规格推荐值里的 Refrain、社区文件里见过的 Hook 都归 Other ——
    /// 本机 89 份一个都没出现过，没有证据说明它们与 Chorus 同义，宁可不亮。
    /// </summary>
    [Theory]
    [InlineData("Chorus", SongPart.Chorus)]
    [InlineData("chorus", SongPart.Chorus)]
    [InlineData("Verse", SongPart.Verse)]
    [InlineData("PreChorus", SongPart.PreChorus)]
    [InlineData("Pre-Chorus", SongPart.PreChorus)]
    [InlineData("pre chorus", SongPart.PreChorus)]
    [InlineData("Bridge", SongPart.Bridge)]
    [InlineData("Intro", SongPart.Intro)]
    [InlineData("Outro", SongPart.Outro)]
    [InlineData("Refrain", SongPart.Other)]
    [InlineData("Hook", SongPart.Other)]
    [InlineData("a-very-long-custom-value-that-overflows", SongPart.Other)]
    [InlineData("", SongPart.None)]
    [InlineData("   ", SongPart.None)]
    [InlineData(null, SongPart.None)]
    public void 段落取值的映射(string? value, SongPart expected) =>
        Assert.Equal(expected, AppleTtml.ParsePart(value));

    [Theory]
    [InlineData("1.5", 1500)]
    [InlineData("00:01.500", 1500)]
    [InlineData("3:21.000", 201000)]
    [InlineData("1:02:03.004", 3723004)]
    [InlineData("12.345s", 12345)]
    [InlineData("250ms", 250)]
    [InlineData(" 7 ", 7000)]
    [InlineData("abc", -1)]
    [InlineData("-1", -1)]
    [InlineData("1:2:3:4", -1)]
    [InlineData("1::2", -1)]
    [InlineData("s", -1)]
    [InlineData("", -1)]
    [InlineData(null, -1)]
    public void 时刻的解析(string? value, long expected) =>
        Assert.Equal(expected, AppleTtml.ParseTime(value));
}
