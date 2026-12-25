using System.Net;
using System.Net.Http;
using LyricGloss.Core.Translation;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 译文已经到手，却因为旁边一个无关紧要的字段写法不同就整批作废 —— 钱花了，屏幕上什么都没有。
/// 用量只是给人看个数，读不懂就按 0 记；emoji 被切成两半也只该影响那一个字。
/// </summary>
public class ReplyToleranceTests
{
    [Theory]
    [InlineData("""{"prompt_tokens":null,"completion_tokens":null}""", 0, 0)]
    [InlineData("""{"prompt_tokens":"12","completion_tokens":"3"}""", 12, 3)]
    [InlineData("""{"prompt_tokens":12.0,"completion_tokens":3.7}""", 12, 3)]
    [InlineData("""{"prompt_tokens":-5,"completion_tokens":"-3"}""", 0, 0)]
    [InlineData("""{"prompt_tokens":{"text":12},"completion_tokens":[3]}""", 0, 0)]
    [InlineData("""{"prompt_tokens":1e300,"completion_tokens":"不知道"}""", 0, 0)]
    [InlineData("""{"prompt_tokens":99999999999999999999999,"completion_tokens":true}""", 0, 0)]
    [InlineData("""{"total_tokens":15}""", 0, 0)]
    [InlineData("null", 0, 0)]
    [InlineData("\"15\"", 0, 0)]
    public async Task OpenAI协议的用量写成什么样都不影响译文(string usage, long prompt, long completion)
    {
        var result = await Ask(OnlineServiceCatalog.Custom,
            Data("""{"choices":[{"delta":{"content":"{\"0\":\"译文\"}"}}]}"""),
            Data("""{"choices":[],"usage":""" + usage + "}"));

        Assert.Equal("译文", result.Lines[0]);
        Assert.Equal(new TokenUsage(prompt, completion), result.Usage);
    }

    [Theory]
    [InlineData("""{"input_tokens":"100","cache_read_input_tokens":null,"output_tokens":1.0}""", 100, 7)]
    [InlineData("""{"input_tokens":-100,"cache_read_input_tokens":20,"output_tokens":null}""", 20, 7)]
    [InlineData("null", 0, 7)]
    public async Task Claude的用量写成什么样都不影响译文(string usage, long prompt, long completion)
    {
        var result = await Ask(OnlineServiceCatalog.Claude,
            Data("""{"type":"message_start","message":{"usage":""" + usage + "}}"),
            Data("""{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"{\"0\":\"译文\"}"}}"""),
            Data("""{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":"7"}}"""),
            Data("""{"type":"message_stop"}"""));

        Assert.Equal("译文", result.Lines[0]);
        Assert.Equal(new TokenUsage(prompt, completion), result.Usage);
    }

    [Theory]
    [InlineData("null", "null", 0, 0)]
    [InlineData("\"12\"", "3.5", 12, 3)]
    [InlineData("-1", "{}", 0, 0)]
    public async Task Ollama的用量写成什么样都不影响译文(string prompt, string completion, long promptTokens, long completionTokens)
    {
        var body = """{"model":"m","message":{"role":"assistant","content":"{\"0\":\"译文\"}"},"done":true,"prompt_eval_count":"""
                   + prompt + ""","eval_count":""" + completion + "}";
        using var translator = new OllamaTranslator("http://localhost:1", "m", http: new HttpClient(new Fixed(body)));

        var result = await translator.TranslateAsync(Request(), CancellationToken.None);

        Assert.Equal("译文", result.Lines[0]);
        Assert.Equal(new TokenUsage(promptTokens, completionTokens), result.Usage);
    }

    [Fact]
    public async Task Ollama没给计数或没给内容都不抛()
    {
        foreach (var body in new[] { """{"message":{"content":null}}""", """{"message":null}""", "{}", "[]" })
        {
            using var translator = new OllamaTranslator("http://localhost:1", "m", http: new HttpClient(new Fixed(body)));
            var result = await translator.TranslateAsync(Request(), CancellationToken.None);
            Assert.Empty(result.Lines);
            Assert.Equal(TokenUsage.None, result.Usage);
        }
    }

    [Fact]
    public async Task 流里夹着看不懂的段落照样读完()
    {
        var result = await Ask(OnlineServiceCatalog.Custom,
            Data("[]"), Data("\"hello\""), Data("null"),
            Data("""{"choices":[null]}"""), Data("""{"choices":["x"]}"""), Data("""{"choices":{}}"""),
            Data("""{"choices":[{"delta":{"content":"{\"0\":\"译文\"}"}}]}"""));

        Assert.Equal("译文", result.Lines[0]);

        var claude = await Ask(OnlineServiceCatalog.Claude,
            Data("""{"type":"message_start","message":null}"""), Data("""{"type":"message_start","message":"x"}"""),
            Data("""{"type":"content_block_delta","delta":{"type":"text_delta","text":"{\"0\":\"译文\"}"}}"""));
        Assert.Equal("译文", claude.Lines[0]);
    }

    [Fact]
    public void 模型列表里一条说明写坏了_别的照样列出来()
    {
        var list = ModelCatalog.ParseOpenAi("""{"data":[{"id":"a","name":"坏\ud83d"},{"id":"b","name":"好"}]}""");
        Assert.Null(list.Error);
        Assert.Equal(["a", "b"], list.Models.Select(m => m.Id).Order());
    }

    [Fact]
    public async Task emoji被切在两段里能拼回来()
    {
        // 按 token 往外吐字的服务会把一个 emoji 的两半分在两段里，单看哪一段都不是合法的字符串。
        var result = await Ask(OnlineServiceCatalog.Custom,
            Data("""{"choices":[{"delta":{"content":"{\"0\":\"译\ud83d"}}]}"""),
            Data("""{"choices":[{"delta":{"content":"\ude00文\"}"}}]}"""));

        Assert.Equal("译😀文", result.Lines[0]);
    }

    [Fact]
    public void 半个emoji只丢那一个字_别的行照常()
    {
        // 两种来法：JSON 里写成转义的半个，和正文里直接就是半个字符。原来前者抛 InvalidOperationException、
        // 后者抛 ArgumentException，整批八十行一起没了。
        var escaped = JsonLineParser.Parse("""{"0":"零","1":"一\ud83d","2":"\ude00二","3":["三\ud83d"],"\ud83d":"x","4":"😀\n\"四\""}""");
        Assert.Equal(["零", "一", "二", "三", "😀\n\"四\""], Enumerable.Range(0, 5).Select(i => escaped[i]));
        Assert.Equal(5, escaped.Count);

        var raw = JsonLineParser.Parse("{\"0\":\"零\",\"1\":\"一\ud83d\",\"2\":\"\ude00二😀\"}");
        Assert.Equal(["零", "一", "二😀"], Enumerable.Range(0, 3).Select(i => raw[i]));
    }

    [Fact]
    public void 只剩半个emoji或根本不是文字的不算模型留空()
    {
        // 「给了空串」是模型说这行不用译；这几种是没给成，要当漏行补。
        var lines = JsonLineParser.Parse("""{"0":"","1":"\ud83d","2":5,"3":{"a":"b"},"4":[],"5":[1],"6":true}""");
        Assert.Equal([0], lines.Keys);
    }

    private static async Task<TranslationBatchResult> Ask(OnlineService service, params string[] script)
    {
        using var translator = service.CreateTranslator(
            "k", "m", service.NeedsAddress ? "http://localhost:1/v1" : null,
            http: new HttpClient(new Fixed(string.Concat(script))));
        return await translator.TranslateAsync(Request(), CancellationToken.None);
    }

    private static string Data(string json) => "data: " + json + "\n\n";

    private static TranslationRequest Request() =>
        new("t", "a", new Dictionary<int, string> { [0] = "walking down the road" }, [], []);

    private sealed class Fixed(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }
}
