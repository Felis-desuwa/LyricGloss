using System.Net;
using System.Net.Http;
using LyricGloss.Core.Translation;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 向服务商要模型列表。
///
/// 起因：DeepSeek 2026 年换了一轮模型名，写死在程序里的 deepseek-chat 从官方文档里消失，
/// 而设置里只有一个文本框，用户无从知道该填什么。样例的外壳照各家文档与 OpenRouter 的真实返回写，不联网。
/// </summary>
public class ModelCatalogTests
{
    [Fact]
    public void 新的排在前面_画图语音向量的不列出来()
    {
        var list = ModelCatalog.ParseOpenAi("""
            {"object":"list","data":[
              {"id":"gpt-old","object":"model","created":1700000000,"owned_by":"openai"},
              {"id":"text-embedding-3-large","object":"model","created":1705953180},
              {"id":"gpt-new","object":"model","created":1797000000},
              {"id":"gpt-image-2","object":"model","created":1797000001},
              {"id":"whisper-1","object":"model","created":1677532384},
              {"id":"dall-e-3","object":"model","created":1698785189},
              {"id":"omni-moderation-latest","object":"model","created":1731689265}
            ]}
            """);

        Assert.Null(list.Error);
        Assert.Equal(["gpt-new", "gpt-old"], list.Models.Select(m => m.Id));
        Assert.Equal(7, list.AllIds.Count);
        Assert.Contains("2026-12", list.Models[0].Detail);
    }

    [Fact]
    public void 没给发布时间的保持服务商自己的顺序()
    {
        // DeepSeek 的列表没有 created。
        var list = ModelCatalog.ParseOpenAi("""
            {"object":"list","data":[
              {"id":"deepseek-flash","object":"model","owned_by":"deepseek","name":"DeepSeek-V4.1-Flash","output_modalities":["text"]},
              {"id":"deepseek-v4-pro","object":"model","owned_by":"deepseek","name":"DeepSeek-V4-Pro"}
            ]}
            """);

        Assert.Equal(["deepseek-flash", "deepseek-v4-pro"], list.Models.Select(m => m.Id));
        Assert.Equal("DeepSeek-V4.1-Flash", list.Models[0].Detail);
        Assert.False(list.Knows("deepseek-chat"));   // 设置页据此提示「不在列表里，随时可能停」
    }

    [Fact]
    public void 写明了输出类型就信它_排队的便宜档不列()
    {
        var list = ModelCatalog.ParseOpenAi("""
            {"data":[
              {"id":"anthropic/claude-x","created":1797877359,"name":"Anthropic: Claude X","architecture":{"output_modalities":["text"]}},
              {"id":"anthropic/claude-x:batch","created":1797877359,"name":"Anthropic: Claude X (batch)","architecture":{"output_modalities":["text"]}},
              {"id":"google/painter","created":1797877360,"name":"Painter","architecture":{"output_modalities":["image","text"]}},
              {"id":"someone/live-audio-writer","created":1797877361,"name":"W","architecture":{"output_modalities":["text"]}}
            ]}
            """);

        // 最后那个名字里带 live 和 audio，但服务商写明了只输出文字：不按名字猜。
        Assert.Equal(["someone/live-audio-writer", "anthropic/claude-x"], list.Models.Select(m => m.Id));
    }

    [Fact]
    public void Gemini的资源前缀去掉()
    {
        // 请求里用的是不带前缀的名字；留着前缀的话选中之后就译不出来。
        var list = ModelCatalog.ParseOpenAi("""{"data":[{"id":"models/gemini-x","object":"model"},{"id":"models/gemini-embedding-001"}]}""");
        Assert.Equal(["gemini-x"], list.Models.Select(m => m.Id));
    }

    [Fact]
    public async Task Claude的列表翻完每一页_带着Key与版本头()
    {
        var handler = new PageHandler(uri => uri.Query.Contains("after_id=claude-a")
            ? (HttpStatusCode.OK, """
                {"data":[{"type":"model","id":"claude-old","display_name":"Claude Old","created_at":"1970-01-01T00:00:00Z","lifecycle":"deprecated"}],
                 "has_more":false,"last_id":"claude-old"}
                """)
            : (HttpStatusCode.OK, """
                {"data":[{"type":"model","id":"claude-a","display_name":"Claude A","created_at":"2026-12-21T00:00:00Z","lifecycle":"active"}],
                 "has_more":true,"last_id":"claude-a"}
                """));

        var list = await Fetch(OnlineServiceCatalog.Claude, handler);

        Assert.Equal(["claude-a", "claude-old"], list.Models.Select(m => m.Id));
        Assert.Equal("Claude A · 2026-12-21", list.Models[0].Detail);
        Assert.Equal("Claude Old · 即将停用", list.Models[1].Detail);   // 1970 年是「不详」，不显示
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, r =>
        {
            Assert.Equal("test-key", r.Headers.GetValues("x-api-key").Single());
            Assert.Equal(ClaudeTranslator.ApiVersion, r.Headers.GetValues("anthropic-version").Single());
            Assert.Null(r.Headers.Authorization);
        });
    }

    [Fact]
    public async Task OpenAI协议的列表走Bearer_没有Key就不挂头()
    {
        var handler = new PageHandler(_ => (HttpStatusCode.OK, """{"data":[]}"""));
        await Fetch(OnlineServiceCatalog.DeepSeek, handler);
        Assert.Equal("Bearer test-key", handler.Requests[0].Headers.Authorization!.ToString());
        Assert.Equal("https://api.deepseek.com/models", handler.Requests[0].RequestUri!.ToString());

        await Fetch(OnlineServiceCatalog.Custom, handler, "http://localhost:1234/v1", key: "");
        Assert.Null(handler.Requests[1].Headers.Authorization);
        Assert.Equal("http://localhost:1234/v1/models", handler.Requests[1].RequestUri!.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "不认这个 Key")]
    [InlineData(HttpStatusCode.NotFound, "没有模型列表接口")]
    [InlineData(HttpStatusCode.BadGateway, "服务端出错")]
    public async Task 读不到时说清楚为什么(HttpStatusCode status, string expected)
    {
        var list = await Fetch(OnlineServiceCatalog.OpenAi, new PageHandler(_ => (status, "<html>")));
        Assert.Contains(expected, list.Error);
        Assert.Empty(list.Models);
    }

    [Fact]
    public async Task 服务商说了原因就照抄出来()
    {
        // 实测 2026-12-23：Gemini 对错的 Key 回 400 而不是 401，光写「拒绝了请求（HTTP 400）」看不出是 Key 的事。
        var list = await Fetch(OnlineServiceCatalog.Gemini, new PageHandler(_ => (HttpStatusCode.BadRequest,
            """[{"error":{"code":400,"message":"API key not valid.","status":"INVALID_ARGUMENT"}}]""")));
        Assert.Contains("API key not valid", list.Error);
    }

    [Fact]
    public async Task 回来的不是列表_地址不是网址_连不上都不抛()
    {
        Assert.Contains("看不懂", (await Fetch(OnlineServiceCatalog.OpenAi, new PageHandler(_ => (HttpStatusCode.OK, "<html>")))).Error);
        Assert.Contains("看不懂", (await Fetch(OnlineServiceCatalog.OpenAi, new PageHandler(_ => (HttpStatusCode.OK, "{}")))).Error);
        Assert.Contains("不是有效的网址",
            (await Fetch(OnlineServiceCatalog.Custom, new PageHandler(_ => (HttpStatusCode.OK, "{}")), "不是网址")).Error);

        var down = new PageHandler(_ => throw new HttpRequestException("refused"));
        Assert.Contains("连不上 OpenAI", (await Fetch(OnlineServiceCatalog.OpenAi, down)).Error);
        Assert.Contains("Ollama 没有响应", (await Fetch(null, down, "http://localhost:11434")).Error);
    }

    [Fact]
    public async Task 调用方取消时照常抛取消()
    {
        // 设置页换了一家就取消旧的那次；当成「没响应」写出来的话，会盖在新一家的提示上。
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        using var http = new HttpClient(new PageHandler(_ => (HttpStatusCode.OK, """{"data":[]}""")));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ModelCatalog.FetchAsync(
            new ModelListRequest(OnlineServiceCatalog.OpenAi, "https://api.openai.com/v1", "k"), http, cts.Token));
    }

    [Fact]
    public void Ollama列已装的_向量模型不算()
    {
        var list = ModelCatalog.ParseOllama("""
            {"models":[
              {"name":"qwen3:14b","modified_at":"2026-12-01T00:00:00Z","details":{"parameter_size":"14.8B"}},
              {"name":"nomic-embed-text:latest","details":{"parameter_size":"137M"}},
              {"name":"gemma3:4b"}
            ]}
            """);
        Assert.Equal(["qwen3:14b", "gemma3:4b"], list.Models.Select(m => m.Id));
        Assert.Equal("14.8B", list.Models[0].Detail);
    }

    [Fact]
    public void 列表里只有带日期的全名时短名也算在()
    {
        var list = new ModelList([]) { AllIds = ["claude-haiku-4-5-20251001"] };
        Assert.True(list.Knows("claude-haiku-4-5"));
        Assert.True(list.Knows("claude-haiku-4-5-20251001"));
        Assert.False(list.Knows("claude-haiku-4"  + "x"));
    }

    [Theory]
    [InlineData("https://api.siliconflow.cn/v1/", "https://api.siliconflow.cn/v1")]
    [InlineData("  api.moonshot.cn/v1/chat/completions ", "https://api.moonshot.cn/v1")]
    [InlineData("localhost:1234/v1", "http://localhost:1234/v1")]
    [InlineData("192.168.1.9:8000/v1/models", "http://192.168.1.9:8000/v1")]
    public void 自定义地址规整成接口根地址(string typed, string expected)
    {
        Assert.True(OnlineService.TryNormalizeAddress(typed, out var address));
        Assert.Equal(expected, address);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ftp://example.com")]
    [InlineData("不是 网址")]
    public void 不是网址的认得出来(string typed) => Assert.False(OnlineService.TryNormalizeAddress(typed, out _));

    private static async Task<ModelList> Fetch(
        OnlineService? service, HttpMessageHandler handler, string? baseUrl = null, string key = "test-key")
    {
        using var http = new HttpClient(handler, disposeHandler: false);
        return await ModelCatalog.FetchAsync(
            new ModelListRequest(service, baseUrl ?? service!.BaseUrl, key), http, CancellationToken.None);
    }

    private sealed class PageHandler(Func<Uri, (HttpStatusCode Status, string Body)> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            var (status, body) = answer(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
}
