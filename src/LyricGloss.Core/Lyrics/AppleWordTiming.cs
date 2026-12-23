using System.Globalization;

namespace LyricGloss.Core.Lyrics;

/// <summary>
/// 一首歌逐行的逐字时刻：Apple Music 本机歌词缓存里逐词计时（<c>itunes:timing="Word"</c>）的 TTML，
/// 每个 <c>p</c> 下面那串 <c>span</c> 的 begin / end。Apple Music 自己画「唱到哪个字哪个字变深」用的就是这一份。
///
/// <para>
/// 用途只有一个：副歌的霓虹灯管跟着逐字走（Design 画布「歌词条 · 副歌灯管跟着逐字走」，选定的是
/// 「B 先亮一半，唱到全亮」）。
/// 与 <see cref="AppleTtmlDocument.Lines"/>、<see cref="AppleRomaji"/> 同等对待：**只在内存里，不落库、不进日志**。
/// 它不决定显示哪一行、什么时候换行（硬约束 3）：时刻是相对**这一行**的起点算的，起点取歌词条亲眼看到这一行变成当前行的那一刻。
/// </para>
///
/// <para>
/// 实测 2026-12-05（本机 84 份 syllable-lyrics，逐词计时的 12 份、503 行）：每一行都带 span，
/// 2980 个叶子 span 的 begin / end 全落在所在 p 的 [begin, end] 里（是绝对时刻，不是相对 p 的）；
/// 第一个 span 的起点与 p 的起点相同的 497 行、晚 0.1–2.1 秒的 6 行；起点倒序的 18 个（和声那几段）；
/// 每个叶子 span 中位 2 个字、最多 9 个，一个字的占 49%；span 覆盖 p 文本的中位 100%、最少 77%（剩下的是词与词之间的空格）。
/// </para>
/// </summary>
public sealed class AppleWordTiming
{
    private readonly LineWordTiming?[] _lines;

    private AppleWordTiming(LineWordTiming?[] lines)
    {
        _lines = lines;
        Present = lines.Count(l => l is not null);
    }

    /// <summary>行数（= TTML 里 p 的个数，与 <see cref="SongStructure.LineCount"/> 相同）。</summary>
    public int Count => _lines.Length;

    /// <summary>有逐字时刻的行数。只用于日志（只有数字）。</summary>
    public int Present { get; }

    /// <summary>第 <paramref name="line"/> 行的逐字时刻；越界或那一行没有时刻时是 null。</summary>
    public LineWordTiming? this[int line] => (uint)line < (uint)_lines.Length ? _lines[line] : null;

    /// <summary>
    /// 歌词条要显示 <paramref name="text"/> 这一句（第 <paramref name="line"/> 行）时用的逐字时刻。长度对不上就不给：
    /// 整首已经过了「指纹逐字节相等 + 行数相等」那道闸，这一道只是防调用方把行号与文本配错 —— 下标错一位，亮的就是别的字。
    /// </summary>
    public LineWordTiming? ForLine(int line, string text) =>
        this[line] is { } words && words.TextLength == text.Length ? words : null;

    /// <summary>
    /// 第 <paramref name="line"/> 行在 TTML 里的起点（毫秒，整首的时间轴；与这一行逐字时刻的原点是同一个，见 <see cref="LineWordTiming.OriginMs"/>）。
    /// 那一行没有逐字时刻时是 -1。歌词条拿它把各次换句对到同一条时间轴上（<see cref="LineOnsetModel"/>）。
    /// </summary>
    public long LineBeginMs(int line) => this[line]?.OriginMs ?? -1;

    /// <summary>一行都没有时刻就是 null（逐行计时的歌）。</summary>
    public static AppleWordTiming? Create(IReadOnlyList<LineWordTiming?> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        return lines.Any(l => l is not null) ? new AppleWordTiming([.. lines]) : null;
    }
}

/// <summary>
/// 一行里每个字（文本元素：一个汉字、一个字母、一个表情符号连同它的修饰符）从**这一行开始**算起的起止毫秒。
///
/// 一个 span 里有几个字，就把这个 span 的时长平分给它们 —— Apple Music 的逐字填色就是一个字一个字推过去的（画布上照这个画）。
/// 不在任何计时 span 里的字（词与词之间的空格、和声外面那对括号）跟着前一个字走：前一个字唱完它就算唱完；
/// 它前面一个计时的字都没有时跟着后一个字的起点。空格本来就没有墨迹，括号跟着前一个字亮也看不出毛病。
///
/// 值相等（逐个元素比）：它挂在 <see cref="LyricFrame.Words"/> 上，而帧的记录相等就是 <c>BarFrameGate</c> 的判重。
/// </summary>
public sealed class LineWordTiming : IEquatable<LineWordTiming>
{
    /// <summary>相对这一行起点的时刻上限（防一手坏数据：一行通常 2–8 秒）。</summary>
    internal const int MaxOffsetMs = 10 * 60 * 1000;

    private readonly int[] _starts;
    private readonly int[] _lengths;
    private readonly int[] _begins;
    private readonly int[] _ends;
    private readonly int _hash;

    private LineWordTiming(int textLength, long originMs, int[] starts, int[] lengths, int[] begins, int[] ends)
    {
        TextLength = textLength;
        OriginMs = originMs;
        _starts = starts;
        _lengths = lengths;
        _begins = begins;
        _ends = ends;
        EndMs = ends.Length == 0 ? 0 : ends.Max();

        var hash = new HashCode();
        hash.Add(textLength);
        for (var i = 0; i < starts.Length; i++)
        {
            hash.Add(starts[i]);
            hash.Add(begins[i]);
            hash.Add(ends[i]);
        }

        _hash = hash.ToHashCode();
    }

    /// <summary>这一行文本的长度（UTF-16）。与显示的那一句对不上就不能用（见调用方）。</summary>
    public int TextLength { get; }

    /// <summary>
    /// 这一行的原点在整首里的时刻（毫秒）：p 的 begin，认不出时是最早的 span 起点。各个字的起止都相对它。
    /// **不参与相等**：帧的判重只看这一句怎么亮（行号变了帧本来就变了）。
    /// </summary>
    public long OriginMs { get; }

    /// <summary>文本元素个数。</summary>
    public int ElementCount => _starts.Length;

    /// <summary>最后一个字唱完的时刻（相对这一行的起点）。过了这个时刻整句都是满的，不再要帧。</summary>
    public int EndMs { get; }

    /// <summary>第 <paramref name="element"/> 个文本元素在行文本里的起点（UTF-16 下标）。</summary>
    public int ElementStart(int element) => _starts[element];

    /// <summary>第 <paramref name="element"/> 个文本元素的长度（UTF-16）。</summary>
    public int ElementLength(int element) => _lengths[element];

    /// <summary>第 <paramref name="element"/> 个文本元素的起止（毫秒，相对这一行的起点）。测试用。</summary>
    public (int Begin, int End) ElementTime(int element) => (_begins[element], _ends[element]);

    /// <summary>
    /// 这一行开始 <paramref name="elapsedMs"/> 毫秒时，第 <paramref name="element"/> 个字唱到了多少（0 = 还没唱到，1 = 唱完）。
    /// 起止相同的（跟着前一个字走的空格）到点就是 1。
    /// </summary>
    public double Fill(int element, double elapsedMs)
    {
        var begin = _begins[element];
        var end = _ends[element];
        if (!(elapsedMs > begin)) return elapsedMs >= end ? 1 : 0;
        if (elapsedMs >= end) return 1;
        return (elapsedMs - begin) / (end - begin);
    }

    /// <summary>
    /// 从一行的文本与它的 span 建。<paramref name="spans"/> 是计时 span 在 <paramref name="text"/> 里的范围（UTF-16）与绝对时刻（毫秒）；
    /// <paramref name="lineBeginMs"/> 是 p 的 begin（认不出时是 -1，那就按最早的 span 起点算）。
    /// 一个能用的 span 都没有时返回 null（逐行计时的歌就是这样）。
    /// </summary>
    public static LineWordTiming? Build(
        string text, IReadOnlyList<(int Start, int Length, long BeginMs, long EndMs)> spans, long lineBeginMs)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(spans);
        if (text.Length == 0) return null;

        var usable = spans
            .Where(s => s.Length > 0 && s.Start >= 0 && s.Start + s.Length <= text.Length
                        && s.BeginMs >= 0 && s.EndMs >= s.BeginMs)
            .ToList();
        if (usable.Count == 0) return null;

        var origin = lineBeginMs >= 0 ? lineBeginMs : usable.Min(s => s.BeginMs);

        // 文本元素（StringInfo 的划分）：一个代理对、一个带修饰符的表情算一个字。
        var starts = new List<int>();
        var lengths = new List<int>();
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
        {
            starts.Add(enumerator.ElementIndex);
            lengths.Add(enumerator.GetTextElement().Length);
        }

        var count = starts.Count;
        var begins = new int[count];
        var ends = new int[count];
        var timed = new bool[count];

        foreach (var span in usable)
        {
            // 落在这个 span 里的元素（按起点判）。和声那种嵌套的、起点倒序的照样各算各的。
            var first = -1;
            var inside = 0;
            for (var e = 0; e < count; e++)
            {
                if (starts[e] < span.Start || starts[e] >= span.Start + span.Length) continue;
                if (first < 0) first = e;
                inside++;
            }

            if (inside == 0) continue;

            var b = Relative(span.BeginMs, origin);
            var duration = Relative(span.EndMs, origin) - b;
            for (var k = 0; k < inside; k++)
            {
                var e = first + k;
                begins[e] = b + (int)Math.Round((double)duration * k / inside);
                ends[e] = b + (int)Math.Round((double)duration * (k + 1) / inside);
                timed[e] = true;
            }
        }

        if (!timed.Contains(true)) return null;

        // 没计时的字跟着前一个计时的字唱完；前面没有计时的字就跟着后一个的起点。
        var previousEnd = -1;
        for (var e = 0; e < count; e++)
        {
            if (timed[e])
            {
                previousEnd = ends[e];
                continue;
            }

            if (previousEnd >= 0)
            {
                begins[e] = ends[e] = previousEnd;
            }
        }

        var firstTimed = Array.IndexOf(timed, true);
        for (var e = 0; e < firstTimed; e++)
        {
            begins[e] = ends[e] = begins[firstTimed];
        }

        return new LineWordTiming(text.Length, origin, [.. starts], [.. lengths], begins, ends);
    }

    private static int Relative(long ms, long origin) => (int)Math.Clamp(ms - origin, 0, MaxOffsetMs);

    public bool Equals(LineWordTiming? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null || other._hash != _hash || other.TextLength != TextLength) return false;
        return _starts.AsSpan().SequenceEqual(other._starts)
               && _lengths.AsSpan().SequenceEqual(other._lengths)
               && _begins.AsSpan().SequenceEqual(other._begins)
               && _ends.AsSpan().SequenceEqual(other._ends);
    }

    public override bool Equals(object? obj) => Equals(obj as LineWordTiming);

    public override int GetHashCode() => _hash;
}
