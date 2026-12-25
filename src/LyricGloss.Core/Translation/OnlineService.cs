using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace LyricGloss.Core.Translation;

/// <summary>在线服务说哪种协议。</summary>
public enum OnlineProtocol
{
    /// <summary>OpenAI 的 chat/completions。DeepSeek、Gemini、OpenRouter 和多数自建服务都兼容它。</summary>
    OpenAi,

    /// <summary>Claude 的 Messages API。官方不建议长期走它的 OpenAI 兼容层，所以单独一套。</summary>
    Claude,
}

/// <summary>
/// 一个「有就更好、没有也能译」的请求参数。
///
/// 型号是用户从列表里现选的，哪个型号收哪个参数每个月都在变，写死一张表迟早过期。
/// 所以一律先带上，服务商回 400 说不收就去掉再发（见 <see cref="StreamingTranslator"/>）。
/// </summary>
/// <param name="Name">请求体里的键。</param>
/// <param name="Value">值。每次发送都要克隆 —— JsonNode 只能有一个父节点。</param>
/// <param name="Mentions">服务商的报错里出现这些字样，就当说的是这个参数。</param>
public sealed record OptionalParameter(string Name, JsonNode Value, params string[] Mentions);

/// <summary>
/// 一家在线翻译服务。加一家 = 在 <see cref="OnlineServiceCatalog"/> 里加一条，不用写新的翻译器。
/// </summary>
public sealed record OnlineService
{
    /// <summary>
    /// 稳定标识：缓存键的引擎名、用量分组、settings.json 里都用它。**不许改**，
    /// 改了等于把用户在这家译过的每一首都作废。
    /// </summary>
    public required string Key { get; init; }

    /// <summary>给人看的名字，也用在报错里。</summary>
    public required string Name { get; init; }

    /// <summary>接口根地址，不带末尾斜杠。自定义那家为空，由用户填。</summary>
    public required string BaseUrl { get; init; }

    public OnlineProtocol Protocol { get; init; } = OnlineProtocol.OpenAi;

    /// <summary>在哪儿建 Key，写在输入框上面。</summary>
    public string KeySite { get; init; } = string.Empty;

    /// <summary>自建的服务（LM Studio、vLLM…）多半不要 Key。</summary>
    public bool KeyRequired { get; init; } = true;

    /// <summary>地址由用户填。</summary>
    public bool NeedsAddress { get; init; }

    /// <summary>不填 Key 也能读模型列表（OpenRouter 的列表是公开的）。</summary>
    public bool PublicModelList { get; init; }

    /// <summary>请求被接受之后多久还没开始生成就放弃，见 <see cref="StreamingTranslator.FirstTokenTimeout"/>。</summary>
    public TimeSpan FirstTokenTimeout { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>「测试连接」那一次的输出上限写在哪个键上。</summary>
    public string ProbeLimitField { get; init; } = "max_tokens";

    /// <summary>「测试连接」那一次最多生成多少 token。每点一次都花用户的钱。</summary>
    public int ProbeLimit { get; init; } = 16;

    /// <summary>按型号给出关思考 / 少思考的参数。逐行翻译歌词用不着长链推理，开着只会更慢更贵。</summary>
    public Func<string, IEnumerable<OptionalParameter>> ReasoningParameters { get; init; } = _ => [];

    /// <summary>设置页的下拉框与读屏都拿它当文字；record 自带的那份会把所有字段摊开。</summary>
    public override string ToString() => Name;

    /// <summary>按协议建对应的翻译器。</summary>
    public StreamingTranslator CreateTranslator(
        string apiKey, string model, string? baseUrl = null, string targetLanguage = "简体中文",
        HttpClient? http = null, string? systemPrompt = null) =>
        Protocol == OnlineProtocol.Claude
            ? new ClaudeTranslator(this, apiKey, model, baseUrl, targetLanguage, http, systemPrompt)
            : new OpenAiCompatibleTranslator(this, apiKey, model, baseUrl, targetLanguage, http, systemPrompt);

    /// <summary>
    /// 不跟重定向：这些接口本来就不跳转，而 Claude 的 Key 放在自定义头里，
    /// .NET 跨站跳转时只替我们摘掉 Authorization，别的头会原样带到新地址去。
    /// </summary>
    internal static HttpClient CreateHttpClient() => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
    });

    /// <summary>给请求挂上这家的认证头。Key 为空就不挂（自建服务）。</summary>
    internal void Authorize(HttpRequestMessage request, string apiKey)
    {
        if (Protocol == OnlineProtocol.Claude) request.Headers.TryAddWithoutValidation("anthropic-version", ClaudeTranslator.ApiVersion);
        if (apiKey.Length == 0) return;

        if (Protocol == OnlineProtocol.Claude) request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
        else request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);
    }

    /// <summary>
    /// 把用户填的地址规整成接口根地址：补协议、去掉末尾斜杠、去掉顺手一起粘进来的接口路径。
    /// 不是网址就返回 false。
    /// </summary>
    public static bool TryNormalizeAddress(string? text, out string address)
    {
        address = string.Empty;
        var trimmed = (text ?? string.Empty).Trim().TrimEnd('/');
        if (trimmed.Length == 0) return false;

        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            // 省略协议时：本机与局域网上自建的服务几乎都是 http，公网上的一律 https —— Key 不能明文出去。
            trimmed = (IsLocal(trimmed) ? "http://" : "https://") + trimmed;
        }

        foreach (var suffix in new[] { "/chat/completions", "/models" })
        {
            if (trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[..^suffix.Length].TrimEnd('/');
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        if (uri.Host.Length == 0) return false;

        address = trimmed;
        return true;
    }

    /// <summary>
    /// 协议 + 主机 + 端口：一个 Key 是给哪台主机用的，按它认。协议也算在里面 ——
    /// 同一个域名从 https 改成 http，Key 就变成明文发了。不是网址返回 null。
    /// </summary>
    public static string? HostOf(string? text) =>
        TryNormalizeAddress(text, out var address) ? new Uri(address).GetLeftPart(UriPartial.Authority) : null;

    /// <summary>
    /// 没写协议的地址是不是指着本机或局域网。按**主机**认，不按字符串开头认：
    /// 原来 <c>10.example.com</c>、<c>localhost.foo.com</c> 这种公网域名会被当成本机补上 http，
    /// Key 和歌词就明文出去了。
    /// </summary>
    private static bool IsLocal(string hostAndPath)
    {
        if (!Uri.TryCreate("http://" + hostAndPath, UriKind.Absolute, out var uri)) return false;

        var host = uri.IdnHost.TrimEnd('.');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(host, out var ip)) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;                                          // 127/8、::1
        if (ip.AddressFamily == AddressFamily.InterNetworkV6) return ip.IsIPv6UniqueLocal || ip.IsIPv6LinkLocal;   // fc00::/7、fe80::/10

        var bytes = ip.GetAddressBytes();
        return bytes[0] == 10
               || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
               || (bytes[0] == 192 && bytes[1] == 168)
               || (bytes[0] == 169 && bytes[1] == 254);
    }
}

/// <summary>
/// 认得的在线服务，按设置界面上的顺序。
///
/// 各家的参数写法 2026-12-23 对着官方文档核过（DeepSeek、Gemini、Claude）；OpenAI 与 OpenRouter 的
/// 关思考写法、以及除 DeepSeek 之外各家的真实请求，**没有拿真 Key 跑过** —— 写错了也只是第一次多发一遍
/// （服务商回 400，去掉那个参数再发），不会译不出来。
/// </summary>
public static class OnlineServiceCatalog
{
    public static readonly OnlineService DeepSeek = new()
    {
        Key = "DeepSeek",
        Name = "DeepSeek",
        BaseUrl = "https://api.deepseek.com",
        KeySite = "platform.deepseek.com",
        FirstTokenTimeout = TimeSpan.FromSeconds(45),
        ProbeLimit = 1,

        // 官方文档：thinking 与 reasoning_effort 都不给时，**默认开着思考**。
        // 旧名 deepseek-chat 本来就是不思考的那一档，不多此一举（它已经不在文档里了，收不收这个参数没人保证）。
        ReasoningParameters = model => model is "deepseek-chat" or "deepseek-reasoner"
            ? []
            : [new OptionalParameter("thinking", new JsonObject { ["type"] = "disabled" }, "thinking")],
    };

    public static readonly OnlineService Claude = new()
    {
        Key = "Claude",
        Name = "Claude",
        BaseUrl = "https://api.anthropic.com/v1",
        Protocol = OnlineProtocol.Claude,
        KeySite = "platform.claude.com",

        // 新型号关不掉思考（送 disabled 回 400），能调的只有 effort；不认 effort 的老型号由去参数重发兜住。
        ReasoningParameters = _ =>
            [new OptionalParameter("output_config", new JsonObject { ["effort"] = "low" }, "effort", "output_config")],
    };

    public static readonly OnlineService OpenAi = new()
    {
        Key = "OpenAI",
        Name = "OpenAI",
        BaseUrl = "https://api.openai.com/v1",
        KeySite = "platform.openai.com",

        // 推理型号不收 max_tokens，只收这个新名字。
        ProbeLimitField = "max_completion_tokens",
        ReasoningParameters = _ => LowEffort,
    };

    public static readonly OnlineService Gemini = new()
    {
        Key = "Gemini",
        Name = "Gemini",
        BaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai",
        KeySite = "aistudio.google.com",
        ReasoningParameters = _ => LowEffort,
    };

    public static readonly OnlineService OpenRouter = new()
    {
        Key = "OpenRouter",
        Name = "OpenRouter",
        BaseUrl = "https://openrouter.ai/api/v1",
        KeySite = "openrouter.ai",
        PublicModelList = true,
        ReasoningParameters = _ =>
            [new OptionalParameter("reasoning", new JsonObject { ["effort"] = "low" }, "reasoning")],
    };

    public static readonly OnlineService Custom = new()
    {
        Key = "Custom",
        Name = "自定义服务",
        BaseUrl = string.Empty,
        KeyRequired = false,
        NeedsAddress = true,
    };

    public static readonly IReadOnlyList<OnlineService> All = [DeepSeek, Claude, OpenAi, Gemini, OpenRouter, Custom];

    public static OnlineService? Find(string key) =>
        All.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<OptionalParameter> LowEffort =>
        [new OptionalParameter("reasoning_effort", JsonValue.Create("low"), "reasoning_effort", "reasoning", "thinking")];
}
