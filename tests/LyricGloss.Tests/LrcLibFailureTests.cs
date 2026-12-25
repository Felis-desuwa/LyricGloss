using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Translation;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// lrclib「这一次没问成」与「没有这首」分开。
///
/// 实测 2026-10-15 / 10-17：播种时间轴 13 次、采纳 0 次，其中 12 次是 lrclib 回 429 / 503。
/// 原来客户端把非 2xx、网络错一律当成「没有」（get 返回 null、search 静默返回空表），
/// 指纹在发请求之前就记进了只进不出的去重表 —— lrclib 抽风一下，这首整个会话都不再问，
/// 歌词条上还写着「lrclib 上没有这首，只能开着歌词页放一遍」。用户没有任何办法分辨。
///
/// 这批测试只用假的 HttpMessageHandler，**不连 lrclib**。逐行完全相等那道闸（<see cref="LrcSeedTests"/>）一点没动。
/// </summary>
public class LrcLibFailureTests
{
    private static readonly string[] Snapshot = ["first line", "second line", "third line"];

    private static readonly TrackInfo Track = new("Song", "Artist", "Album");

    /// <summary>这首有多长。与夹具 <see cref="Synced"/> 里写的一致：时长对不上或者不知道都不采纳，那一半在 LrcSeedDurationTests。</summary>
    private static readonly TimeSpan Length = TimeSpan.FromSeconds(200);

    [Theory]
    [InlineData(429)]
    [InlineData(408)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task 服务端临时出错不算没有这首(int status)
    {
        var stub = new LrcLibStub { Get = () => new HttpResponseMessage((HttpStatusCode)status) };
        using var client = Client(stub, new FakeClock());

        var fetched = await client.FetchAsync("Song", "Artist", "Album", TimeSpan.Zero, "[测试]", CancellationToken.None);

        Assert.Equal(LrcLibStatus.Unavailable, fetched.Status);
        Assert.Null(fetched.Lyrics);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(400)]
    public async Task 只有404与别的4xx才算没有(int status)
    {
        // 别的 4xx 是请求本身不对，再问一遍也一样 —— 退避重试只会白白加压。
        var stub = new LrcLibStub { Get = () => new HttpResponseMessage((HttpStatusCode)status) };
        using var client = Client(stub, new FakeClock());

        var fetched = await client.FetchAsync("Song", "Artist", "Album", TimeSpan.Zero, "[测试]", CancellationToken.None);

        Assert.Equal(LrcLibStatus.NotFound, fetched.Status);
    }

    [Fact]
    public async Task search出错不再静默当成搜了没有()
    {
        var failing = new LrcLibStub { Search = () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) };
        using (var client = Client(failing, new FakeClock()))
        {
            var search = await client.SearchAsync("Song", "Artist", "[测试]", CancellationToken.None);
            Assert.Equal(LrcLibStatus.Unavailable, search.Status);
            Assert.Empty(search.Candidates);
        }

        // 真的搜了、一份带时间戳的都没有，才是「没有」。
        var empty = new LrcLibStub { Search = () => Json("[" + Plain("first line") + "]") };
        using (var client = Client(empty, new FakeClock()))
        {
            var search = await client.SearchAsync("Song", "Artist", "[测试]", CancellationToken.None);
            Assert.Equal(LrcLibStatus.NotFound, search.Status);
        }
    }

    [Fact]
    public async Task 连不上读到一半断与脏JSON都算这一次没问成()
    {
        // 读到一半断：正文是边读边收的（ResponseHeadersRead），抛的是 IOException，原来它连 catch 都没进，
        // 一路冒到播种的兜底 catch，歌词条上那句一直停在「正在问 lrclib…」。
        Func<HttpResponseMessage>[] failures =
        [
            () => throw new HttpRequestException("连不上"),
            () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BrokenStream()) },
            () => Json("<html>gateway</html>"),
        ];

        foreach (var failure in failures)
        {
            using var client = Client(new LrcLibStub { Get = failure, Search = failure }, new FakeClock());

            var fetched = await client.FetchAsync("Song", "Artist", "Album", TimeSpan.Zero, "[测试]", CancellationToken.None);
            var search = await client.SearchAsync("Song", "Artist", "[测试]", CancellationToken.None);

            Assert.Equal(LrcLibStatus.Unavailable, fetched.Status);
            Assert.Equal(LrcLibStatus.Unavailable, search.Status);
        }
    }

    [Fact]
    public async Task 回429之后按RetryAfter冷却期间一个请求都不发()
    {
        // 不设冷却的话一次 429 之后每首歌各打一次（get 加 search 是两次）—— 正是在被限流时继续加压。
        var clock = new FakeClock();
        var stub = new LrcLibStub { Get = () => TooManyRequests(r => r.Delta = TimeSpan.FromSeconds(120)) };
        using var client = Client(stub, clock);

        await client.FetchAsync("Song", "Artist", "Album", TimeSpan.Zero, "[测试]", CancellationToken.None);
        Assert.Equal(TimeSpan.FromSeconds(120), client.CooldownRemaining);

        stub.Get = () => Json(Synced(Snapshot));
        clock.Now += TimeSpan.FromSeconds(119);
        var during = await client.FetchAsync("Other", "Artist", "Album", TimeSpan.Zero, "[测试]", CancellationToken.None);
        var searchDuring = await client.SearchAsync("Other", "Artist", "[测试]", CancellationToken.None);

        Assert.Equal(LrcLibStatus.Unavailable, during.Status);
        Assert.Equal(LrcLibStatus.Unavailable, searchDuring.Status);
        Assert.Equal(1, stub.GetCalls);
        Assert.Equal(0, stub.SearchCalls);

        clock.Now += TimeSpan.FromSeconds(2);
        var after = await client.FetchAsync("Other", "Artist", "Album", TimeSpan.Zero, "[测试]", CancellationToken.None);

        Assert.Equal(LrcLibStatus.Found, after.Status);
        Assert.Equal(2, stub.GetCalls);
    }

    [Fact]
    public async Task RetryAfter给日期也认_没给用默认_离谱的有上限()
    {
        var clock = new FakeClock();

        async Task<TimeSpan> CooldownAfter(Action<RetryConditionHeaderValueBuilder>? retryAfter)
        {
            var stub = new LrcLibStub { Get = () => TooManyRequests(retryAfter) };
            using var client = Client(stub, clock);
            await client.FetchAsync("Song", "Artist", "Album", TimeSpan.Zero, "[测试]", CancellationToken.None);
            return client.CooldownRemaining;
        }

        Assert.Equal(TimeSpan.FromSeconds(300), await CooldownAfter(r => r.Date = clock.Now.AddSeconds(300)));
        Assert.Equal(LrcLibClient.DefaultCooldown, await CooldownAfter(null));
        Assert.Equal(LrcLibClient.MaxCooldown, await CooldownAfter(r => r.Delta = TimeSpan.FromDays(10)));
        Assert.Equal(LrcLibClient.MinCooldown, await CooldownAfter(r => r.Delta = TimeSpan.Zero));
    }

    [Fact]
    public async Task get出错而search搜了没有时结论是这一次没问成而不是没有这首()
    {
        // 2026-10-17 的样子：get 回 503。原来这里的结论是「lrclib 没有这首」、本会话不再问。
        var stub = new LrcLibStub
        {
            Get = () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            Search = () => Json("[]"),
        };
        using var client = Client(stub, new FakeClock());

        var attempt = await LrcTimelineSeeder.TryAsync(client, Track, Length, Snapshot, CancellationToken.None);

        Assert.Equal(LrcSeedConclusion.Unavailable, attempt.Conclusion);
        Assert.False(attempt.Verdict.Accepted);
        Assert.DoesNotContain("没有这首", attempt.Verdict.Reason);
        Assert.Equal(1, stub.SearchCalls);   // get 没问成照样搜：10-17 那两次 503 时 search 是好的
    }

    [Fact]
    public async Task 两个接口都明确答了没有才是没有这首()
    {
        var stub = new LrcLibStub
        {
            Get = () => new HttpResponseMessage(HttpStatusCode.NotFound),
            Search = () => Json("[]"),
        };
        using var client = Client(stub, new FakeClock());

        var attempt = await LrcTimelineSeeder.TryAsync(client, Track, Length, Snapshot, CancellationToken.None);

        Assert.Equal(LrcSeedConclusion.NotFound, attempt.Conclusion);
    }

    [Fact]
    public async Task 搜到的都对不上而get没问成时下次还要再问()
    {
        // get 可能挑出 search 前几份里没有的那一份，缺了它就不能说「对不上」。
        var stub = new LrcLibStub
        {
            Get = () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            Search = () => Json("[" + Synced("first line", "second line") + "]"),
        };
        using var client = Client(stub, new FakeClock());

        var attempt = await LrcTimelineSeeder.TryAsync(client, Track, Length, Snapshot, CancellationToken.None);

        Assert.Equal(LrcSeedConclusion.Unavailable, attempt.Conclusion);
        Assert.Equal(1, attempt.Tried);
    }

    [Fact]
    public async Task get回429之后search那一下不再发出去()
    {
        var stub = new LrcLibStub
        {
            Get = () => TooManyRequests(r => r.Delta = TimeSpan.FromSeconds(30)),
            Search = () => Json("[" + Synced(Snapshot) + "]"),
        };
        using var client = Client(stub, new FakeClock());

        var attempt = await LrcTimelineSeeder.TryAsync(client, Track, Length, Snapshot, CancellationToken.None);

        Assert.Equal(LrcSeedConclusion.Unavailable, attempt.Conclusion);
        Assert.Equal(0, stub.SearchCalls);
    }

    [Fact]
    public async Task 都对不上时判据是最后一份候选的()
    {
        // 原来只在采纳时才更新判据，日志里「最后一条判据」其实一直是 get 那一份的。
        var stub = new LrcLibStub
        {
            Get = () => Json(Synced("first line", "second line")),
            Search = () => Json("[" + Synced("a", "b", "c", "d") + "," + Synced("a", "b", "c", "d", "e") + "]"),
        };
        using var client = Client(stub, new FakeClock());

        var attempt = await LrcTimelineSeeder.TryAsync(client, Track, Length, Snapshot, CancellationToken.None);

        Assert.Equal(LrcSeedConclusion.Mismatch, attempt.Conclusion);
        Assert.Equal(3, attempt.Tried);
        Assert.Contains("5 行", attempt.Verdict.Reason);
    }

    [Fact]
    public async Task get那一份逐行相符时直接采纳不再搜()
    {
        var stub = new LrcLibStub { Get = () => Json(Synced(Snapshot)) };
        using var client = Client(stub, new FakeClock());

        var attempt = await LrcTimelineSeeder.TryAsync(client, Track, Length, Snapshot, CancellationToken.None);

        Assert.Equal(LrcSeedConclusion.Accepted, attempt.Conclusion);
        Assert.Equal([1000L, 10000L, 20000L], attempt.Verdict.Offsets);
        Assert.Equal(0, stub.SearchCalls);
    }

    [Fact]
    public void 没问成按1_5_15分钟退避最多再问三次()
    {
        var schedule = new LrcSeedSchedule();
        var now = new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);

        foreach (var wait in LrcSeedSchedule.Backoff)
        {
            Assert.True(schedule.TryBegin("FP", now));
            var next = schedule.Complete("FP", LrcSeedConclusion.Unavailable, tried: 0, now);

            Assert.Equal(now + wait, next.RetryAt);
            Assert.Equal(LrcSeedSchedule.UnavailableNotice, next.Notice);
            Assert.False(schedule.IsDue("FP", now + wait - TimeSpan.FromSeconds(1)));

            now += wait;
        }

        // 第四次还没问成：本会话不再问。
        Assert.True(schedule.TryBegin("FP", now));
        var last = schedule.Complete("FP", LrcSeedConclusion.Unavailable, tried: 0, now);

        Assert.Null(last.RetryAt);
        Assert.Equal(LrcSeedSchedule.GaveUpNotice, last.Notice);
        Assert.False(schedule.IsDue("FP", now + TimeSpan.FromDays(1)));
    }

    [Fact]
    public void 有结论的本会话不再问()
    {
        // 采集每 200ms 一拍：「没有」要是不记住，一首冷门曲一分钟能打出三百次 404。
        var schedule = new LrcSeedSchedule();
        var now = new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);

        foreach (var conclusion in new[] { LrcSeedConclusion.NotFound, LrcSeedConclusion.Mismatch, LrcSeedConclusion.Accepted })
        {
            var fingerprint = conclusion.ToString();
            Assert.True(schedule.TryBegin(fingerprint, now));
            var next = schedule.Complete(fingerprint, conclusion, tried: 1, now);

            Assert.Null(next.RetryAt);
            Assert.False(schedule.IsDue(fingerprint, now + TimeSpan.FromDays(1)));
        }
    }

    [Fact]
    public void 正在问的不会再发第二个()
    {
        var schedule = new LrcSeedSchedule();
        var now = new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);

        Assert.True(schedule.TryBegin("FP", now));
        Assert.False(schedule.TryBegin("FP", now));
        Assert.True(schedule.TryBegin("另一首", now));
    }

    [Fact]
    public void 歌词条不再把没问成说成没有这首()
    {
        var schedule = new LrcSeedSchedule();
        var now = new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);

        schedule.TryBegin("FP", now);
        var notice = schedule.Complete("FP", LrcSeedConclusion.Unavailable, tried: 0, now).Notice;

        Assert.DoesNotContain("没有这首", notice);
        Assert.DoesNotContain("只能开着歌词页", notice);   // 还会再问，不该叫用户死心

        // 退避用完时：比过却对不上就说对不上，一份都没比过就说一直不可用 —— 都不说「没有」。
        var gaveUp = new LrcSeedSchedule();
        var tried = new LrcSeedSchedule();
        for (var i = 0; i <= LrcSeedSchedule.Backoff.Count; i++)
        {
            gaveUp.TryBegin("FP", now);
            tried.TryBegin("FP", now);
            notice = gaveUp.Complete("FP", LrcSeedConclusion.Unavailable, tried: 0, now).Notice;
            var triedNotice = tried.Complete("FP", LrcSeedConclusion.Unavailable, tried: 2, now).Notice;
            if (i == LrcSeedSchedule.Backoff.Count)
            {
                Assert.Equal(LrcSeedSchedule.GaveUpNotice, notice);
                Assert.Equal(LrcSeedSchedule.MismatchNotice, triedNotice);
            }

            now += TimeSpan.FromHours(1);
        }

        Assert.Equal(LrcSeedSchedule.NotFoundNotice,
            new LrcSeedSchedule().Complete("FP", LrcSeedConclusion.NotFound, tried: 0, now).Notice);
    }

    private static LrcLibClient Client(HttpMessageHandler handler, FakeClock clock) =>
        new(new HttpClient(handler)) { Clock = () => clock.Now };

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage TooManyRequests(Action<RetryConditionHeaderValueBuilder>? retryAfter)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        if (retryAfter is not null)
        {
            var builder = new RetryConditionHeaderValueBuilder();
            retryAfter(builder);
            response.Headers.RetryAfter = builder.Build();
        }

        return response;
    }

    /// <summary>一份带时间戳的 lrclib 记录：第 i 行在 [1, 10, 20, 30, …] 秒。</summary>
    private static string Synced(params string[] lines)
    {
        var lrc = new StringBuilder();
        for (var i = 0; i < lines.Length; i++)
        {
            var seconds = i == 0 ? 1 : i * 10;
            lrc.Append($"[{seconds / 60:00}:{seconds % 60:00}.00]{lines[i]}\n");
        }

        return JsonSerializer.Serialize(new { syncedLyrics = lrc.ToString(), plainLyrics = (string?)null, instrumental = false, duration = 200 });
    }

    /// <summary>只有纯文本、没有时间戳的一份 —— 对补时间轴没用，搜索结果里要筛掉。</summary>
    private static string Plain(params string[] lines) =>
        JsonSerializer.Serialize(new { syncedLyrics = (string?)null, plainLyrics = string.Join("\n", lines), instrumental = false });

    private sealed class FakeClock
    {
        public DateTimeOffset Now { get; set; } = new(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);
    }

    /// <summary>RetryConditionHeaderValue 只能整个构造，测试里按「给秒数 / 给日期」两种写法拼一个。</summary>
    private sealed class RetryConditionHeaderValueBuilder
    {
        public TimeSpan? Delta { get; set; }

        public DateTimeOffset? Date { get; set; }

        public RetryConditionHeaderValue Build() =>
            Date is { } date ? new RetryConditionHeaderValue(date) : new RetryConditionHeaderValue(Delta ?? TimeSpan.Zero);
    }

    /// <summary>按地址分给 get / search，各自数被打了几次。不连网。</summary>
    private sealed class LrcLibStub : HttpMessageHandler
    {
        public Func<HttpResponseMessage> Get { get; set; } = () => new HttpResponseMessage(HttpStatusCode.NotFound);

        public Func<HttpResponseMessage> Search { get; set; } = () => Json("[]");

        public int GetCalls { get; private set; }

        public int SearchCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/get":
                    GetCalls++;
                    return Task.FromResult(Get());
                case "/api/search":
                    SearchCalls++;
                    return Task.FromResult(Search());
                default:
                    throw new InvalidOperationException("没想到的地址：" + request.RequestUri.AbsolutePath);
            }
        }
    }

    /// <summary>读第一下就断：连接被重置。</summary>
    private sealed class BrokenStream : Stream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("connection reset");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("connection reset");

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
