namespace LyricGloss.Core.Lyrics;

/// <summary>
/// 离线挑档案时，避开换歌那一瞬存错的那些（见 <see cref="TrackLyricPairing"/>；修好之前存下的还在库里）。
///
/// **只在挑选时避开，不删、不改库。** 认错了的代价是这首离线时少一份可选的档案，删错了就找不回来了。
///
/// 判据要三条都成立才避开一份 F：
/// <list type="number">
///   <item>F 还挂在别的歌名下，而且那边记着的时长与这首对不上（差出 <see cref="LyricArchive.DurationTolerance"/>）
///   —— 说明 F 多半是那一首的。同一首歌以两个名字入库（重制版、不同专辑）时时长对得上，不算；</item>
///   <item>这首名下另有一份 G，没有第 1 条那种嫌疑；</item>
///   <item>F 与 G 的词几乎不重合。一首歌不会有两份毫不相干的歌词，所以两份里必有一份是错的。
///   主窗口与迷你播放器那两份只差一两行，不会走到这里。</item>
/// </list>
///
/// 分不清的一律保持原样：两份都只挂在这首名下、都挂在别处、时长都没记下来。那种要等这首歌开着歌词页再放一次 ——
/// 对的那份会成为「最近确认过」的一份（<c>TouchArchive</c> 按曲目 + 指纹刷新），错的那份从此不再被刷新。
/// </summary>
public static class MisfiledArchives
{
    /// <summary>两份歌词重合的行低于这个比例，就当作两首不相干的歌。两首歌共用几句 "Oh oh" 是常事，所以不是零。</summary>
    private const double UnrelatedBelow = 0.3;

    /// <param name="candidates">这首名下的全部档案。</param>
    /// <param name="durationMs">此刻这首的时长；不知道传 0。</param>
    /// <param name="tracksOf">一份歌词挂在哪些歌名下（曲目键, 时长）。</param>
    /// <returns>去掉存错的之后剩下的，顺序不变。一份都认不出来时原样返回。</returns>
    public static IReadOnlyList<LyricArchive> Exclude(
        IReadOnlyList<LyricArchive> candidates,
        long durationMs,
        Func<string, IReadOnlyList<(string TrackKey, long DurationMs)>> tracksOf)
    {
        if (candidates.Count < 2) return candidates;

        var words = candidates.Select(LineSet).ToArray();

        // 先看有没有互不相干的两份。绝大多数歌没有，就不必再去查库。
        if (!AnyUnrelated(words)) return candidates;

        var elsewhere = candidates.Select(c => tracksOf(c.DocFingerprint)).ToArray();
        List<LyricArchive> kept = [];

        for (var i = 0; i < candidates.Count; i++)
        {
            var misfiled = false;
            for (var j = 0; j < candidates.Count && !misfiled; j++)
            {
                if (i == j || !Unrelated(words[i], words[j])) continue;

                // 这首的时长：此刻正放着的最准；不知道就按对照的那一份记着的。
                // F 自己记的那个不能用 —— 换歌那一瞬时长多半还没报出来，存成了 0。
                var mine = durationMs > 0 ? durationMs : candidates[j].DurationMs;
                misfiled = BelongsElsewhere(candidates[i].TrackKey, elsewhere[i], mine)
                           && !BelongsElsewhere(candidates[j].TrackKey, elsewhere[j], mine);
            }

            if (!misfiled) kept.Add(candidates[i]);
        }

        return kept.Count == candidates.Count ? candidates : kept;
    }

    /// <summary>挂在别的歌名下、那边有时长、而且没有一处与这首对得上。</summary>
    private static bool BelongsElsewhere(
        string trackKey, IReadOnlyList<(string TrackKey, long DurationMs)> tracks, long mine)
    {
        if (mine <= 0) return false;

        var known = tracks
            .Where(t => t.DurationMs > 0 && !string.Equals(t.TrackKey, trackKey, StringComparison.Ordinal))
            .ToArray();

        return known.Length > 0
               && known.All(t => Math.Abs(t.DurationMs - mine) > LyricArchive.DurationTolerance.TotalMilliseconds);
    }

    private static HashSet<string> LineSet(LyricArchive archive) =>
        [.. archive.Lines.Select(l => l.Trim()).Where(l => l.Length > 0)];

    private static bool AnyUnrelated(HashSet<string>[] sets)
    {
        for (var i = 0; i < sets.Length; i++)
        {
            for (var j = i + 1; j < sets.Length; j++)
            {
                if (Unrelated(sets[i], sets[j])) return true;
            }
        }

        return false;
    }

    private static bool Unrelated(HashSet<string> a, HashSet<string> b)
    {
        var smaller = Math.Min(a.Count, b.Count);
        return smaller > 0 && a.Count(b.Contains) < smaller * UnrelatedBelow;
    }
}
