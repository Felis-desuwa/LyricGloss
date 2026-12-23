using System.Text.Json;
using System.Text.RegularExpressions;

namespace LyricGloss.Core.Translation;

/// <summary>
/// 把模型返回的文本解析成 行号 → 译文 的字典。
///
/// 即使已经在 API 层要求 JSON 输出，模型仍可能包上代码块、带前言、或（推理模型）
/// 前置一段 &lt;think&gt;。这里统一做清洗，让上层的校验逻辑只需面对干净的字典。
/// </summary>
public static partial class JsonLineParser
{
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>解析失败时返回空字典，由上层按"这批全部留空"处理，绝不猜测。</summary>
    public static Dictionary<int, string> Parse(string? raw)
    {
        var result = new Dictionary<int, string>();
        if (string.IsNullOrWhiteSpace(raw)) return result;

        var cleaned = Clean(raw);
        if (cleaned.Length == 0) return result;

        try
        {
            using var document = JsonDocument.Parse(cleaned, DocumentOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return result;

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!int.TryParse(property.Name, out var index)) continue;

                var value = property.Value.ValueKind switch
                {
                    JsonValueKind.String => property.Value.GetString() ?? string.Empty,
                    JsonValueKind.Null => string.Empty,
                    // 模型偶尔会把译文包成 ["..."]，取第一个字符串元素。
                    JsonValueKind.Array => FirstString(property.Value),
                    _ => string.Empty,
                };

                result[index] = value;
            }
        }
        catch (JsonException)
        {
            return new Dictionary<int, string>();
        }

        return result;
    }

    private static string FirstString(JsonElement array)
    {
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String) return item.GetString() ?? string.Empty;
        }

        return string.Empty;
    }

    /// <summary>剥掉思考块、代码围栏与 JSON 对象前后的杂文。</summary>
    internal static string Clean(string raw)
    {
        var text = ThinkBlock().Replace(raw, string.Empty);
        text = CodeFence().Replace(text, string.Empty);
        text = text.Trim();

        // 截取最外层的 { ... }，丢弃模型在前后附加的说明文字。
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        return start >= 0 && end > start ? text[start..(end + 1)] : string.Empty;
    }

    /// <summary>推理模型的思考块。即使已通过参数关闭，这里再兜一次底。</summary>
    [GeneratedRegex(@"<think>.*?</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ThinkBlock();

    [GeneratedRegex(@"^\s*```(?:json)?\s*|\s*```\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex CodeFence();
}
