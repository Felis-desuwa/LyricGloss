using LyricGloss.Core.Translation;

namespace LyricGloss.Core.Lyrics;

/// <summary>采不采纳，以及为什么。<see cref="Offsets"/> 非 null 才是采纳。</summary>
public readonly record struct LrcSeedResult(long[]? Offsets, string Reason)
{
    public bool Accepted => Offsets is not null;
}

/// <summary>
/// 判断一份 lrclib 歌词的时间戳能不能直接拿来当这份 UIA 快照的时间轴。
///
/// 存在的理由：时间轴本来只能靠**完整听一遍**慢慢学 —— SMTC 定位被实测堵死，
/// UIA 树上也没有任何时刻（两条都记在 docs/DEVELOPMENT.md 里）。而 lrclib 的 LRC 自带精确时间戳，
/// 只要那份文本与 Apple Music 显示的**逐行完全相同**，它的时间戳就是这份歌词的时间戳。
/// 那样开着歌词页两秒钟就能拿到整条时间轴，不必听完。
///
/// **歌词文本仍然全部来自 Apple Music，这里只取时间戳。**
/// lrclib 的行一个字都不会被显示、不会被归档 —— `PutArchive` 在存储层就只收
/// <see cref="LyricOrigin.Observed"/>。这里产出的只有一张毫秒表，
/// 而且它必须与快照等长才可能被 <see cref="TimelineIndex.Build"/> 接受。
///
/// 判据刻意卡死在"逐行完全相等"上，不做任何模糊匹配。同名不同版本（现场版、
/// 重录版、翻唱）的歌词行数常常只差一两行，模糊匹配能提高"命中率"，
/// 代价是整首歌的时间戳系统性错位 —— 而那种错误在界面上看起来完全正常，
/// 只是"歌词老是慢半句"，没有任何东西会报错。
/// </summary>
public static class LrcTimelineSeed
{
    /// <summary><see cref="TimelineIndex"/> 至少要两个锚点，少于这个数采纳了也用不上。</summary>
    private const int MinLines = 2;

    /// <summary>
    /// lrclib 那份与正在放的这首，时长最多差多少。
    ///
    /// 取 2 秒：lrclib 自己的 /api/get 按时长找时用的就是 ±2 秒，两边口径一致；它存的又是取整的秒，留 1 秒给取整、1 秒给编码差。
    /// 比离线挑档案的 3 秒（<see cref="LyricArchive.DurationTolerance"/>）严，因为错了的后果不同：档案的时刻是本机听出来的，
    /// 这里是别人的录音的 —— 前奏短两秒的版本，整首歌都会提前两秒换行，违反「只滞后、不抢跑」。
    /// 时长相同、只是中间编排不同的版本它拦不住，那种没有别的东西能证伪。
    /// </summary>
    public static readonly TimeSpan DurationTolerance = TimeSpan.FromSeconds(2);

    /// <summary>平均每行不到这么久就不是真的时间轴。最快的说唱一行也有一秒上下。</summary>
    private const double MinAverageLineMs = 300;

    /// <summary>
    /// 借不借这份的时间戳：**先逐行完全相等，再核对是不是同一版录音**。播种一律走这个。
    ///
    /// 光有前一条不够：现场版、加长前奏版的歌词逐行相同，时间却整体错开。
    /// </summary>
    /// <param name="duration">正在放的这首有多长。不知道（≤ 0）时不采纳 —— 调用方应当等知道了再来问，见 <see cref="LrcTimelineSeeder"/>。</param>
    public static LrcSeedResult Evaluate(LrcLyrics? lyrics, IReadOnlyList<string> snapshotLines, TimeSpan duration)
    {
        var verdict = Evaluate(lyrics, snapshotLines);
        if (!verdict.Accepted) return verdict;

        if (duration <= TimeSpan.Zero) return new LrcSeedResult(null, "还不知道这首有多长");

        var theirs = lyrics!.Duration;
        if (theirs <= TimeSpan.Zero) return new LrcSeedResult(null, "lrclib 那份没写时长");

        if ((theirs - duration).Duration() > DurationTolerance)
        {
            return new LrcSeedResult(
                null, $"时长对不上（lrclib {theirs.TotalSeconds:F0}s，正在放的 {duration.TotalSeconds:F0}s）");
        }

        return verdict.Offsets![^1] > (duration + DurationTolerance).TotalMilliseconds
            ? new LrcSeedResult(null, "最后一行的时刻超出了曲长")
            : verdict;
    }

    /// <summary>只看文本与时间戳本身，不核对时长（测试直接测这一半）。</summary>
    internal static LrcSeedResult Evaluate(LrcLyrics? lyrics, IReadOnlyList<string> snapshotLines)
    {
        if (lyrics is null) return new LrcSeedResult(null, "lrclib 没有这首");
        if (!lyrics.Synced) return new LrcSeedResult(null, "lrclib 那份没有时间戳");

        if (lyrics.Offsets.Count != lyrics.Lines.Count)
        {
            return new LrcSeedResult(
                null, $"时间戳与行数不符（{lyrics.Offsets.Count} / {lyrics.Lines.Count}）");
        }

        if (lyrics.Lines.Count < MinLines) return new LrcSeedResult(null, "行数太少");

        // **整个方案的闸门。** 差一行、差一个字符，一律整份作废 ——
        // 不存在"用一部分"这种中间状态，那正是用户担心的"行数不匹配怎么处理"的答案。
        if (!lyrics.MatchesExactly(snapshotLines))
        {
            return new LrcSeedResult(
                null, $"文本与 Apple Music 不符（{lyrics.Lines.Count} 行 vs 快照 {snapshotLines.Count} 行）");
        }

        var offsets = new long[lyrics.Offsets.Count];
        var previous = long.MinValue;

        for (var i = 0; i < offsets.Length; i++)
        {
            var ms = (long)lyrics.Offsets[i].TotalMilliseconds;

            // 负数时刻是坏文件。播放位置永远 ≥ 0，负值只会让二分查出一个永远命中不了的锚点。
            if (ms < 0) return new LrcSeedResult(null, $"第 {i} 行的时刻是负数");

            // 倒挂的表说明这份 LRC 本身是乱的。下游 KeepLongestNonDecreasing 会把倒挂的丢掉，
            // 但那是给"库里可能是任何东西"兜底用的；一份新采纳的种子不该先天就带伤，
            // 而且丢掉一半锚点之后剩下的那半是不是对的，没有任何东西能保证。
            if (ms < previous) return new LrcSeedResult(null, $"第 {i} 行的时刻倒挂");

            offsets[i] = ms;
            previous = ms;
        }

        // 不倒挂不等于有时间轴：全是 [00:00.00] 的、只在开头写了几个的、按毫秒挨着排的，都能走到这里。
        // 采纳了的话，歌一开始就跳到最后几行。
        if (Degenerate(offsets) is { } reason) return new LrcSeedResult(null, reason);

        return new LrcSeedResult(offsets, $"逐行相符，{offsets.Length} 个时间戳");
    }

    /// <summary>
    /// 时间戳是不是摆设。对唱、和声偶尔两行同一个时刻，所以容许重复，但不同的时刻至少要有一半行数那么多。
    /// </summary>
    private static string? Degenerate(long[] offsets)
    {
        var distinct = offsets.Distinct().Count();
        if (distinct < 2) return "所有行都是同一个时刻";
        if (distinct * 2 < offsets.Length) return $"{offsets.Length} 行只有 {distinct} 个不同的时刻";

        return (offsets[^1] - offsets[0]) / (double)(offsets.Length - 1) < MinAverageLineMs
            ? "时刻挤在一起，不是真的时间轴"
            : null;
    }
}
