namespace LyricGloss.Core.Lyrics;

/// <summary>合成出来的时间轴里，某一行的起点是从哪来的。</summary>
public enum AnchorBasis : byte
{
    /// <summary>没有起点（没学到、TTML 也补不上）。</summary>
    None = 0,

    /// <summary>本机边听边学到的（<see cref="TimelineLearner"/>，或 lrclib 种子）。</summary>
    Learned = 1,

    /// <summary>Apple TTML 的逐行起点 + 偏移补上的空洞。</summary>
    Ttml = 2,
}

/// <summary>
/// 学到的时间轴与 Apple TTML 起点之间那个常量的标定结果（毫秒，学到的 − TTML）。
/// <c>Measured</c> 为 false 时是写死的默认值（本机数据不够标定）。
/// </summary>
public readonly record struct TimelineCalibration(long CenterMs, int Songs, bool Measured)
{
    public static readonly TimelineCalibration Default = new(TimelineSynthesis.DefaultCenterMs, 0, false);
}

/// <summary>
/// 一份合成好的偏移表 + 每一行的依据。只有毫秒与计数，没有歌词。
/// </summary>
/// <param name="Offsets">与歌词等长，-1 = 没有起点。保证非递减。</param>
/// <param name="OffsetMs">补洞用的偏移（已含余量）。没用 TTML 时是 0。</param>
/// <param name="SongOffset">偏移取的是这首自己的常量（≥ <see cref="TimelineSynthesis.MinSongPairs"/> 对）还是全局的。</param>
/// <param name="TtmlTimed">有没有拿到这份歌词逐行计时的 TTML（没拿到时只按学到的走）。</param>
public sealed record TimelineComposition(
    long[] Offsets,
    AnchorBasis[] Basis,
    int Learned,
    int FromTtml,
    int Vetoed,
    long OffsetMs,
    bool SongOffset,
    int SongPairs,
    bool TtmlTimed)
{
    /// <summary>这份表有没有动用 TTML（补了空洞或否决了锚点）。</summary>
    public bool UsedTtml => FromTtml > 0 || Vetoed > 0;
}

/// <summary>
/// 离线推算用的时间轴：**学到的锚点优先，空洞用 Apple TTML 的逐行起点 + 偏移补**。
///
/// <para>
/// <b>为什么在读的时候合成、不写进 <c>timelines</c>：</b>那张表是旧值优先合并的
/// （<see cref="TimelineOffsets.Merge"/>）。TTML 换算出来的值一旦先落库，以后本机的真实观测就再也盖不掉它 ——
/// 那正是「别把 TTML 的时刻与学到的时刻逐行混着合并」要挡的事。这里每次挑档案都现算，
/// 边听边学到的锚点一个个替换掉 TTML 补的那些，库里的 <c>timelines</c> 一个字节不变。
/// </para>
/// <para>
/// <b>尽量只滞后（硬约束 3）—— 但不是绝对的：</b>补上的行多数比真实晚，少数会早（下面回放里 5.5%），
/// 所以它只给离线推算用（带「≈」）；歌词页开着时，句间放不放开实时停留只认学到的起点
/// （控制器 <c>MovedPastHeld</c>），TTML 补的不许推翻实时观测。
/// TTML 的 begin 是音频时间，学到的时刻比它系统性早约 1.27 秒
/// （本机 115 首，每首「学到 − TTML」中位数的中位 −1273 ms，四分之三分位 −1179 ms）。
/// 补洞的值 = TTML + max(这首自己的常量, 全局四分之三分位) + <see cref="MarginMs"/>，
/// 两处都往「晚」的一侧取：每首扣掉自己的常量之后残差 p90 还有 560 ms，宁可每行晚零点几秒也不能早。
/// 余量与分位是用留一法回放定的（学全的 42 首、只用 TTML 时比真实换行早的行 5.5%、早过 0.5 s 的 13 行 / 1713），
/// 见 docs/DEVELOPMENT.md 与 <c>UiaProbe --chorus-eval</c> 的「时间轴」一节。
/// </para>
/// <para>
/// <b>补上的值必须夹在两侧学到的锚点之间</b>，否则不补 —— 合成出来的表不倒挂，
/// <see cref="TimelineIndex.Build"/> 里那遍非递减过滤就不会为了迁就 TTML 而剔掉一个学到的锚点。
/// 补的是每一行自己的时刻，不是在两个锚点之间插值，<see cref="TimelineIndex.Locate"/> 的语义不变。
/// </para>
/// <para>
/// <b>TTML 只能把换行往后推，不能往前拉。</b>比「TTML + 这首的常量」**早**超过 <see cref="VetoEarlyMs"/> 的学到锚点
/// 会被否决（当成空洞再按上面的规则补）：本机那个早 25 秒的锚点就是这么挡住的。
/// 这首的常量最多只信到比全局早 <see cref="MaxSongDriftMs"/>，而且否决排在「只留不倒挂的」之前：
/// 认错行的那几遍会连着记错一串（2026-12-24 本机 166 首里 11 首、57 行，早 5–50 秒），错的占多数时中位数就是错的，
/// 不倒挂的最长一串也是错的那串 —— 拿它们当尺子，对的反倒被剔掉。
/// 晚的那一侧不否决 —— TTML 自己也会错
/// （本机一首第 0 行 begin 写着 0、学到的是 17 秒），按 TTML 改早就是抢跑；晚只是滞后。
/// </para>
/// </summary>
public static class TimelineSynthesis
{
    /// <summary>补洞时往「晚」的一侧多留的余量。留一法回放定的（300 / 350 / 400 / 500 里取了 400）。</summary>
    public const long MarginMs = 400;

    /// <summary>
    /// 本机数据不够标定时用的全局常量：本机 115 首每首中位数的四分之三分位（2026-10-31，学到的 − TTML）。
    /// 取四分之三分位而不是中位，是同一个「宁可晚」：中位 + 400 回放下早的行 10.4%，四分之三分位 + 400 是 5.5%。
    /// </summary>
    public const long DefaultCenterMs = -1179;

    /// <summary>这首自己至少有这么多对（学到的 + TTML 都有）才算这首自己的常量。</summary>
    public const int MinSongPairs = 3;

    /// <summary>
    /// 否决时，这首自己的常量最多比全局早这么多，再早就不信它。本机没认错过行的歌，每首的常量在全局 −850 ~ +1470 ms 之内。
    /// 对数不够、没有自己的常量时直接拿全局的当尺子 —— 否决只会让换行变晚，尺子不准也只错在晚的那一侧。
    /// </summary>
    public const long MaxSongDriftMs = 1500;

    /// <summary>比「TTML + 这首的常量」早超过这么多就否决。与 <c>--chorus-eval</c> 那把尺子的离群门槛同一个数。</summary>
    public const long VetoEarlyMs = 3000;

    /// <summary>少于这么多首能标定的歌时不信本机标定，用 <see cref="DefaultCenterMs"/>。</summary>
    public const int MinCalibrationSongs = 10;

    /// <summary>标定取每首中位数的这个分位（见 <see cref="DefaultCenterMs"/>）。</summary>
    public const double CalibrationQuantile = 0.75;

    /// <summary>标定结果的理智范围。超出说明库里的东西不对劲，夹回来而不是照用。</summary>
    public const long MinCenterMs = -3000;
    public const long MaxCenterMs = 1000;

    /// <summary>
    /// 合成一份离线用的偏移表。
    /// </summary>
    /// <param name="learned">库里学到的那份（可以为 null；长度不等于 <paramref name="lineCount"/> 时当没有）。</param>
    /// <param name="structure">这份歌词的段落结构（指纹逐字节相等才会到这里）。null、不逐行计时、行数不符时只用学到的。</param>
    /// <param name="marginMs">余量。运行时永远是 <see cref="MarginMs"/>；只有离线评估扫敏感性时才传别的。</param>
    public static TimelineComposition Compose(
        IReadOnlyList<long>? learned, SongStructure? structure, int lineCount, TimelineCalibration calibration,
        long marginMs = MarginMs)
    {
        if (lineCount <= 0) return new TimelineComposition([], [], 0, 0, 0, 0, false, 0, false);

        var table = new long[lineCount];
        Array.Fill(table, -1L);
        if (learned is not null && learned.Count == lineCount)
        {
            for (var i = 0; i < lineCount; i++) table[i] = learned[i];
        }

        var timed = structure is not null && structure.IsLineTimed && structure.LineCount == lineCount;
        var vetoed = timed ? VetoTooEarly(table, structure!.Begins, calibration.CenterMs) : 0;
        table = TimelineOffsets.KeepLongestNonDecreasing(table);

        var basis = new AnchorBasis[lineCount];
        var learnedCount = 0;
        for (var i = 0; i < lineCount; i++)
        {
            if (table[i] < 0) continue;
            basis[i] = AnchorBasis.Learned;
            learnedCount++;
        }

        if (!timed)
        {
            return new TimelineComposition(table, basis, learnedCount, 0, 0, 0, false, 0, false);
        }

        // 补洞用的常量按否决之后剩下的算：错的那一串不许把它带偏。
        var begins = structure!.Begins;
        var diffs = Differences(table, begins);
        long? songMedian = diffs.Count >= MinSongPairs ? Median(diffs) : null;

        var center = Math.Max(songMedian ?? calibration.CenterMs, calibration.CenterMs);
        var offset = center + marginMs;

        // 每一行右边最近的那个学到的锚点（否决之后的）。补上的值不许超过它。
        var nextLearned = new long[lineCount];
        var upper = long.MaxValue;
        for (var i = lineCount - 1; i >= 0; i--)
        {
            nextLearned[i] = upper;
            if (table[i] >= 0) upper = table[i];
        }

        var fromTtml = 0;
        var previous = long.MinValue;
        for (var i = 0; i < lineCount; i++)
        {
            if (table[i] >= 0)
            {
                previous = table[i];
                continue;
            }

            if (!Usable(begins[i])) continue;

            var value = Math.Max(0, begins[i] + offset);
            if (value < previous || value > nextLearned[i]) continue;

            table[i] = value;
            basis[i] = AnchorBasis.Ttml;
            fromTtml++;
            previous = value;
        }

        return new TimelineComposition(table, basis, learnedCount, fromTtml, vetoed, offset, songMedian is not null, diffs.Count, true);
    }

    /// <summary>
    /// 从本机的 (学到的, TTML 起点) 里标定全局常量：每首（≥ <see cref="MinSongPairs"/> 对）取「学到 − TTML」的中位数，
    /// 再取这些中位数的 <see cref="CalibrationQuantile"/> 分位。不到 <see cref="MinCalibrationSongs"/> 首时用默认值。
    ///
    /// 用 lrclib 播种的歌（它的时刻与 TTML 一样是音频时间，中位数在 0 附近）也算在里面：它们只会把分位往「晚」推，
    /// 那是安全的一侧；每首自己够对数时本来就用自己的常量。
    /// </summary>
    /// <param name="quantile">取哪个分位。运行时永远是 <see cref="CalibrationQuantile"/>；只有离线评估扫敏感性时才传别的。</param>
    public static TimelineCalibration Calibrate(
        IEnumerable<(IReadOnlyList<long> Learned, IReadOnlyList<long> Begins)> songs, double quantile = CalibrationQuantile)
    {
        ArgumentNullException.ThrowIfNull(songs);

        var medians = new List<long>();
        foreach (var (learned, begins) in songs)
        {
            if (SongMedian(learned, begins) is { } median) medians.Add(median);
        }

        if (medians.Count < MinCalibrationSongs) return TimelineCalibration.Default with { Songs = medians.Count };

        medians.Sort();
        var center = (long)Math.Round(Quantile(medians, quantile));
        return new TimelineCalibration(Math.Clamp(center, MinCenterMs, MaxCenterMs), medians.Count, true);
    }

    /// <summary>一首歌「学到 − TTML」的中位数。对数不到 <see cref="MinSongPairs"/> 或长度不齐时为 null。</summary>
    public static long? SongMedian(IReadOnlyList<long> learned, IReadOnlyList<long> begins)
    {
        if (learned.Count != begins.Count) return null;

        var diffs = Differences(learned, begins);
        return diffs.Count >= MinSongPairs ? Median(diffs) : null;
    }

    private static List<long> Differences(IReadOnlyList<long> learned, IReadOnlyList<long> begins)
    {
        var diffs = new List<long>();
        for (var i = 0; i < learned.Count; i++)
        {
            if (learned[i] >= 0 && Usable(begins[i])) diffs.Add(learned[i] - begins[i]);
        }

        return diffs;
    }

    /// <summary>把早得离谱的学到锚点清成「没有」，返回清了几个。</summary>
    private static int VetoTooEarly(long[] table, IReadOnlyList<long> begins, long globalCenterMs)
    {
        var trusted = Math.Max(SongMedian(table, begins) ?? globalCenterMs, globalCenterMs - MaxSongDriftMs);
        var vetoed = 0;
        for (var i = 0; i < table.Length; i++)
        {
            if (table[i] < 0 || !Usable(begins[i]) || table[i] - (begins[i] + trusted) >= -VetoEarlyMs) continue;
            table[i] = -1;
            vetoed++;
        }

        return vetoed;
    }

    /// <summary>
    /// TTML 起点能不能用。**begin = 0 一律不用**：本机 193 份里 2 份第 0 行写着 0，其中一份学到的是 17 秒、
    /// 下一行 TTML 是 44 秒 —— 那个 0 更像是占位，照它补就是在前奏里提前十几秒出第一句。
    /// 真从 0 秒开唱的歌只是第一句离线时不显示，滞后的那一侧。
    /// </summary>
    private static bool Usable(long begin) => begin > 0;

    private static long Median(List<long> values)
    {
        values.Sort();
        var mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2;
    }

    private static double Quantile(List<long> sorted, double q)
    {
        if (sorted.Count == 1) return sorted[0];
        var position = (sorted.Count - 1) * q;
        var low = (int)Math.Floor(position);
        var high = Math.Min(low + 1, sorted.Count - 1);
        return sorted[low] + ((sorted[high] - sorted[low]) * (position - low));
    }
}
