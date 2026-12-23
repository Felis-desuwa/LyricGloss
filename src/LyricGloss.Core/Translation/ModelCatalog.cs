using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace LyricGloss.Core.Translation;

/// <summary>列表里的一个模型。</summary>
/// <param name="Id">发请求时用的名字，也是用户选中之后存下来的那个。</param>
/// <param name="Name">给人看的名字，与 Id 一样或没有时为空。</param>
/// <param name="Released">发布时间；服务商没给就是 null。</param>
/// <param name="Retiring">服务商说它快要停用了。</param>
public sealed record ModelInfo(string Id, string Name = "", DateTimeOffset? Released = null, bool Retiring = false)
{
    /// <summary>下拉列表里跟在名字后面的小字。</summary>
    public string Detail => string.Join(" · ", new[]
    {
        Name,
        Released is { } day ? day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Empty,
        Retiring ? "即将停用" : string.Empty,
    }.Where(part => part.Length > 0));

    /// <summary>读屏与可编辑下拉框都拿它当文字。</summary>
    public override string ToString() => Id;
}

/// <summary>要哪家的列表。<paramref name="Service"/> 为 null 表示本机 Ollama。</summary>
public sealed record ModelListRequest(OnlineService? Service, string BaseUrl, string ApiKey);

/// <summary>读列表的结果：要么有模型，要么 <see cref="Error"/> 说明为什么没有。</summary>
public sealed record ModelList(IReadOnlyList<ModelInfo> Models, string? Error = null)
{
    /// <summary>服务商列出来的全部名字，含我们没显示的（画图、语音那些）。</summary>
    public IReadOnlyList<string> AllIds { get; init; } = [];

    public static ModelList Failed(string error) => new([], error);

    /// <summary>
    /// 这个名字还在服务商的列表里吗。列表里常常只有带日期的全名（claude-haiku-4-5-20251001），
    /// 而不带日期的短名照样能用，所以「有以它开头的」也算在。
    /// </summary>
    public bool Knows(string id) =>
        AllIds.Any(known => known.Equals(id, StringComparison.OrdinalIgnoreCase)
                            || known.StartsWith(id + "-", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// 向服务商要此刻能用的模型列表。
///
/// 原来型号名写死在程序里：DeepSeek 2026 年换过一轮名字，写死的 deepseek-chat 从官方文档里消失了，
/// 而设置里只有一个文本框，用户无从知道现在该填什么。列表只在设置窗口里用，翻译那条路不依赖它。
/// </summary>
public static class ModelCatalog
{
    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(15);

    /// <summary>名字按 - _ / : . 切开后，含这些词的不是对话模型。</summary>
    private static readonly HashSet<string> NonChatWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "embed", "embedding", "embeddings", "rerank", "reranker", "moderation", "aqa",
        "tts", "whisper", "transcribe", "speech", "audio", "realtime", "live",
        "image", "images", "imagen", "banana", "video", "veo", "sora", "lyria",
        "babbage", "davinci",
    };

    public static async Task<ModelList> FetchAsync(ModelListRequest request, CancellationToken cancellationToken)
    {
        using var http = OnlineService.CreateHttpClient();
        return await FetchAsync(request, http, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>不抛（调用方自己取消除外）：连不上、Key 错、格式变了都写进 <see cref="ModelList.Error"/>。</summary>
    internal static async Task<ModelList> FetchAsync(
        ModelListRequest request, HttpClient http, CancellationToken cancellationToken)
    {
        var name = request.Service?.Name ?? "Ollama";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ListTimeout);

        try
        {
            var root = request.BaseUrl.TrimEnd('/');
            if (request.Service is null)
            {
                return ParseOllama(await GetAsync(http, request, $"{root}/api/tags", limit.Token).ConfigureAwait(false));
            }

            if (request.Service.Protocol != OnlineProtocol.Claude)
            {
                return ParseOpenAi(await GetAsync(http, request, $"{root}/models", limit.Token).ConfigureAwait(false));
            }

            var pages = new List<string>();
            var after = string.Empty;
            for (var page = 0; page < 10; page++)
            {
                var url = $"{root}/models?limit=1000" + (after.Length > 0 ? "&after_id=" + Uri.EscapeDataString(after) : "");
                var json = await GetAsync(http, request, url, limit.Token).ConfigureAwait(false);
                pages.Add(json);
                after = NextPage(json);
                if (after.Length == 0) break;
            }

            return ParseClaude(pages);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ModelList.Failed($"{name} {ListTimeout.TotalSeconds:0} 秒没有响应");
        }
        catch (BackendRejectedException ex)
        {
            // 服务商的原话照抄：这个请求里没有歌词，而 Gemini 对错的 Key 回的是 400，光看状态码看不出是 Key 的事。
            return ModelList.Failed(ex.ServerMessage.Length == 0 || ex.StatusCode == HttpStatusCode.Unauthorized
                ? ex.Message
                : $"{ex.Message}：{ex.ServerMessage}");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return ModelList.Failed(request.Service is null ? "Ollama 没有响应，确认它正在运行" : $"连不上 {name}，检查网络与地址");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return ModelList.Failed($"{name} 回的模型列表看不懂");
        }
        catch (UriFormatException)
        {
            return ModelList.Failed("服务地址不是有效的网址");
        }
    }

    private static async Task<string> GetAsync(
        HttpClient http, ModelListRequest request, string url, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, new Uri(url, UriKind.Absolute));
        request.Service?.Authorize(message, request.ApiKey);

        using var response = await http.SendAsync(message, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return body;

        throw new BackendRejectedException(
            BackendRejectedException.Describe(request.Service?.Name ?? "Ollama", (int)response.StatusCode, null),
            response.StatusCode, BackendRejectedException.ExtractMessage(body));
    }

    /// <summary><c>{"data":[{"id","created",…}]}</c>。多出来的字段各家不同，有就用、没有就算了。</summary>
    internal static ModelList ParseOpenAi(string json)
    {
        using var document = JsonDocument.Parse(json);
        var models = new List<ModelInfo>();
        var all = new List<string>();

        foreach (var item in document.RootElement.GetProperty("data").EnumerateArray())
        {
            var id = Text(item, "id");
            if (id.StartsWith("models/", StringComparison.Ordinal)) id = id["models/".Length..];   // Gemini 带着资源前缀
            if (id.Length == 0) continue;

            all.Add(id);
            if (!IsChat(id, item)) continue;

            var name = Text(item, "name");
            models.Add(new ModelInfo(id, name == id ? string.Empty : name, FromUnix(item)));
        }

        return Build(models, all);
    }

    internal static ModelList ParseClaude(IEnumerable<string> pages)
    {
        var models = new List<ModelInfo>();
        foreach (var json in pages)
        {
            using var document = JsonDocument.Parse(json);
            foreach (var item in document.RootElement.GetProperty("data").EnumerateArray())
            {
                var id = Text(item, "id");
                if (id.Length == 0) continue;

                // 发布时间不详时官方给的是 1970 年。
                DateTimeOffset? released =
                    DateTimeOffset.TryParse(Text(item, "created_at"), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var at) && at.Year > 2000 ? at : null;
                models.Add(new ModelInfo(id, Text(item, "display_name"), released, Text(item, "lifecycle") == "deprecated"));
            }
        }

        return Build(models, [.. models.Select(m => m.Id)]);
    }

    /// <summary>本机已装的，按 Ollama 自己的顺序（最近动过的在前），后面写上参数量。</summary>
    internal static ModelList ParseOllama(string json)
    {
        using var document = JsonDocument.Parse(json);
        var models = new List<ModelInfo>();
        if (document.RootElement.TryGetProperty("models", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                var id = Text(item, "name");
                if (id.Length == 0 || id.Contains("embed", StringComparison.OrdinalIgnoreCase)) continue;

                var size = item.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object
                    ? Text(details, "parameter_size")
                    : string.Empty;
                models.Add(new ModelInfo(id, size));
            }
        }

        return new ModelList(models) { AllIds = [.. models.Select(m => m.Id)] };
    }

    /// <summary>新的在前。没给发布时间的保持服务商自己的顺序，排在有时间的后面。</summary>
    private static ModelList Build(IEnumerable<ModelInfo> models, IReadOnlyList<string> all) =>
        new([.. models.DistinctBy(m => m.Id).OrderByDescending(m => m.Released ?? DateTimeOffset.MinValue)]) { AllIds = all };

    /// <summary>服务商写明了输出类型就信它；没写才按名字猜。猜漏的用户可以自己把名字填进去。</summary>
    private static bool IsChat(string id, JsonElement item)
    {
        // OpenRouter 的「:batch」是排队慢慢跑的便宜档，不能用来等着看译文。
        if (id.EndsWith(":batch", StringComparison.OrdinalIgnoreCase)) return false;

        var holder = item.TryGetProperty("architecture", out var architecture) && architecture.ValueKind == JsonValueKind.Object
            ? architecture
            : item;
        if (holder.TryGetProperty("output_modalities", out var outputs) && outputs.ValueKind == JsonValueKind.Array)
        {
            return outputs.GetArrayLength() == 1 && outputs[0].ValueKind == JsonValueKind.String
                                                 && outputs[0].GetString() == "text";
        }

        return !id.StartsWith("dall-e", StringComparison.OrdinalIgnoreCase)
               && !id.Split('-', '_', '/', ':', '.').Any(NonChatWords.Contains);
    }

    private static string NextPage(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty("has_more", out var more) && more.ValueKind == JsonValueKind.True
            ? Text(document.RootElement, "last_id")
            : string.Empty;
    }

    private static DateTimeOffset? FromUnix(JsonElement item) =>
        item.TryGetProperty("created", out var value) && value.ValueKind == JsonValueKind.Number
                                                      && value.TryGetInt64(out var seconds)
                                                      && seconds is > 946_684_800 and < 253_402_300_799
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
}
