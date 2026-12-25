using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LyricGloss.Core.Translation;

/// <summary>
/// 本机 Ollama 后端。
///
/// 关键参数：
/// - <c>think: false</c> 关闭新版 Ollama 上推理模型的思考模式；
///   老版本会忽略这个字段，因此 <see cref="JsonLineParser"/> 还会再剥一次 &lt;think&gt; 兜底。
/// - <c>format: "json"</c> 强制结构化输出，避免模型加前言。
/// - 低温度：歌词翻译要的是稳定与忠实，不是发挥。
/// </summary>
public sealed class OllamaTranslator : ITranslator, IDisposable
{
    private readonly HttpClient _http;
    private readonly string _model;
    private readonly string _targetLanguage;

    /// <summary>用户自定义的系统提示词模板；null 或空白表示用内置那份。</summary>
    private readonly string? _systemPrompt;

    public OllamaTranslator(
        string baseUrl,
        string model,
        string targetLanguage = "简体中文",
        HttpClient? http = null,
        string? systemPrompt = null)
    {
        _model = model;
        _targetLanguage = targetLanguage;
        _systemPrompt = systemPrompt;
        _http = http ?? new HttpClient();
        _http.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
        // 本地大模型整批翻译可能很慢，超时给足。
        _http.Timeout = TimeSpan.FromMinutes(10);
    }

    public string Name => $"Ollama/{_model}";

    public string Model => _model;

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.GetAsync("api/tags", cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    /// <summary>列出本机已安装的模型，供设置界面下拉选择。</summary>
    public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var tags = await _http.GetFromJsonAsync<TagsResponse>("api/tags", cancellationToken)
                .ConfigureAwait(false);
            if (tags?.Models is null) return [];
            return [.. tags.Models.Select(m => m.Name).Where(n => !string.IsNullOrEmpty(n))];
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// 挑一个可用的模型。配置里的模型没装时不该直接失败 —— 用户装的模型五花八门，
    /// 硬编码默认值几乎必然对不上。
    ///
    /// 偏好顺序：配置值 &gt; 纯文本模型 &gt; 任意已安装模型。
    /// 视觉模型（vl / vision）为了塞进视觉能力牺牲了文本质量，翻译时排到最后。
    /// </summary>
    public static string PickModel(string configured, IReadOnlyList<string> installed)
    {
        if (installed.Count == 0) return configured;
        if (installed.Contains(configured, StringComparer.OrdinalIgnoreCase)) return configured;

        foreach (var name in installed)
        {
            if (!IsVisionModel(name)) return name;
        }

        return installed[0];
    }

    private static bool IsVisionModel(string name) =>
        name.Contains("vl", StringComparison.OrdinalIgnoreCase)
        || name.Contains("vision", StringComparison.OrdinalIgnoreCase)
        || name.Contains("llava", StringComparison.OrdinalIgnoreCase);

    public async Task<TranslationBatchResult> TranslateAsync(
        TranslationRequest request, CancellationToken cancellationToken)
    {
        var body = new ChatRequest
        {
            Model = _model,
            Stream = false,
            Think = false,
            Format = "json",
            Options = new ChatOptions { Temperature = 0.3, NumCtx = 8192 },
            Messages =
            [
                new ChatMessage { Role = "system", Content = Prompts.SystemPrompt(_targetLanguage, _systemPrompt) },
                new ChatMessage
                {
                    Role = "user",
                    Content = Prompts.UserMessage(
                        request.Title, request.Artist, request.Lines,
                        request.ContextBefore, request.ContextAfter),
                },
            ],
        };

        using var response = await _http.PostAsJsonAsync("api/chat", body, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        // 逐个字段取，不整份反序列化成类：类型写得不一样（计数写成字符串、小数）时反序列化会整份抛掉，
        // 译文跟着没了。外面套着 Ollama 接口的兼容服务不少，不能指望它们写得和 Ollama 一字不差。
        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;

        // 用量平铺在响应根上，没有 usage 子对象。老版本不返回这两个计数，那时按 0 记，不做估算。
        var usage = new TokenUsage(JsonFields.Count(root, "prompt_eval_count"), JsonFields.Count(root, "eval_count"));
        var content = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("message", out var message)
            ? JsonFields.Text(message, "content")
            : string.Empty;
        return new TranslationBatchResult(JsonLineParser.Parse(content), usage);
    }

    public void Dispose() => _http.Dispose();

    private sealed class ChatRequest
    {
        [JsonPropertyName("model")] public string Model { get; set; } = string.Empty;
        [JsonPropertyName("messages")] public List<ChatMessage> Messages { get; set; } = [];
        [JsonPropertyName("stream")] public bool Stream { get; set; }
        [JsonPropertyName("format")] public string Format { get; set; } = "json";
        /// <summary>关闭思考模式。老版本 Ollama 会忽略此字段。</summary>
        [JsonPropertyName("think")] public bool Think { get; set; }
        [JsonPropertyName("options")] public ChatOptions Options { get; set; } = new();
    }

    private sealed class ChatOptions
    {
        [JsonPropertyName("temperature")] public double Temperature { get; set; }
        [JsonPropertyName("num_ctx")] public int NumCtx { get; set; }
    }

    private sealed class ChatMessage
    {
        [JsonPropertyName("role")] public string Role { get; set; } = string.Empty;
        [JsonPropertyName("content")] public string Content { get; set; } = string.Empty;
    }

    private sealed class TagsResponse
    {
        [JsonPropertyName("models")] public List<ModelEntry>? Models { get; set; }
    }

    private sealed class ModelEntry
    {
        [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    }
}
