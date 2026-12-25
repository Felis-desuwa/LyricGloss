using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LyricGloss.Core.Diagnostics;

namespace LyricGloss.Core.Translation;

/// <summary>
/// 在线翻译后端的共同部分：流式请求、按「有没有在生成」判超时、断线与拒绝分得开、
/// 服务商不收的可选参数去掉再发。协议差异（请求体、流里每一段怎么读）在子类。
/// </summary>
public abstract class StreamingTranslator : ITranslator
{
    /// <summary>
    /// 哪家的哪个型号不收哪些可选参数。只在去掉之后真的发成了才记，进程内有效 ——
    /// 省得每一批都先吃一个 400。型号改了脾气，重启就重新试。
    /// </summary>
    private static readonly ConcurrentDictionary<string, string[]> Unsupported = new();

    private readonly HttpClient _http;
    private readonly string _apiKey;
    private readonly string _baseUrl;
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
    /// DeepSeek 的 45 秒是拍的：正常时首字在几秒内，高峰时段没量过。
    /// 别家给 90 秒：思考过程不往外发的型号，首字要等它想完。
    /// </summary>
    internal TimeSpan FirstTokenTimeout { get; set; }

    /// <summary>开始生成之后两段内容之间最多停多久。心跳不算进展。</summary>
    internal TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 正在思考时两段之间最多停多久。比 <see cref="StallTimeout"/> 长：Claude 默认不把思考内容发出来，
    /// 从「开始思考」到「思考完」之间流里什么都没有，按 30 秒算会把好好在想的请求掐掉。
    /// </summary>
    internal TimeSpan ThinkingTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>一次请求的总上限，与原来非流式时 HttpClient 的超时相同。</summary>
    internal TimeSpan TotalTimeout { get; set; } = TimeSpan.FromMinutes(5);

    protected StreamingTranslator(
        OnlineService service, string apiKey, string model, string? baseUrl,
        string targetLanguage, HttpClient? http, string? systemPrompt)
    {
        Service = service;
        Model = model;
        _apiKey = apiKey;
        _baseUrl = (string.IsNullOrWhiteSpace(baseUrl) ? service.BaseUrl : baseUrl).TrimEnd('/');
        _targetLanguage = targetLanguage;
        _systemPrompt = systemPrompt;
        _http = http ?? OnlineService.CreateHttpClient();
        _http.Timeout = Timeout.InfiniteTimeSpan;   // 时限全由下面的看门狗管，HttpClient 自己的超时抛的是「取消」，分不开
        FirstTokenTimeout = service.FirstTokenTimeout;
    }

    protected OnlineService Service { get; }

    public string Name => $"{Service.Key}/{Model}";

    public string Model { get; }

    /// <summary>接口路径，相对根地址。</summary>
    protected abstract string Path { get; }

    /// <summary>必带的那部分请求体。<paramref name="system"/> 为 null 时是「测试连接」，只求它开口。</summary>
    protected abstract JsonObject BuildBody(string? system, string user);

    /// <summary>可带可不带的参数，按重要程度从前到后。</summary>
    protected abstract IEnumerable<OptionalParameter> OptionalParameters(bool probe);

    /// <summary>读流里的一段，返回这一段算什么进展。</summary>
    protected abstract StreamProgress Read(JsonElement chunk, StreamState state);

    /// <summary>
    /// 只问模型列表：说明 Key 有效、网络通，**不说明模型此刻能生成** ——
    /// 2026-10-01 DeepSeek 一个字都不吐的那段时间，这里照样回 200。要那个结论用 <see cref="ProbeGenerationAsync"/>。
    /// </summary>
    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken)
    {
        var list = await ModelCatalog
            .FetchAsync(new ModelListRequest(Service, _baseUrl, _apiKey), _http, cancellationToken)
            .ConfigureAwait(false);
        return list.Error is null;
    }

    public async Task<TranslationBatchResult> TranslateAsync(
        TranslationRequest request, CancellationToken cancellationToken)
    {
        var state = await StreamAsync(
            Prompts.SystemPrompt(_targetLanguage, _systemPrompt),
            Prompts.UserMessage(
                request.Title, request.Artist, request.Lines, request.ContextBefore, request.ContextAfter),
            FirstTokenTimeout, probe: false, cancellationToken).ConfigureAwait(false);

        return new TranslationBatchResult(JsonLineParser.Parse(state.Content.ToString()), state.Usage);
    }

    /// <summary>
    /// 让模型真的开始生成，量要多久。给设置里「测试连接」用：只问模型列表的话，
    /// 服务端不生成时也报「连接正常」（见 <see cref="FirstTokenTimeout"/>）。一见到它开口就断开。
    /// </summary>
    public async Task<GenerationProbe> ProbeGenerationAsync(TimeSpan firstTokenTimeout, CancellationToken cancellationToken)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await StreamAsync(null, "Reply with the single word: hi", firstTokenTimeout, probe: true, cancellationToken)
                .ConfigureAwait(false);
            return new GenerationProbe(GenerationProbeOutcome.Generated, null, started.ElapsedMilliseconds);
        }
        catch (HttpRequestException ex) when (ex is not BackendDisconnectedException)
        {
            // 断线不是「拒绝」：照原样往上抛，设置页的兜底写「测试失败：… 连接就断了」，
            // 而不是「拒绝了请求（HTTP ?），检查余额与 Key」—— 那会把人往错的方向上引。
            var rejected = ex as BackendRejectedException;
            return new GenerationProbe(
                GenerationProbeOutcome.Rejected, (int?)ex.StatusCode, started.ElapsedMilliseconds,
                rejected?.Message, rejected?.ServerMessage);
        }
        catch (BackendStalledException)
        {
            return new GenerationProbe(GenerationProbeOutcome.NoGeneration, null, started.ElapsedMilliseconds);
        }
        catch (BackendEmptyReplyException ex)
        {
            return new GenerationProbe(
                GenerationProbeOutcome.Rejected, null, started.ElapsedMilliseconds, ex.Message);
        }
    }

    /// <summary>
    /// 流式请求，按「有没有在生成」而不是「连接还在不在」判超时：心跳行（<c>:</c> 开头）与空行不算进展。
    /// 我们自己的计时到了抛 <see cref="BackendStalledException"/>（一种 <see cref="TimeoutException"/>）；
    /// 读到一半连接断了抛 <see cref="BackendDisconnectedException"/>（一种 <see cref="HttpRequestException"/>）；
    /// 调用方的取消照常抛 <see cref="OperationCanceledException"/> —— 两类必须分得开，
    /// 上层把后者当「切歌了」静默放过，把前两种当失败记下来。
    /// </summary>
    private async Task<StreamState> StreamAsync(
        string? system, string user, TimeSpan firstTokenTimeout, bool probe, CancellationToken cancellationToken)
    {
        using var total = new CancellationTokenSource(TotalTimeout);
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, total.Token);
        watchdog.CancelAfter(firstTokenTimeout);

        var state = new StreamState();
        var last = StreamProgress.None;

        try
        {
            using var response = await SendAsync(system, user, probe, watchdog.Token).ConfigureAwait(false);
            using var stream = await response.Content.ReadAsStreamAsync(watchdog.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            while (!state.Done && await reader.ReadLineAsync(watchdog.Token).ConfigureAwait(false) is { } line)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

                var data = line.AsMemory(5).Trim();
                if (data.Length == 0) continue;
                if (data.Span.SequenceEqual("[DONE]")) break;

                using var chunk = JsonDocument.Parse(data);
                if (chunk.RootElement.ValueKind != JsonValueKind.Object) continue;   // 往里取字段会抛，看不懂就跳过
                ThrowIfError(chunk.RootElement);

                var progress = Read(chunk.RootElement, state);
                if (progress == StreamProgress.None) continue;

                last = progress;
                if (probe) break;
                watchdog.CancelAfter(progress == StreamProgress.Thinking ? ThinkingTimeout : StallTimeout);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (total.IsCancellationRequested)
            {
                throw new BackendStalledException($"{Service.Name} 超过 {TotalTimeout.TotalMinutes:0} 分钟还没生成完");
            }

            throw new BackendStalledException(last switch
            {
                StreamProgress.Thinking => $"{Service.Name} 思考了 {ThinkingTimeout.TotalSeconds:0} 秒还没开始写",
                StreamProgress.Text => $"{Service.Name} 生成到一半停了 {StallTimeout.TotalSeconds:0} 秒",
                _ => $"{Service.Name} 接受了请求，但 {firstTokenTimeout.TotalSeconds:0} 秒内没有开始生成（服务端可能繁忙）",
            });
        }
        catch (IOException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // 读流时连接被重置、服务端提前关了 SSE（.NET 报 HttpIOException「response ended prematurely」或包着
            // SocketException 的 IOException）。流式请求的正文是边读边收的，这类错不会像非流式那样被包成
            // HttpRequestException —— 原来它不在管线认的那几种异常里，一路冒到控制器的通用 catch：
            // 那里清了 _translatingFingerprint、不弹提示，于是一首只有一批的歌（≤ 80 行，多数歌如此）
            // 断一次就紧接着整首重发，直到网络恢复；被打断的那些请求大概率照样计费，本地却一笔用量都没记。
            // 转成 HttpRequestException 的子类，走与「连不上 / HTTP 错误」同一条后端失败的路。
            throw new BackendDisconnectedException(last != StreamProgress.None
                ? $"{Service.Name} 生成到一半连接断了"
                : $"{Service.Name} 接受了请求，还没开始生成连接就断了", ex);
        }

        // 拒绝翻译不是网络问题，换哪一批再发都一样：当后端失败报上去，而不是留一首空译文让人以为没生效。
        if (state.Refused) throw new BackendRefusedException($"{Service.Name} 的 {Model} 拒绝翻译这首歌，换个模型试试");

        // 回了 200、正常结束，流里却没有一段是在生成。自建服务不支持流式时就是这样：整段 JSON 一次性回来，
        // 没有一行 data:；地址填成了别的网页也是。原来当成「回了一份空译文」，记「完成，0 行」、存进缓存，
        // 「测试连接」还报正常。重试同一个请求不会变，所以算后端失败，不再接着发。
        if (last == StreamProgress.None)
        {
            throw new BackendEmptyReplyException(
                $"{Service.Name} 有回应，但里面没有生成的内容（地址可能不对，或者这个服务不支持流式返回）");
        }

        return state;
    }

    /// <summary>
    /// 发请求。回 400 / 422 且手上有可选参数时去掉再发：先只去掉报错里点了名的，一个都没点名就全去掉。
    /// 去掉之后发成了才记住 —— 400 也可能是没有这个型号、余额不足，那时参数是无辜的。
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(
        string? system, string user, bool probe, CancellationToken cancellationToken)
    {
        var memory = _baseUrl + "|" + Model;
        var dropped = new HashSet<string>(Unsupported.GetValueOrDefault(memory) ?? []);
        var known = dropped.Count;

        while (true)
        {
            var optional = OptionalParameters(probe).Where(p => !dropped.Contains(p.Name)).ToList();
            var body = BuildBody(system, user);
            foreach (var parameter in optional) body[parameter.Name] = parameter.Value.DeepClone();

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/{Path}")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            Service.Authorize(request, _apiKey);

            var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                if (dropped.Count > known) Unsupported[memory] = [.. dropped];
                return response;
            }

            using (response)
            {
                var text = await ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity
                    && optional.Count > 0)
                {
                    var named = optional
                        .Where(p => p.Mentions.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase)))
                        .ToList();
                    if (named.Count == 0) named = optional;

                    foreach (var parameter in named) dropped.Add(parameter.Name);
                    Log.Write($"[翻译] {Name} 不收参数 {string.Join("、", named.Select(p => p.Name))}，去掉再发");
                    continue;
                }

                throw new BackendRejectedException(
                    BackendRejectedException.Describe(Service.Name, (int)response.StatusCode, Model),
                    response.StatusCode, BackendRejectedException.ExtractMessage(text));
            }
        }
    }

    /// <summary>错误正文最多读 16 KB：网关有时回一整页 HTML。</summary>
    private static async Task<string> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[16 * 1024];
            var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken)
                .ConfigureAwait(false);
            return Encoding.UTF8.GetString(buffer, 0, length);
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }

    /// <summary>回了 200、流到一半才报错（过载、上游断了）。两种协议都把它放在 <c>error</c> 里。</summary>
    private void ThrowIfError(JsonElement chunk)
    {
        if (chunk.ValueKind != JsonValueKind.Object
            || !chunk.TryGetProperty("error", out var error)
            || error.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return;
        }

        throw new BackendRejectedException(
            $"{Service.Name} 生成途中报错", null, BackendRejectedException.ExtractMessage(chunk.GetRawText()));
    }

    public void Dispose()
    {
        _http.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>测试用：忘掉各型号不收哪些参数。</summary>
    internal static void ForgetUnsupportedForTests() => Unsupported.Clear();
}

/// <summary>流里的一段算什么进展。</summary>
public enum StreamProgress
{
    /// <summary>心跳、开场白，不算。</summary>
    None,

    /// <summary>在思考，还没开始写。</summary>
    Thinking,

    /// <summary>在写。</summary>
    Text,
}

/// <summary>边读流边攒的东西。</summary>
public sealed class StreamState
{
    public StringBuilder Content { get; } = new();

    public TokenUsage Usage { get; set; }

    /// <summary>模型自己说写完了（有的协议不发 <c>[DONE]</c>）。</summary>
    public bool Done { get; set; }

    /// <summary>模型拒绝翻译。</summary>
    public bool Refused { get; set; }
}

/// <summary>接受了请求、却在时限内没有（继续）生成。和网络断开、HTTP 错误分开，好在日志与提示里说准。</summary>
public sealed class BackendStalledException(string message) : TimeoutException(message);

/// <summary>
/// 返回到一半连接断了（读 SSE 流时的 <see cref="IOException"/>，原样挂在 InnerException 上）。
/// 是 <see cref="HttpRequestException"/> 的子类，所以管线把它当后端失败；没有状态码 ——
/// 「测试连接」那边因此不把它报成「拒绝了请求（HTTP ?）」，见 <see cref="StreamingTranslator.ProbeGenerationAsync"/>。
/// </summary>
public sealed class BackendDisconnectedException(string message, Exception inner) : HttpRequestException(message, inner);

/// <summary>回了 200，流里却一段生成的内容都没有。多半是地址不对，或者对方不支持流式。</summary>
public sealed class BackendEmptyReplyException(string message) : InvalidOperationException(message);

/// <summary>模型看了歌词之后拒绝翻译（安全分类器、内容过滤）。</summary>
public sealed class BackendRefusedException(string message) : InvalidOperationException(message);

/// <summary>
/// 服务商回了错误。<see cref="Exception.Message"/> 是我们自己写的，进日志与托盘气泡；
/// <see cref="ServerMessage"/> 是服务商的原话，**只给设置里的「测试连接」看** ——
/// 有的服务会把请求内容抄进报错里，而日志里不许出现歌词。
/// </summary>
public sealed class BackendRejectedException(string message, HttpStatusCode? status, string serverMessage)
    : HttpRequestException(message, null, status)
{
    public string ServerMessage { get; } = serverMessage;

    /// <summary>状态码翻成人话。<paramref name="model"/> 为 null 时是在读模型列表。</summary>
    public static string Describe(string service, int status, string? model) => status switch
    {
        401 => $"{service} 不认这个 Key（HTTP 401）",
        402 => $"{service} 余额不足（HTTP 402）",
        403 => $"{service} 不让这个 Key 用{(model is null ? "这个接口" : "这个模型")}（HTTP 403）",
        404 when model is not null => $"{service} 没有「{model}」这个模型，或者它不能用来对话（HTTP 404）",
        404 => $"{service} 没有模型列表接口（HTTP 404）",
        429 => $"{service} 限流或额度用完了（HTTP 429）",
        >= 500 => $"{service} 服务端出错（HTTP {status}）",
        _ => $"{service} 拒绝了请求（HTTP {status}）",
    };

    /// <summary>从错误正文里取出那句人话，取不到就空着。各家的外壳都不一样。</summary>
    internal static string ExtractMessage(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0) root = root[0];   // Gemini 外面套一层数组
            if (root.ValueKind != JsonValueKind.Object) return string.Empty;

            if (root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String) return Shorten(JsonFields.Text(error));
                if (error.ValueKind == JsonValueKind.Object) root = error;
            }

            foreach (var name in new[] { "message", "detail" })
            {
                if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    return Shorten(JsonFields.Text(value));
                }
            }
        }
        catch (JsonException)
        {
            // 网关回的 HTML、写到一半的 JSON：没有能给人看的话。
        }

        return string.Empty;
    }

    private static string Shorten(string text)
    {
        var line = JsonFields.DropLoneSurrogates(text).ReplaceLineEndings(" ").Trim();
        return line.Length > 200 ? line[..200] + "…" : line;
    }
}

public enum GenerationProbeOutcome
{
    /// <summary>首字在时限内到了。</summary>
    Generated,

    /// <summary>
    /// 回了 HTTP 错误（Key 错、欠费、限流…），<see cref="GenerationProbe.StatusCode"/> 是几；
    /// 或者回了 200 却没有生成的内容，那时没有状态码，看 <see cref="GenerationProbe.Reason"/>。
    /// </summary>
    Rejected,

    /// <summary>接受了请求，但时限内一个字都没生成。</summary>
    NoGeneration,
}

/// <summary>「测试连接」那一次真生成的结果。被拒绝时带上原因，与服务商自己的说法。</summary>
public sealed record GenerationProbe(
    GenerationProbeOutcome Outcome, int? StatusCode, long ElapsedMs,
    string? Reason = null, string? ServerMessage = null);
