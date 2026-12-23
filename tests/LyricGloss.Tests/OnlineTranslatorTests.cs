using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Translation;
using LyricGloss.Overlay;
using LyricGloss.Settings;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 各家在线服务的请求怎么写、返回怎么读。超时、断线、心跳那一套几家共用，在 <see cref="TranslationFailureTests"/>。
/// 全走假的 HttpMessageHandler，不联网、不花钱。
/// </summary>
public class OnlineTranslatorTests
{
    private const string OpenAiReply =
        "data: {\"choices\":[{\"delta\":{\"content\":\"{\\\"0\\\": \\\"译文\\\"}\"},\"finish_reason\":\"stop\"}]}\n\n"
        + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":3}}\n\ndata: [DONE]\n\n";

    private const string ClaudeReply =
        "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"m\",\"usage\":{\"input_tokens\":100,\"cache_read_input_tokens\":20,\"output_tokens\":1}}}\n\n"
        + "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\",\"thinking\":\"\"}}\n\n"
        + "event: ping\ndata: {\"type\":\"ping\"}\n\n"
        + "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"signature_delta\",\"signature\":\"x\"}}\n\n"
        + "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n"
        + "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"text_delta\",\"text\":\"{\\\"0\\\": \"}}\n\n"
        + "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"text_delta\",\"text\":\"\\\"译文\\\"}\"}}\n\n"
        + "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":44}}\n\n"
        + "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";

    [Fact]
    public async Task Claude的请求与返回()
    {
        var handler = new Script(Ok(ClaudeReply));
        using var translator = OnlineServiceCatalog.Claude.CreateTranslator("k", Fresh("claude"), http: new HttpClient(handler));

        var result = await translator.TranslateAsync(Request(), CancellationToken.None);

        Assert.Equal("译文", result.Lines[0]);
        Assert.Equal(new TokenUsage(120, 44), result.Usage);   // 命中缓存的那 20 也是输入

        var sent = handler.Sent.Single();
        Assert.Equal("https://api.anthropic.com/v1/messages", sent.Uri);
        Assert.Equal("k", sent.Headers["x-api-key"]);
        Assert.Equal(ClaudeTranslator.ApiVersion, sent.Headers["anthropic-version"]);
        Assert.False(sent.Headers.ContainsKey("Authorization"));
        Assert.True(sent.Body.GetProperty("max_tokens").GetInt32() > 8000);   // 必填；思考也算在里面
        Assert.Equal("low", sent.Body.GetProperty("output_config").GetProperty("effort").GetString());
        Assert.Equal(JsonValueKind.String, sent.Body.GetProperty("system").ValueKind);   // 系统提示词是顶层字段，不是一条消息
        Assert.Equal("user", sent.Body.GetProperty("messages")[0].GetProperty("role").GetString());

        // 这一版接口上，这几样任何型号收到都回 400。
        foreach (var banned in new[] { "temperature", "top_p", "top_k", "thinking" })
        {
            Assert.False(sent.Body.TryGetProperty(banned, out _), banned);
        }
    }

    [Fact]
    public async Task DeepSeek的新模型要显式关掉思考_旧名字不多送()
    {
        // 官方文档：不写 thinking 时默认开着，一首歌会先想上一大段，又慢又贵。
        var handler = new Script(Ok(OpenAiReply), Ok(OpenAiReply));
        using (var current = OnlineServiceCatalog.DeepSeek.CreateTranslator("k", "deepseek-flash", http: new HttpClient(handler, false)))
        {
            var result = await current.TranslateAsync(Request(), CancellationToken.None);
            Assert.Equal("译文", result.Lines[0]);
            Assert.Equal(new TokenUsage(12, 3), result.Usage);
        }

        using (var old = OnlineServiceCatalog.DeepSeek.CreateTranslator("k", "deepseek-chat", http: new HttpClient(handler, false)))
        {
            await old.TranslateAsync(Request(), CancellationToken.None);
        }

        Assert.Equal("disabled", handler.Sent[0].Body.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal("json_object", handler.Sent[0].Body.GetProperty("response_format").GetProperty("type").GetString());
        Assert.False(handler.Sent[1].Body.TryGetProperty("thinking", out _));
    }

    [Fact]
    public async Task 服务商点名不收的参数去掉再发_之后不再送()
    {
        var model = Fresh("gpt");
        var handler = new Script(
            Bad("Unsupported value: 'reasoning_effort' does not support 'low' with this model."),
            Ok(OpenAiReply), Ok(OpenAiReply));
        using var translator = OnlineServiceCatalog.OpenAi.CreateTranslator("k", model, http: new HttpClient(handler));

        Assert.Equal("译文", (await translator.TranslateAsync(Request(), CancellationToken.None)).Lines[0]);
        await translator.TranslateAsync(Request(), CancellationToken.None);

        Assert.Equal(3, handler.Sent.Count);   // 第二批不再吃那个 400
        Assert.True(handler.Sent[0].Body.TryGetProperty("reasoning_effort", out _));
        Assert.All(handler.Sent.Skip(1), sent =>
        {
            Assert.False(sent.Body.TryGetProperty("reasoning_effort", out _));
            Assert.True(sent.Body.TryGetProperty("response_format", out _));   // 没点名的留着
        });
    }

    [Fact]
    public async Task 没点名就全去掉再试一次_还是不行才报错_而且不记账()
    {
        // 400 也可能是没有这个型号、余额不足。那时参数是无辜的：记成「不收」的话，之后这个型号就一直裸奔（思考关不掉）。
        var model = Fresh("gpt");
        var handler = new Script(Bad("something is off"), Bad("something is off"), Ok(OpenAiReply));
        using var translator = OnlineServiceCatalog.OpenAi.CreateTranslator("k", model, http: new HttpClient(handler));

        var error = await Assert.ThrowsAsync<BackendRejectedException>(
            () => translator.TranslateAsync(Request(), CancellationToken.None));
        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
        Assert.Equal("something is off", error.ServerMessage);
        Assert.DoesNotContain("something", error.Message);   // 服务商的原话不进日志与气泡
        Assert.Equal(2, handler.Sent.Count);
        Assert.False(handler.Sent[1].Body.TryGetProperty("stream_options", out _));

        await translator.TranslateAsync(Request(), CancellationToken.None);
        Assert.True(handler.Sent[2].Body.TryGetProperty("reasoning_effort", out _));
    }

    [Fact]
    public async Task Key不对不重发()
    {
        var handler = new Script(new Reply(HttpStatusCode.Unauthorized, """{"error":{"message":"bad key"}}"""));
        using var translator = OnlineServiceCatalog.Claude.CreateTranslator("k", Fresh("claude"), http: new HttpClient(handler));

        var error = await Assert.ThrowsAsync<BackendRejectedException>(
            () => translator.TranslateAsync(Request(), CancellationToken.None));

        Assert.Contains("不认这个 Key", error.Message);
        Assert.Single(handler.Sent);
    }

    [Fact]
    public async Task 模型拒绝翻译时当失败报出来()
    {
        // HTTP 200 + stop_reason refusal：不单独认的话就是一首空译文，用户以为没生效。
        var refusal = new Script(Ok(
            "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"refusal\"},\"usage\":{\"output_tokens\":0}}\n\n"
            + "data: {\"type\":\"message_stop\"}\n\n"));
        using (var claude = OnlineServiceCatalog.Claude.CreateTranslator("k", Fresh("claude"), http: new HttpClient(refusal)))
        {
            var pipeline = new TranslationPipeline(claude);
            await pipeline.TranslateAsync(["walking down the road"], "FP", TrackInfo.Unknown, CancellationToken.None);
            Assert.Contains("拒绝翻译", Assert.IsType<BackendRefusedException>(pipeline.BackendFailure).Message);
        }

        var filtered = new Script(Ok("data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"content_filter\"}]}\n\n"));
        using var openAi = OnlineServiceCatalog.OpenAi.CreateTranslator("k", Fresh("gpt"), http: new HttpClient(filtered));
        await Assert.ThrowsAsync<BackendRefusedException>(() => openAi.TranslateAsync(Request(), CancellationToken.None));
    }

    [Fact]
    public async Task 流到一半报错当失败()
    {
        foreach (var (service, chunk) in new[]
                 {
                     (OnlineServiceCatalog.Claude, "data: {\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"Overloaded\"}}\n\n"),
                     (OnlineServiceCatalog.OpenRouter, "data: {\"error\":{\"code\":502,\"message\":\"Overloaded\"},\"choices\":[]}\n\n"),
                 })
        {
            using var translator = service.CreateTranslator("k", Fresh("m"), http: new HttpClient(new Script(Ok(chunk))));
            var error = await Assert.ThrowsAsync<BackendRejectedException>(
                () => translator.TranslateAsync(Request(), CancellationToken.None));
            Assert.Equal("Overloaded", error.ServerMessage);
        }
    }

    [Fact]
    public async Task 思考的时候按思考的时限等()
    {
        // Claude 默认不把思考内容发出来：「开始思考」之后流里可以很久什么都没有，按写到一半停住算会误杀。
        var thinking = new Script(new Reply(HttpStatusCode.OK,
            "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\"}}\n\n", HangAfter: true));
        using var translator = OnlineServiceCatalog.Claude.CreateTranslator("k", Fresh("claude"), http: new HttpClient(thinking));
        translator.StallTimeout = TimeSpan.FromMilliseconds(50);
        translator.ThinkingTimeout = TimeSpan.FromMilliseconds(600);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<BackendStalledException>(
            () => translator.TranslateAsync(Request(), CancellationToken.None));

        Assert.True(clock.ElapsedMilliseconds >= 500, $"只等了 {clock.ElapsedMilliseconds}ms");
        Assert.Contains("思考", error.Message);
    }

    [Fact]
    public async Task 测试连接带着同样的参数_上限写在各家认的键上()
    {
        foreach (var service in OnlineServiceCatalog.All)
        {
            var claude = service.Protocol == OnlineProtocol.Claude;
            var handler = new Script(Ok(claude ? ClaudeReply : OpenAiReply));
            using var translator = service.CreateTranslator(
                "k", Fresh("m"), service.NeedsAddress ? "http://localhost:1/v1" : null, http: new HttpClient(handler));

            var probe = await translator.ProbeGenerationAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

            Assert.Equal(GenerationProbeOutcome.Generated, probe.Outcome);
            var body = handler.Sent.Single().Body;
            Assert.InRange(body.GetProperty(service.ProbeLimitField).GetInt32(), 1, 16);   // 每点一次都花用户的钱
            foreach (var parameter in service.ReasoningParameters(translator.Model))
            {
                Assert.True(body.TryGetProperty(parameter.Name, out _), $"{service.Name} 的测试没带 {parameter.Name}");
            }
        }
    }

    [Fact]
    public async Task 被拒绝时测试连接带回服务商的原话()
    {
        using var translator = OnlineServiceCatalog.Custom.CreateTranslator(
            "", Fresh("m"), "http://localhost:1/v1",
            http: new HttpClient(new Script(new Reply(HttpStatusCode.NotFound, """{"error":{"message":"This is not a chat model"}}"""))));

        var probe = await translator.ProbeGenerationAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(GenerationProbeOutcome.Rejected, probe.Outcome);
        Assert.Equal("This is not a chat model", probe.ServerMessage);
        Assert.Contains("404", probe.Reason);
    }

    [Theory]
    [InlineData("""{"error":{"message":"a"}}""", "a")]
    [InlineData("""[{"error":{"code":400,"message":"b"}}]""", "b")]
    [InlineData("""{"code":30014,"message":"c"}""", "c")]
    [InlineData("""{"error":"d"}""", "d")]
    [InlineData("""{"detail":"e"}""", "e")]
    [InlineData("<html>502</html>", "")]
    [InlineData("", "")]
    public void 各家的错误外壳都取得出那句人话(string body, string expected) =>
        Assert.Equal(expected, BackendRejectedException.ExtractMessage(body));

    [Fact]
    public void 每个在线引擎都对得上一家服务_缓存键的引擎名不变()
    {
        var online = Enum.GetValues<TranslationEngine>().Where(e => e != TranslationEngine.Ollama).ToList();
        Assert.Equal(OnlineServiceCatalog.All.Select(s => s.Key), online.Select(e => e.ToString()));
        Assert.All(online, e => Assert.Equal(e.ToString(), e.Service()!.Key));
        Assert.Null(TranslationEngine.Ollama.Service());
        Assert.Equal(0, (int)TranslationEngine.Ollama);   // 认不出的配置落到 0：必须是不把歌词发出去的那个

        // 库里几百首译文的键就是这个，改了等于全部重译一遍。
        using var translator = OnlineServiceCatalog.DeepSeek.CreateTranslator("k", "deepseek-chat");
        Assert.Equal("DeepSeek/deepseek-chat", translator.Name);
    }

    [Fact]
    public void Ollama改选模型立刻生效_不等重启()
    {
        // 原来启动时解析出来的模型永远压过设置：列表里选了 B，翻译照样用 A。
        var resolved = new OllamaChoice("http://localhost:11434", "a:7b", "a:7b");
        Assert.Equal("a:7b", resolved.For("http://localhost:11434", "a:7b"));
        Assert.Equal("b:14b", resolved.For("http://localhost:11434", "b:14b"));
        Assert.Equal("", resolved.For("http://other:11434", ""));   // 换了地址又没填：要重新挑

        // 填的那个没装、换成了装了的：设置没变就一直用换过的。
        Assert.Equal("c:4b", new OllamaChoice("u", "没装的", "c:4b").For("u", "没装的"));
        Assert.Equal("", OllamaChoice.None.For("u", ""));
    }

    [Fact]
    public void 每家的Key和模型各记各的_落盘再读回来还在()
    {
        var settings = TestSettings.Create();
        settings.SetOnlineApiKey(TranslationEngine.DeepSeek, "key-d");
        settings.SetOnlineApiKey(TranslationEngine.Claude, "key-c");
        settings.SetOnlineModel(TranslationEngine.Claude, "claude-x");
        settings.SetOnlineAddress(TranslationEngine.Custom, "localhost:1234/v1/");
        settings.AcknowledgeOnlineNotice(TranslationEngine.Claude);
        settings.Engine = TranslationEngine.Claude;
        settings.LastOnlineEngine = TranslationEngine.Claude;
        settings.Save();

        Assert.DoesNotContain("key-c", System.IO.File.ReadAllText(settings.StorePath!));

        var back = TestSettings.Reload(settings);
        Assert.Equal(TranslationEngine.Claude, back.Engine);
        Assert.Equal("key-d", back.GetOnlineApiKey(TranslationEngine.DeepSeek));
        Assert.Equal("key-c", back.GetOnlineApiKey(TranslationEngine.Claude));
        Assert.Equal("", back.GetOnlineApiKey(TranslationEngine.OpenAI));
        Assert.Equal("claude-x", back.GetOnlineModel(TranslationEngine.Claude));
        Assert.Equal("", back.GetOnlineModel(TranslationEngine.Gemini));
        Assert.Equal("http://localhost:1234/v1", back.GetOnlineBaseUrl(TranslationEngine.Custom));
        Assert.True(back.IsOnlineNoticeAcknowledged(TranslationEngine.Claude));
        Assert.False(back.IsOnlineNoticeAcknowledged(TranslationEngine.OpenAI));   // 换一家就是换一个收歌词的人
        Assert.False(back.OnlineServices.ContainsKey("OpenAI"));   // 只是看一眼不往配置里添东西
    }

    [Fact]
    public void 老配置里存着的旧模型名原样留着()
    {
        // 型号是缓存键的一部分：悄悄换成新名字，译过的歌就全部重译一遍。
        var settings = TestSettings.Create();
        settings.Save();   // 先把目录建出来
        System.IO.File.WriteAllText(settings.StorePath!, """{"engine":"DeepSeek","deepSeekModel":"deepseek-chat"}""");
        Assert.Equal("deepseek-chat", TestSettings.Reload(settings).GetOnlineModel(TranslationEngine.DeepSeek));

        System.IO.File.WriteAllText(settings.StorePath!, """{"engine":"DeepSeek","deepSeekModel":"","onlineServices":{"Claude":null},"lastOnlineEngine":"Ollama"}""");
        var blank = TestSettings.Reload(settings);
        Assert.Equal(AppSettings.DefaultDeepSeekModel, blank.GetOnlineModel(TranslationEngine.DeepSeek));
        Assert.Equal("", blank.GetOnlineModel(TranslationEngine.Claude));
        Assert.Equal(TranslationEngine.DeepSeek, blank.LastOnlineEngine);
    }

    /// <summary>「哪个型号不收哪个参数」是进程级的记忆，每条测试用自己的型号名，并行时互不影响。</summary>
    private static string Fresh(string prefix) => prefix + "-" + Guid.NewGuid().ToString("N")[..8];

    private static TranslationRequest Request() =>
        new("t", "a", new Dictionary<int, string> { [0] = "walking down the road" }, [], []);

    private static Reply Ok(string sse) => new(HttpStatusCode.OK, sse);

    private static Reply Bad(string message) =>
        new(HttpStatusCode.BadRequest, JsonSerializer.Serialize(new { error = new { message } }));

    private sealed record Reply(HttpStatusCode Status, string Body, bool HangAfter = false);

    private sealed record Sent(string Uri, Dictionary<string, string> Headers, JsonElement Body);

    /// <summary>按顺序吐事先写好的回答，记下每次发了什么。</summary>
    private sealed class Script(params Reply[] replies) : HttpMessageHandler
    {
        public List<Sent> Sent { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement;
            Sent.Add(new Sent(
                request.RequestUri!.ToString(), request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value)), body));

            var reply = replies[Sent.Count - 1];
            return new HttpResponseMessage(reply.Status)
            {
                Content = reply.HangAfter
                    ? new StreamContent(new HangingStream(Encoding.UTF8.GetBytes(reply.Body)))
                    : new StringContent(reply.Body),
            };
        }
    }

    /// <summary>吐完这些字节就再也不动，也不结束。</summary>
    private sealed class HangingStream(byte[] bytes) : System.IO.MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < Length) return Read(buffer.Span);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
