namespace LyricGloss.Core.Lyrics;

/// <summary>这张副歌表是依据什么定的。日志里写中文名（<see cref="ChorusResolver.Describe"/>）。</summary>
public enum ChorusBasis
{
    /// <summary>纯文本检测器（<see cref="ChorusDetector"/>）。</summary>
    Text,

    /// <summary>Apple Music 本机缓存里 TTML 的 <c>songPart=Chorus</c>。</summary>
    AppleLabels,

    /// <summary>纯文本检测器的结果，块的起止吸附到 TTML 的段落（div）边界上。</summary>
    TextSnapped,
}

/// <summary>交给补强步骤的东西。只有指纹、原文、当前这张表与结构 —— 补强自己决定要不要看别的（比如音频）。</summary>
/// <param name="Lines">原文。**补强步骤同样不许把它写进任何日志或文件。**</param>
public readonly record struct ChorusAugmentInput(
    string Fingerprint, IReadOnlyList<string> Lines, ChorusMap Current, ChorusBasis Basis, SongStructure? Structure);

/// <summary>
/// 副歌的补强步骤：环回音频的 chroma 那条路（运行时是 <c>AudioChorusAugmenter</c>，**现在是影子模式**：照样跑、记日志，
/// 但 <see cref="Augment"/> 返回 null、<see cref="StampFor"/> 返回 0，见 <see cref="ChorusFusion.ApplyToDisplay"/>）。不接时是 <see cref="NoChorusAugmentation"/>。
///
/// 只在文本那条路上被调用：有 Apple 的 Chorus 标注时标注说了算，不补强 —— 标注覆盖约四分之一的歌，
/// 而补强正是为了剩下那四分之三（尤其是第二遍换了词、文本看不见的副歌）。
/// </summary>
public interface IChorusAugmenter
{
    /// <summary>
    /// 这一份指纹的补强依据「版本号」：依据变了（比如音频又听到了一遍副歌）就返回一个新的数，
    /// 副歌表缓存会按它重算。没有依据时返回 0。会在 UI 线程上每帧调一次，**必须零分配、不阻塞**。
    /// </summary>
    long StampFor(string fingerprint);

    /// <summary>
    /// 返回补强后的逐行标记（长度必须等于行数，否则当作没补强），或 null 表示不改。
    /// 只在副歌表缓存没命中时调一次（每个指纹 + 版本一次），在 UI 线程上 —— 重活要在别处先算好。
    /// </summary>
    bool[]? Augment(in ChorusAugmentInput input);
}

/// <summary>不补强。</summary>
public sealed class NoChorusAugmentation : IChorusAugmenter
{
    public static readonly NoChorusAugmentation Instance = new();

    private NoChorusAugmentation()
    {
    }

    public long StampFor(string fingerprint) => 0;

    public bool[]? Augment(in ChorusAugmentInput input) => null;
}

/// <summary>定下来的副歌表与它的依据。</summary>
public sealed record ChorusResolution(ChorusMap Map, ChorusBasis Basis, bool Augmented);

/// <summary>
/// 一首歌的副歌到底按谁的算：**Apple 的段落标注优先，其次纯文本检测器**（可选吸附到段落边界，再可选补强）。纯函数。
///
/// <list type="number">
///   <item>有结构、行数对得上、而且**至少一段标了 Chorus** → 标记 = 这些段落里的行。
///         PreChorus 不算（它本来就不该亮，文本检测器花了一整套「截前缀」才把它压到 13%）。
///         整首只标 Verse 的（本机 30 份）与完全没标的（38 份）都算「没标注」，走下一条；</item>
///   <item>纯文本检测器。有结构、而 <see cref="SnapUnlabeled"/> 开着时，把块的起止吸附到段落边界；</item>
///   <item>补强（<see cref="IChorusAugmenter"/>），只作用在第 2 条的结果上。</item>
/// </list>
///
/// 结构能不能用由调用方把关（指纹逐字节相等 + 行数相等，与 lrclib 那道闸一样是全有或全无），
/// 这里只再核一遍行数 —— 对不上就当没有结构，宁可退回文本也不亮错行。
/// </summary>
public static class ChorusResolver
{
    /// <summary>
    /// 没有 Chorus 标注、但有段落边界时，要不要把文本检测器的块吸附到边界上。
    ///
    /// **开着：过了评估的闸（A5），但过得很险。** 2026-09-22 在银标准 16 首上量
    /// （<c>UiaProbe --chorus-eval</c>，装作这些歌没有标注、只用 div 边界，严格口径）：
    /// 纯文本 P 84.5% / R 50.8%（TP 191 FP 35 FN 185），两端都对齐的块 15/29；
    /// 吸附（容差 2）P 84.6% / R 54.0%（TP 203 FP 37 FN 173），两端对齐 23/28。
    /// 闸是「精确率不低于纯文本、召回不降、两端对齐的占比升且个数不少」（<see cref="ChorusEvaluation.PassesSnapGate"/>），
    /// 精确率只高了 0.07 个百分点（多标对 12 行、多标错 2 行）；去掉 Outro 计分时精确率反而 89.7% → 89.4%，
    /// 容差 1 时精确率 83.9% 过不了闸。**再调这里之前先重跑那个子命令**，别凭感觉改容差。
    /// 另一个要记住的偏差：评估用的是「有标注的歌装作没标注」，而运行时它只作用在真没标注的歌上 ——
    /// 两类歌的分段习惯未必一样（没标注的 41 首里吸附会改动 13 首、只加不减共 28 行，那批没有参照）。
    /// </summary>
    public const bool SnapUnlabeled = true;

    /// <summary>
    /// 吸附最多挪几行。探查里文本块的起点晚 1–3 行的最多（85 段里 18 段），挪得更远就不是
    /// 「边界没对齐」而是「块本身认错了」，吸附只会把错放大。
    /// </summary>
    public const int SnapTolerance = 2;

    public static string Describe(ChorusBasis basis) => basis switch
    {
        ChorusBasis.AppleLabels => "苹果标注",
        ChorusBasis.TextSnapped => "文本+段落吸附",
        _ => "文本",
    };

    /// <param name="detect">文本检测器。默认 <see cref="ChorusDetector.Detect"/>；测试换成会数次数的。</param>
    /// <param name="snap">默认 <see cref="SnapUnlabeled"/>。评估时显式传。</param>
    public static ChorusResolution Resolve(
        string fingerprint, IReadOnlyList<string> lines, SongStructure? structure,
        Func<IReadOnlyList<string>, ChorusMap>? detect = null, IChorusAugmenter? augmenter = null,
        bool snap = SnapUnlabeled)
    {
        ArgumentNullException.ThrowIfNull(lines);

        if (structure is not null && structure.LineCount != lines.Count) structure = null;

        if (structure is { HasChorusLabels: true })
        {
            return new ChorusResolution(FromAppleLabels(structure, lines), ChorusBasis.AppleLabels, false);
        }

        var map = (detect ?? ChorusDetector.Detect)(lines);
        var basis = ChorusBasis.Text;

        if (snap && structure is not null && map.IsFound)
        {
            map = SnapToSections(map, structure.Sections, SnapTolerance, lines);
            basis = ChorusBasis.TextSnapped;
        }

        var augmented = false;
        if (augmenter is not null && augmenter is not NoChorusAugmentation)
        {
            var flags = augmenter.Augment(new ChorusAugmentInput(fingerprint, lines, map, basis, structure));
            if (flags is not null && flags.Length == lines.Count)
            {
                var marks = (bool[])flags.Clone();
                for (var i = 0; i < marks.Length; i++)
                {
                    if (marks[i] && ChorusDetector.IsBlank(lines[i])) marks[i] = false;
                }

                map = ChorusMap.FromMarks(marks, map.Reason, map.NonBlankLines,
                    map.BlockLength, map.FixedCount, map.Occurrences, map.TrimmedPrefix);
                augmented = true;
            }
        }

        return new ChorusResolution(map, basis, augmented);
    }

    /// <summary>
    /// 标记 = Chorus 段落里的行（空行除外）。诊断里「出现」填 Chorus 段数，块长 / 实行 / 截前缀都是 0。
    /// </summary>
    public static ChorusMap FromAppleLabels(SongStructure structure, IReadOnlyList<string>? lines = null)
    {
        ArgumentNullException.ThrowIfNull(structure);

        var n = structure.LineCount;
        var marks = new bool[n];
        var nonBlank = 0;
        for (var i = 0; i < n; i++)
        {
            var blank = lines is not null && i < lines.Count && ChorusDetector.IsBlank(lines[i]);
            if (!blank) nonBlank++;
            marks[i] = !blank && structure.Parts[i] == SongPart.Chorus;
        }

        return ChorusMap.FromMarks(marks, ChorusReason.NoRepeat, nonBlank, occurrences: structure.ChorusSectionCount);
    }

    /// <summary>
    /// 把每一个连续标记块的起止挪到最近的段落边界上，最多挪 <paramref name="tolerance"/> 行。
    ///
    /// 起点落在一段中间时：离这段开头 ≤ 容差、而且不比离下一段开头远 → 往前补到这段开头（补上被截掉的副歌首句）；
    /// 否则离下一段开头 ≤ 容差、而且块确实延伸到了下一段 → 往后收到下一段开头（去掉从上一段溢出来的尾巴）。
    /// 终点对称。**块只挪边、不消失**：收缩只在块跨段时才做。空行永远不标。
    /// </summary>
    public static ChorusMap SnapToSections(
        ChorusMap text, IReadOnlyList<int> sections, int tolerance = SnapTolerance, IReadOnlyList<string>? lines = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(sections);

        var n = text.LineCount;
        if (n == 0 || sections.Count != n || !text.IsFound || tolerance <= 0) return text;

        var (first, last) = Bounds(sections);
        var source = text.CopyMarks();
        var result = text.CopyMarks();

        var i = 0;
        while (i < n)
        {
            if (!source[i])
            {
                i++;
                continue;
            }

            var a = i;
            var b = i;
            while (b + 1 < n && source[b + 1]) b++;

            var newA = a;
            if (a != first[a])
            {
                var back = a - first[a];
                var forward = last[a] + 1 - a;
                if (back <= tolerance && back <= forward) newA = first[a];
                else if (forward <= tolerance && last[a] + 1 <= b) newA = last[a] + 1;
            }

            var newB = b;
            if (b != last[b])
            {
                var forward = last[b] - b;
                var back = b - first[b] + 1;
                if (forward <= tolerance && forward <= back) newB = last[b];
                else if (back <= tolerance && first[b] - 1 >= newA) newB = first[b] - 1;
            }

            for (var k = a; k < newA; k++) result[k] = false;
            for (var k = newA; k < a; k++) result[k] = true;
            for (var k = newB + 1; k <= b; k++) result[k] = false;
            for (var k = b + 1; k <= newB; k++) result[k] = true;

            i = b + 1;
        }

        ClearBlank(result, lines);
        return ChorusMap.FromMarks(result, text.Reason, text.NonBlankLines,
            text.BlockLength, text.FixedCount, text.Occurrences, text.TrimmedPrefix);
    }

    /// <summary>
    /// 评估用的对照吸附：每一段按多数票整段标或整段不标（标到的行 ≥ 一半就整段标）。
    /// 不上运行时 —— 它会让一个只占某段一两行的块整个消失，也会把半段预副歌整段拉进来。
    /// </summary>
    public static ChorusMap MajorityBySection(ChorusMap text, IReadOnlyList<int> sections, IReadOnlyList<string>? lines = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(sections);

        var n = text.LineCount;
        if (n == 0 || sections.Count != n || !text.IsFound) return text;

        var (_, last) = Bounds(sections);
        var result = new bool[n];
        var i = 0;
        while (i < n)
        {
            var end = last[i];
            var marked = 0;
            for (var k = i; k <= end; k++)
            {
                if (text.IsChorus(k)) marked++;
            }

            var take = marked * 2 >= end - i + 1 && marked > 0;
            for (var k = i; k <= end; k++) result[k] = take;
            i = end + 1;
        }

        ClearBlank(result, lines);
        return ChorusMap.FromMarks(result, text.Reason, text.NonBlankLines,
            text.BlockLength, text.FixedCount, text.Occurrences, text.TrimmedPrefix);
    }

    /// <summary>每一行所在段落的首行与末行下标。</summary>
    private static (int[] First, int[] Last) Bounds(IReadOnlyList<int> sections)
    {
        var n = sections.Count;
        var first = new int[n];
        var last = new int[n];
        for (var i = 0; i < n; i++) first[i] = i > 0 && sections[i] == sections[i - 1] ? first[i - 1] : i;
        for (var i = n - 1; i >= 0; i--) last[i] = i < n - 1 && sections[i] == sections[i + 1] ? last[i + 1] : i;
        return (first, last);
    }

    private static void ClearBlank(bool[] marks, IReadOnlyList<string>? lines)
    {
        if (lines is null) return;
        for (var i = 0; i < marks.Length && i < lines.Count; i++)
        {
            if (marks[i] && ChorusDetector.IsBlank(lines[i])) marks[i] = false;
        }
    }
}
