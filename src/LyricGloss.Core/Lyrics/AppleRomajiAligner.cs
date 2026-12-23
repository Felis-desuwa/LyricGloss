using System.Globalization;
using System.Text;

namespace LyricGloss.Core.Lyrics;

/// <summary>
/// 把 Apple 给的整句罗马音（<see cref="AppleRomaji"/> 的一行）分到 Windows 词典切出的每个词（文节）头上 —— 歌词条照旧「逐词对齐」
/// （设计稿 C），只是读音换成 Apple 的。纯函数。
///
/// 为什么要换：Windows 的 <c>JapanesePhoneticAnalyzer</c> 按字典读，「・」把词切成单字时会读错 —— 实际碰到过：
/// 一句四个汉字用「・」隔开的歌词，最后一个字被单独读成了训读（うつつ），Apple Music 歌词页上同一句是音读（gen）。
/// 歌里的特殊读法（「剣」唱 tsurugi、「永久」唱 towa）词典也只会按字典读。
/// 用户的决定（2026-11-24）：用 Apple 的罗马音；仍然逐词放在每个词上方；某一句拆不开时，这一句 Apple 的罗马音整条放在原文上方
/// （<see cref="RubyLine.IsWhole"/>），不显示词典猜的读音；Apple 没给的歌照旧用词典。
///
/// <para>
/// 怎么分：Apple 的罗马音按空格与「・」切成片段（实测 2026-11-24，本机 22 份 ja-Latn：词与词之间是空格，助词单独一段，
/// 「・」原样留着，标点贴在词尾，英文原样）。词典切出的每个词带着它自己的读音，当锚点。然后做一次单调的分段对齐（动态规划）：
/// 每个词（或相邻几个词并成一组，罚 <see cref="MergePenalty"/>）配一段连续的片段，代价是两边罗马字的编辑距离
/// （只留字母数字、抹平长音与 を/づ 这类写法差异之后 —— 抹平要对**拼起来的整组**做，逐段抹完再拼，「houchou」+「o」
/// 会比整组少一个 o，助词就被挤到下一个词头上去了），总代价最小。
/// </para>
///
/// <para>
/// 什么时候不信、整句退回：词典读错的词（就是要修的那个）在这里自然是「代价高」的一组。它被两边读对的词夹着时，
/// 归它的片段是被锚点定死的 —— 这种放心用。**相邻两组都对不上**时，它们之间的分界是猜的；只有分界处有一个两边都认的助词
/// （前一组末尾、或后一组开头那一段与词典给的那个助词逐字相同，比如「剣も｜永久の」的 mo）才算定得住，否则整句退回。
/// 总编辑距离超过六成（<see cref="MaxLineDistance"/>）、对不上的组超过一半，也整句退回。只有一个要标音的组时不存在怎么分的问题，直接用。
/// 退回的代价只是这一句不逐词对齐，所以门槛宁严勿松：分错了就是把读音标到别的词头上。
/// </para>
///
/// <para>
/// 实测（2026-11-24，本机缓存 27 份带 ja-Latn 的文档、1062 句要标的日文句，词典用这台机器的分词器）：见 docs/DEVELOPMENT.md
/// 「歌词条上的罗马音」一节的数字。整句退回的多半是词典本身切不回原文的句子（夹着半角括号、引号、英文的那种）。
/// </para>
/// </summary>
public static class AppleRomajiAligner
{
    /// <summary>一组「对得上」的门槛：编辑距离 / 两边较长的那个 ≤ 这个数。</summary>
    public const double GoodGroup = 0.35;

    /// <summary>
    /// 整句的总编辑距离 / 总长 超过它就整句退回。不是 0.5：只有两个词、其中一个读错的句子（「星・現」词典读 hoshi・utsutsu、
    /// Apple 是 hoshi・gen）光是那一个词就占了 7/12 —— 而这种句子怎么分是被另一个词定死的。
    /// </summary>
    public const double MaxLineDistance = 0.6;

    /// <summary>
    /// 把相邻两个要标音的词并成一组的罚分（按编辑距离算）。并组只在 Apple 一段罗马音跨了词典的两个词时才划算
    /// （词典把「生き急いでも」切成两段、Apple 写成一个 ikiisoidemo）；平时并组只会让逐词对齐变粗。
    /// 不标音的词（标点、单独的长音符）并进去不罚：它们本来就不配片段。
    /// </summary>
    public const int MergePenalty = 2;

    /// <summary>一组最多并几个要标音的词（重叠词「羅鬼羅鬼」被词典切成四个单字、Apple 写成一个 ragiragi）。</summary>
    private const int MaxWordsPerGroup = 4;

    private const int MaxPiecesPerGroup = 8;

    /// <summary>
    /// 代价 = 抹平写法之后的编辑距离 × 这个数 + 没抹平的编辑距离。后者只用来打破平局：长音一抹平，「egao o｜oboete」与
    /// 「egao｜o oboete」一样好（o 和 oboete 的 o 并成了一个），只有看原样的字母才知道 o 该跟着前一个词（を 读 o，跟在「笑顔」后面）。
    /// </summary>
    private const int Primary = 1000;

    /// <summary>
    /// 分不开就返回整句那种（<see cref="RubyLine.Whole"/>）；Apple 这一句不是罗马字、或者是空的返回 null（调用方退回词典）。
    /// </summary>
    /// <param name="line">原文（显示的字，永远是 Apple Music 那一句）。</param>
    /// <param name="dictionary">词典按文节切的结果（<see cref="RubyBuilder.Build"/>）；分词器不可用、拼不回原文时是 null —— 那就只能整句。</param>
    /// <param name="apple">Apple 给的这一句罗马音。</param>
    public static RubyLine? Align(string line, RubyLine? dictionary, string? apple)
    {
        if (string.IsNullOrEmpty(line) || string.IsNullOrWhiteSpace(apple)) return null;
        apple = apple.Trim();
        if (!AppleRomaji.IsRomaji(apple)) return null;

        var pieces = Split(apple);
        if (pieces.Count == 0) return null;

        if (dictionary is null || dictionary.IsWhole || dictionary.Chunks.Count == 0 || dictionary.Text != line)
        {
            return RubyLine.Whole(line, apple);
        }

        var words = dictionary.Chunks;
        var groups = Segment(words, pieces);
        if (groups is null || !Trust(groups, words, pieces)) return RubyLine.Whole(line, apple);

        var chunks = new List<RubyChunk>(groups.Count);
        foreach (var group in groups)
        {
            var text = string.Concat(words.Skip(group.Word).Take(group.Words).Select(w => w.Base));

            // 英文、标点那几段不标（Apple 给的就是原文本身，标上去是在英文头上再写一遍英文）。
            var reading = group.Pieces > 0 && text.Any(RubyBuilder.IsJapanese)
                ? string.Join(' ', pieces.Skip(group.Piece).Take(group.Pieces).Select(p => p.Display))
                : string.Empty;
            chunks.Add(new RubyChunk(text, reading));
        }

        var result = new RubyLine(chunks);
        return result.Text == line ? result : RubyLine.Whole(line, apple);
    }

    /// <summary>一段 Apple 罗马音：显示的样子（去掉两头的标点）与只留字母数字的小写（还没抹平写法）。</summary>
    private readonly record struct Piece(string Display, string Letters);

    /// <summary>对齐出来的一组：从第几个词起、几个词，配从第几段起、几段，编辑距离与两边较长的长度（不标音的组长度为 0）。</summary>
    private readonly record struct Group(int Word, int Words, int Piece, int Pieces, int Distance, int Length);

    /// <summary>
    /// 按空白与「・」切。每段去掉两头的标点（「[saa」「hayaku]」「dare?」→ saa / hayaku / dare —— 标点原文里有，头上不再写一遍），
    /// 词中间的撇号留着（kon'ya）。只剩标点、符号的段（单独的「?」「♡」）不要：它不是谁的读音。
    /// </summary>
    private static List<Piece> Split(string apple)
    {
        var result = new List<Piece>();
        var start = 0;
        for (var i = 0; i <= apple.Length; i++)
        {
            if (i < apple.Length && !char.IsWhiteSpace(apple[i]) && apple[i] is not ('・' or '･')) continue;

            if (i > start)
            {
                var display = TrimEdges(apple[start..i]);
                var letters = Letters(display);
                if (letters.Length > 0) result.Add(new Piece(display, letters));
            }

            start = i + 1;
        }

        return result;
    }

    /// <summary>两头不是字母数字的都去掉（标点、括号、引号、符号）；中间的不动。</summary>
    private static string TrimEdges(string text)
    {
        var start = 0;
        var end = text.Length;
        while (start < end && !char.IsLetterOrDigit(text[start])) start++;
        while (end > start && !char.IsLetterOrDigit(text[end - 1])) end--;
        return text[start..end];
    }

    /// <summary>
    /// 一个词「应该」读成什么（只留字母数字）：词典给的读音，加上这个词两头夹着的英文、数字（Apple 的罗马音里英文原样照抄，
    /// 而词典只给日文那部分标音）；整个词都是英文就是它自己；纯标点、单独的长音符是空串（不配任何片段）。
    /// </summary>
    private static string Expected(RubyChunk word)
    {
        var text = word.Base.Normalize(NormalizationForm.FormKC);
        var head = text.TakeWhile(c => !RubyBuilder.IsJapanese(c)).Count();
        if (head == text.Length) return Letters(text);

        var tail = text.Length - text.Reverse().TakeWhile(c => !RubyBuilder.IsJapanese(c)).Count();
        return Letters(text[..head]) + Letters(word.Reading) + Letters(text[tail..]);
    }

    /// <summary>NFKD 去掉附加符号、只留字母数字、小写。</summary>
    private static string Letters(string text)
    {
        var decomposed = text.Normalize(NormalizationForm.FormKD);
        var letters = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(c)) letters.Append(char.ToLowerInvariant(c));
        }

        return letters.ToString();
    }

    /// <summary>
    /// 比较用的键：抹平两边写法上的差异 —— 不是读音不同，只是罗马字写法不同：长音（ou / oo / aa / ii / uu / ee / ei 并成一个元音）、
    /// を（wo / o）、づ（dzu / zu）。两边用同一个函数，抹得狠一点也不会制造假的「对得上」。**对整组拼好的字母做**，见类注释。
    /// </summary>
    internal static string Key(string text)
    {
        var s = Letters(text).Replace("dzu", "zu", StringComparison.Ordinal).Replace("wo", "o", StringComparison.Ordinal);
        var folded = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (folded.Length > 0 && IsVowel(c))
            {
                var previous = folded[^1];
                if (previous == c || (previous == 'o' && c == 'u') || (previous == 'e' && c == 'i')) continue;
            }

            folded.Append(c);
        }

        return folded.ToString();
    }

    private static bool IsVowel(char c) => c is 'a' or 'i' or 'u' or 'e' or 'o';

    /// <summary>单调分段对齐：cost[i, j] = 前 i 个词配前 j 段的最小代价。走不到终点（片段太少、一组要的太多）返回 null。</summary>
    private static List<Group>? Segment(IReadOnlyList<RubyChunk> words, List<Piece> pieces)
    {
        var n = words.Count;
        var m = pieces.Count;
        var expected = words.Select(Expected).ToArray();
        var cost = new int[n + 1, m + 1];
        var back = new Group[n + 1, m + 1];
        for (var i = 0; i <= n; i++)
        {
            for (var j = 0; j <= m; j++) cost[i, j] = int.MaxValue;
        }

        cost[0, 0] = 0;
        for (var i = 0; i < n; i++)
        {
            for (var j = 0; j <= m; j++)
            {
                if (cost[i, j] == int.MaxValue) continue;

                var want = new StringBuilder();
                var reading = 0;
                for (var end = i + 1; end <= n; end++)
                {
                    if (Key(expected[end - 1]).Length > 0) reading++;
                    if (reading > MaxWordsPerGroup) break;

                    want.Append(expected[end - 1]);
                    var target = Key(want.ToString());
                    var penalty = MergePenalty * Primary * Math.Max(0, reading - 1);

                    if (target.Length == 0)
                    {
                        // 不标音的词（标点、单独的长音符）：不配片段。
                        Relax(cost, back, end, j, cost[i, j] + penalty, new Group(i, end - i, j, 0, 0, 0));
                        continue;
                    }

                    var raw = Letters(want.ToString());
                    var have = new StringBuilder();
                    for (var b = 1; b <= MaxPiecesPerGroup && j + b <= m; b++)
                    {
                        have.Append(pieces[j + b - 1].Letters);
                        var got = Key(have.ToString());
                        var distance = Levenshtein(target, got);
                        var tieBreak = Levenshtein(raw, have.ToString());
                        Relax(cost, back, end, j + b, cost[i, j] + penalty + (distance * Primary) + tieBreak,
                            new Group(i, end - i, j, b, distance, Math.Max(target.Length, got.Length)));
                    }
                }
            }
        }

        if (cost[n, m] == int.MaxValue) return null;

        var groups = new List<Group>();
        for (int i = n, j = m; i > 0;)
        {
            var group = back[i, j];
            groups.Add(group);
            i = group.Word;
            j = group.Piece;
        }

        groups.Reverse();
        return groups;
    }

    private static void Relax(int[,] cost, Group[,] back, int i, int j, int value, Group group)
    {
        if (value >= cost[i, j]) return;
        cost[i, j] = value;
        back[i, j] = group;
    }

    /// <summary>见类注释「什么时候不信」。</summary>
    private static bool Trust(List<Group> groups, IReadOnlyList<RubyChunk> words, List<Piece> pieces)
    {
        var reading = groups.Where(g => g.Length > 0).ToList();
        if (reading.Count == 0) return false;

        // 整句只有一个要标音的组：所有片段都归它，没有「怎么分」的问题。
        if (reading.Count == 1) return true;

        var distance = reading.Sum(g => g.Distance);
        var length = reading.Sum(g => g.Length);
        if (distance > length * MaxLineDistance) return false;

        var bad = reading.Select(g => g.Distance > g.Length * GoodGroup).ToArray();
        if (bad.Count(b => b) * 2 > bad.Length) return false;
        for (var k = 1; k < bad.Length; k++)
        {
            if (bad[k] && bad[k - 1] && !Anchored(reading[k - 1], reading[k], words, pieces)) return false;
        }

        return true;
    }

    /// <summary>
    /// 两个都对不上的相邻组之间的分界定不定得住：前一组最后一段与词典给它的最后一个词（助词）逐字相同，
    /// 或后一组第一段与词典给它的第一个词相同 —— 而且词典那边那个词是单独分开写的（读音里至少两个词）。
    /// 「剣も｜永久の」词典读 ken mo｜eikyuu no、Apple 是 tsurugi mo｜towa no：mo 两边都认，分界就在它后面。
    /// </summary>
    private static bool Anchored(Group left, Group right, IReadOnlyList<RubyChunk> words, List<Piece> pieces)
    {
        var leftWords = DictionaryWords(left, words);
        if (leftWords.Count >= 2 && Key(leftWords[^1]) == Key(pieces[left.Piece + left.Pieces - 1].Letters)) return true;

        var rightWords = DictionaryWords(right, words);
        return rightWords.Count >= 2 && Key(rightWords[0]) == Key(pieces[right.Piece].Letters);
    }

    private static List<string> DictionaryWords(Group group, IReadOnlyList<RubyChunk> words) =>
        words.Skip(group.Word).Take(group.Words)
            .SelectMany(w => w.Reading.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(w => Letters(w).Length > 0)
            .ToList();

    private static int Levenshtein(string a, string b)
    {
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;

        Span<int> previous = b.Length < 256 ? stackalloc int[b.Length + 1] : new int[b.Length + 1];
        Span<int> current = b.Length < 256 ? stackalloc int[b.Length + 1] : new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) previous[j] = j;

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var substitute = previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1);
                current[j] = Math.Min(substitute, Math.Min(previous[j] + 1, current[j - 1] + 1));
            }

            current.CopyTo(previous);
        }

        return previous[b.Length];
    }
}
