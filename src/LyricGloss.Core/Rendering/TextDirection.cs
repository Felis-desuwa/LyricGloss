using System.Globalization;
using System.Text;

namespace LyricGloss.Core.Rendering;

/// <summary>
/// 一句字的基本方向：从左到右还是从右到左（阿拉伯语、希伯来语……）。
///
/// 按 Unicode 双向算法（UAX #9）的 P2 / P3：看第一个强方向字符，跳过数字、标点、空白、变音符，
/// 以及隔离符（U+2066–U+2068 到与它配对的 U+2069）里面的内容。一个强方向字符都没有时算从左到右。
///
/// 只回答「这一句按哪个方向排」，一句里夹的外文、数字怎么摆是排版引擎的事 —— 但那要先知道段落方向：
/// 从右到左的句子按从左到右的段落排，字形照样是对的，句末的标点却跑到右边（句首那一头），夹着英文时前后两截对调。
/// </summary>
public static class TextDirection
{
    public static bool IsRightToLeft(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;

        // 从左到右的歌（绝大多数）第一个字符就有答案，每拍都问也不花什么。
        var depth = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            switch (rune.Value)
            {
                case 0x2066 or 0x2067 or 0x2068:
                    depth++;
                    continue;

                case 0x2069:
                    // 多出来的那种不算。
                    if (depth > 0) depth--;
                    continue;

                // 段落到头，没配上对的隔离符也到此为止。一句歌词就一段；真有换行时接着看下一段。
                case '\n' or '\r' or 0x85 or 0x1C or 0x1D or 0x1E or 0x2029:
                    depth = 0;
                    continue;
            }

            if (depth > 0) continue;
            if (IsStrongRight(rune)) return true;
            if (IsStrongLeft(rune)) return false;
        }

        return false;
    }

    /// <summary>
    /// Bidi_Class 是 R 或 AL 的码位。.NET 不公开这个属性，只好自己带一张表
    /// （2026-12-24 与 Windows 自带的 ICU、Unicode 15.1 逐个码位比过，已分配的一个不差）。
    /// 表里夹着的变音符（NSM，占了这几块里零散的一大半）不逐个抠掉，用通用类别挡；数字（AN / EN）与中性符号按区间留空。
    /// 每一段是闭区间，按码位从小到大。
    /// </summary>
    private static readonly (int First, int Last)[] StrongRight =
    [
        (0x0590, 0x05FF), // 希伯来
        (0x0608, 0x0608), (0x060B, 0x060B), (0x060D, 0x060D), (0x061B, 0x065F), // 阿拉伯；空着的是数字符号、标点与 0660–0669
        (0x066D, 0x06DC), (0x06DF, 0x06E8), (0x06EA, 0x06EF), (0x06FA, 0x07F5), // 06F0–06F9 是数字；往后是叙利亚、阿拉伯补充、它拿、恩科（恩科的数字也是 R）
        (0x07FA, 0x088F), (0x0892, 0x08E1), (0x08E3, 0x08FF), // 撒马利亚、曼达、叙利亚补充、阿拉伯扩展 B / A
        (0x200F, 0x200F), // RLM
        (0xFB1D, 0xFB28), (0xFB2A, 0xFD3D), (0xFD50, 0xFDCE), (0xFDD0, 0xFDFC), (0xFE70, 0xFEFE), // 希伯来、阿拉伯的表现形式
        (0x10800, 0x1091E), (0x10920, 0x10B38), (0x10B40, 0x10D2F), // 古代中东诸文字、哈乃斐罗兴亚
        (0x10D3A, 0x10D3F), (0x10D4A, 0x10D6D), (0x10D6F, 0x10E5F), (0x10E7F, 0x10FFF), // 加莱、雅兹迪、阿拉伯扩展 C、粟特、回鹘……
        (0x1E800, 0x1EEEF), (0x1EEF2, 0x1EFFF), // 门得、阿德拉姆、阿拉伯数学字母
    ];

    private static bool IsStrongRight(Rune rune)
    {
        var value = rune.Value;
        if (value < StrongRight[0].First || value > StrongRight[^1].Last) return false;

        foreach (var (first, last) in StrongRight)
        {
            if (value < first) return false;
            if (value > last) continue;
            return Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark);
        }

        return false;
    }

    /// <summary>
    /// Bidi_Class 是 L 的码位，按通用类别认（只在上一条不成立时问）：字母、占位的元音符、字母数字、各文字自己的数字、U+200E。
    /// ASCII、全角与阿拉伯数字是 EN / AN，不算；汉字、假名、谚文都是字母。差在极少数记号上（Bidi 里是 L 而通用类别是符号的，
    /// 如带圈片假名）：它们打头时接着往后看，看到的第一个字母仍然是同一种文字。
    /// </summary>
    private static bool IsStrongLeft(Rune rune)
    {
        if (rune.Value == 0x200E) return true;

        return Rune.GetUnicodeCategory(rune) switch
        {
            UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
                or UnicodeCategory.OtherLetter or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.LetterNumber => true,

            // 修饰字母里有一批是中性的（ʹ ʺ ˆ ˇ ˉ …）。
            UnicodeCategory.ModifierLetter => rune.Value is not (0x02B9 or 0x02BA or (>= 0x02C2 and <= 0x02CF) or 0x02EC or 0x0374
                or (>= 0xA700 and <= 0xA721) or 0xA788),

            UnicodeCategory.DecimalDigitNumber => rune.Value is not ((>= '0' and <= '9') or (>= 0x0660 and <= 0x0669) or (>= 0x06F0 and <= 0x06F9)
                or (>= 0xFF10 and <= 0xFF19) or (>= 0x10D30 and <= 0x10D39) or (>= 0x10D40 and <= 0x10D49) or (>= 0x1D7CE and <= 0x1D7FF) or (>= 0x1FBF0 and <= 0x1FBF9)),

            _ => false,
        };
    }
}
