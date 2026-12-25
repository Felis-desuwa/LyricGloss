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

    /// <summary>
    /// 解析失败时返回空字典，由上层按"这批全部留空"处理，绝不猜测。
    ///
    /// 值是空串（或 null）表示模型说这行不用译；没给成文字的（数字、对象、空数组、只剩半个 emoji）
    /// **不进结果**，和漏了这一行一样算 —— 上层会把前者当成结论，见 <see cref="TranslationPipeline"/>。
    /// </summary>
    public static Dictionary<int, string> Parse(string? raw)
    {
        var result = new Dictionary<int, string>();
        if (string.IsNullOrWhiteSpace(raw)) return result;

        // 正文里直接夹着半个代理对时，解析器转 UTF-8 那一步就抛，八十行一起没了。
        var cleaned = Clean(JsonFields.DropLoneSurrogates(raw));
        if (cleaned.Length == 0) return result;

        try
        {
            using var document = JsonDocument.Parse(cleaned, DocumentOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return result;

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!TryReadIndex(property, out var index)) continue;

                var value = property.Value.ValueKind switch
                {
                    JsonValueKind.String => ReadText(property.Value),
                    JsonValueKind.Null => string.Empty,
                    // 模型偶尔会把译文包成 ["..."]，取第一个字符串元素。
                    JsonValueKind.Array => FirstString(property.Value),
                    _ => null,
                };

                if (value is not null) result[index] = value;
            }
        }
        catch (JsonException)
        {
            return new Dictionary<int, string>();
        }

        return result;
    }

    /// <summary>键里有半个转义的代理对时，光是取键名就抛；那当然不是行号。</summary>
    private static bool TryReadIndex(JsonProperty property, out int index)
    {
        index = 0;
        try
        {
            return int.TryParse(property.Name, out index);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>去掉半个代理对之后什么都不剩的，返回 null：模型想写字、没写成，不是「不用译」。</summary>
    private static string? ReadText(JsonElement value)
    {
        var text = JsonFields.Text(value);
        var clean = JsonFields.DropLoneSurrogates(text);
        return clean.Length == 0 && text.Length > 0 ? null : clean;
    }

    private static string? FirstString(JsonElement array)
    {
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String) return ReadText(item);
        }

        return null;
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
