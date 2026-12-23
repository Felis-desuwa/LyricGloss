namespace LyricGloss.Core.Lyrics;

/// <summary>
/// 一段歌词属于哪个段落。取值来自 Apple Music TTML 的 <c>itunes:songPart</c>。
///
/// **数值会落库（<c>song_structure.parts</c>），只许在末尾加，不许改号。**
/// 改号不报错：库里存着的旧结构会被静默地读成另一种段落，副歌亮到主歌上。
/// </summary>
public enum SongPart : byte
{
    /// <summary>这一段没有标注（属性缺失或为空）。</summary>
    None = 0,
    Verse = 1,
    Chorus = 2,
    PreChorus = 3,
    Bridge = 4,
    Intro = 5,
    Outro = 6,

    /// <summary>
    /// 别的取值（规格里推荐的 Refrain / Instrumental，社区文件里见过的 Hook / Transition，或交付方自造的词）。
    /// **一律不当副歌**：本机 89 份一个都没出现过，没有证据说明它们与 Chorus 同义。
    /// </summary>
    Other = 7,
}

/// <summary>TTML 根上的 <c>itunes:timing</c>。落库时存名字，不存数值。</summary>
public enum TtmlTiming : byte
{
    /// <summary>属性缺失。</summary>
    Unknown = 0,

    /// <summary>不计时：一个时刻都没有（本机 14 份，全都没有 songPart）。</summary>
    None = 1,

    /// <summary>逐行计时：每个 <c>&lt;p&gt;</c> 都有 begin/end（本机 75 份）。</summary>
    Line = 2,

    /// <summary>逐字计时。本机缓存里 0 份（没有任何 <c>&lt;span&gt;</c>），只在公开 issue 的样例里见过。</summary>
    Word = 3,

    /// <summary>别的取值。</summary>
    Other = 4,
}

/// <summary>
/// 一首歌的段落结构：每一行属于第几段、那一段标的是什么、每一行的起止时刻。
///
/// **只有派生数据，没有一个字的歌词。** 按指纹对应到歌词，指纹就是行文本的哈希 ——
/// 所以可以放心落库（<c>song_structure</c> 表），也可以放心留在内存里的索引上。
/// 原文从来不需要跟着它走：它在本机档案里本来就有，而且与 Apple 那份逐字节相同。
///
/// 起点（<see cref="Begins"/>）只有一个用处：歌词条按档案推算时补时间轴的空洞（<see cref="TimelineSynthesis"/>，
/// 设置「用段落标注里的时刻补时间轴」，2026-10-31 起）。TTML 的 begin 是音频时间，与学出来的时间轴差着一个稳定的常量
/// （本机 115 首，学到 − TTML 每首中位数的中位 −1273 ms），所以换算时按本机标定、再往「晚」的一侧多留余量；
/// 它含有「将来」的信息，只当离线推算的锚点、绝不能让显示提前换行（README 硬约束 3）。补出来的值**不落库**。
/// 终点（<see cref="Ends"/>）仍然只存不用。
/// </summary>
public sealed class SongStructure
{
    /// <summary>来源标签：Apple Music 本机歌词缓存里的 TTML。落库的 <c>source</c> 列。</summary>
    public const string AppleTtmlSource = "apple-ttml";

    private readonly SongPart[] _parts;
    private readonly int[] _sections;
    private readonly long[] _begins;
    private readonly long[] _ends;

    /// <exception cref="ArgumentException">四个数组长度不一致。</exception>
    public SongStructure(
        string fingerprint, SongPart[] parts, int[] sections, long[] begins, long[] ends,
        TtmlTiming timing, string source)
    {
        ArgumentNullException.ThrowIfNull(fingerprint);
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentNullException.ThrowIfNull(sections);
        ArgumentNullException.ThrowIfNull(begins);
        ArgumentNullException.ThrowIfNull(ends);

        if (sections.Length != parts.Length || begins.Length != parts.Length || ends.Length != parts.Length)
        {
            throw new ArgumentException("段落、分段、起止时刻的行数必须一致");
        }

        Fingerprint = fingerprint;
        _parts = parts;
        _sections = sections;
        _begins = begins;
        _ends = ends;
        Timing = timing;
        Source = source ?? string.Empty;

        var sectionCount = 0;
        var chorusSections = 0;
        var chorusLines = 0;
        var labeled = false;
        for (var i = 0; i < parts.Length; i++)
        {
            var newSection = i == 0 || sections[i] != sections[i - 1];
            if (newSection) sectionCount++;
            if (parts[i] == SongPart.Chorus)
            {
                chorusLines++;
                if (newSection || parts[i - 1] != SongPart.Chorus) chorusSections++;
            }

            if (parts[i] != SongPart.None) labeled = true;
        }

        SectionCount = sectionCount;
        ChorusSectionCount = chorusSections;
        ChorusLineCount = chorusLines;
        HasAnyPart = labeled;
    }

    /// <summary>对应的歌词指纹（<see cref="LyricSnapshot.ComputeFingerprint(IReadOnlyList{string})"/>）。</summary>
    public string Fingerprint { get; }

    public int LineCount => _parts.Length;

    /// <summary>每一行所在段落的标注。</summary>
    public IReadOnlyList<SongPart> Parts => _parts;

    /// <summary>每一行所在段落（TTML 里第几个 <c>&lt;div&gt;</c>）的下标，从 0 起、不减。</summary>
    public IReadOnlyList<int> Sections => _sections;

    /// <summary>每一行的起点毫秒，-1 表示没有。</summary>
    public IReadOnlyList<long> Begins => _begins;

    /// <summary>每一行的终点毫秒，-1 表示没有。</summary>
    public IReadOnlyList<long> Ends => _ends;

    public TtmlTiming Timing { get; }

    public string Source { get; }

    /// <summary>段落个数（相邻两行分段下标不同就算换了一段）。</summary>
    public int SectionCount { get; }

    /// <summary>标成 Chorus 的段落个数（相邻两个 Chorus 段各算一个）。</summary>
    public int ChorusSectionCount { get; }

    /// <summary>标成 Chorus 的行数。</summary>
    public int ChorusLineCount { get; }

    /// <summary>
    /// 至少有一行标了 Chorus。**只有这种才算「有标注」**：整首都标 Verse 的（本机 30 份）
    /// 与完全没有 songPart 的（38 份）一样，等于没标 —— 副歌交还给文本检测器。
    /// </summary>
    public bool HasChorusLabels => ChorusLineCount > 0;

    /// <summary>至少有一段带了任何 songPart（包括只有 Verse 的）。只用于统计。</summary>
    public bool HasAnyPart { get; }

    /// <summary>逐行计时，而且每一行都有起点。</summary>
    public bool IsLineTimed
    {
        get
        {
            if (Timing != TtmlTiming.Line || _begins.Length == 0) return false;
            foreach (var begin in _begins)
            {
                if (begin < 0) return false;
            }

            return true;
        }
    }
}
