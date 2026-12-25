using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using LyricGloss.Core.Discord;
using LyricGloss.Core.Interop;
using LyricGloss.Settings;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 内置的 Discord 状态。
///
/// **这批测试绝不连真的 Discord，也绝不连 Apple**：管道名换成只有测试自己知道的前缀、起一个假的 Discord 管道服务端；
/// 搜索接口只走假的 <see cref="HttpMessageHandler"/>。连真的 Discord 就是在用户的资料上公开一首歌 ——
/// 测试绝不能替谁做这件事（<see cref="测试里不许用连真Discord的那个构造函数"/> 按源码守着）。
/// </summary>
public class DiscordPresenceTests
{
    private static readonly TrackInfo Song = new("朝を待つ", "TESTBAND", "THE ALBUM");
    private const long Now = 1_800_000_000_000;

    // ---------------- 拼状态 ----------------

    [Fact]
    public void 在放时卡片是歌名艺人进度条_歌词在封面悬停文字里()
    {
        var activity = DiscordPresenceComposer.Compose(
            Song, isPlaying: true, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(261), Now, "窓の外が少しずつ明るくなる", null)!;

        Assert.Equal("朝を待つ", activity.Details);
        Assert.Equal("TESTBAND", activity.State);
        Assert.Equal("窓の外が少しずつ明るくなる", activity.LargeText);
        Assert.Equal(Now - 30_000, activity.StartMs);
        Assert.Equal(Now - 30_000 + 261_000, activity.EndMs);

        // 没认出封面：用应用自带的图标，不带按钮；在放时没有暂停图标。
        Assert.Equal(DiscordPresenceComposer.DefaultImageKey, activity.LargeImage);
        Assert.Null(activity.Button);
        Assert.Null(activity.SmallImage);
    }

    [Fact]
    public void 没有在唱的那一句时悬停文字放专辑名()
    {
        var activity = DiscordPresenceComposer.Compose(Song, true, TimeSpan.Zero, TimeSpan.FromSeconds(261), Now, null, null)!;
        Assert.Equal("THE ALBUM", activity.LargeText);

        var blank = DiscordPresenceComposer.Compose(Song, true, TimeSpan.Zero, TimeSpan.FromSeconds(261), Now, "   ", null)!;
        Assert.Equal("THE ALBUM", blank.LargeText);
    }

    /// <summary>暂停时 Discord 上的进度条要停住：不给起止，换成暂停的小图标。给了起点它会接着往前走。</summary>
    [Fact]
    public void 暂停时不给进度_带暂停图标()
    {
        var activity = DiscordPresenceComposer.Compose(Song, false, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(261), Now, "x y", null)!;

        Assert.Null(activity.StartMs);
        Assert.Null(activity.EndMs);
        Assert.Equal(DiscordPresenceComposer.PauseImageKey, activity.SmallImage);
        Assert.Equal(DiscordPresenceComposer.PausedText, activity.SmallText);
    }

    [Fact]
    public void 时长不知道时只给起点_位置超出时长夹回去()
    {
        var unknown = DiscordPresenceComposer.Compose(Song, true, TimeSpan.FromSeconds(12), TimeSpan.Zero, Now, null, null)!;
        Assert.Equal(Now - 12_000, unknown.StartMs);
        Assert.Null(unknown.EndMs);

        var past = DiscordPresenceComposer.Compose(Song, true, TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(261), Now, null, null)!;
        Assert.Equal(Now, past.EndMs);

        var negative = DiscordPresenceComposer.Compose(Song, true, TimeSpan.FromSeconds(-5), TimeSpan.FromSeconds(261), Now, null, null)!;
        Assert.Equal(Now, negative.StartMs);
    }

    [Fact]
    public void 认出封面时用封面并带上在AppleMusic打开()
    {
        var catalog = new AppleCatalogMatch("https://is1-ssl.mzstatic.com/a/512x512bb.jpg", "https://music.apple.com/us/album/x/1?i=2");
        var activity = DiscordPresenceComposer.Compose(Song, true, TimeSpan.Zero, TimeSpan.FromSeconds(261), Now, null, catalog)!;

        Assert.Equal(catalog.ArtworkUrl, activity.LargeImage);
        Assert.Equal(new DiscordButton(DiscordPresenceComposer.OpenInAppleMusic, catalog.TrackUrl), activity.Button);
        Assert.True(DiscordText.FitsButtonLabel(DiscordPresenceComposer.OpenInAppleMusic));

        // 不是 https 的链接不用（Discord 不收，而且不该把人引到明文链接上）。
        var insecure = new AppleCatalogMatch("http://example.com/a.jpg", "http://music.apple.com/x");
        var fallback = DiscordPresenceComposer.Compose(Song, true, TimeSpan.Zero, TimeSpan.FromSeconds(261), Now, null, insecure)!;
        Assert.Equal(DiscordPresenceComposer.DefaultImageKey, fallback.LargeImage);
        Assert.Null(fallback.Button);
    }

    [Fact]
    public void 没有曲目时什么都不显示()
    {
        Assert.Null(DiscordPresenceComposer.Compose(TrackInfo.Unknown, true, TimeSpan.Zero, TimeSpan.Zero, Now, "x", null));
    }

    // ---------------- 字段长度 ----------------

    /// <summary>
    /// Discord 嫌一个字的字段太短，整份状态作废（一首叫「雨」的歌就什么都不显示）。办法是补一个 U+0000。
    /// </summary>
    [Fact]
    public void 一个字的字段补一个空字符_太长的截到128个字符不拆代理对()
    {
        Assert.Equal("雨\u0000", DiscordText.Fit("雨"));
        Assert.Equal("雨\u0000", DiscordText.Fit("  雨 "));
        Assert.Null(DiscordText.Fit("   "));
        Assert.Null(DiscordText.Fit(null));

        var longText = new string('あ', 300);
        var fitted = DiscordText.Fit(longText)!;
        Assert.Equal(DiscordText.MaxLength, fitted.Length);
        Assert.EndsWith("…", fitted, StringComparison.Ordinal);

        // 第 127 个位置正好落在一个表情符号（代理对）中间：往前退一格，不留半个字符。
        var emoji = new string('a', 126) + "😀" + new string('b', 10);
        var cut = DiscordText.Fit(emoji)!;
        Assert.True(cut.Length <= DiscordText.MaxLength);
        Assert.False(char.IsHighSurrogate(cut[^2]));
        Assert.Equal(cut.Length, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(cut)).Length);
    }

    // ---------------- 什么时候算变了 ----------------

    [Fact]
    public void 只换了一句歌词算小变化_换歌暂停拖进度算大变化()
    {
        var a = Activity(lyric: "第一句", start: Now);

        Assert.Equal(DiscordChange.None, DiscordActivity.Compare(a, a with { }));
        Assert.Equal(DiscordChange.Text, DiscordActivity.Compare(a, a with { LargeText = "第二句" }));
        Assert.Equal(DiscordChange.Major, DiscordActivity.Compare(a, a with { Details = "别的歌" }));
        Assert.Equal(DiscordChange.Major, DiscordActivity.Compare(a, a with { StartMs = null, EndMs = null, SmallImage = "p" }));
        Assert.Equal(DiscordChange.Major, DiscordActivity.Compare(a, null));
        Assert.Equal(DiscordChange.Major, DiscordActivity.Compare(null, a));
        Assert.Equal(DiscordChange.None, DiscordActivity.Compare(null, null));
    }

    /// <summary>每一拍都按 SMTC 外推重算进度条起点，几百毫秒的抖动不能每拍都引出一次发送（Discord 限着频率）。</summary>
    [Fact]
    public void 进度条起点抖几百毫秒不算变了_拖进度条算()
    {
        var a = Activity(lyric: "x y", start: Now);

        Assert.Equal(DiscordChange.None, DiscordActivity.Compare(a, a with { StartMs = Now + 600, EndMs = a.EndMs + 600 }));
        Assert.Equal(DiscordChange.None, DiscordActivity.Compare(a, a with { StartMs = Now - DiscordActivity.TimestampToleranceMs }));
        Assert.Equal(DiscordChange.Major, DiscordActivity.Compare(a, a with { StartMs = Now - 30_000, EndMs = a.EndMs - 30_000 }));

        // 抖动与换句同时发生：仍然只是换句。
        Assert.Equal(DiscordChange.Text, DiscordActivity.Compare(a, a with { StartMs = Now + 300, LargeText = "下一句" }));
    }

    // ---------------- 发出去的 JSON ----------------

    [Fact]
    public void SET_ACTIVITY的JSON_类型是正在听_成员列表那一行显示艺人_空字段不写()
    {
        var catalog = new AppleCatalogMatch("https://a.example/c.jpg", "https://music.apple.com/us/album/x/1?i=2");
        var activity = DiscordPresenceComposer.Compose(Song, true, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(261), Now, null, catalog)!;

        using var doc = JsonDocument.Parse(DiscordActivity.BuildSetActivity(activity, 4242, "7"));
        var root = doc.RootElement;
        Assert.Equal("SET_ACTIVITY", root.GetProperty("cmd").GetString());
        Assert.Equal("7", root.GetProperty("nonce").GetString());
        Assert.Equal(4242, root.GetProperty("args").GetProperty("pid").GetInt32());

        var json = root.GetProperty("args").GetProperty("activity");
        Assert.Equal(2, json.GetProperty("type").GetInt32());
        Assert.Equal(1, json.GetProperty("status_display_type").GetInt32());
        Assert.Equal("朝を待つ", json.GetProperty("details").GetString());
        Assert.Equal("TESTBAND", json.GetProperty("state").GetString());
        Assert.Equal(Now - 1000, json.GetProperty("timestamps").GetProperty("start").GetInt64());
        Assert.Equal(catalog.ArtworkUrl, json.GetProperty("assets").GetProperty("large_image").GetString());
        Assert.Equal("THE ALBUM", json.GetProperty("assets").GetProperty("large_text").GetString());

        // 在放时没有暂停图标：small_image 这个键根本不出现（空串 Discord 报长度不够，整份作废）。
        Assert.False(json.GetProperty("assets").TryGetProperty("small_image", out _));
        var button = Assert.Single(json.GetProperty("buttons").EnumerateArray().ToList());
        Assert.Equal("在 Apple Music 打开", button.GetProperty("label").GetString());
    }

    [Fact]
    public void 清空状态时activity是null()
    {
        using var doc = JsonDocument.Parse(DiscordActivity.BuildSetActivity(null, 1, "1"));
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("args").GetProperty("activity").ValueKind);
    }

    // ---------------- 节流 ----------------

    [Fact]
    public void 节流_二十秒最多五次()
    {
        var limiter = new DiscordRateLimiter();
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(1000 + i, limiter.NextAllowedMs(1000 + i, DiscordChange.Major));
            limiter.Record(1000 + i);
        }

        // 第六次要等第一次滚出 20 秒窗口。
        Assert.Equal(1000 + DiscordRateLimiter.WindowMs, limiter.NextAllowedMs(1010, DiscordChange.Major));
    }

    /// <summary>
    /// 歌词一句一句换得很勤，按它的节奏发会把额度吃光，换歌、暂停就要排到窗口滚过去 —— 歌词隔 5 秒才发一次，
    /// 二十秒里最多占四次，留一次给要紧的变化。
    /// </summary>
    [Fact]
    public void 节流_歌词隔五秒才发一次_留一次额度给换歌()
    {
        var limiter = new DiscordRateLimiter();
        long t = 0;
        for (var i = 0; i < 4; i++)
        {
            t = limiter.NextAllowedMs(t, DiscordChange.Text);
            limiter.Record(t);
        }

        Assert.Equal(15_000, t);

        // 第五句歌词要再隔 5 秒；而换歌此刻就能发。
        Assert.Equal(20_000, limiter.NextAllowedMs(16_000, DiscordChange.Text));
        Assert.Equal(16_000, limiter.NextAllowedMs(16_000, DiscordChange.Major));
    }

    // ---------------- 帧 ----------------

    [Fact]
    public async Task 帧编解码往返_对方关了返回null_长度离谱当坏连接()
    {
        var stream = new MemoryStream();
        stream.Write(DiscordFrame.Encode(DiscordOpcode.Frame, "{\"evt\":\"READY\"}"));
        stream.Position = 0;

        var frame = await DiscordFrame.ReadAsync(stream, CancellationToken.None);
        Assert.Equal(DiscordOpcode.Frame, frame!.Value.Opcode);
        Assert.Equal("READY", DiscordFrame.Inspect(frame.Value.Json).Evt);
        Assert.Null(await DiscordFrame.ReadAsync(stream, CancellationToken.None));

        var huge = new byte[8];
        BitConverter.TryWriteBytes(huge.AsSpan(0), 1);
        BitConverter.TryWriteBytes(huge.AsSpan(4), DiscordFrame.MaxPayloadBytes + 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => DiscordFrame.ReadAsync(new MemoryStream(huge), CancellationToken.None));

        Assert.Equal(4000, DiscordFrame.Inspect("{\"code\":4000,\"message\":\"Invalid Client ID\"}").Code);
        var error = DiscordFrame.Inspect("{\"evt\":\"ERROR\",\"data\":{\"code\":4002}}");
        Assert.Equal("ERROR", error.Evt);
        Assert.Equal(4002, error.Code);
        var broken = DiscordFrame.Inspect("{坏");
        Assert.Null(broken.Evt);
        Assert.Null(broken.Code);
    }

    // ---------------- 连接（假的 Discord 管道） ----------------

    [Fact]
    public void 列管道只列出真有的那几个()
    {
        using var fake = new FakeDiscord(index: 3);
        var pipes = DiscordPresenceClient.CandidatePipes(fake.Prefix);
        Assert.Equal(new[] { fake.Prefix + "3" }, pipes);
    }

    [Fact]
    public async Task 握手之后发出状态_撤掉时发一次清空()
    {
        using var fake = new FakeDiscord();
        using var client = new DiscordPresenceClient(fake.Prefix, null, 4242);

        client.Configure("123456789");
        client.Offer(Activity(lyric: "第一句", start: Now));

        await fake.AcceptAsync();
        var handshake = await fake.ReadAsync();
        Assert.Equal(DiscordOpcode.Handshake, handshake.Opcode);
        using (var doc = JsonDocument.Parse(handshake.Json))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("v").GetInt32());
            Assert.Equal("123456789", doc.RootElement.GetProperty("client_id").GetString());
        }

        await fake.SendReadyAsync();
        var set = await fake.ReadAsync();
        Assert.Equal(DiscordOpcode.Frame, set.Opcode);
        using (var doc = JsonDocument.Parse(set.Json))
        {
            Assert.Equal(4242, doc.RootElement.GetProperty("args").GetProperty("pid").GetInt32());
            Assert.Equal("歌名", doc.RootElement.GetProperty("args").GetProperty("activity").GetProperty("details").GetString());
        }

        await WaitFor(() => client.State == DiscordLinkState.Connected);

        client.Offer(null);
        var clear = await fake.ReadAsync();
        using (var doc = JsonDocument.Parse(clear.Json))
        {
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("args").GetProperty("activity").ValueKind);
        }
    }

    /// <summary>没在放歌就不去连 Discord（也不扫管道）：开着这个功能、什么都不放的时候，Discord 那边不该看见我们。</summary>
    [Fact]
    public async Task 没东西要显示时不连()
    {
        using var fake = new FakeDiscord();
        using var client = new DiscordPresenceClient(fake.Prefix, null, 1);
        client.Configure("123");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fake.AcceptAsync(TimeSpan.FromMilliseconds(1200)));
        await WaitFor(() => client.State == DiscordLinkState.Idle);
    }

    [Fact]
    public async Task 应用ID被拒时报出来_不发状态()
    {
        using var fake = new FakeDiscord();
        using var client = new DiscordPresenceClient(fake.Prefix, null, 1);
        client.Configure("bad");
        client.Offer(Activity(lyric: "x y", start: Now));

        await fake.AcceptAsync();
        await fake.ReadAsync();
        await fake.SendAsync(DiscordOpcode.Close, "{\"code\":4000,\"message\":\"Invalid Client ID\"}");

        await WaitFor(() => client.State == DiscordLinkState.Rejected);
        Assert.Equal(0, client.SentCount);
    }

    /// <summary>Discord 关掉（或者重启）之后，再开起来时自动连回去、把手上那一份重新发一遍。</summary>
    [Fact]
    public async Task Discord关了连接之后自动重连并重发()
    {
        using var fake = new FakeDiscord();
        using var client = new DiscordPresenceClient(fake.Prefix, null, 1);
        client.Configure("123");
        client.Offer(Activity(lyric: "x y", start: Now));

        await fake.AcceptAsync();
        await fake.ReadAsync();
        await fake.SendReadyAsync();
        await fake.ReadAsync();
        await WaitFor(() => client.State == DiscordLinkState.Connected);

        fake.Restart();
        await WaitFor(() => client.State != DiscordLinkState.Connected);

        await fake.AcceptAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DiscordOpcode.Handshake, (await fake.ReadAsync()).Opcode);
        await fake.SendReadyAsync();
        var again = await fake.ReadAsync();
        using var doc = JsonDocument.Parse(again.Json);
        Assert.Equal("x y", doc.RootElement.GetProperty("args").GetProperty("activity").GetProperty("assets").GetProperty("large_text").GetString());
    }

    [Fact]
    public async Task Discord发PING时回PONG_回ERROR时不断开()
    {
        using var fake = new FakeDiscord();
        using var client = new DiscordPresenceClient(fake.Prefix, null, 1);
        client.Configure("123");
        client.Offer(Activity(lyric: "x y", start: Now));

        await fake.AcceptAsync();
        await fake.ReadAsync();
        await fake.SendReadyAsync();
        await fake.ReadAsync();

        await fake.SendAsync(DiscordOpcode.Ping, "{\"n\":7}");
        var pong = await fake.ReadAsync();
        Assert.Equal(DiscordOpcode.Pong, pong.Opcode);
        Assert.Equal("{\"n\":7}", pong.Json);

        await fake.SendAsync(DiscordOpcode.Frame, "{\"cmd\":\"SET_ACTIVITY\",\"evt\":\"ERROR\",\"data\":{\"code\":4000,\"message\":\"m\"}}");
        client.Offer(Activity(lyric: "x y", start: Now) with { Details = "另一首" });
        var next = await fake.ReadAsync();
        Assert.Equal(DiscordOpcode.Frame, next.Opcode);
        Assert.Equal(DiscordLinkState.Connected, client.State);
    }

    /// <summary>关掉功能：先撤掉状态，再断开（关管道 Discord 也会撤，但先发清空不用等它发现）。</summary>
    [Fact]
    public async Task 关掉时先撤掉状态再断开()
    {
        using var fake = new FakeDiscord();
        using var client = new DiscordPresenceClient(fake.Prefix, null, 1);
        client.Configure("123");
        client.Offer(Activity(lyric: "x y", start: Now));

        await fake.AcceptAsync();
        await fake.ReadAsync();
        await fake.SendReadyAsync();
        await fake.ReadAsync();
        await WaitFor(() => client.State == DiscordLinkState.Connected);

        client.Configure(null);
        var clear = await fake.ReadAsync();
        using (var doc = JsonDocument.Parse(clear.Json))
        {
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("args").GetProperty("activity").ValueKind);
        }

        Assert.Null(await fake.TryReadAsync());
        await WaitFor(() => client.State == DiscordLinkState.Off);
    }

    /// <summary>连真的 Discord 等于在用户的资料上公开一首歌。测试只许用带假管道前缀的那个构造函数。</summary>
    [Fact]
    public void 测试里不许用连真Discord的那个构造函数()
    {
        var offenders = Directory.GetFiles(SourceDirectory(), "*.cs", SearchOption.AllDirectories)
            // 拼出来，免得这一行自己被当成违规。
            .Where(f => File.ReadAllText(f).Contains("new DiscordPresenceClient" + "()", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ToList();
        Assert.Empty(offenders);
    }

    // ---------------- Apple 公开搜索 ----------------

    private const string SearchJson = """
        {"resultCount":4,"results":[
          {"wrapperType":"track","kind":"song","trackName":"朝を待つ","artistName":"别的人","collectionName":"翻唱集","trackTimeMillis":261000,
           "artworkUrl100":"https://is1-ssl.mzstatic.com/wrong/100x100bb.jpg","trackViewUrl":"https://music.apple.com/us/album/wrong/1?i=1&uo=4"},
          {"wrapperType":"track","kind":"song","trackName":"朝を待つ","artistName":"TESTBAND","collectionName":"朝を待つ - Single","trackTimeMillis":261000,
           "artworkUrl100":"https://is1-ssl.mzstatic.com/single/100x100bb.jpg","trackViewUrl":"https://music.apple.com/us/album/single/2?i=2&uo=4"},
          {"wrapperType":"track","kind":"song","trackName":"朝を待つ","artistName":"TESTBAND","collectionName":"THE ALBUM","trackTimeMillis":261500,
           "artworkUrl100":"https://is1-ssl.mzstatic.com/book/100x100bb.jpg","trackViewUrl":"https://music.apple.com/us/album/book/3?i=3&uo=4"},
          {"wrapperType":"artist","kind":"music-video","trackName":"朝を待つ","artistName":"TESTBAND"}
        ]}
        """;

    [Fact]
    public void 认这一首_曲名艺人是门槛_专辑相同的优先_封面放大到512_链接去掉来源标记()
    {
        var items = AppleCatalogLookup.Parse(SearchJson)!;
        Assert.Equal(3, items.Count);

        var match = AppleCatalogLookup.Pick(Song, TimeSpan.FromSeconds(261), items, out var candidates)!;
        Assert.Equal(2, candidates);
        Assert.Equal("https://is1-ssl.mzstatic.com/book/512x512bb.jpg", match.ArtworkUrl);
        Assert.Equal("https://music.apple.com/us/album/book/3?i=3", match.TrackUrl);
    }

    [Fact]
    public void 艺人对不上就不认_挂一张别的歌的封面比挂图标糟()
    {
        var items = AppleCatalogLookup.Parse(SearchJson)!;
        Assert.Null(AppleCatalogLookup.Pick(new TrackInfo("朝を待つ", "Other", ""), TimeSpan.Zero, items, out _));
        Assert.Null(AppleCatalogLookup.Pick(new TrackInfo("夕方", "TESTBAND", ""), TimeSpan.Zero, items, out _));
    }

    [Fact]
    public void 曲名带括号说明的宽松地也认()
    {
        var items = AppleCatalogLookup.Parse("""
            {"results":[{"kind":"song","trackName":"Song (feat. B)","artistName":"A","collectionName":"X",
             "artworkUrl100":"https://a/100x100bb.jpg","trackViewUrl":"https://music.apple.com/x"}]}
            """)!;
        Assert.NotNull(AppleCatalogLookup.Pick(new TrackInfo("Song", "A", ""), TimeSpan.Zero, items, out _));
        Assert.Null(AppleCatalogLookup.Parse("不是 JSON"));
        Assert.Null(AppleCatalogLookup.Parse("{\"x\":1}"));
    }

    [Fact]
    public async Task 搜索只发曲名与艺人_结论记住_没问成的不记住()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SearchJson) });
        using var lookup = new AppleCatalogLookup(new HttpClient(handler));

        var first = await lookup.FindAsync(Song, TimeSpan.FromSeconds(261), "jp", CancellationToken.None);
        Assert.Equal(AppleCatalogStatus.Found, first.Status);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("itunes.apple.com", request.Host);
        Assert.Contains("country=jp", request.Query, StringComparison.Ordinal);
        var term = Uri.UnescapeDataString(request.Query.Split('&').Single(p => p.TrimStart('?').StartsWith("term=", StringComparison.Ordinal)).TrimStart('?')["term=".Length..]);
        Assert.Equal("朝を待つ TESTBAND", term);

        await lookup.FindAsync(Song, TimeSpan.FromSeconds(261), "jp", CancellationToken.None);
        Assert.Single(handler.Requests);

        var failing = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        using var flaky = new AppleCatalogLookup(new HttpClient(failing));
        Assert.Equal(AppleCatalogStatus.Unavailable, (await flaky.FindAsync(Song, TimeSpan.Zero, "us", CancellationToken.None)).Status);
        Assert.Equal(AppleCatalogStatus.Unavailable, (await flaky.FindAsync(Song, TimeSpan.Zero, "us", CancellationToken.None)).Status);
        Assert.Equal(2, failing.Requests.Count);
    }

    [Fact]
    public async Task 本区没有时按us区再找一次()
    {
        var handler = new StubHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.Query.Contains("country=us", StringComparison.Ordinal)
                ? SearchJson
                : "{\"resultCount\":0,\"results\":[]}"),
        });
        using var lookup = new AppleCatalogLookup(new HttpClient(handler));

        var result = await lookup.FindAsync(Song, TimeSpan.Zero, "cn", CancellationToken.None);
        Assert.Equal(AppleCatalogStatus.Found, result.Status);
        Assert.Equal(2, handler.Requests.Count);
    }

    // ---------------- 设置 ----------------

    [Fact]
    public void 默认关_没有默认应用ID_没填就不发()
    {
        var settings = new AppSettings();
        Assert.False(settings.DiscordPresence);
        Assert.Equal(string.Empty, settings.DiscordClientId);
        Assert.True(settings.DiscordShowLyric);
        Assert.True(settings.DiscordShowCover);

        // 开着但没填应用 ID：不连、不发（也就不会去查封面）。填的全是空格算没填。
        Assert.False(new AppSettings { DiscordPresence = true }.DiscordActive);
        var blank = new AppSettings { DiscordPresence = true, DiscordClientId = "  " };
        blank.Normalize();
        Assert.Equal(string.Empty, blank.DiscordClientId);
        Assert.False(blank.DiscordActive);
        Assert.False(new AppSettings { DiscordClientId = "42" }.DiscordActive);
        Assert.True(new AppSettings { DiscordPresence = true, DiscordClientId = "42" }.DiscordActive);

        var json = JsonSerializer.Serialize(new AppSettings { DiscordPresence = true, DiscordClientId = " 42 " }, AppSettings.JsonOptions);
        Assert.Contains("\"discordPresence\": true", json, StringComparison.Ordinal);
        var back = JsonSerializer.Deserialize<AppSettings>(json, AppSettings.JsonOptions)!;
        back.Normalize();
        Assert.Equal("42", back.DiscordClientId);
    }

    // ---------------- 代码审查之后补的 ----------------

    /// <summary>
    /// 新歌开头常是三次要紧的发送（第一份、封面晚到、补上终点），再来两句歌词窗口就满了，接着换歌要等七八秒 ——
    /// Discord 上一直挂着上一首。窗口里已经有四次时，最后那一次只给要紧的变化。
    /// </summary>
    [Fact]
    public void 节流_窗口里只剩最后一次额度时只给换歌不给歌词()
    {
        var limiter = new DiscordRateLimiter();
        limiter.Record(0);
        limiter.Record(1_000);
        limiter.Record(2_000);
        Assert.Equal(7_000, limiter.NextAllowedMs(7_000, DiscordChange.Text));
        limiter.Record(7_000);

        // 第四次之后：歌词等第一次滚出窗口，换歌当场就发。
        Assert.Equal(20_000, limiter.NextAllowedMs(12_000, DiscordChange.Text));
        Assert.Equal(12_000, limiter.NextAllowedMs(12_000, DiscordChange.Major));
    }

    /// <summary>
    /// 图片链接比按钮链接短得多（256 vs 512 个字符）：太长的封面链接整份状态都会被拒。退回 Apple Music 图标，按钮照给。
    /// </summary>
    [Fact]
    public void 封面链接超过256个字符时退回AppleMusic图标_按钮照给()
    {
        var longArt = "https://is1-ssl.mzstatic.com/image/thumb/" + new string('a', 300) + "/512x512bb.jpg";
        Assert.True(DiscordText.IsUsableUrl(longArt));
        Assert.False(DiscordText.IsUsableImageUrl(longArt));

        var activity = DiscordPresenceComposer.Compose(Song, true, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(200), Now, null,
            new AppleCatalogMatch(longArt, "https://music.apple.com/jp/album/x/1?i=2"))!;
        Assert.Equal(DiscordPresenceComposer.DefaultImageKey, activity.LargeImage);
        Assert.NotNull(activity.Button);

        var shortArt = "https://is1-ssl.mzstatic.com/image/thumb/a/512x512bb.jpg";
        var ok = DiscordPresenceComposer.Compose(Song, true, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(200), Now, null,
            new AppleCatalogMatch(shortArt, "https://music.apple.com/jp/album/x/1?i=2"))!;
        Assert.Equal(shortArt, ok.LargeImage);
    }

    /// <summary>
    /// 本机区不是 Apple 的商店区时接口回 400：那算「这一区没有」、退回 us 区；算成「没问成」的话永远不退回、
    /// 每分钟把曲名艺人再发一遍。限流、超时、5xx 才是没问成。
    /// </summary>
    [Fact]
    public async Task 本区参数被拒算没有_按us区再找()
    {
        Assert.Equal(AppleCatalogStatus.NotFound, AppleCatalogLookup.ClassifyFailure(400));
        Assert.Equal(AppleCatalogStatus.NotFound, AppleCatalogLookup.ClassifyFailure(404));
        Assert.Equal(AppleCatalogStatus.Unavailable, AppleCatalogLookup.ClassifyFailure(403));
        Assert.Equal(AppleCatalogStatus.Unavailable, AppleCatalogLookup.ClassifyFailure(408));
        Assert.Equal(AppleCatalogStatus.Unavailable, AppleCatalogLookup.ClassifyFailure(429));
        Assert.Equal(AppleCatalogStatus.Unavailable, AppleCatalogLookup.ClassifyFailure(503));

        var handler = new StubHandler(request => request.RequestUri!.Query.Contains("country=us", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SearchJson) }
            : new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"errorMessage\":\"Invalid value(s) for key(s): [country]\"}") });
        using var lookup = new AppleCatalogLookup(new HttpClient(handler));

        var result = await lookup.FindAsync(Song, TimeSpan.FromSeconds(261), "ir", CancellationToken.None);
        Assert.Equal(AppleCatalogStatus.Found, result.Status);
        Assert.Equal(2, handler.Requests.Count);

        // 结论记住了：同一首不再问。
        await lookup.FindAsync(Song, TimeSpan.FromSeconds(261), "ir", CancellationToken.None);
        Assert.Equal(2, handler.Requests.Count);
    }

    /// <summary>
    /// 艺人不按子串认：Eve 不是 Steve Aoki、AI 不是 Kaito Ishikawa。拆成一位一位的名字，有一位逐字相同才算。
    /// </summary>
    [Fact]
    public void 艺人按一位一位的名字认_不按子串认()
    {
        Assert.False(AppleCatalogLookup.SharesArtist("Eve", "Steve Aoki"));
        Assert.False(AppleCatalogLookup.SharesArtist("Kaito Ishikawa", "AI"));
        Assert.False(AppleCatalogLookup.SharesArtist("Featherstone", "herstone"));
        Assert.True(AppleCatalogLookup.SharesArtist("TESTBAND & Someone", "TESTBAND"));
        Assert.True(AppleCatalogLookup.SharesArtist("Ado", "Vaundy, Ado"));
        Assert.True(AppleCatalogLookup.SharesArtist("Aimer feat. Vaundy", "Vaundy"));
        Assert.True(AppleCatalogLookup.SharesArtist("Florence and the Machine", "Florence + The Machine"));
        Assert.True(AppleCatalogLookup.SharesArtist("米津玄師、菅田将暉", "菅田将暉"));

        var items = AppleCatalogLookup.Parse("""
            {"results":[{"kind":"song","trackName":"Home","artistName":"Steve Aoki","collectionName":"X","trackTimeMillis":200000,
             "artworkUrl100":"https://a/100x100bb.jpg","trackViewUrl":"https://music.apple.com/x"}]}
            """)!;
        Assert.Null(AppleCatalogLookup.Pick(new TrackInfo("Home", "Eve", ""), TimeSpan.FromSeconds(200), items, out _));
    }

    /// <summary>
    /// 曲名与艺人都只是「差不多」（宽松曲名 + 只对上其中一位艺人）时，要专辑或时长作证才认；有一样对上就认。
    /// </summary>
    [Fact]
    public void 曲名艺人都只是差不多时要专辑或时长作证()
    {
        var items = AppleCatalogLookup.Parse("""
            {"results":[{"kind":"song","trackName":"Song (Remix)","artistName":"Aimer & Vaundy","collectionName":"Remixes","trackTimeMillis":240000,
             "artworkUrl100":"https://a/100x100bb.jpg","trackViewUrl":"https://music.apple.com/x"}]}
            """)!;
        Assert.Null(AppleCatalogLookup.Pick(new TrackInfo("Song", "Aimer", ""), TimeSpan.Zero, items, out _));
        Assert.Null(AppleCatalogLookup.Pick(new TrackInfo("Song", "Aimer", ""), TimeSpan.FromSeconds(180), items, out _));
        Assert.NotNull(AppleCatalogLookup.Pick(new TrackInfo("Song", "Aimer", "Remixes"), TimeSpan.Zero, items, out _));
        Assert.NotNull(AppleCatalogLookup.Pick(new TrackInfo("Song", "Aimer", ""), TimeSpan.FromSeconds(241), items, out _));
    }

    /// <summary>
    /// 连接（握手最多等 5 秒）的这段时间里关掉了功能：连上之后不许再把连之前那一份发出去 ——
    /// 那等于关掉之后照样把一首歌公开在资料上一次。连上之后第一帧只能是清空。
    /// </summary>
    [Fact]
    public async Task 连接途中关掉功能_连上之后不发连之前那一份()
    {
        using var fake = new FakeDiscord();
        using var client = new DiscordPresenceClient(fake.Prefix, null, 1);
        client.Configure("123");
        client.Offer(Activity(lyric: "x y", start: Now));

        await fake.AcceptAsync();
        Assert.Equal(DiscordOpcode.Handshake, (await fake.ReadAsync()).Opcode);

        client.Offer(null);
        client.Configure(null);
        await fake.SendReadyAsync();

        var first = await fake.TryReadAsync();
        if (first is not null)
        {
            using var doc = JsonDocument.Parse(first.Value.Json);
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("args").GetProperty("activity").ValueKind);
        }

        Assert.Equal(0, client.SentCount);
        await WaitFor(() => client.State == DiscordLinkState.Off);
    }

    /// <summary>连接途中换了歌：连上之后发的是新的那一份，不是先发一遍旧的（白占一次额度、还闪一下上一首）。</summary>
    [Fact]
    public async Task 连接途中换了歌_连上之后发的是新的那一份()
    {
        using var fake = new FakeDiscord();
        using var client = new DiscordPresenceClient(fake.Prefix, null, 1);
        client.Configure("123");
        client.Offer(Activity(lyric: "旧的", start: Now));

        await fake.AcceptAsync();
        await fake.ReadAsync();
        client.Offer(Activity(lyric: "旧的", start: Now) with { Details = "新歌" });
        await fake.SendReadyAsync();

        var set = await fake.ReadAsync();
        using var doc = JsonDocument.Parse(set.Json);
        Assert.Equal("新歌", doc.RootElement.GetProperty("args").GetProperty("activity").GetProperty("details").GetString());
    }

    /// <summary>Discord 关了连接：等重连的那 3 秒里不再报「已连上」。</summary>
    [Fact]
    public async Task 断开之后等重连时不报已连上()
    {
        using var fake = new FakeDiscord();
        using var client = new DiscordPresenceClient(fake.Prefix, null, 1);
        client.Configure("123");
        client.Offer(Activity(lyric: "x y", start: Now));

        await fake.AcceptAsync();
        await fake.ReadAsync();
        await fake.SendReadyAsync();
        await fake.ReadAsync();
        await WaitFor(() => client.State == DiscordLinkState.Connected);

        fake.Restart();

        // 3 秒的退避还没过完就已经不是「已连上」了（原来要等到 3 秒后去重连时才变）。
        await WaitFor(() => client.State == DiscordLinkState.Connecting, timeoutMs: 1_500);
    }

    /// <summary>
    /// 应用 ID 被拒、在退避（60 秒）时歌停了一下又接着放：设置页要报回「ID 不对」，不能停在「此刻没在放歌」。
    /// </summary>
    [Fact]
    public async Task 退避中没东西要显示之后再有歌_报回原来那个原因()
    {
        using var fake = new FakeDiscord();
        using var client = new DiscordPresenceClient(fake.Prefix, null, 1);
        client.Configure("bad");
        client.Offer(Activity(lyric: "x y", start: Now));

        await fake.AcceptAsync();
        await fake.ReadAsync();
        await fake.SendAsync(DiscordOpcode.Close, "{\"code\":4000,\"message\":\"Invalid Client ID\"}");
        await WaitFor(() => client.State == DiscordLinkState.Rejected);

        client.Offer(null);
        await WaitFor(() => client.State == DiscordLinkState.Idle);
        client.Offer(Activity(lyric: "x y", start: Now));
        await WaitFor(() => client.State == DiscordLinkState.Rejected, timeoutMs: 2_000);
    }

    /// <summary>
    /// 握手时 Discord 因为别的原因（限流 4002 之类）关了连接：不是「应用 ID 不对」—— 只有 4000 是。报「没准备好」，过一会儿再连。
    /// </summary>
    [Fact]
    public async Task 握手被别的关闭码回绝不算应用ID不对()
    {
        using var fake = new FakeDiscord();
        using var client = new DiscordPresenceClient(fake.Prefix, null, 1);
        client.Configure("123");
        client.Offer(Activity(lyric: "x y", start: Now));

        await fake.AcceptAsync();
        await fake.ReadAsync();
        await fake.SendAsync(DiscordOpcode.Close, "{\"code\":4002,\"message\":\"Rate limited\"}");

        await WaitFor(() => client.State == DiscordLinkState.NotReady);
        Assert.NotEqual(string.Empty, SettingsWindow.DiscordStatusLine(DiscordLinkState.NotReady));
        Assert.NotEqual(SettingsWindow.DiscordStatusLine(DiscordLinkState.Rejected), SettingsWindow.DiscordStatusLine(DiscordLinkState.NotReady));
    }

    // ---------------- 状态卡上的那一句 ----------------

    private static readonly TrackInfo Other = new("夕方", "TESTBAND", "THE ALBUM");

    [Fact]
    public void 那一句_空的不覆盖_换了歌不用_久不再报就扔()
    {
        var line = new DiscordLineMemory();
        line.Note(Song, "第一句", 0);
        line.Note(Song, "  ", 100);
        Assert.Equal("第一句", line.Current(Song, playing: true, 200));
        Assert.Null(line.Current(Other, playing: true, 200));

        Assert.Equal("第一句", line.Current(Song, playing: true, DiscordLineMemory.StaleMs));
        Assert.Null(line.Current(Song, playing: true, DiscordLineMemory.StaleMs + 1));

        // 过期的扔掉了：之后暂停也不会再出来。
        Assert.Null(line.Current(Song, playing: false, DiscordLineMemory.StaleMs + 2));
    }

    /// <summary>
    /// 往回拖、按「上一首」从头重放、单曲循环回到开头：曲目没变，手上那一句是这一遍还没唱到的。跳转要把它作废，
    /// 而且接下来一小会儿报上来的也不信（歌词页上可能还是跳之前的高亮）。
    /// </summary>
    [Fact]
    public void 那一句_跳转作废_之后一小会儿报上来的不信()
    {
        var line = new DiscordLineMemory();
        line.Note(Song, "第三十句", 0);
        line.Forget(1_000);
        Assert.Null(line.Current(Song, playing: true, 1_000));

        line.Note(Song, "第三十句", 1_000 + DiscordLineMemory.BlockAfterResetMs - 1);
        Assert.Null(line.Current(Song, playing: true, 1_000 + DiscordLineMemory.BlockAfterResetMs));

        line.Note(Song, "第一句", 1_000 + DiscordLineMemory.BlockAfterResetMs);
        Assert.Equal("第一句", line.Current(Song, playing: true, 1_000 + DiscordLineMemory.BlockAfterResetMs));
    }

    /// <summary>
    /// 暂停时还没过期的那一句一直挂着（歌词条上它也停在那儿）；暂停那一刻已经过期的不会被续回来 ——
    /// 原来暂停时不管过没过期一律续上：关了歌词页听两分钟、一暂停，两分钟前那句又挂了回去。
    /// </summary>
    [Fact]
    public void 那一句_暂停时还新鲜的不过期_已经过期的不会被暂停续回来()
    {
        // 控制器每 500ms 问一次。
        var fresh = new DiscordLineMemory();
        fresh.Note(Song, "停住的那句", 0);
        for (long t = 9_000; t <= 60_000; t += 500)
        {
            Assert.Equal("停住的那句", fresh.Current(Song, playing: false, t));
        }

        Assert.Equal("停住的那句", fresh.Current(Song, playing: true, 60_000 + DiscordLineMemory.StaleMs));
        Assert.Null(fresh.Current(Song, playing: true, 60_000 + DiscordLineMemory.StaleMs + 1));

        var stale = new DiscordLineMemory();
        stale.Note(Song, "两分钟前那句", 0);
        for (long t = 500; t <= DiscordLineMemory.StaleMs; t += 500)
        {
            Assert.Equal("两分钟前那句", stale.Current(Song, playing: true, t));
        }

        Assert.Null(stale.Current(Song, playing: true, 30_000));
        Assert.Null(stale.Current(Song, playing: false, 120_000));
        Assert.Null(stale.Current(Song, playing: false, 120_500));

        // 期间一次都没问过（「显示当前这句歌词」或整个功能关着、刚打开），一上来就是暂停：两分钟前那句同样不许出来。
        var untouched = new DiscordLineMemory();
        untouched.Note(Song, "两分钟前那句", 0);
        Assert.Null(untouched.Current(Song, playing: false, 120_000));
    }

    // ---------------- 什么时候查封面、什么时候发 ----------------

    /// <summary>
    /// 只在连着 Discord 时去 Apple 查封面：Discord 没开、应用 ID 不对时查到了也显示不出来，等于白白把听歌记录发给 Apple。
    /// </summary>
    [Fact]
    public void 封面只在连着Discord时查()
    {
        Assert.True(DiscordPresenceTiming.WantsCover(true, DiscordLinkState.Connected));
        foreach (var state in new[] { DiscordLinkState.Off, DiscordLinkState.Idle, DiscordLinkState.Connecting,
                     DiscordLinkState.NoDiscord, DiscordLinkState.Rejected, DiscordLinkState.NotReady })
        {
            Assert.False(DiscordPresenceTiming.WantsCover(true, state));
        }

        Assert.False(DiscordPresenceTiming.WantsCover(false, DiscordLinkState.Connected));
    }

    /// <summary>
    /// 换歌后时长还是 0 时先不查（按时长挑版本那一段用不上、结论还按本次运行记住），最多等 1.5 秒；
    /// 查过有结论的不再查，没问成的到点再问。
    /// </summary>
    [Fact]
    public void 封面等时长定下来再查_最多等一秒半()
    {
        var wait = DiscordPresenceTiming.CoverWaitForDurationMs;
        Assert.False(DiscordPresenceTiming.ShouldLookUpCover(true, false, 100, 0, null, TimeSpan.Zero, 100));
        Assert.True(DiscordPresenceTiming.ShouldLookUpCover(true, false, 100, 0, null, TimeSpan.FromSeconds(200), 100));
        Assert.True(DiscordPresenceTiming.ShouldLookUpCover(true, false, wait, 0, null, TimeSpan.Zero, wait));

        Assert.False(DiscordPresenceTiming.ShouldLookUpCover(false, false, wait, 0, null, TimeSpan.FromSeconds(200), wait));
        Assert.False(DiscordPresenceTiming.ShouldLookUpCover(true, true, wait, 0, null, TimeSpan.FromSeconds(200), wait));
        Assert.False(DiscordPresenceTiming.ShouldLookUpCover(true, false, wait, 0, AppleCatalogStatus.Found, TimeSpan.FromSeconds(200), wait));
        Assert.False(DiscordPresenceTiming.ShouldLookUpCover(true, false, wait, 0, AppleCatalogStatus.NotFound, TimeSpan.FromSeconds(200), wait));
        Assert.False(DiscordPresenceTiming.ShouldLookUpCover(true, false, 5_000, 60_000, AppleCatalogStatus.Unavailable, TimeSpan.FromSeconds(200), 5_000));
        Assert.True(DiscordPresenceTiming.ShouldLookUpCover(true, false, 60_000, 60_000, AppleCatalogStatus.Unavailable, TimeSpan.FromSeconds(200), 60_000));
    }

    [Fact]
    public void 换歌后先等封面与时长_最多两秒半()
    {
        var settle = DiscordPresenceTiming.SettleMs;
        var length = TimeSpan.FromSeconds(200);

        // 封面还没结论（在等时长再查、或者在查）。
        Assert.True(DiscordPresenceTiming.IsSettling(100, true, false, null, false, length));
        Assert.True(DiscordPresenceTiming.IsSettling(100, true, true, null, false, length));
        Assert.False(DiscordPresenceTiming.IsSettling(100, true, false, AppleCatalogStatus.Found, false, length));
        Assert.False(DiscordPresenceTiming.IsSettling(100, false, false, null, false, length));

        // 在放而时长还是 0。
        Assert.True(DiscordPresenceTiming.IsSettling(100, false, false, null, true, TimeSpan.Zero));
        Assert.False(DiscordPresenceTiming.IsSettling(100, false, false, null, false, TimeSpan.Zero));

        // 等够了就发。
        Assert.False(DiscordPresenceTiming.IsSettling(settle, true, true, null, true, TimeSpan.Zero));
    }

    /// <summary>刚打开、换歌后还在等的那一两秒，有歌在放时设置页说「正在连」，不说「此刻没在放歌」。</summary>
    [Fact]
    public void 有歌在放时不报没在放歌()
    {
        Assert.Equal(DiscordLinkState.Connecting, DiscordPresenceTiming.Reported(DiscordLinkState.Idle, true, true, true));
        Assert.Equal(DiscordLinkState.Idle, DiscordPresenceTiming.Reported(DiscordLinkState.Idle, true, true, false));
        Assert.Equal(DiscordLinkState.Rejected, DiscordPresenceTiming.Reported(DiscordLinkState.Rejected, true, true, true));
        Assert.Equal(DiscordLinkState.Connected, DiscordPresenceTiming.Reported(DiscordLinkState.Connected, true, true, true));

        // 开着但没填应用 ID：说清楚差的是这个，别让人去查 Discord 开没开。关着时不提。
        Assert.Equal(DiscordLinkState.NeedsClientId, DiscordPresenceTiming.Reported(DiscordLinkState.Off, true, false, true));
        Assert.Equal(DiscordLinkState.Off, DiscordPresenceTiming.Reported(DiscordLinkState.Off, false, false, true));
    }

    /// <summary>暂停满一分钟才撤，接着放当场挂回去，再暂停重新数一分钟。</summary>
    [Fact]
    public void 暂停满一分钟就不显示_接着放当场回来()
    {
        var pause = new DiscordPauseTimer();
        Assert.False(pause.Update(playing: true, 500_000));

        Assert.False(pause.Update(playing: false, 500_500));
        Assert.False(pause.Update(playing: false, 560_499));
        Assert.True(pause.Update(playing: false, 560_500));
        Assert.True(pause.Update(playing: false, 9_000_000));

        Assert.False(pause.Update(playing: true, 9_000_500));
        Assert.False(pause.Hidden);
        Assert.False(pause.Update(playing: false, 9_001_000));
        Assert.True(pause.Update(playing: false, 9_061_000));

        // 功能关掉再打开：重新数，不会一打开就什么都不显示。
        pause.Reset();
        Assert.False(pause.Hidden);
        Assert.False(pause.Update(playing: false, 9_062_000));
    }

    /// <summary>撤掉之后设置页说「没在放歌，不显示」：不能因为有曲目就说「正在连」，也不能只说「已连上」。别的毛病照报。</summary>
    [Fact]
    public void 暂停撤掉之后设置页说没在放歌()
    {
        static DiscordLinkState Paused(DiscordLinkState state, bool on = true, bool id = true) =>
            DiscordPresenceTiming.Reported(state, on, id, hasTrack: true, pausedOut: true);

        Assert.Equal(DiscordLinkState.Idle, Paused(DiscordLinkState.Idle));
        Assert.Equal(DiscordLinkState.Idle, Paused(DiscordLinkState.Connected));
        Assert.Equal(DiscordLinkState.NoDiscord, Paused(DiscordLinkState.NoDiscord));
        Assert.Equal(DiscordLinkState.NeedsClientId, Paused(DiscordLinkState.Off, id: false));
        Assert.Equal(DiscordLinkState.Off, Paused(DiscordLinkState.Off, on: false));
    }

    // ---------------- 工具 ----------------

    private static DiscordActivity Activity(string lyric, long start) =>
        new("歌名", "艺人", DiscordPresenceComposer.DefaultImageKey, lyric, null, null, start, start + 200_000, null);

    private static async Task WaitFor(Func<bool> condition, int timeoutMs = 10_000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("等不到条件成立");
            await Task.Delay(20);
        }
    }

    private static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    /// <summary>一个假的 Discord：起一个只有这条测试知道名字的管道服务端，按协议收发帧。</summary>
    private sealed class FakeDiscord : IDisposable
    {
        private readonly int _index;
        private NamedPipeServerStream _server;

        public FakeDiscord(int index = 0)
        {
            _index = index;
            Prefix = $"lyricgloss-test-ipc-{Guid.NewGuid():N}-";
            _server = Create();
        }

        public string Prefix { get; }

        private NamedPipeServerStream Create() => new(
            Prefix + _index, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        public async Task AcceptAsync(TimeSpan? timeout = null)
        {
            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
            await _server.WaitForConnectionAsync(cts.Token);
        }

        public async Task<(DiscordOpcode Opcode, string Json)> ReadAsync()
        {
            var frame = await TryReadAsync();
            Assert.NotNull(frame);
            return frame!.Value;
        }

        public async Task<(DiscordOpcode Opcode, string Json)?> TryReadAsync()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            return await DiscordFrame.ReadAsync(_server, cts.Token);
        }

        public Task SendReadyAsync() =>
            SendAsync(DiscordOpcode.Frame, "{\"cmd\":\"DISPATCH\",\"data\":{\"v\":1,\"user\":{\"username\":\"u\"}},\"evt\":\"READY\",\"nonce\":null}");

        public async Task SendAsync(DiscordOpcode opcode, string json)
        {
            await _server.WriteAsync(DiscordFrame.Encode(opcode, json));
            await _server.FlushAsync();
        }

        /// <summary>Discord 关掉又开起来：断开这一条，在同一个名字上重新等连接。</summary>
        public void Restart()
        {
            _server.Dispose();
            _server = Create();
        }

        public void Dispose() => _server.Dispose();
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests) Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request));
        }
    }
}
