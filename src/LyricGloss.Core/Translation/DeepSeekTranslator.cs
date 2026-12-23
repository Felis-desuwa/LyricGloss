using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LyricGloss.Core.Translation;

/// <summary>
/// DeepSeek API 后端（OpenAI 兼容的 chat/completions 协议）。
///
/// 固定使用 <c>deepseek-chat</c> 而非 <c>deepseek-reasoner</c>：
/// 歌词翻译不需要长链推理，推理模型只会让首字延迟翻好几倍、成本上升，
/// 且思考过程会污染结构化输出。
/// </summary>
public sealed class DeepSeekTranslator : ITranslator, IDisposable
{
    public const string DefaultBaseUrl = "https://api.deepseek.com";

    /// <summary>非推理模型。不要改成 deepseek-reasoner。</summary>
    public const string DefaultModel = "deepseek-chat";

    private readonly HttpClient _http;
    private readonly string _model;
    private readonly string _targetLanguage;

    /// <summary>用户自定义的系统提示词模板；null 或空白表示用内置那份。</summary>
    private readonly string? _systemPrompt;

    /// <summary>
    /// 请求被接受之后，多久还没开始生成就放弃。
    ///
    /// 实测 2026-10-01：DeepSeek 服务端出状况时照样 0.5–0.6 秒回 200，然后只每 12 秒发一条 SSE 心跳
    /// （<c>: keep-alive</c>），连「回复一个词 hi」都 60–180 秒一个字不吐（同一时刻 status.deepseek.com 回 502）。
    /// 原来是非流式请求，这种时候要等满 HttpClient 的 5 分钟超时才会失败 —— 而那个超时又被当成
    /// 「切歌取消」静默吞掉了，用户看到的是「重译之后半分钟也没有译文」、日志里一行都没有。
    /// 45 秒是拍的：正常时首字在几秒内，高峰时段没量过。
    /// </summary>
    internal TimeSpan FirstTokenTimeout { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>开始生成之后两段内容之间最多停多久。心跳不算进展。</summary>
    internal TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>一次请求的总上限，与原来非流式时 HttpClient 的超时相同。</summary>
    internal TimeSpan TotalTimeout { get; set; } = TimeSpan.FromMinutes(5);

    public DeepSeekTranslator(
        string apiKey,
        string model = DefaultModel,
        string baseUrl = DefaultBaseUrl,
        string targetLanguage = "简体中文",
        HttpClient? http = null,
        string? systemPrompt = null)
    {
        _model = model;
        _targetLanguage = targetLanguage;
        _systemPrompt = systemPrompt;
        _http = http ?? new HttpClient();
        _http.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        _http.Timeout = TimeSpan.FromMinutes(5);
    }

    public string Name => $"DeepSeek/{_model}";

    public string Model => _model;

    /// <summary>
    /// 只问模型列表：说明 Key 有效、网络通，**不说明模型此刻能生成** ——
    /// 2026-10-01 DeepSeek 一个字都不吐的那段时间，这里照样回 200。要那个结论用 <see cref="ProbeGenerationAsync"/>。
    /// </summary>
    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.GetAsync("models", cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    public async Task<TranslationBatchResult> TranslateAsync(
        TranslationRequest request, CancellationToken cancellationToken)
    {
        var body = new ChatRequest
        {
            Model = _model,
            Temperature = 1.0,
            ResponseFormat = new ResponseFormat { Type = "json_object" },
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

        var (content, usage) = await StreamAsync(body, FirstTokenTimeout, stopAtFirstToken: false, cancellationToken)
            .ConfigureAwait(false);

        return new TranslationBatchResult(JsonLineParser.Parse(content), usage);
    }

    /// <summary>
    /// 让模型真的生成一个字，量首字要多久。给设置里「测试连接」用：只问模型列表的话，
    /// 服务端不生成时也报「连接正常」（见 <see cref="FirstTokenTimeout"/>）。花的 token 是个位数。
    /// </summary>
    public async Task<GenerationProbe> ProbeGenerationAsync(TimeSpan firstTokenTimeout, CancellationToken cancellationToken)
    {
        var body = new ChatRequest
        {
            Model = _model,
            Temperature = 0,
            MaxTokens = 1,
            Messages = [new ChatMessage { Role = "user", Content = "Reply with the single word: hi" }],
        };

        var started = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await StreamAsync(body, firstTokenTimeout, stopAtFirstToken: true, cancellationToken).ConfigureAwait(false);
            return new GenerationProbe(GenerationProbeOutcome.Generated, null, started.ElapsedMilliseconds);
        }
        catch (HttpRequestException ex) when (ex is not DeepSeekDisconnectedException)
        {
            // 断线不是「拒绝」：照原样往上抛，设置页的兜底写「测试失败：DeepSeek … 连接就断了」，
            // 而不是「拒绝了请求（HTTP ?），检查余额与 Key」—— 那会把人往错的方向上引。
            return new GenerationProbe(GenerationProbeOutcome.Rejected, (int?)ex.StatusCode, started.ElapsedMilliseconds);
        }
        catch (DeepSeekStalledException)
        {
            return new GenerationProbe(GenerationProbeOutcome.NoGeneration, null, started.ElapsedMilliseconds);
        }
    }

    /// <summary>
    /// 流式请求，按「有没有在生成」而不是「连接还在不在」判超时：心跳行（<c>:</c> 开头）与空行不算进展。
    /// 我们自己的计时到了抛 <see cref="DeepSeekStalledException"/>（一种 <see cref="TimeoutException"/>）；
    /// 读到一半连接断了抛 <see cref="DeepSeekDisconnectedException"/>（一种 <see cref="HttpRequestException"/>）；
    /// 调用方的取消照常抛 <see cref="OperationCanceledException"/> —— 两类必须分得开，
    /// 上层把后者当「切歌了」静默放过，把前两种当失败记下来。
    /// </summary>
    private async Task<(string Content, TokenUsage Usage)> StreamAsync(
        ChatRequest body, TimeSpan firstTokenTimeout, bool stopAtFirstToken, CancellationToken cancellationToken)
    {
        body.Stream = true;
        body.StreamOptions = new StreamOptions { IncludeUsage = true };

        using var total = new CancellationTokenSource(TotalTimeout);
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, total.Token);
        watchdog.CancelAfter(firstTokenTimeout);

        var content = new StringBuilder();
        var usage = TokenUsage.None;
        var started = false;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "chat/completions")
            {
                Content = JsonContent.Create(body),
            };

            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, watchdog.Token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            using var stream = await response.Content.ReadAsStreamAsync(watchdog.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            while (await reader.ReadLineAsync(watchdog.Token).ConfigureAwait(false) is { } line)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

                var data = line.AsSpan(5).Trim();
                if (data.SequenceEqual("[DONE]")) break;

                var chunk = JsonSerializer.Deserialize<StreamChunk>(data);
                if (chunk?.Usage is { } u) usage = new TokenUsage(u.PromptTokens, u.CompletionTokens);

                var choice = chunk?.Choices is { Count: > 0 } ? chunk.Choices[0] : null;
                var delta = choice?.Delta?.Content;
                if (!string.IsNullOrEmpty(delta)) content.Append(delta);

                if (!string.IsNullOrEmpty(delta) || choice?.FinishReason is not null)
                {
                    started = true;
                    if (stopAtFirstToken) break;
                    watchdog.CancelAfter(StallTimeout);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (total.IsCancellationRequested)
            {
                throw new DeepSeekStalledException($"DeepSeek 超过 {TotalTimeout.TotalMinutes:0} 分钟还没生成完");
            }

            throw new DeepSeekStalledException(started
                ? $"DeepSeek 生成到一半停了 {StallTimeout.TotalSeconds:0} 秒"
                : $"DeepSeek 接受了请求，但 {firstTokenTimeout.TotalSeconds:0} 秒内没有开始生成（服务端可能繁忙）");
        }
        catch (IOException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // 读流时连接被重置、服务端提前关了 SSE（.NET 报 HttpIOException「response ended prematurely」或包着
            // SocketException 的 IOException）。流式请求的正文是边读边收的，这类错不会像非流式那样被包成
            // HttpRequestException —— 原来它不在管线认的那几种异常里，一路冒到控制器的通用 catch：
            // 那里清了 _translatingFingerprint、不弹提示，于是一首只有一批的歌（≤ 80 行，多数歌如此）
            // 断一次就紧接着整首重发，直到网络恢复；被打断的那些请求大概率照样计费，本地却一笔用量都没记。
            // 转成 HttpRequestException 的子类，走与「连不上 / HTTP 错误」同一条后端失败的路。
            throw new DeepSeekDisconnectedException(started
                ? "DeepSeek 生成到一半连接断了"
                : "DeepSeek 接受了请求，还没开始生成连接就断了", ex);
        }

        return (content.ToString(), usage);
    }

    public void Dispose() => _http.Dispose();

    private sealed class ChatRequest
    {
        [JsonPropertyName("model")] public string Model { get; set; } = string.Empty;
        [JsonPropertyName("messages")] public List<ChatMessage> Messages { get; set; } = [];
        [JsonPropertyName("stream")] public bool Stream { get; set; }
        [JsonPropertyName("temperature")] public double Temperature { get; set; }

        [JsonPropertyName("max_tokens")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? MaxTokens { get; set; }

        [JsonPropertyName("response_format")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ResponseFormat? ResponseFormat { get; set; }

        [JsonPropertyName("stream_options")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public StreamOptions? StreamOptions { get; set; }
    }

    private sealed class StreamOptions
    {
        [JsonPropertyName("include_usage")] public bool IncludeUsage { get; set; }
    }

    private sealed class StreamChunk
    {
        [JsonPropertyName("choices")] public List<StreamChoice>? Choices { get; set; }
        [JsonPropertyName("usage")] public UsageBlock? Usage { get; set; }
    }

    private sealed class StreamChoice
    {
        [JsonPropertyName("delta")] public ChatMessage? Delta { get; set; }
        [JsonPropertyName("finish_reason")] public string? FinishReason { get; set; }
    }

    private sealed class ResponseFormat
    {
        [JsonPropertyName("type")] public string Type { get; set; } = "json_object";
    }

    private sealed class ChatMessage
    {
        [JsonPropertyName("role")] public string Role { get; set; } = string.Empty;
        [JsonPropertyName("content")] public string Content { get; set; } = string.Empty;
    }

    private sealed class UsageBlock
    {
        [JsonPropertyName("prompt_tokens")] public long PromptTokens { get; set; }
        [JsonPropertyName("completion_tokens")] public long CompletionTokens { get; set; }
    }
}

/// <summary>DeepSeek 接受了请求、却在时限内没有（继续）生成。和网络断开、HTTP 错误分开，好在日志与提示里说准。</summary>
public sealed class DeepSeekStalledException(string message) : TimeoutException(message);

/// <summary>
/// DeepSeek 返回到一半连接断了（读 SSE 流时的 <see cref="IOException"/>，原样挂在 InnerException 上）。
/// 是 <see cref="HttpRequestException"/> 的子类，所以管线把它当后端失败；没有状态码 ——
/// 「测试连接」那边因此不把它报成「拒绝了请求（HTTP ?）」，见 <see cref="DeepSeekTranslator.ProbeGenerationAsync"/>。
/// </summary>
public sealed class DeepSeekDisconnectedException(string message, Exception inner) : HttpRequestException(message, inner);

public enum GenerationProbeOutcome
{
    /// <summary>首字在时限内到了。</summary>
    Generated,

    /// <summary>回了 HTTP 错误（Key 错、欠费、限流…），<see cref="GenerationProbe.StatusCode"/> 是几。</summary>
    Rejected,

    /// <summary>接受了请求，但时限内一个字都没生成。</summary>
    NoGeneration,
}

/// <summary>「测试连接」那一次真生成的结果。</summary>
public sealed record GenerationProbe(GenerationProbeOutcome Outcome, int? StatusCode, long ElapsedMs);
