using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LyricGloss.Core.Lyrics;

/// <summary>
/// Apple Music 自己给的逐行罗马音（歌词页上每一行原文下面那一行小字，也就是 TTML 里 <c>ja-Latn</c> 的那份 transliteration）。
/// 两个来源，实测 2026-11-24 逐行完全相同（56/56）：
/// <list type="bullet">
///   <item>歌词页开着时 UIA：Apple Music 1.1792 起每一行按钮下面除了 <c>LineContainer</c>（原文）还有一个
///         <c>LinePronunciationTextBlock</c>（整句的罗马音），见 <see cref="LyricLineAssembler"/>；</item>
///   <item>歌词页关着时 Apple 的本机缓存 <c>syllable-lyrics*.json</c>：TTML 的
///         <c>head/metadata/iTunesMetadata/transliterations/transliteration[xml:lang=ja-Latn]/text[@for=L1]</c>，
///         按 <c>p</c> 的 <c>itunes:key</c> 对上行，见 <see cref="AppleTtml"/>。</item>
/// </list>
///
/// **它是歌词派生出来的文字，和原文同等对待**：只活在内存里，不落库（<c>song_structure</c> 那张表「不存一个字」）、
/// 不进日志（只记几行有、几行没有）、**不参与指纹、不当成歌词行、不送去翻译** —— 指纹只由原文决定，
/// 罗马音多一行少一行、换一种写法，译文表与档案都不该跟着变。
///
/// 每一行要么是一段罗马字（<see cref="IsRomaji"/>：至少一个拉丁字母，没有假名、没有汉字），要么是 null。
/// 不是罗马字的（<c>ja-Kana</c> 那种片假名读音、<c>en-Kana</c> 给英文歌标的片假名）一律当没有：歌词条上标的是罗马音。
/// </summary>
public sealed class AppleRomaji
{
    private readonly string?[] _lines;

    private AppleRomaji(string?[] lines, int present, long stamp)
    {
        _lines = lines;
        Present = present;
        Stamp = stamp;
    }

    /// <summary>逐行，长度 = 这份歌词的行数。没有的行是 null。</summary>
    public IReadOnlyList<string?> Lines => _lines;

    public int Count => _lines.Length;

    /// <summary>有罗马音的行数（≥ 1；一行都没有时根本不会造出这个对象）。</summary>
    public int Present { get; }

    /// <summary>
    /// 内容的哈希（非零）。缓存键用：实时快照每 200ms 造一份新对象，内容没变就不该重算。不是安全用途。
    /// </summary>
    public long Stamp { get; }

    public string? this[int index] => (uint)index < (uint)_lines.Length ? _lines[index] : null;

    /// <summary>
    /// 逐行收下（前后空白去掉，不是罗马字的当没有）。一行都没有时返回 null —— 调用方据此当「Apple 没给」。
    /// </summary>
    public static AppleRomaji? Create(IReadOnlyList<string?> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);

        var copy = new string?[lines.Count];
        var present = 0;
        for (var i = 0; i < copy.Length; i++)
        {
            var text = lines[i]?.Trim();
            if (string.IsNullOrEmpty(text) || !IsRomaji(text)) continue;
            copy[i] = text;
            present++;
        }

        if (present == 0) return null;

        // FNV-1a 64：逐行（带下标与分隔），空行也占一个位置 —— 「第 3 行有、第 4 行没有」与「第 4 行有」要不同。
        var hash = 14695981039346656037UL;
        for (var i = 0; i < copy.Length; i++)
        {
            hash = Mix(hash, (uint)i);
            if (copy[i] is { } text)
            {
                foreach (var c in text) hash = Mix(hash, c);
            }

            hash = Mix(hash, 0xFFFF);
        }

        var stamp = unchecked((long)hash);
        return new AppleRomaji(copy, present, stamp == 0 ? 1 : stamp);
    }

    /// <summary>
    /// 是不是一段罗马字：至少一个拉丁字母，而且一个假名、一个汉字都没有。
    /// 「・」「、」这类标点不算假名（<see cref="Romaji.IsKana"/> 不收它们），所以 Apple 的「ai・jou」照样算。
    /// </summary>
    public static bool IsRomaji(string text)
    {
        var latin = false;
        foreach (var c in text)
        {
            if (RubyBuilder.IsJapanese(c)) return false;
            if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z') latin = true;
        }

        return latin;
    }

    /// <summary>
    /// 一整首的这些行看起来是不是**日文罗马字**，而不是一份拉丁字母写的翻译（英文、法文…）。
    /// 只给逐字歌词那种结构里的 <c>TranslationContainer</c> 用（见 <see cref="LyricSelectors.TranslationIds"/>）：
    /// 名字叫「翻译容器」，歌词页右下角的「文A」能在发音与翻译之间切换，单看「全是拉丁字母」分不开罗马音与英文翻译。
    ///
    /// 判据：非空的行里 ≥ 90% 是罗马字（<see cref="IsRomaji"/>），而且所有单词（按字母连续段切，去掉附加符号、转小写）
    /// 里 ≥ 80% 能完整拆成日文的音节（辅音 + 元音、拨音 n、促音的重复辅音），一共至少 6 个单词。
    /// 英文里 the / and / my / is / of / love 这类拆不开（l、c 不在辅音表里），本机 5 份 en-US 翻译整首只有 19–30% 的词拆得开（实测）；按整首判，凑出能过闸的英文得整首几乎全是 go / no / me / take / home 这类词；
    /// 罗马音里夹着英文词（Apple 照原样保留）会拉低比例 —— 那样的歌这条路不用，退回本机缓存或词典，错在安全的一侧。
    /// </summary>
    public static bool LooksLikeJapaneseRomaji(IEnumerable<string?> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);

        int nonEmpty = 0, romaji = 0, words = 0, morae = 0;
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            nonEmpty++;
            if (!IsRomaji(line)) continue;
            romaji++;

            foreach (var word in Words(line))
            {
                words++;
                if (IsMoraWord(word)) morae++;
            }
        }

        return nonEmpty > 0
            && romaji * 10 >= nonEmpty * 9
            && words >= 6
            && morae * 5 >= words * 4;
    }

    /// <summary>
    /// 一个能完整拆成日文音节的词：(辅音)元音、拨音 n、m 在 b/p/m 前（Hepburn 的 shimbun）、促音（重复的辅音、tch）。
    /// 长音的附加符号在 <see cref="Words"/> 里已经去掉（ō → o）。
    ///
    /// **每个位置只能有一种拆法，拨音 n 后面不许跟元音或 y。** 第一版写的是光秃秃的 <c>n</c>：「na」既能拆成辅音 n + a，
    /// 也能拆成拨音 n + 单独的 a（「nya」三种），整词在结尾对不上时回溯引擎把每种拆法都试一遍，耗时 2^k
    /// （k = 词里「n + 元音」的个数）。实测（.NET 9.0.9，<c>("na"×k) + "h"</c>）：k = 20 用 354ms、22 用 1420ms、
    /// 每多 2 个乘 4，k = 30 约 6 分钟 —— 一行「Nanananana…aah」这样的拟声词就能把采集线程卡死（它每拍都跑这里）。
    /// 「n + 元音」「ny + 元音」第一支本来就认，所以加上 <c>(?![aiueoy])</c> 认出来的词一个不变
    /// （审查者在 "naiyokhstcm" 上长度 1–6 的 1,948,716 个串上逐个比过，0 处不同）。
    /// 反向引用让它用不了 <see cref="RegexOptions.NonBacktracking"/>，所以再挂一个超时兜底：超时当「拆不开」，错在安全的一侧。
    /// </summary>
    private static readonly Regex MoraWord = new(
        @"^(?:(?:ch|sh|ts|dz|[kgnhbpmrjfv]y|[kgsztdnhbpmrwyfjv])?[aiueo]|n(?![aiueoy])|m(?=[bpm])|([kgstdhbpcfjrz])(?=\1)|t(?=ch))+$",
        RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(50));

    internal static bool IsMoraWord(string word)
    {
        try
        {
            return MoraWord.IsMatch(word);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static IEnumerable<string> Words(string line)
    {
        var folded = new StringBuilder(line.Length);
        foreach (var c in line.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            folded.Append(char.ToLowerInvariant(c));
        }

        var start = -1;
        for (var i = 0; i <= folded.Length; i++)
        {
            var letter = i < folded.Length && folded[i] is >= 'a' and <= 'z';
            if (letter && start < 0) start = i;
            if (!letter && start >= 0)
            {
                yield return folded.ToString(start, i - start);
                start = -1;
            }
        }
    }

    private static ulong Mix(ulong hash, uint value)
    {
        unchecked
        {
            hash ^= value;
            return hash * 1099511628211UL;
        }
    }
}
