using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LyricGloss.Core.Translation;

/// <summary>
/// 说 OpenAI chat/completions 协议的后端：DeepSeek、OpenAI、Gemini、OpenRouter、自建服务。
///
/// 不送 temperature：DeepSeek 的默认值就是原来写死的 1，而 OpenAI 的推理型号一送就回 400。
/// </summary>
public sealed class OpenAiCompatibleTranslator(
    OnlineService service, string apiKey, string model, string? baseUrl = null,
    string targetLanguage = "简体中文", HttpClient? http = null, string? systemPrompt = null)
    : StreamingTranslator(service, apiKey, model, baseUrl, targetLanguage, http, systemPrompt)
{
    protected override string Path => "chat/completions";

    protected override JsonObject BuildBody(string? system, string user)
    {
        var messages = new JsonArray();
        if (system is not null) messages.Add(new JsonObject { ["role"] = "system", ["content"] = system });
        messages.Add(new JsonObject { ["role"] = "user", ["content"] = user });

        var body = new JsonObject { ["model"] = Model, ["messages"] = messages, ["stream"] = true };

        // 翻译不设输出上限：各家默认值都够一批用，写死一个反而可能超过小型号的上限。
        if (system is null) body[Service.ProbeLimitField] = Service.ProbeLimit;
        return body;
    }

    protected override IEnumerable<OptionalParameter> OptionalParameters(bool probe)
    {
        yield return new OptionalParameter(
            "stream_options", new JsonObject { ["include_usage"] = true }, "stream_options", "include_usage");

        // 测试那句话里没有 JSON 字样，要求 JSON 输出会被拒。
        if (!probe)
        {
            yield return new OptionalParameter(
                "response_format", new JsonObject { ["type"] = "json_object" },
                "response_format", "json_object", "json mode", "response mime type");
        }

        foreach (var parameter in Service.ReasoningParameters(Model)) yield return parameter;
    }

    protected override StreamProgress Read(JsonElement chunk, StreamState state)
    {
        if (chunk.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            state.Usage = new TokenUsage(Count(usage, "prompt_tokens"), Count(usage, "completion_tokens"));
        }

        if (!chunk.TryGetProperty("choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
        {
            return StreamProgress.None;
        }

        var choice = choices[0];
        var progress = StreamProgress.None;

        if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
        {
            // 思考内容各家叫法不同，只拿来判断「还活着」，不往译文里放。
            if (Text(delta, "reasoning_content").Length > 0 || Text(delta, "reasoning").Length > 0)
            {
                progress = StreamProgress.Thinking;
            }

            var content = Text(delta, "content");
            if (content.Length > 0)
            {
                state.Content.Append(content);
                progress = StreamProgress.Text;
            }

            if (Text(delta, "refusal").Length > 0) state.Refused = true;
        }

        // 不因为 finish_reason 就停：用量在它后面那一段才来。
        var finish = Text(choice, "finish_reason");
        if (finish.Length > 0) progress = StreamProgress.Text;
        if (finish == "content_filter") state.Refused = true;

        return progress;
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static long Count(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt64(out var count) ? count : 0;
}
