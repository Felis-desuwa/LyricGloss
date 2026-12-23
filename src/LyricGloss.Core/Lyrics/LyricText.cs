using System.Globalization;
using System.Text;

namespace LyricGloss.Core.Lyrics;

/// <summary>
/// 两段文字「是不是同一句」的唯一判据：NFKC、忽略大小写、只留字母与数字之后**逐字相同**，不做相似度匹配。
/// 忽略的只有标点、空格、全半角、大小写 —— 这几样不改变一句话的意思。
/// 副歌检测（<see cref="ChorusDetector"/>）与封面匹配（<c>AppleCatalogLookup</c>）共用这一份，各写一份迟早会不一致。
/// </summary>
public static class LyricText
{
    /// <summary>只留字母与数字（含假名、汉字、谚文），NFKC 之后小写。</summary>
    public static string Normalize(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var folded = text.Normalize(NormalizationForm.FormKC);
        var builder = new StringBuilder(folded.Length);
        foreach (var rune in folded.EnumerateRunes())
        {
            if (!IsLetterOrDigit(Rune.GetUnicodeCategory(rune))) continue;
            builder.Append(Rune.ToLowerInvariant(rune).ToString());
        }

        return builder.ToString();
    }

    private static bool IsLetterOrDigit(UnicodeCategory category) => category
        is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter
        or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter
        or UnicodeCategory.OtherLetter or UnicodeCategory.DecimalDigitNumber
        or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber;
}
