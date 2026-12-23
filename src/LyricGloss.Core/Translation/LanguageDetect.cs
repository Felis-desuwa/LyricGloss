using System.Globalization;

namespace LyricGloss.Core.Translation;

public enum LineDisposition
{
    /// <summary>需要翻译。</summary>
    Translate,

    /// <summary>已经是中文，不翻译。</summary>
    AlreadyChinese,

    /// <summary>空行、纯符号、纯语气词 —— 翻译了反而是噪声。</summary>
    NoContent,
}

/// <summary>
/// 判断一行歌词是否需要翻译。
///
/// 难点在中日之争：日文歌词里大量整行汉字（如「感傷」「形骸」），
/// 单看字符集与中文无法区分。这里的策略是保守的 ——
/// 只有在整首歌都没有出现假名时，才允许把纯汉字行判为中文。
/// 也就是说判定是**按整首歌**做的，不是按单行做的。
/// 剩下的边界情况交给模型：提示词要求它对已是中文的行返回空字符串。
/// </summary>
public static class LanguageDetect
{
    /// <summary>常见的纯语气词/拟声词，翻译出来只会干扰阅读。</summary>
    private static readonly HashSet<string> Interjections = new(StringComparer.OrdinalIgnoreCase)
    {
        "oh", "ooh", "oooh", "ah", "aah", "aha", "ha", "haha", "hey", "heyy",
        "yeah", "yeh", "yea", "ya", "wow", "woo", "woah", "whoa", "uh", "uhh",
        "um", "hmm", "mmm", "mm", "la", "lala", "na", "nana", "da", "dada",
        "doo", "du", "ba", "ooo", "aaa", "eh", "ey", "yo", "hoo", "wooh",
    };

    /// <summary>
    /// 对整首歌做一次判定。返回每行的处置方式，长度与输入一致。
    /// </summary>
    public static LineDisposition[] Analyze(IReadOnlyList<string> lines)
    {
        // 整首歌出现过假名 → 这是日文歌，纯汉字行也应视为日文。
        var songHasKana = false;
        // 整首歌出现过谚文 → 韩文歌。
        var songHasHangul = false;

        foreach (var line in lines)
        {
            foreach (var ch in line)
            {
                if (IsKana(ch)) songHasKana = true;
                else if (IsHangul(ch)) songHasHangul = true;
            }

            if (songHasKana && songHasHangul) break;
        }

        var result = new LineDisposition[lines.Count];
        for (var i = 0; i < lines.Count; i++)
        {
            result[i] = Classify(lines[i], songHasKana, songHasHangul);
        }

        return result;
    }

    /// <summary>单行判定。songHasKana/songHasHangul 来自整首歌的扫描结果。</summary>
    public static LineDisposition Classify(string line, bool songHasKana, bool songHasHangul)
    {
        var text = line.Trim();
        if (text.Length == 0) return LineDisposition.NoContent;

        var han = 0;
        var kana = 0;
        var hangul = 0;
        var latin = 0;
        var letterLike = 0;

        foreach (var ch in text)
        {
            if (IsKana(ch)) { kana++; letterLike++; }
            else if (IsHangul(ch)) { hangul++; letterLike++; }
            else if (IsHan(ch)) { han++; letterLike++; }
            else if (char.IsLetter(ch)) { latin++; letterLike++; }
        }

        // 没有任何表意字符：纯标点、纯数字、纯空白。
        if (letterLike == 0) return LineDisposition.NoContent;

        // 本行自带假名或谚文 → 明确是日文/韩文。
        if (kana > 0 || hangul > 0) return LineDisposition.Translate;

        // 整首歌是日文/韩文歌 → 本行的纯汉字也按原语言处理，不能当成中文跳过。
        if (songHasKana || songHasHangul)
        {
            return han > 0 || latin > 0 ? LineDisposition.Translate : LineDisposition.NoContent;
        }

        // 到这里可以放心把高汉字占比的行判为中文。
        if (han > 0 && han * 2 >= letterLike) return LineDisposition.AlreadyChinese;

        // 纯拉丁字母且全部是语气词。
        if (latin > 0 && han == 0 && IsAllInterjections(text)) return LineDisposition.NoContent;

        return LineDisposition.Translate;
    }

    private static bool IsAllInterjections(string text)
    {
        var any = false;
        foreach (var rawToken in text.Split(
                     [' ', '\t', ',', '.', '!', '?', '-', '~', '(', ')', '[', ']', '"', '\''],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var token = rawToken.Trim();
            if (token.Length == 0) continue;
            any = true;
            // 允许 "ohhh"、"laaa" 这类拖长音的写法：压缩连续重复字母后再比对。
            if (!Interjections.Contains(token) && !Interjections.Contains(CollapseRepeats(token)))
            {
                return false;
            }
        }

        return any;
    }

    private static string CollapseRepeats(string token)
    {
        Span<char> buffer = token.Length <= 64 ? stackalloc char[token.Length] : new char[token.Length];
        var length = 0;
        foreach (var ch in token)
        {
            if (length > 0 && char.ToLowerInvariant(buffer[length - 1]) == char.ToLowerInvariant(ch)) continue;
            buffer[length++] = ch;
        }

        return new string(buffer[..length]);
    }

    private static bool IsKana(char ch) =>
        ch is >= '\u3040' and <= '\u309F'   // 平假名
            or >= '\u30A0' and <= '\u30FF'  // 片假名
            or >= '\uFF66' and <= '\uFF9D'; // 半角片假名

    private static bool IsHangul(char ch) =>
        ch is >= '\uAC00' and <= '\uD7A3'   // 谚文音节
            or >= '\u1100' and <= '\u11FF'  // 谚文字母
            or >= '\u3130' and <= '\u318F'; // 谚文兼容字母

    private static bool IsHan(char ch) =>
        ch is >= '\u4E00' and <= '\u9FFF'   // CJK 统一表意文字
            or >= '\u3400' and <= '\u4DBF'  // 扩展 A
            or >= '\uF900' and <= '\uFAFF'; // 兼容表意文字

    /// <summary>供 UI 展示用的语言粗分类。</summary>
    public static string DescribeSong(IReadOnlyList<string> lines)
    {
        var dispositions = Analyze(lines);
        var translate = dispositions.Count(d => d == LineDisposition.Translate);
        var chinese = dispositions.Count(d => d == LineDisposition.AlreadyChinese);
        var skip = dispositions.Count(d => d == LineDisposition.NoContent);
        return string.Create(CultureInfo.InvariantCulture,
            $"需翻译 {translate} 行，已是中文 {chinese} 行，跳过 {skip} 行");
    }
}
