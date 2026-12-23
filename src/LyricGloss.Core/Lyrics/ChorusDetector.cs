using System.Text;
using System.Text.RegularExpressions;
using LyricGloss.Core.Translation;

namespace LyricGloss.Core.Lyrics;

/// <summary>整首判完之后，为什么标了 / 为什么没标。</summary>
public enum ChorusReason
{
    /// <summary>非空行少于 <see cref="ChorusDetector.MinLines"/>，不判。</summary>
    Short,

    /// <summary>没有任何「至少 2 行、至少出现 2 次」的块。</summary>
    NoRepeat,

    /// <summary>标记会超过 <see cref="ChorusDetector.MaxFrac"/>：整首都是重复（退化输入）。</summary>
    Degenerate,

    /// <summary>块只出现在一个地方（背靠背唱两遍、之后再没出现）。</summary>
    OneSection,

    /// <summary>实行太少、段数也太少：证据太弱，基本不是一个段落。</summary>
    Weak,

    /// <summary>标了。</summary>
    Found,
}

/// <summary>选中的块的一次出现是哪一种。见 <see cref="ChorusBlockOccurrence"/>。</summary>
public enum ChorusOccurrenceKind
{
    /// <summary>整块逐字相同（带洞的那一行任何内容都算对上）。</summary>
    Exact,

    /// <summary>整块、但有 1 个内部实行不同（实行 ≥ <see cref="ChorusDetector.TolMinFixed"/> 时才允许）。</summary>
    Tolerant,

    /// <summary>块的一个连续切片（≥ <see cref="ChorusDetector.PartialMin"/> 行）在这里逐字出现。</summary>
    Partial,
}

/// <summary>
/// 选中的块在哪里出现过。**下标是「非空行」的下标**（检测器在压缩掉空行之后的序列上工作），
/// 用 <see cref="ChorusMap.NonBlankIndices"/> 换回原文行号。
///
/// 给音频补认（<see cref="ChorusFusionBridge"/>）当种子用：精确出现是「这几行肯定是同一段音乐」的正例，
/// 部分出现带着它对应块里的第几行（<see cref="OffsetInBlock"/>），补认从它后面接着往下比。
/// </summary>
public readonly record struct ChorusBlockOccurrence(int Start, int Length, ChorusOccurrenceKind Kind, int OffsetInBlock);

/// <summary>
/// 一首歌的副歌标记。**不可变**：同一份行文本永远给出同一个结果，所以可以按指纹缓存。
///
/// 只回答「第几行在不在副歌里」，不回答「现在唱到哪」—— 那是时间的事，这里一概不碰。
/// 诊断字段只有数字，供日志用（<c>Log</c> 从不写歌词）。
/// </summary>
public sealed class ChorusMap
{
    public static readonly ChorusMap Empty = new([], ChorusReason.Short, 0, 0, 0, 0, 0, 0, 0);

    private readonly bool[] _marks;

    internal ChorusMap(
        bool[] marks, ChorusReason reason, int nonBlank,
        int blockLength, int fixedCount, int occurrences, int sections, int markedCount, int trimmedPrefix,
        IReadOnlyList<ChorusBlockOccurrence>? blockOccurrences = null, IReadOnlyList<int>? nonBlankIndices = null)
    {
        _marks = marks;
        BlockOccurrences = blockOccurrences ?? [];
        NonBlankIndices = nonBlankIndices ?? [];
        Reason = reason;
        NonBlankLines = nonBlank;
        BlockLength = blockLength;
        FixedCount = fixedCount;
        Occurrences = occurrences;
        Sections = sections;
        MarkedCount = markedCount;
        TrimmedPrefix = trimmedPrefix;
    }

    /// <summary>
    /// 拿一组现成的标记造一张表：Apple 段落标注、段落吸附、以后的音频补强都走这里（见 <see cref="ChorusResolver"/>）。
    /// 有标记时原因一律是 <see cref="ChorusReason.Found"/>，没有时用 <paramref name="reasonIfEmpty"/>；
    /// <see cref="MarkedCount"/> 与 <see cref="Sections"/> 按标记现算，其余诊断数字照传入的抄（日志里要看得出是从哪张表改来的）。
    /// </summary>
    internal static ChorusMap FromMarks(
        bool[] marks, ChorusReason reasonIfEmpty, int nonBlank,
        int blockLength = 0, int fixedCount = 0, int occurrences = 0, int trimmedPrefix = 0)
    {
        var marked = 0;
        var sections = 0;
        for (var i = 0; i < marks.Length; i++)
        {
            if (!marks[i]) continue;
            marked++;
            if (i == 0 || !marks[i - 1]) sections++;
        }

        return new ChorusMap(
            marks, marked > 0 ? ChorusReason.Found : reasonIfEmpty, nonBlank,
            blockLength, fixedCount, occurrences, sections, marked, trimmedPrefix);
    }

    /// <summary>标记的一份拷贝。吸附与补强要在它上面改，不能动这张表自己的（它是不可变的、被缓存共用的）。</summary>
    internal bool[] CopyMarks() => (bool[])_marks.Clone();

    /// <summary>输入一共多少行（含空行）。</summary>
    public int LineCount => _marks.Length;

    public ChorusReason Reason { get; }

    public bool IsFound => Reason == ChorusReason.Found;

    /// <summary>参与判定的非空行数。</summary>
    public int NonBlankLines { get; }

    /// <summary>选中的块有几行（含通配行）。没选出块时是 0。</summary>
    public int BlockLength { get; }

    /// <summary>块里的实行（非通配）数。</summary>
    public int FixedCount { get; }

    /// <summary>出现次数（精确 + 容错 + 部分出现）。</summary>
    public int Occurrences { get; }

    /// <summary>标记里极大连续段的个数（背靠背的两次出现并成一段）。</summary>
    public int Sections { get; }

    /// <summary>
    /// 这个块会标出多少行。被护栏拒掉时也照实填（日志里要看得出「差在哪」），
    /// 那时 <see cref="IsChorus"/> 一律为 false。
    /// </summary>
    public int MarkedCount { get; }

    /// <summary>截掉了几行前缀（预副歌）。</summary>
    public int TrimmedPrefix { get; }

    /// <summary>
    /// 最终选中的块（截前缀之后）的每一次出现，按起点排好，下标是非空行下标。
    /// 只有 <see cref="ChorusDetector.Detect"/> 直接给出的表才有；Apple 标注、段落吸附造出来的表是空的
    /// （它们改的是标记，不是「块在哪里出现」）。护栏拒掉时照实填，和 <see cref="MarkedCount"/> 一样。
    /// </summary>
    public IReadOnlyList<ChorusBlockOccurrence> BlockOccurrences { get; }

    /// <summary>非空行下标 → 原文行号。与 <see cref="BlockOccurrences"/> 同样只有检测器直接给出的表才有。</summary>
    public IReadOnlyList<int> NonBlankIndices { get; }

    /// <summary>第 <paramref name="index"/> 行在不在副歌里。越界一律 false。</summary>
    public bool IsChorus(int index) => (uint)index < (uint)_marks.Length && _marks[index];

    /// <summary>被标的下标，升序。测试与对拍用，运行时路径不调（会分配）。</summary>
    public int[] MarkedIndices()
    {
        var result = new List<int>();
        for (var i = 0; i < _marks.Length; i++)
        {
            if (_marks[i]) result.Add(i);
        }

        return [.. result];
    }
}

/// <summary>
/// 从一首歌自己的原文里认出副歌：**重复得最多的那一段**。纯函数，只看文本，不看时间。
///
/// 存在的理由：歌词条唱到副歌时给当前这一句亮一圈红光。它只是一个装饰性的标签 ——
/// 不决定显示哪一行、不预测下一句（README 硬约束 3），错了最多是亮错或不亮。
///
/// <para>
/// **判据是规范化之后逐字相同，不做相似度匹配。** 规范化直接复用
/// <see cref="LyricText.Normalize"/>（NFKC、小写、只留字母和数字）。
/// 「差一个字也算」在这里不做，**也不要把这里当成先例**去放宽 lrclib（整份逐行相等）那道闸：
/// 那里出错是整首错位，这里出错只是一圈光。
/// </para>
///
/// <para>
/// 算法与参数全部来自一次离线评估（2026-09-22，本机档案 81 首 + 合成曲式 3000 首，
/// 脚本与报告不在仓库里，结论记在 docs/DEVELOPMENT.md「副歌检测与发光」一节）：
/// 带洞候选段 + 闭包覆盖打分 + 部分出现 / 紧邻扩展 + 截前缀（预副歌）+ 三道护栏。
/// 合成集精确率 / 召回率 93.5 / 77.3（基线「极大重复对 × 出现次数最多」是 88.7 / 60.3）；
/// 真实档案检出 48/81 首，标记占全曲中位 31.5%。
/// 这份实现与评估用的 Python 参考实现逐位对拍：真实档案每一份 + 合成 3000 首，0 差异
/// （<c>ChorusDetectorDifferentialTests</c>，按环境变量开）。**改任何一个平局规则都会让对拍红** ——
/// 平局必须有确定的顺序，否则同一首歌两次启动可能标出不同的块。
/// </para>
///
/// 纯文本方法的天花板：日系歌第二遍副歌常换词，文本上看不见；81 首里 19 首根本没有
/// ≥2 行的连续重复。时间轴能补（同一副歌两次出现的行时长逐行相对误差中位 0.06，
/// 随机窗口 0.48），但没有做。
/// </summary>
public static class ChorusDetector
{
    /// <summary>
    /// 非空行少于这个数不判。完整档案里 0 首受影响（最短 16 行）；挡的是运行时拿到
    /// 文本还没填满的快照 —— 库里有 3 份残份只有 2/3/4 行有字。
    /// </summary>
    public const int MinLines = 8;

    /// <summary>候选块至少 2 个实行（非通配）。</summary>
    public const int MinFixed = 2;

    /// <summary>
    /// 带洞合并时洞两边的精确段各至少 2 行（洞恰好 1 行）。
    /// 带洞候选让「中间换了一行」的两次出现仍然并成一块：合成集召回 +3.4，
    /// 改一行的扰动稳定性 0.916 → 0.941，是所有单项里最大的。
    /// 放宽到「一边 1 行也行」时被标的全曲唯一行 13 → 32，没采用。
    /// </summary>
    public const int MinSide = 2;

    /// <summary>
    /// 实行 ≥ 5 的块，一次出现允许 1 个内部实行不同（不许是首行或末行）。
    /// 有了带洞候选之后几乎被覆盖，保留是因为便宜（合成集召回 +0.8）。
    /// </summary>
    public const int TolMinFixed = 5;

    /// <summary>
    /// 部分出现：块的连续切片至少 2 行在别处精确出现也标（允许中间跳 1 行再接 ≥2 行）。
    /// 最大的一项：合成集召回 +11.2，真实档案漏标的块内同文行 80 → 49 行。
    /// 典型是开头的半段副歌、最后一遍只唱后半段。
    /// </summary>
    public const int PartialMin = 2;

    /// <summary>截前缀后剩余至少 3 个实行，且长度不短于原块一半。</summary>
    public const int TrimMinFixed = 3;

    /// <summary>
    /// 判「后缀独立出现」时往前看几行非语气词行：那几行都不能被整块（含切片）标到。
    /// 早期判据（「后缀的段数多于整块」）在合成集上丢的副歌行（1394）比去掉的预副歌行（964）还多。
    /// 现在的判据让预副歌被标 25.0% → 13.1%，召回不掉（78.3 → 78.4）。
    /// </summary>
    public const int TrimLookback = 2;

    /// <summary>
    /// 实行 &lt; 3 且段数 &lt; 3 → 拒判。证据来自时间轴：「2 行 × 2 次」的块开头落在
    /// 停顿处的只有 1/14（7%），比全体行的基线 19% 还低 —— 基本不是一个段落。
    /// 「2 行 × ≥3 段」的钩子放过。
    /// </summary>
    public const int WeakFixed = 3;

    /// <inheritdoc cref="WeakFixed"/>
    public const int WeakSections = 3;

    /// <summary>
    /// 段数 &lt; 2 → 拒判（块只在一个地方出现，背靠背唱两遍之后再不出现）。
    /// 真实档案拦下 3 首，合成集召回 −0.8。
    /// </summary>
    public const int MinSections = 2;

    /// <summary>
    /// 标记占比 &gt; 0.85 → 拒判。只挡退化输入（「150 行同一句」「AB 交替」会标 100%）：
    /// 真实档案最高 0.72，0 首受影响。**不能压到 0.5 / 0.6** —— 被拒的恰好是
    /// 副歌带题名的那些歌（题名召回 52.6% → 30.8%）。
    /// </summary>
    public const double MaxFrac = 0.85;

    /// <summary>通配（带洞的那一行）。不等于任何行号 id，也不等于语气词的 -1。</summary>
    private const int Wild = -2;

    /// <summary>语气词 / 太短：永远不与任何行相等，包括另一个语气词。</summary>
    private const int Filler = -1;

    /// <summary>
    /// 拉丁语气词。整串由这些音节构成的行不参与比较 ——「oh oh oh」连唱十遍不是副歌。
    /// 3799 个非空行里命中 1 行；CJK 感知的规则（加假名语气词）试过，指标几乎不变，没换。
    /// </summary>
    private static readonly Regex FillerPattern = new(
        @"\A(?:oh|ah|la|na|yeah|woo|hey|ooh|uh|mm|ha)+\z",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>规范化后少于这么多个字（按 Unicode 标量数）当语气词。1–2 个字的行不够当证据。</summary>
    private const int MinKeyRunes = 3;

    /// <summary>
    /// 判一整首。<paramref name="lines"/> 是 Apple Music 给的原文行，可含空行；
    /// 返回值的下标与它一一对应，空行永远不标。
    /// </summary>
    public static ChorusMap Detect(IReadOnlyList<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);

        // 0. 压缩掉空行：后面全部在压缩后的下标上做，最后映射回去。
        var idx = new List<int>(lines.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            if (!IsBlank(lines[i])) idx.Add(i);
        }

        var n = idx.Count;
        var marksOut = new bool[lines.Count];
        if (n < MinLines) return new ChorusMap(marksOut, ChorusReason.Short, n, 0, 0, 0, 0, 0, 0);

        // 1. 键 → 整数 id。相等判断从字符串比较变成整数比较；语气词一律 Filler。
        var keys = new int[n];
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var c = 0; c < n; c++)
        {
            var key = LineKey(lines[idx[c]]);
            if (key.Length == 0)
            {
                keys[c] = Filler;
                continue;
            }

            if (!ids.TryGetValue(key, out var id))
            {
                id = ids.Count;
                ids[key] = id;
            }

            keys[c] = id;
        }

        // 5. 选块：按闭包覆盖打分，字典序取最大，完全相同取先生成的。
        int[]? best = null;
        List<Occurrence>? bestOcc = null;
        Score bestScore = default;

        foreach (var pattern in Candidates(keys))
        {
            var occ = Occurrences(keys, pattern);
            if (occ.Count < 2) continue;

            var closure = Closure(keys, pattern, occ);
            var exactCoverage = 0;
            foreach (var o in occ)
            {
                if (o.Kind == OccurrenceKind.Exact) exactCoverage += o.End - o.Start;
            }

            var score = new Score(Count(closure), exactCoverage, -Holes(pattern), pattern.Length, -occ[0].Start);
            if (best is null || score.CompareTo(bestScore) > 0)
            {
                best = pattern;
                bestOcc = occ;
                bestScore = score;
            }
        }

        if (best is null || bestOcc is null)
        {
            return new ChorusMap(marksOut, ChorusReason.NoRepeat, n, 0, 0, 0, 0, 0, 0);
        }

        var pat = best;
        var occurrences = bestOcc;

        // 6. 截前缀（预副歌）：块的某个后缀在别处**独立**出现过，就只要那个后缀。
        var full = Mark(n, occurrences);
        var closure0 = Mark(n, WithPartials(keys, pat, occurrences));
        var length = pat.Length;
        var trimmed = 0;

        for (var s = 1; s < length; s++)
        {
            if (pat[s] == Wild) continue;

            var subLength = length - s;
            var subFixed = 0;
            for (var t = s; t < length; t++)
            {
                if (pat[t] != Wild) subFixed++;
            }

            if (subFixed < TrimMinFixed || 2 * subLength < length) break;

            var sub = pat[s..];
            var o2 = Occurrences(keys, sub);
            var independent = false;
            foreach (var o in o2)
            {
                if (IsIndependent(keys, full, closure0, pat[s - 1], o.Start, o.End))
                {
                    independent = true;
                    break;
                }
            }

            if (independent)
            {
                pat = sub;
                occurrences = o2;
                trimmed = s;
                break;
            }
        }

        // 7. 最终标记。
        occurrences = WithPartials(keys, pat, occurrences);
        var marked = Extend(keys, pat, Mark(n, occurrences));
        var sections = Sections(marked);
        var markedCount = Count(marked);
        var frac = markedCount / (double)n;
        var fixedCount = pat.Length - Holes(pat);

        // 8. 护栏，原因码按这个顺序取第一个。
        var reason = frac > MaxFrac ? ChorusReason.Degenerate
            : sections < MinSections ? ChorusReason.OneSection
            : fixedCount < WeakFixed && sections < WeakSections ? ChorusReason.Weak
            : ChorusReason.Found;

        if (reason == ChorusReason.Found)
        {
            for (var c = 0; c < n; c++) marksOut[idx[c]] = marked[c];
        }

        // 块的出现只是把已经算好的东西交出去（给音频补认当种子），不参与上面任何一步判定。
        var block = new ChorusBlockOccurrence[occurrences.Count];
        for (var k = 0; k < block.Length; k++)
        {
            var o = occurrences[k];
            var kind = o.Kind switch
            {
                OccurrenceKind.Exact => ChorusOccurrenceKind.Exact,
                OccurrenceKind.Tolerant => ChorusOccurrenceKind.Tolerant,
                _ => ChorusOccurrenceKind.Partial,
            };
            block[k] = new ChorusBlockOccurrence(o.Start, o.End - o.Start, kind, o.Offset);
        }

        return new ChorusMap(
            marksOut, reason, n, pat.Length, fixedCount, occurrences.Count, sections, markedCount, trimmed,
            block, idx.ToArray());
    }

    /// <summary>
    /// 行的比较键。空串 = 语气词 / 太短，永远不与任何行相等。
    ///
    /// 规范化是 <see cref="LyricText.Normalize"/> 原样复用。它用 <c>ToLowerInvariant</c>、评估脚本用 Python 的 <c>casefold</c>，
    /// 只在 ß 这类字符上有差别，本机档案里对拍 0 差异。
    /// </summary>
    internal static string LineKey(string line)
    {
        var key = LyricText.Normalize(line);
        if (RuneCount(key) < MinKeyRunes || FillerPattern.IsMatch(key)) return string.Empty;
        return key;
    }

    /// <summary>
    /// 空行。与参考实现的 Python <c>str.strip()</c> 同一个判据：.NET 的空白字符集
    /// 少了 U+001C–U+001F（Python 把它们算作空白），补上，免得对拍在这种行上分叉。
    /// </summary>
    internal static bool IsBlank(string? line)
    {
        if (string.IsNullOrEmpty(line)) return true;
        foreach (var ch in line)
        {
            if (!char.IsWhiteSpace(ch) && ch is not (>= '' and <= '')) return false;
        }

        return true;
    }

    private static int RuneCount(string text)
    {
        var count = 0;
        foreach (var _ in text.EnumerateRunes()) count++;
        return count;
    }

    // ==================== 2. 候选块 ====================

    /// <summary>
    /// 按对角线（第 i 行与第 i+d 行）找极大精确段；每段 ≥ <see cref="MinFixed"/> 行就是一个候选，
    /// 隔 1 行的两段（各 ≥ <see cref="MinSide"/> 行）再串成一个带通配的候选。
    ///
    /// 生成顺序就是平局时的先后：d 升序，同一个 d 内先精确段（按起点）后带洞链（按起点）。
    /// 相同的模式只留第一次生成的那个。O(n²) 时间，不建 n×n 矩阵。
    /// </summary>
    private static List<int[]> Candidates(int[] keys)
    {
        var n = keys.Length;
        var seen = new HashSet<int[]>(PatternComparer.Instance);
        var output = new List<int[]>();
        var runs = new List<(int Start, int Length)>();

        void Add(int start, int span, List<int>? holes)
        {
            var pattern = new int[span];
            for (var t = 0; t < span; t++)
            {
                pattern[t] = holes is not null && holes.Contains(t) ? Wild : keys[start + t];
            }

            if (seen.Add(pattern)) output.Add(pattern);
        }

        for (var d = 1; d < n; d++)
        {
            runs.Clear();
            var i = 0;
            while (i + d < n)
            {
                if (keys[i] >= 0 && keys[i] == keys[i + d])
                {
                    var s = i;
                    while (i + d < n && keys[i] >= 0 && keys[i] == keys[i + d]) i++;
                    runs.Add((s, i - s));
                }
                else
                {
                    i++;
                }
            }

            foreach (var (s, length) in runs)
            {
                if (length >= MinFixed) Add(s, length, null);
            }

            var k = 0;
            while (k < runs.Count)
            {
                var (s0, l0) = runs[k];
                if (l0 < MinSide)
                {
                    k++;
                    continue;
                }

                var end = s0 + l0;
                var holes = new List<int>();
                var m = k + 1;
                while (m < runs.Count && runs[m].Start - end == 1 && runs[m].Length >= MinSide)
                {
                    holes.Add(end - s0);
                    end = runs[m].Start + runs[m].Length;
                    m++;
                }

                if (m > k + 1)
                {
                    // 只在第一份于第二份开始之前结束时收：否则两份重叠，洞会落进对方身上。
                    if (end - s0 <= d) Add(s0, end - s0, holes);
                    k = m;
                }
                else
                {
                    k++;
                }
            }
        }

        return output;
    }

    // ==================== 3. 出现 ====================

    private enum OccurrenceKind
    {
        Exact,
        Partial,
        Tolerant,
    }

    /// <param name="Offset">部分出现对应块里的第几行（切片起点）；整块出现是 0。只往外交，不参与判定。</param>
    private readonly record struct Occurrence(int Start, int End, OccurrenceKind Kind, int Offset = 0);

    /// <summary>
    /// 贪心、从左到右、不重叠。通配位置任何行都算对上（包括语气词行）；
    /// 首末两个实行必须精确，实行 ≥ <see cref="TolMinFixed"/> 时内部允许 1 行不同。
    /// </summary>
    private static List<Occurrence> Occurrences(int[] keys, int[] pattern)
    {
        var n = keys.Length;
        var length = pattern.Length;
        var fixedCount = length - Holes(pattern);
        var allow = fixedCount >= TolMinFixed ? 1 : 0;
        var result = new List<Occurrence>();

        var p = 0;
        while (p + length <= n)
        {
            var mismatches = 0;
            var ok = true;
            for (var t = 0; t < length; t++)
            {
                if (pattern[t] == Wild) continue;
                if (keys[p + t] == pattern[t]) continue;

                if (t == 0 || t == length - 1)
                {
                    ok = false;
                    break;
                }

                mismatches++;
                if (mismatches > allow)
                {
                    ok = false;
                    break;
                }
            }

            if (ok)
            {
                result.Add(new Occurrence(p, p + length, mismatches == 0 ? OccurrenceKind.Exact : OccurrenceKind.Tolerant));
                p += length;
            }
            else
            {
                p++;
            }
        }

        return result;
    }

    // ==================== 4. 闭包 ====================

    private static bool[] Mark(int n, List<Occurrence> occurrences)
    {
        var marks = new bool[n];
        foreach (var o in occurrences)
        {
            for (var k = o.Start; k < o.End; k++) marks[k] = true;
        }

        return marks;
    }

    /// <summary>
    /// 加上部分出现：块的某个连续切片（≥ <see cref="PartialMin"/> 行）在还没标的地方精确出现，
    /// 允许中间跳 1 行再接一段 ≥ <see cref="PartialMin"/> 行的。结果按起点排好。
    /// </summary>
    private static List<Occurrence> WithPartials(int[] keys, int[] pattern, List<Occurrence> occurrences)
    {
        var n = keys.Length;
        var length = pattern.Length;
        var taken = Mark(n, occurrences);
        var result = new List<Occurrence>(occurrences);

        int RunAt(int p, int s)
        {
            var m = 0;
            while (s + m < length && p + m < n && !taken[p + m]
                   && pattern[s + m] != Wild && keys[p + m] == pattern[s + m])
            {
                m++;
            }

            return m;
        }

        var p = 0;
        while (p < n)
        {
            if (taken[p] || keys[p] < 0)
            {
                p++;
                continue;
            }

            var best = 0;
            var bestOffset = 0;
            for (var s = 0; s < length; s++)
            {
                if (pattern[s] != keys[p]) continue;

                var m = RunAt(p, s);
                if (m < PartialMin) continue;

                var total = m;
                if (s + m + 1 < length && p + m + 1 < n && !taken[p + m])
                {
                    var m2 = RunAt(p + m + 1, s + m + 1);
                    if (m2 >= PartialMin) total = m + 1 + m2;
                }

                // 与原来的 best = Max(best, total) 取值完全相同；多记一个「是哪个切片起点」——
                // 同样长时留第一个，和 Max 的结果对得上。
                if (total > best)
                {
                    best = total;
                    bestOffset = s;
                }
            }

            if (best >= PartialMin)
            {
                result.Add(new Occurrence(p, p + best, OccurrenceKind.Partial, bestOffset));
                for (var k = p; k < p + best; k++) taken[k] = true;
                p += best;
            }
            else
            {
                p++;
            }
        }

        // 各段互不重叠，按起点排就是参考实现里按元组排的顺序。
        result.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        return result;
    }

    /// <summary>
    /// 紧邻扩展：反复把「没标、内容是块里某个实行、左右紧挨着已标行」的行标上，直到不再变。
    /// 典型是最后一句在末尾多唱一遍。
    /// </summary>
    private static bool[] Extend(int[] keys, int[] pattern, bool[] marked)
    {
        var block = new HashSet<int>();
        foreach (var k in pattern)
        {
            if (k >= 0) block.Add(k);
        }

        var n = keys.Length;
        var changed = true;
        while (changed)
        {
            changed = false;
            for (var i = 0; i < n; i++)
            {
                if (!marked[i] && keys[i] >= 0 && block.Contains(keys[i])
                    && ((i > 0 && marked[i - 1]) || (i + 1 < n && marked[i + 1])))
                {
                    marked[i] = true;
                    changed = true;
                }
            }
        }

        return marked;
    }

    private static bool[] Closure(int[] keys, int[] pattern, List<Occurrence> occurrences) =>
        Extend(keys, pattern, Mark(keys.Length, WithPartials(keys, pattern, occurrences)));

    /// <summary>
    /// 后缀的这一次出现是不是「独立」的：不落在整块的出现里，而且往前
    /// <see cref="TrimLookback"/> 个非语气词行都没被整块（含切片）标到，
    /// 紧挨着的那一行也不是块里被截掉的最后一行。
    /// </summary>
    private static bool IsIndependent(int[] keys, bool[] full, bool[] closure0, int cutKey, int start, int end)
    {
        for (var k = start; k < end; k++)
        {
            if (full[k]) return false;
        }

        var j = start - 1;
        var seen = 0;
        while (j >= 0 && seen < TrimLookback)
        {
            if (keys[j] >= 0)
            {
                if (closure0[j] || (seen == 0 && keys[j] == cutKey)) return false;
                seen++;
            }

            j--;
        }

        return true;
    }

    private static int Sections(bool[] marked)
    {
        var sections = 0;
        for (var i = 0; i < marked.Length; i++)
        {
            if (marked[i] && (i == 0 || !marked[i - 1])) sections++;
        }

        return sections;
    }

    private static int Count(bool[] marks)
    {
        var count = 0;
        foreach (var m in marks)
        {
            if (m) count++;
        }

        return count;
    }

    private static int Holes(int[] pattern)
    {
        var holes = 0;
        foreach (var k in pattern)
        {
            if (k == Wild) holes++;
        }

        return holes;
    }

    /// <summary>
    /// 打分元组：(闭包会标多少行, 精确出现覆盖行数, −通配数, 块长, −第一次出现的起点)，字典序比较。
    ///
    /// 用闭包覆盖而不是精确覆盖：后者会选「中间换了一行的 5 行块 × 3」而放弃
    /// 「7 行块 × 2 + 那一次的两段切片」（真实档案里就有这样一首），合成集召回 75.4 → 78.3。
    /// </summary>
    private readonly record struct Score(int Closure, int Exact, int NegHoles, int Length, int NegFirst)
        : IComparable<Score>
    {
        public int CompareTo(Score other)
        {
            var c = Closure.CompareTo(other.Closure);
            if (c != 0) return c;
            c = Exact.CompareTo(other.Exact);
            if (c != 0) return c;
            c = NegHoles.CompareTo(other.NegHoles);
            if (c != 0) return c;
            c = Length.CompareTo(other.Length);
            if (c != 0) return c;
            return NegFirst.CompareTo(other.NegFirst);
        }
    }

    private sealed class PatternComparer : IEqualityComparer<int[]>
    {
        public static readonly PatternComparer Instance = new();

        public bool Equals(int[]? x, int[]? y) =>
            ReferenceEquals(x, y) || (x is not null && y is not null && x.AsSpan().SequenceEqual(y));

        public int GetHashCode(int[] obj)
        {
            var hash = new HashCode();
            foreach (var k in obj) hash.Add(k);
            return hash.ToHashCode();
        }
    }
}
