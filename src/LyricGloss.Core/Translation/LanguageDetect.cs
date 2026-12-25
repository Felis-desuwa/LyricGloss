using System.Globalization;
using System.Text.RegularExpressions;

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
public static partial class LanguageDetect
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
        // 带假名的行够多 → 这是日文歌，纯汉字行也应视为日文。
        // 只看「出现过」不够：中文歌里夹一句「你の名字」、人名里一个「・」，整首汉字行就全送出去，
        // 模型照提示词每行回空串，最后报成「翻译失败」，每次播放都重来一遍。
        // 比的是有汉字或假名的行，不是总行数：大半是英文的日文歌照样算日文。
        var kanaLines = 0;
        var cjkLines = 0;
        // 整首歌出现过谚文 → 韩文歌。
        var songHasHangul = false;

        foreach (var line in lines)
        {
            var kana = false;
            var han = false;
            foreach (var ch in line)
            {
                if (IsKana(ch)) kana = true;
                else if (IsHangul(ch)) songHasHangul = true;
                else if (IsHan(ch)) han = true;
            }

            if (kana) kanaLines++;
            if (kana || han) cjkLines++;
        }

        var songHasKana = kanaLines > 0 && kanaLines * 5 >= cjkLines;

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
            else if (char.IsLetter(ch) && ch is not ('ー' or 'ｰ')) { latin++; letterLike++; }   // 长音号在 .NET 里也算字母
        }

        // 没有任何表意字符：纯标点、纯数字、纯空白。
        if (letterLike == 0) return LineDisposition.NoContent;

        // 本行自带假名或谚文 → 明确是日文/韩文。
        if (kana > 0 || hangul > 0) return LineDisposition.Translate;

        // 纯拉丁字母且全部是语气词。要排在下面「日文/韩文歌」之前：那类歌里夹一句「Oh yeah」很常见，
        // 原来先被判成要翻译，模型按提示词给空串，这一行就永远算缺，每次播放都补译一次。
        if (latin > 0 && han == 0 && IsAllInterjections(text)) return LineDisposition.NoContent;

        // 整首歌是日文/韩文歌 → 本行的纯汉字也按原语言处理，不能当成中文跳过。
        if (songHasKana || songHasHangul)
        {
            return han > 0 || latin > 0 ? LineDisposition.Translate : LineDisposition.NoContent;
        }

        // 到这里可以放心把高汉字占比的行判为中文。
        if (han > 0 && han * 2 >= letterLike) return LineDisposition.AlreadyChinese;

        return LineDisposition.Translate;
    }

    /// <summary>
    /// 这一行看着是不是整行拟声词（ラララ、라라라、Shalala…）。比 <see cref="Classify"/> 用的那张表宽，
    /// **只在模型自己也说「这行不用译」时拿来印证**，不能单独用它跳过翻译：
    /// 「はは」可能是笑声，也可能是母亲。
    /// </summary>
    internal static bool LooksLikeVocables(string line)
    {
        var any = false;
        foreach (var word in Words(line))
        {
            any = true;
            var kana = ToKatakana(word);
            if (!IsInterjection(word)
                && !LatinVocable.IsMatch(word) && !LatinVocable.IsMatch(CollapseRepeats(word))
                && !KanaVocable().IsMatch(kana) && !HangulVocable().IsMatch(word))
            {
                return false;
            }
        }

        return any;
    }

    /// <summary>
    /// 不回溯：「hoohoohoo…」有不止一种切法（hoo+hoo、ho+oh+oo），后面跟一个认不出的字母时，
    /// 普通引擎会把所有切法试一遍，几十个音节就要跑几分钟。
    /// </summary>
    private static readonly Regex LatinVocable = new(
        "^(?:shoop|shoo|sha|la|lu|na|da|ba|pa|ra|ta|doop|doo|dum|du|dee|di|bop|bap|wop|wap|bam|boom|bum"
        + "|ooh|oo|oh|ah|uh|eh|hey|hoo|ho|ha|yeah|yo|whoa|woah|woo|wo|hmm|mm)+$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>
    /// 同一个音反复唱，带长音、促音、小写元音。不许不同的音混着来：ハル、アオ、ハナ 都是实词。
    /// 每个位置只有一种切法，不会越试越多。
    /// </summary>
    [GeneratedRegex("^(?:([アオウエラルナハホフンワ])[ァィゥェォーッ]*(?:\\1[ァィゥェォーッ]*)*|(?:イェー*(?:イー*)?ッ?)+|(?:ヘー*イー*ッ?)+|(?:シャラー*(?:ラー*)*)+)$")]
    private static partial Regex KanaVocable();

    [GeneratedRegex("^(?:([라나아오우워와예에어음하후호야두다빠뚜])\\1*|(?:헤이|예이|랄라|룰루|샤라라*)+)$")]
    private static partial Regex HangulVocable();

    private static string ToKatakana(string word) =>
        string.Create(word.Length, word, static (span, source) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = source[i] is >= '\u3041' and <= '\u3096' ? (char)(source[i] + 0x60) : source[i];
            }
        });

    private static bool IsAllInterjections(string text)
    {
        var any = false;
        foreach (var word in Words(text))
        {
            any = true;
            if (!IsInterjection(word)) return false;
        }

        return any;
    }

    /// <summary>允许 "ohhh"、"laaa" 这类拖长音的写法：压缩连续重复字母后再比对。</summary>
    private static bool IsInterjection(string word) =>
        Interjections.Contains(word) || Interjections.Contains(CollapseRepeats(word));

    /// <summary>
    /// 连着的字母与数字算一个词，别的都是分隔。不列标点：日文歌里的英文句子用的多半是全角标点
    /// （「Oh… yeah！」），原来只列了半角的，漏一个就整行认不出来。
    /// </summary>
    private static IEnumerable<string> Words(string text)
    {
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && char.IsLetterOrDigit(text[i]))
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                yield return text[start..i];
                start = -1;
            }
        }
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

    /// <summary>
    /// 片假名那一段里的「゠」「・」「ー」不算：中文也用（约翰・史密斯、啦ー），认不出语言。半角的「･」本来就在范围外，「ｰ」一并去掉。
    /// </summary>
    private static bool IsKana(char ch) =>
        ch is >= '\u3040' and <= '\u309F'   // 平假名
            or >= '\u30A1' and <= '\u30FA'  // 片假名
            or >= '\u30FD' and <= '\u30FF'
            or (>= '\uFF66' and <= '\uFF9D' and not '\uFF70'); // 半角片假名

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
