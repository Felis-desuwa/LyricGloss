using LyricGloss.Core.Audio;

namespace LyricGloss.Core.Lyrics;

/// <summary>一行被标成副歌的依据。</summary>
public enum ChorusLineSource : byte
{
    None,

    /// <summary>文本检测标的（规范化后逐字相同）。融合一行都不动它。</summary>
    Text,

    /// <summary>音频补的：和声与节奏都对得上种子块，文本却不同（第二遍副歌换了词）。</summary>
    Audio,
}

/// <summary>
/// 融合停在哪一步。每一种的含义与解法都不同，诊断日志要写准是哪一个 ——
/// 「证据不够」要多听几遍，「分不开」是这首歌的和声本身不够区分，「护栏」是补得太多被拦下。
/// </summary>
public enum ChorusFusionReason
{
    /// <summary>补上了至少一行。</summary>
    Augmented,

    /// <summary>标定通过，但没有哪个行窗 / 延伸同时过了三道闸。</summary>
    NothingToAdd,

    /// <summary>有候选过了三道闸，但全被护栏拦下（补得比文本还多、总占比超 85%、补出的连续段不到 3 行）。</summary>
    BlockedByGuards,

    /// <summary>输入自相矛盾（数组长度不一致、出现越界、块长不一）。</summary>
    InvalidInput,

    /// <summary>文本没检出种子块（没有精确出现）。</summary>
    NoSeed,

    /// <summary>没有特征（没听过、或者特征是空的）。</summary>
    NoFeatures,

    /// <summary>没有哪一次精确出现的行起点齐全、每一行的行段都可用。</summary>
    SeedNotTimed,

    /// <summary>有行段齐全的出现，但特征没覆盖到它（那几十秒没听到）。</summary>
    SeedNotCovered,

    /// <summary>正例（文本同文的行对）不到 3 个 —— 本曲没法标定"副歌对副歌"有多像。</summary>
    TooFewPositives,

    /// <summary>负例（由可当负例的行连成的行窗）不到 5 个。</summary>
    TooFewNegatives,

    /// <summary>
    /// 按歌标定出的门限高于正例的中位数：这首歌里"副歌对副歌"并不比"主歌对副歌"明显更像，
    /// 典型是整首一套和弦进行。这种歌补什么都是猜。
    /// </summary>
    NotSeparable,
}

/// <summary>一次精确出现：从第 <paramref name="Start"/> 行起连续 <paramref name="Length"/> 行。</summary>
public readonly record struct ChorusOccurrence(int Start, int Length);

/// <summary>
/// 一次部分出现：从第 <paramref name="Start"/> 行起连续 <paramref name="Length"/> 行，
/// 与种子块第 <paramref name="OffsetInBlock"/> 行起的那一段逐字相同（典型是只保留了开头两行、其余换了词）。
/// </summary>
public readonly record struct ChorusPartialOccurrence(int Start, int Length, int OffsetInBlock);

/// <summary>
/// 融合的输入。刻意不依赖文本检测器的类型：文本那边只要交出"哪几行标了、种子块在哪几处精确 / 部分出现"。
/// </summary>
public sealed class ChorusFusionInput
{
    public required int LineCount { get; init; }

    /// <summary>文本检测的逐行结论，长度 = <see cref="LineCount"/>。</summary>
    public required IReadOnlyList<bool> TextMarked { get; init; }

    /// <summary>种子块的精确出现，块长必须一致。</summary>
    public required IReadOnlyList<ChorusOccurrence> ExactOccurrences { get; init; }

    public IReadOnlyList<ChorusPartialOccurrence> PartialOccurrences { get; init; } = [];

    /// <summary>每行起点（曲目位置，毫秒），-1 = 不知道。来自缓存里的偏移表，不是学习器的活状态。</summary>
    public required IReadOnlyList<long> LineStartMs { get; init; }

    /// <summary>曲目时长（毫秒），给最后一行当"下一行起点"；0 = 不知道。</summary>
    public long DurationMs { get; init; }

    public required ChromaFeatures? Features { get; init; }

    /// <summary>
    /// 可选：哪些行可以当负例（应当是"文本全曲唯一"的行）。为 null 时用全部没被文本标的行 ——
    /// 那里面可能混着换了词的副歌，会把负例的 P95 抬高一点，门限因此偏严，错在安全的一侧。
    /// 负例是由这些行连成的 L 行窗；连续的可用行不到 L + 4 行时凑不够 5 个窗，结论是「负例不够」。
    /// </summary>
    public IReadOnlyList<bool>? NegativeLines { get; init; }
}

/// <summary>
/// 融合的参数。门限、节奏门、带宽、正负例个数、护栏来自 loopback-hybrid 调研报告 §6.3；
/// SeedMinCoverage / InteriorExceptionMinLength / MaxSegmentFactor / SmoothFrames 是实现时补的，各自注释里写了理由。
/// 全部是推断值或合成数据上的值，改之前先在 G1（真实歌曲 + 人工标注）上量。
/// </summary>
public sealed record ChorusFusionOptions
{
    public static readonly ChorusFusionOptions Default = new();

    /// <summary>
    /// 节奏门：两段行窗的行时长逐行相对误差的中位数不超过它。
    /// 本机实测：同一副歌两次出现中位 0.06，随机窗 0.48；门槛 0.12 时副歌对过 61%、随机窗过 7%（24 首、33 对 / 198 窗）。
    /// </summary>
    public double RhythmGate { get; init; } = 0.12;

    /// <summary>
    /// 行段两端各裁掉多少毫秒。时间轴是看像素学出来的，系统性偏晚、最多一个采集周期（常规 200 ms）；
    /// 裁掉两端让行段落在这一行确实在唱的地方，而不是跨进上一行的尾巴。
    /// </summary>
    public int TrimMs { get; init; } = 100;

    /// <summary>DTW 带宽（占长段帧数的比例）。</summary>
    public double DtwBand { get; init; } = ChromaSimilarity.DefaultBand;

    /// <summary>门限的正例一侧：<c>P10(正例) × 这个系数</c>。</summary>
    public double PositiveFactor { get; init; } = 0.9;

    /// <summary>门限的负例一侧：<c>P95(负例窗分) + 这个余量</c>。</summary>
    public double NegativeMargin { get; init; } = 0.02;

    public int MinPositives { get; init; } = 3;

    /// <summary>负例窗至少几个。</summary>
    public int MinNegatives { get; init; } = 5;

    /// <summary>一个行窗里允许几行没过音频门（只许是内部行，首末行不许）。</summary>
    public int InteriorExceptions { get; init; } = 1;

    /// <summary>
    /// 块长至少这么多才允许内部例外。与文本检测「实行 ≥ 5 的块允许 1 个内部实行不同」同一口径 ——
    /// 3 行的块放过中间一行等于三分之一没验证。
    /// </summary>
    public int InteriorExceptionMinLength { get; init; } = 5;

    /// <summary>补出的连续段至少几行。</summary>
    public int MinAugmentedRun { get; init; } = 3;

    /// <summary>补完之后总标记占比上限，与文本检测的 MaxFrac 同值。</summary>
    public double MaxMarkedFraction { get; init; } = 0.85;

    /// <summary>行距超过中位行距这么多倍 → 这一行后面是间奏或空档，行段不可用。</summary>
    public double MaxGapFactor { get; init; } = 3.0;

    /// <summary>
    /// 行段最长取到中位行距的这么多倍（从行起点算）。调研伪代码的行段是 [T(i), T(i+1))，
    /// 但时间轴上只有行起点、没有行尾：一段副歌的最后一行后面常接间奏，它的 [T(i), T(i+1)) 把间奏也包了进去，
    /// 而几遍副歌后面接的间奏各不相同（一遍接主歌、一遍接桥段、最后一遍接尾奏）——
    /// 最后一行因此对不上，而首末行不许例外，整块补不上。
    ///
    /// 取 1.0：合成测试里（段后接 3 s、各段不同的间奏）试过 1.5，最后一行的行段有三分之一是间奏，
    /// 该补的整块被音频门拦下。截到中位行距之后，比长行时两边都被截在同一处，
    /// 比的仍是对齐的内容（节奏门已经保证两行长短相近，剩下的差额在 DTW 的 ±10% 带宽里）。
    /// 节奏门仍用完整行距（中位数本身容得下一两行的离群）。这是推断值，要在 G1 上量。
    /// </summary>
    public double MaxSegmentFactor { get; init; } = 1.0;

    /// <summary>位置门：行窗起点前的行距至少是中位行距的这么多倍（段落边界），或紧跟在文本已标行之后。</summary>
    public double BoundaryGapFactor { get; init; } = 1.6;

    /// <summary>行段至少几帧（裁完之后）。</summary>
    public int MinSegmentFrames { get; init; } = 5;

    /// <summary>
    /// 种子那次出现的时间范围里被覆盖的帧至少占多少。调研伪代码写的是「全覆盖」，这里放到 95%：
    /// 帧是按 SMTC 外推的位置落到曲目帧号上的，四舍五入偶尔会让某一帧号拿到两次、隔壁一次没拿到，
    /// 留下一两个单帧的洞 —— 为此整首放弃不值得。每一行自己的比对仍要求 ≥ 90% 覆盖。
    /// </summary>
    public double SeedMinCoverage { get; init; } = 0.95;

    /// <summary>比对前的时间平滑窗（帧），见 <see cref="ChromaSequence.From"/>。</summary>
    public int SmoothFrames { get; init; } = 3;
}

/// <summary>补上的一段。</summary>
/// <param name="Extension">true = 把一次部分出现往后补全；false = 整块（换了词的一整遍副歌）。</param>
/// <param name="Shift">这一段相对种子的移调（半音，升高）。</param>
/// <param name="MeanSimilarity">段内各行在该移调下相似度的均值。</param>
public readonly record struct ChorusAugmentedSegment(int Start, int Length, int Shift, double MeanSimilarity, bool Extension);

/// <summary>
/// 诊断数字。日志只写这些，不写任何歌词。
/// </summary>
public sealed record ChorusFusionDiagnostics
{
    public ChorusFusionReason Reason { get; init; }

    /// <summary>按歌标定出的音频门限 τa；没走到标定那一步时是 NaN。</summary>
    public double Threshold { get; init; } = double.NaN;

    /// <summary>最可信的那一段补标的移调；一段都没补时是 -1。</summary>
    public int Shift { get; init; } = -1;

    /// <summary>正例个数：文本同文的行对（精确出现两两之间、部分出现对精确出现），按整块移调取值。</summary>
    public int Positives { get; init; }

    /// <summary>负例个数：可当负例的 L 行窗的窗分。</summary>
    public int Negatives { get; init; }

    public double PositiveP10 { get; init; } = double.NaN;

    public double PositiveP50 { get; init; } = double.NaN;

    /// <summary>负例窗分的 P95。</summary>
    public double NegativeP95 { get; init; } = double.NaN;

    public int AugmentedLines { get; init; }

    public int AugmentedSegments { get; init; }

    /// <summary>整首被覆盖的比例（按时长或特征帧数）。</summary>
    public double Coverage { get; init; }

    /// <summary>当作种子的那次精确出现的起始行；没选出来时 -1。</summary>
    public int SeedStart { get; init; } = -1;

    public double SeedCoverage { get; init; }

    /// <summary>全部没被文本标、行段都可用、拿去过闸的行窗数。</summary>
    public int WindowsTried { get; init; }

    public int RhythmRejected { get; init; }

    public int PositionRejected { get; init; }

    public int AudioRejected { get; init; }

    public int GuardRejected { get; init; }

    public IReadOnlyList<ChorusAugmentedSegment> Segments { get; init; } = [];
}

public sealed class ChorusFusionResult
{
    public ChorusFusionResult(IReadOnlyList<ChorusLineSource> lines, ChorusFusionDiagnostics diagnostics)
    {
        Lines = lines;
        Diagnostics = diagnostics;
    }

    /// <summary>逐行结论，长度 = 输入的行数（输入非法时按文本标记原样返回）。</summary>
    public IReadOnlyList<ChorusLineSource> Lines { get; }

    public ChorusFusionDiagnostics Diagnostics { get; }

    public bool IsChorus(int index) => (uint)index < (uint)Lines.Count && Lines[index] != ChorusLineSource.None;
}
