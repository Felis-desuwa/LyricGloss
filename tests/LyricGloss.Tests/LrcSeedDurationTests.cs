using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Translation;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 借 lrclib 的时间戳之前核对是不是同一版录音，以及那张表是不是真的时间轴。
///
/// 光看「逐行完全相等」不够：现场版、加长前奏版的歌词一个字不差，时刻却整体错开几秒到几十秒。
/// 借错了的后果是整首歌提前换行，而且落进库里就一直在。只用假的 HttpMessageHandler，不连 lrclib。
/// </summary>
public class LrcSeedDurationTests
{
    private static readonly string[] Lines = ["first line", "second line", "third line"];
    private static readonly TrackInfo Track = new("Song", "Artist", "Album");

    private static LrcLyrics Sheet(double[] seconds, double length = 200) =>
        new([.. seconds.Select((_, i) => "line " + i)], [.. seconds.Select(TimeSpan.FromSeconds)], Synced: true)
        {
            Duration = TimeSpan.FromSeconds(length),
        };

    private static LrcSeedResult Evaluate(LrcLyrics lyrics, double playing = 200) =>
        LrcTimelineSeed.Evaluate(lyrics, lyrics.Lines, TimeSpan.FromSeconds(playing));

    // ==================== 时长 ====================

    [Theory]
    [InlineData(200, true)]
    [InlineData(198, true)]    // lrclib 存的是取整的秒，差一两秒是常事
    [InlineData(202, true)]
    [InlineData(197.9, false)]
    [InlineData(202.1, false)]
    [InlineData(231, false)]   // 现场版
    public void 时长差出两秒就不借(double theirs, bool accepted) =>
        Assert.Equal(accepted, Evaluate(Sheet([1, 10, 20], theirs)).Accepted);

    [Fact]
    public void 任一边不知道时长都不借()
    {
        Assert.False(Evaluate(Sheet([1, 10, 20], length: 0)).Accepted);
        Assert.False(Evaluate(Sheet([1, 10, 20]), playing: 0).Accepted);
    }

    [Fact]
    public void 最后一行落在歌放完之后的不借() =>
        Assert.False(Evaluate(Sheet([1, 100, 230])).Accepted);

    [Fact]
    public void 时长对得上也不放松逐行相等()
    {
        var sheet = Sheet([1, 10, 20]);
        Assert.False(LrcTimelineSeed.Evaluate(sheet, ["line 0", "line 1", "line X"], TimeSpan.FromSeconds(200)).Accepted);
        Assert.False(LrcTimelineSeed.Evaluate(sheet, ["line 0", "line 1"], TimeSpan.FromSeconds(200)).Accepted);
    }

    // ==================== 退化的表 ====================

    [Fact]
    public void 全是同一个时刻的表不借()
    {
        Assert.False(Evaluate(Sheet([0, 0, 0])).Accepted);
        Assert.False(Evaluate(Sheet([12, 12, 12, 12])).Accepted);
    }

    [Fact]
    public void 只有开头几行有时刻的表不借() =>
        Assert.False(Evaluate(Sheet([0, 5, 10, 10, 10, 10, 10, 10])).Accepted);

    [Fact]
    public void 挤在一两秒里的表不借() =>
        Assert.False(Evaluate(Sheet([0, 0.01, 0.02, 0.03, 0.04, 0.05])).Accepted);

    [Fact]
    public void 对唱偶尔两行同一时刻照常借() =>
        Assert.True(Evaluate(Sheet([1, 10, 10, 20, 30, 30])).Accepted);

    // ==================== 从 lrclib 回来的 ====================

    [Fact]
    public async Task get的时长对不上就去search里找对得上的那份()
    {
        var stub = new Stub
        {
            Get = Record(231, [31, 40, 50]),
            Search = $"[{Record(260, [60, 70, 80])},{Record(200, [1, 10, 20])}]",
        };

        var attempt = await Ask(stub, 200);

        Assert.Equal(LrcSeedConclusion.Accepted, attempt.Conclusion);
        Assert.Equal([1000L, 10_000L, 20_000L], attempt.Verdict.Offsets);
        Assert.Equal(3, attempt.Tried);
    }

    [Fact]
    public async Task 词对得上而时长都对不上_算对不上()
    {
        var stub = new Stub { Get = Record(231, [31, 40, 50]), Search = $"[{Record(260, [60, 70, 80])}]" };
        Assert.Equal(LrcSeedConclusion.Mismatch, (await Ask(stub, 200)).Conclusion);
    }

    [Fact]
    public async Task 一份的时长写坏了只丢那一份()
    {
        // 写成字符串、null、负数、没写：当作不知道时长。不能让整次搜索变成「脏 JSON」。
        var stub = new Stub
        {
            Search = "[" + string.Join(",",
                Record("\"200\"", [2, 11, 21]), Record("null", [2, 11, 21]), Record("-5", [2, 11, 21]), Record(200.4, [1, 10, 20])) + "]",
        };

        var attempt = await Ask(stub, 200);
        Assert.Equal(LrcSeedConclusion.Accepted, attempt.Conclusion);
        Assert.Equal([1000L, 10_000L, 20_000L], attempt.Verdict.Offsets);
    }

    [Fact]
    public async Task 当前时长还不知道时一个请求都不发_也不下结论()
    {
        // SMTC 换歌后一两秒报 0。那时去问，要么白问一次，要么不核对就借了。
        var stub = new Stub { Get = Record(200, [1, 10, 20]) };

        Assert.False(LrcTimelineSeeder.CanAsk(TimeSpan.Zero));
        Assert.True(LrcTimelineSeeder.CanAsk(TimeSpan.FromSeconds(200)));

        var attempt = await Ask(stub, 0);
        Assert.Equal(LrcSeedConclusion.Unavailable, attempt.Conclusion);   // 不是「没有」「对不上」：以后还能问
        Assert.Equal(0, stub.Calls);
    }

    [Fact]
    public void 控制器先看时长再占次数()
    {
        // 起不了控制器，按源码守：占了次数再返回的话，这首要等一分钟才会再问，三次之后就不问了。
        var file = System.IO.Path.Combine(
            System.IO.Path.GetDirectoryName(Here())!, "..", "..", "src", "LyricGloss", "Overlay", "LyricsOverlayController.cs");
        var source = System.IO.File.ReadAllText(file);

        var gate = source.IndexOf("if (!LrcTimelineSeeder.CanAsk(duration)) return;", StringComparison.Ordinal);
        Assert.InRange(gate, 1, source.IndexOf("_timelineSeeds.TryBegin(", StringComparison.Ordinal));
        Assert.DoesNotContain("TimeSpan.FromMilliseconds(archive.DurationMs)", source);   // 不拿档案里的时长顶替
    }

    private static string Here([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    private static async Task<LrcSeedAttempt> Ask(Stub stub, double playing)
    {
        using var client = new LrcLibClient(new HttpClient(stub));
        return await LrcTimelineSeeder.TryAsync(client, Track, TimeSpan.FromSeconds(playing), Lines, CancellationToken.None);
    }

    private static string Record(double duration, int[] seconds) =>
        Record(duration.ToString(System.Globalization.CultureInfo.InvariantCulture), seconds);

    private static string Record(string duration, int[] seconds)
    {
        var lrc = string.Concat(Lines.Select((line, i) => $"[{seconds[i] / 60:00}:{seconds[i] % 60:00}.00]{line}\n"));
        return $"{{\"syncedLyrics\":{JsonSerializer.Serialize(lrc)},\"instrumental\":false,\"duration\":{duration}}}";
    }

    private sealed class Stub : HttpMessageHandler
    {
        public string? Get { get; init; }
        public string Search { get; init; } = "[]";
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var body = request.RequestUri!.AbsolutePath == "/api/get" ? Get : Search;
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
