using System.Text;

namespace LyricGloss.Core.Lyrics;

/// <summary>
/// 假名 → 罗马音（小写、平文式的常见写法：shi / chi / tsu / fu / ji，长音按假名照写：とおく → tooku、ラーメン → raamen）。
/// 纯函数，只管假名本身；助词的 は → wa、へ → e 不在这里判 —— 那要知道「这个字是不是单独一个助词」，
/// 由 <see cref="RubyBuilder"/> 按分词结果判。
///
/// 写法按华语歌词站常见的那一套（用户最可能拿来对照）：を 写 wo、ん 一律 n、长音不用长音符号。
/// 认不出的字符（数字、拉丁字母）NFKC 之后原样小写放过去。
/// </summary>
public static class Romaji
{
    private static readonly Dictionary<char, string> Single = new()
    {
        ['あ'] = "a", ['い'] = "i", ['う'] = "u", ['え'] = "e", ['お'] = "o",
        ['か'] = "ka", ['き'] = "ki", ['く'] = "ku", ['け'] = "ke", ['こ'] = "ko",
        ['さ'] = "sa", ['し'] = "shi", ['す'] = "su", ['せ'] = "se", ['そ'] = "so",
        ['た'] = "ta", ['ち'] = "chi", ['つ'] = "tsu", ['て'] = "te", ['と'] = "to",
        ['な'] = "na", ['に'] = "ni", ['ぬ'] = "nu", ['ね'] = "ne", ['の'] = "no",
        ['は'] = "ha", ['ひ'] = "hi", ['ふ'] = "fu", ['へ'] = "he", ['ほ'] = "ho",
        ['ま'] = "ma", ['み'] = "mi", ['む'] = "mu", ['め'] = "me", ['も'] = "mo",
        ['や'] = "ya", ['ゆ'] = "yu", ['よ'] = "yo",
        ['ら'] = "ra", ['り'] = "ri", ['る'] = "ru", ['れ'] = "re", ['ろ'] = "ro",
        ['わ'] = "wa", ['ゐ'] = "i", ['ゑ'] = "e", ['を'] = "wo", ['ん'] = "n",
        ['が'] = "ga", ['ぎ'] = "gi", ['ぐ'] = "gu", ['げ'] = "ge", ['ご'] = "go",
        ['ざ'] = "za", ['じ'] = "ji", ['ず'] = "zu", ['ぜ'] = "ze", ['ぞ'] = "zo",
        ['だ'] = "da", ['ぢ'] = "ji", ['づ'] = "zu", ['で'] = "de", ['ど'] = "do",
        ['ば'] = "ba", ['び'] = "bi", ['ぶ'] = "bu", ['べ'] = "be", ['ぼ'] = "bo",
        ['ぱ'] = "pa", ['ぴ'] = "pi", ['ぷ'] = "pu", ['ぺ'] = "pe", ['ぽ'] = "po",
        ['ゔ'] = "vu",
        ['ぁ'] = "a", ['ぃ'] = "i", ['ぅ'] = "u", ['ぇ'] = "e", ['ぉ'] = "o",
        ['ゃ'] = "ya", ['ゅ'] = "yu", ['ょ'] = "yo", ['ゎ'] = "wa", ['ゕ'] = "ka", ['ゖ'] = "ke",
    };

    /// <summary>拗音：前一个假名 + 小 ゃゅょ。</summary>
    private static readonly Dictionary<char, string> YoonRoot = new()
    {
        ['き'] = "ky", ['ぎ'] = "gy", ['し'] = "sh", ['じ'] = "j", ['ち'] = "ch", ['ぢ'] = "j",
        ['に'] = "ny", ['ひ'] = "hy", ['び'] = "by", ['ぴ'] = "py", ['み'] = "my", ['り'] = "ry",
        ['ふ'] = "fy", ['て'] = "ty", ['で'] = "dy", ['ゔ'] = "vy",
    };

    /// <summary>外来语那些带小元音的组合（ファ、ティ、ウィ……）。查不到的按「前一个的辅音 + 小元音」拼。</summary>
    private static readonly Dictionary<string, string> Combo = new()
    {
        ["ふぁ"] = "fa", ["ふぃ"] = "fi", ["ふぇ"] = "fe", ["ふぉ"] = "fo",
        ["てぃ"] = "ti", ["でぃ"] = "di", ["とぅ"] = "tu", ["どぅ"] = "du",
        ["うぃ"] = "wi", ["うぇ"] = "we", ["うぉ"] = "wo",
        ["ゔぁ"] = "va", ["ゔぃ"] = "vi", ["ゔぇ"] = "ve", ["ゔぉ"] = "vo",
        ["しぇ"] = "she", ["じぇ"] = "je", ["ちぇ"] = "che",
        ["つぁ"] = "tsa", ["つぃ"] = "tsi", ["つぇ"] = "tse", ["つぉ"] = "tso",
        ["いぇ"] = "ye", ["くぁ"] = "kwa", ["ぐぁ"] = "gwa",
    };

    private static bool IsSmallVowel(char c) => c is 'ぁ' or 'ぃ' or 'ぅ' or 'ぇ' or 'ぉ';

    private static bool IsSmallY(char c) => c is 'ゃ' or 'ゅ' or 'ょ';

    /// <summary>平假名、片假名（含半角，NFKC 之后）或长音符号。</summary>
    public static bool IsKana(char c) =>
        c is >= 'ぁ' and <= 'ゖ' or >= 'ァ' and <= 'ヺ' or 'ー' or 'ゝ' or 'ゞ' or 'ヽ' or 'ヾ';

    /// <summary>片假名折成平假名（ヴ → ゔ、ヵ → ゕ）；别的字符不动。先 NFKC，半角片假名也收进来。</summary>
    public static string ToHiragana(string text)
    {
        var folded = text.Normalize(NormalizationForm.FormKC);
        var builder = new StringBuilder(folded.Length);
        foreach (var c in folded)
        {
            builder.Append(c is >= 'ァ' and <= 'ヶ' ? (char)(c - 0x60) : c);
        }

        return builder.ToString();
    }

    public static string FromKana(string kana)
    {
        if (string.IsNullOrEmpty(kana)) return string.Empty;

        var s = ToHiragana(kana);
        var output = new StringBuilder(s.Length * 2);
        var pendingSokuon = false;

        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            var next = i + 1 < s.Length ? s[i + 1] : '\0';

            if (c == 'っ')
            {
                pendingSokuon = true;
                continue;
            }

            if (c is 'ー' or '〜' or '～')
            {
                // 长音：重复前一个元音。前面没有元音（开头就是 ー）就什么都不写。
                var vowel = LastVowel(output);
                if (vowel != '\0') output.Append(vowel);
                continue;
            }

            if (c is 'ゝ' or 'ゞ')
            {
                // 一の字点：重复前一个假名（ゞ 浊化）。歌词里极少见，按前一个音节的罗马音照抄。
                var previous = i > 0 ? FromKana(s[i - 1].ToString()) : string.Empty;
                Emit(output, c == 'ゞ' ? Voice(previous) : previous, ref pendingSokuon);
                continue;
            }

            string? syllable = null;
            if (next != '\0' && Combo.TryGetValue(string.Concat(c, next), out var combo))
            {
                syllable = combo;
                i++;
            }
            else if (IsSmallY(next) && YoonRoot.TryGetValue(c, out var root))
            {
                syllable = root + Single[next].Substring(1);
                i++;
            }
            else if (IsSmallVowel(next) && Single.TryGetValue(c, out var bigger) && bigger.Length > 1)
            {
                // 同一个元音（ねぇ、なぁ、よぉ）：拖长音 → nee / naa / yoo，歌词里最常见的就是这种。
                // 不同元音是查不到的外来语组合：前一个的辅音 + 小元音（クィ → kwi 之类的变体不追求，读得出来就行）。
                var vowel = Single[next];
                syllable = bigger[^1] == vowel[0] ? bigger + vowel : bigger[..^1] + vowel;
                i++;
            }
            else if (Single.TryGetValue(c, out var plain))
            {
                syllable = plain;
            }

            if (syllable is null)
            {
                // 不是假名：数字、拉丁字母原样（小写）。促音挂在它前面没有意义，丢掉。
                pendingSokuon = false;
                output.Append(char.ToLowerInvariant(c));
                continue;
            }

            Emit(output, syllable, ref pendingSokuon);
        }

        return output.ToString();
    }

    private static void Emit(StringBuilder output, string syllable, ref bool pendingSokuon)
    {
        if (pendingSokuon && syllable.Length > 0 && !IsVowel(syllable[0]) && syllable[0] != 'n')
        {
            // 促音：下一个音节的辅音写两遍；ch 前面写 t（matcha）。
            output.Append(syllable.StartsWith("ch", StringComparison.Ordinal) ? 't' : syllable[0]);
        }

        pendingSokuon = false;
        output.Append(syllable);
    }

    private static string Voice(string syllable) => syllable.Length == 0 ? syllable : syllable[0] switch
    {
        'k' => "g" + syllable[1..],
        's' => syllable.StartsWith("sh", StringComparison.Ordinal) ? "j" + syllable[2..] : "z" + syllable[1..],
        't' => "d" + syllable[1..],
        'c' => "j" + syllable[2..],
        'h' => "b" + syllable[1..],
        'f' => "bu",
        _ => syllable,
    };

    private static bool IsVowel(char c) => c is 'a' or 'i' or 'u' or 'e' or 'o';

    private static char LastVowel(StringBuilder output)
    {
        for (var i = output.Length - 1; i >= 0; i--)
        {
            if (IsVowel(output[i])) return output[i];
            if (!char.IsLetter(output[i])) break;
        }

        return '\0';
    }
}
