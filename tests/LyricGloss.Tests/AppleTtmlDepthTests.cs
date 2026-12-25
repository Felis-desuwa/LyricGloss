using System.Diagnostics;
using System.Text;
using LyricGloss.Core.Lyrics;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// Apple Music 缓存里的歌词文件是不可信输入：套得再深也只能当坏文件，不能栈溢出 ——
/// 那个接不住，整个程序当场没，而文件还在缓存里，下次启动读到它又没。
/// （改前这几条不是失败，是把测试进程一起带走。）
/// </summary>
public class AppleTtmlDepthTests
{
    private const string Head =
        "<tt xmlns=\"http://www.w3.org/ns/ttml\" xmlns:itunes=\"http://music.apple.com/lyric-ttml-internal\"><body>";

    private static string Repeat(string text, int count) => new StringBuilder(text.Length * count).Insert(0, text, count).ToString();

    /// <summary>总共 <paramref name="depth"/> 层：tt、body、p 各占一层，其余是 div。</summary>
    private static string Nested(int depth) =>
        Head + Repeat("<div>", depth - 3) + "<p begin=\"1\" end=\"2\">x</p>" + Repeat("</div>", depth - 3) + "</body></tt>";

    [Fact]
    public void 套了九万层的div_当坏文件()
    {
        var ttml = Nested(90_000);
        Assert.True(ttml.Length < AppleTtml.MaxBytes);

        Assert.Null(AppleTtml.ParseTtml(ttml, "id", out var status));
        Assert.Equal(AppleTtmlStatus.Malformed, status);
    }

    [Theory]
    [InlineData("span", "<div><p begin=\"1\" end=\"2\">", "</p></div>")]
    [InlineData("x", "", "")]
    public void 套在别处的一样挡(string tag, string before, string after)
    {
        var ttml = Head + before + Repeat($"<{tag}>", 60_000) + "字" + Repeat($"</{tag}>", 60_000) + after + "</body></tt>";
        Assert.Null(AppleTtml.ParseTtml(ttml, "id", out var status));
        Assert.Equal(AppleTtmlStatus.Malformed, status);
    }

    [Fact]
    public void 没超过上限的嵌套照样收()
    {
        // Depth 从 0 数，根是 0；p 里那段字比 p 再深一层。
        var allowed = AppleTtml.ParseTtml(Nested(AppleTtml.MaxDepth), "id", out var status);
        Assert.Equal(AppleTtmlStatus.Ok, status);
        Assert.Equal(["x"], allowed!.Lines);

        Assert.Null(AppleTtml.ParseTtml(Nested(AppleTtml.MaxDepth + 1), "id", out _));
    }

    [Fact]
    public void 外壳的JSON套得再深也只是坏文件()
    {
        var json = Encoding.UTF8.GetBytes("{\"data\":" + new string('[', 200_000) + new string(']', 200_000) + "}");
        Assert.Null(AppleTtml.Parse(json, out var status));
        Assert.Equal(AppleTtmlStatus.Malformed, status);
    }

    [Theory]
    [InlineData("<span begin=\"1\" end=\"2\">", "a<b/>", 100_000, "</span>")]     // 一个 span 里十万段字
    [InlineData("", "<span begin=\"1\" end=\"2\">a</span>", 28_000, "")]          // 两万八千个 span
    public void 一行塞得再满也不会卡住(string before, string piece, int count, string after)
    {
        // 逐字时刻那一段对每段字都要看一眼所在的 span 是不是叶子，再往下是「段数 × 字数」。
        // 这条线程同时在给别的歌查段落标注。
        var ttml = Head + "<div><p begin=\"0\" end=\"9\">" + before + Repeat(piece, count) + after + "</p></div></body></tt>";
        Assert.True(ttml.Length < AppleTtml.MaxBytes);

        var clock = Stopwatch.StartNew();
        AppleTtml.ParseTtml(ttml, "id", out var status);

        Assert.Equal(AppleTtmlStatus.Ok, status);
        Assert.InRange(clock.ElapsedMilliseconds, 0, 3_000);
    }

    [Fact]
    public void 逐字时刻的上限不碰正常的行()
    {
        static string Line(int words) => Head + "<div><p begin=\"0\" end=\"9\">"
            + string.Concat(Enumerable.Range(0, words).Select(i => $"<span begin=\"{i}ms\" end=\"{i + 1}ms\">词</span>")) + "</p></div></body></tt>";

        Assert.NotNull(AppleTtml.ParseTtml(Line(200), "id", out _)!.Words);

        // 离谱的那种：行还在，只是没有逐字时刻。
        var huge = AppleTtml.ParseTtml(Line(2_000), "id", out _)!;
        Assert.Equal(2_000, huge.Lines[0].Length);
        Assert.Null(huge.Words);
    }
}
