using System.Globalization;
using System.Text;
using System.Text.Json;

namespace LyricGloss.Core.Translation;

/// <summary>
/// 从服务返回里取字段，取不到就给空，**从不抛**。
///
/// 各家（尤其是自建服务与中转）的字段写法五花八门：用量写成 null、字符串、小数都见过。
/// 原来碰上一个就抛 <see cref="InvalidOperationException"/>，被管线当成后端失败，
/// 已经收完的译文整批作废 —— 钱花了，屏幕上什么都没有。
/// </summary>
internal static class JsonFields
{
    /// <summary>取一个计数。读不懂、负数、大得离谱一律按 0 记：宁可显示 0 也不要一个假数。</summary>
    public static long Count(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return 0;

        var number = value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDouble(out var plain) => plain,
            JsonValueKind.String when double.TryParse(
                Text(value), NumberStyles.Float, CultureInfo.InvariantCulture, out var quoted) => quoted,
            _ => 0,
        };

        // NaN 与无穷也落在这里。上限是为了几批加起来不溢出。
        return number is >= 0 and <= int.MaxValue ? (long)number : 0;
    }

    /// <summary>取一个字符串字段；没有、或者不是字符串，返回空串。</summary>
    public static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? Text(value) : string.Empty;

    /// <summary>
    /// 字符串的内容，不是字符串返回空串。里面有半个代理对（emoji 只有一半）时照样取出来，那一半原样留着：
    /// 逐 token 往外吐字的服务会把一个 emoji 的两半分在两段里，丢掉的话两段拼起来就少一个字；
    /// 而 <see cref="JsonElement.GetString"/> 碰上半个就抛。
    /// </summary>
    public static string Text(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return string.Empty;

        try
        {
            return value.GetString() ?? string.Empty;
        }
        catch (InvalidOperationException)
        {
            return Unescape(value.GetRawText().AsSpan()[1..^1]);
        }
    }

    /// <summary>去掉落单的半个代理对。留着的话画出来是方块，写进库再读回来也对不上。</summary>
    public static string DropLoneSurrogates(string text)
    {
        StringBuilder? kept = null;
        for (var i = 0; i < text.Length; i++)
        {
            var pair = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]);
            if (pair || !char.IsSurrogate(text[i]))
            {
                kept?.Append(text, i, pair ? 2 : 1);
                if (pair) i++;
            }
            else
            {
                kept ??= new StringBuilder(text.Length).Append(text, 0, i);
            }
        }

        return kept?.ToString() ?? text;
    }

    /// <summary>自己把 JSON 转义还原一遍。进来的是解析器已经认过的字符串，写法一定合法。</summary>
    private static string Unescape(ReadOnlySpan<char> raw)
    {
        var result = new StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] != '\\')
            {
                result.Append(raw[i]);
                continue;
            }

            i++;
            if (raw[i] == 'u')
            {
                result.Append((char)ushort.Parse(raw.Slice(i + 1, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                i += 4;
                continue;
            }

            result.Append(raw[i] switch
            {
                'n' => '\n',
                't' => '\t',
                'r' => '\r',
                'b' => '\b',
                'f' => '\f',
                var same => same,
            });
        }

        return result.ToString();
    }
}
