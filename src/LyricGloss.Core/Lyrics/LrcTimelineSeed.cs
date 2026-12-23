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

    public static LrcSeedResult Evaluate(LrcLyrics? lyrics, IReadOnlyList<string> snapshotLines)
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

        return new LrcSeedResult(offsets, $"逐行相符，{offsets.Length} 个时间戳");
    }
}
