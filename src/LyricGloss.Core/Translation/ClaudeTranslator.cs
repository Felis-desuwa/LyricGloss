using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LyricGloss.Core.Translation;

/// <summary>
/// Claude 的 Messages API。直接发 HTTP，与别的后端一致，不为它引一个 SDK 包。
///
/// - 不送 temperature / top_p / top_k：<see cref="ApiVersion"/> 这一版上任何型号收到都回 400。
/// - 不送 thinking：新型号关不掉（送 disabled 回 400），用 <c>output_config.effort = low</c> 压低。
/// - max_tokens 必填，思考也算在里面，所以给得宽。
/// - 安全分类器拒绝时是 HTTP 200 + <c>stop_reason: "refusal"</c>。不开服务端的自动换型号：
///   型号是用户自己挑的，悄悄换成另一个会按另一个的价钱计费，译文还记在原来那个型号名下。
/// </summary>
public sealed class ClaudeTranslator(
    OnlineService service, string apiKey, string model, string? baseUrl = null,
    string targetLanguage = "简体中文", HttpClient? http = null, string? systemPrompt = null)
    : StreamingTranslator(service, apiKey, model, baseUrl, targetLanguage, http, systemPrompt)
{
    /// <summary>请求头 anthropic-version。换版本前先看官方的迁移说明，每一版都有不兼容的改动。</summary>
    internal const string ApiVersion = "2026-10-21";

    /// <summary>一批最多 80 行，译文几千 token；多出来的留给思考。现役型号的上限都在 64K 以上。</summary>
    private const int MaxTokens = 32_000;

    protected override string Path => "messages";

    protected override JsonObject BuildBody(string? system, string user)
    {
        var body = new JsonObject
        {
            ["model"] = Model,
            ["max_tokens"] = system is null ? Service.ProbeLimit : MaxTokens,
            ["stream"] = true,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = user }),
        };
        if (system is not null) body["system"] = system;
        return body;
    }

    protected override IEnumerable<OptionalParameter> OptionalParameters(bool probe) =>
        Service.ReasoningParameters(Model);

    protected override StreamProgress Read(JsonElement chunk, StreamState state)
    {
        switch (Text(chunk, "type"))
        {
            // 只说明收到了，还没开始生成。输入 token 数在这里。
            case "message_start":
                if (chunk.TryGetProperty("message", out var message)) AddUsage(message, state);
                return StreamProgress.None;

            case "content_block_start":
                return chunk.TryGetProperty("content_block", out var block) && Text(block, "type").Contains("thinking")
                    ? StreamProgress.Thinking
                    : StreamProgress.Text;

            case "content_block_delta":
                if (!chunk.TryGetProperty("delta", out var delta)) return StreamProgress.None;
                if (Text(delta, "type") != "text_delta") return StreamProgress.Thinking;
                state.Content.Append(Text(delta, "text"));
                return StreamProgress.Text;

            case "content_block_stop":
                return StreamProgress.Text;

            case "message_delta":
                AddUsage(chunk, state);
                if (chunk.TryGetProperty("delta", out var end) && Text(end, "stop_reason") == "refusal") state.Refused = true;
                return StreamProgress.Text;

            case "message_stop":
                state.Done = true;
                return StreamProgress.Text;

            default:
                return StreamProgress.None;   // ping，以及以后新加的事件
        }
    }

    /// <summary>两处的计数都是累计值，后来的盖掉前面的；命中缓存的输入另外列，一起算进输入。</summary>
    private static void AddUsage(JsonElement holder, StreamState state)
    {
        if (!holder.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) return;

        var input = Count(usage, "input_tokens") + Count(usage, "cache_creation_input_tokens")
                                                 + Count(usage, "cache_read_input_tokens");
        var output = Count(usage, "output_tokens");
        state.Usage = new TokenUsage(
            Math.Max(state.Usage.PromptTokens, input), Math.Max(state.Usage.CompletionTokens, output));
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static long Count(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
                                                    && value.TryGetInt64(out var count) ? count : 0;
}
