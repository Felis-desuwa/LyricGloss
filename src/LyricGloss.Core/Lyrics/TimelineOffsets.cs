namespace LyricGloss.Core.Lyrics;

/// <summary>
/// 时间轴偏移表（每行的起始毫秒，-1 表示未观测）的两个纯函数。
///
/// 拆出来是因为它们有两个调用方，而且这两个调用方分处不同的层：
/// <see cref="TimelineLearner"/> 在产出快照时用，
/// <see cref="Translation.TranslationCache"/> 在落库合并时用。
/// 两边必须用同一套规则，否则"学的时候剔掉了倒挂点、存的时候又混进来"这种事会悄悄发生。
/// </summary>
public static class TimelineOffsets
{
    /// <summary>
    /// 保留最长的非递减子序列，其余置回 -1。
    ///
    /// 不用"从头扫、遇到比前一个小就丢"的贪心：只要早期混进一个偏大的坏值（漏挡的跳转、
    /// SMTC 报了个陈旧位置），贪心会为了迁就它把后面所有正确条目全丢掉。
    /// 歌词行数最多几百，O(n²) 的 DP 完全够快，换来的是显然正确的实现。
    /// </summary>
    public static long[] KeepLongestNonDecreasing(IReadOnlyList<long> offsets)
    {
        ArgumentNullException.ThrowIfNull(offsets);

        // 先把已观测的行压到一起，DP 只在它们之间做，-1 不参与比较。
        List<int> observed = [];
        for (var i = 0; i < offsets.Count; i++)
        {
            if (offsets[i] >= 0) observed.Add(i);
        }

        var n = observed.Count;
        var length = new int[n];
        var previous = new int[n];
        var best = -1;
        var bestLength = 0;

        for (var i = 0; i < n; i++)
        {
            length[i] = 1;
            previous[i] = -1;

            for (var j = 0; j < i; j++)
            {
                if (offsets[observed[j]] > offsets[observed[i]]) continue;
                if (length[j] + 1 <= length[i]) continue;

                length[i] = length[j] + 1;
                previous[i] = j;
            }

            if (length[i] > bestLength)
            {
                bestLength = length[i];
                best = i;
            }
        }

        var result = new long[offsets.Count];
        Array.Fill(result, -1L);

        for (var k = best; k >= 0; k = previous[k])
        {
            var line = observed[k];
            result[line] = offsets[line];
        }

        return result;
    }

    /// <summary>
    /// 把新学到的观测并进已有的表里。**旧值优先。**
    ///
    /// 存在的理由是一个真实存在过的缺陷：<see cref="TimelineLearner"/> 每次运行都从全 -1 开始学，
    /// 而落库是整行覆盖。于是"昨天完整听完一首、库里 58 个锚点；今天听了 20 秒就切走"
    /// 会让 3 个锚点把 58 个盖掉。表只会越用越稀。
    ///
    /// 旧值优先而不是新值优先，与 <see cref="TimelineLearner.Observe"/> 里
    /// "已经有值就不覆盖"同源：最早那次观测最可能落在行首，后来的要么等价、要么更差
    /// （跳走再跳回来那一下未必落在行首）。
    ///
    /// 合并完要重跑一遍 <see cref="KeepLongestNonDecreasing"/>：两份各自单调，
    /// 拼在一起未必还单调（比如旧表第 5 行 20s、新表第 6 行 15s）。
    /// </summary>
    /// <returns>
    /// 合并后的表。两份长度不一致时**直接返回 incoming** ——
    /// 长度不同说明它们属于两个版本的歌词，逐项合并只会造出一份两边都不是的东西。
    /// </returns>
    public static long[] Merge(IReadOnlyList<long>? existing, IReadOnlyList<long> incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);

        if (existing is null || existing.Count != incoming.Count)
        {
            return [.. incoming];
        }

        var merged = new long[incoming.Count];
        for (var i = 0; i < merged.Length; i++)
        {
            merged[i] = existing[i] >= 0 ? existing[i] : incoming[i];
        }

        return KeepLongestNonDecreasing(merged);
    }

    /// <summary>
    /// 两次观测之间差多少以内算「同一个时刻」。学到的时刻来自 SMTC 的播放位置，同一行两遍之间本来就会差
    /// 零点几秒到一秒（位置的刷新粒度 + 采集周期）；差 2 秒以上才算「两遍说的不是一回事」。
    /// </summary>
    public const long AgreeToleranceMs = 2000;

    /// <summary>
    /// 把一轮**本机观测**并进库里那份，并给旧值留一条纠错的出路。
    ///
    /// <para>
    /// 旧值优先（<see cref="Merge"/>）挡的是「稀疏表盖掉完整表」，这个目的站得住，可它假定第一次观测是对的。
    /// 实测不总是：本机一首 26/26 锚点全满的歌，有一行比 Apple 的 TTML 早约 25 秒，重听一遍之后还在，
    /// 推算时会提前 25 秒换到那一行（违反「只滞后、不抢跑」）；20 首有偏差超过 3 秒的锚点。
    /// 它们不倒挂，<see cref="KeepLongestNonDecreasing"/> 剔不掉；用户唯一的办法是连所有译文一起清。
    /// </para>
    /// <para>
    /// 规则（逐行，只看这一轮观测到的行）：
    /// <list type="bullet">
    /// <item>库里没有 → 收下（与原来一样）；</item>
    /// <item>与库里的差 ≤ <see cref="AgreeToleranceMs"/> → 印证了旧值，清掉这一行的候补；</item>
    /// <item>差得多 → 记成候补。已有一个**别的轮次**留下的候补、而且与它一致 → 两遍独立观测都说旧值不对，
    ///       换成这两遍里**较晚**的那个（宁可晚、不可早）；同一轮反复落库不算第二遍。</item>
    /// </list>
    /// 没选「最近 3 次取中位数」：它会让每一遍的零点几秒抖动都改动库里的值（旧值优先原本的意义就没了），
    /// 还要每行存三个值；这里库里的值只在出现「两遍互相印证、又与它差 2 秒以上」这种强证据时才动，
    /// 中间夹着一遍印证旧值的，候补就作废。
    /// </para>
    /// </summary>
    /// <param name="existing">库里那份。null 或长度不同时整份换成 incoming（同 <see cref="Merge"/>）。</param>
    /// <param name="pending">库里那份候补。null 表示没有。长度不对时当没有。</param>
    /// <param name="incoming">这一轮学到的表（-1 = 这一轮没看到）。</param>
    /// <param name="session">
    /// 这一轮的观测编号（<see cref="TimelineLearner.Session"/>）。0 表示不参与纠错的来源（lrclib 种子）：
    /// 只填空洞，与 <see cref="Merge"/> 完全一样 —— 拿第三方的数据推翻本机观测那个方向不能开。
    /// </param>
    public static TimelineMergeResult MergeObservation(
        IReadOnlyList<long>? existing, TimelinePending? pending, IReadOnlyList<long> incoming, long session)
    {
        ArgumentNullException.ThrowIfNull(incoming);

        var count = incoming.Count;
        if (existing is null || existing.Count != count)
        {
            return new TimelineMergeResult([.. incoming], TimelinePending.Empty(count), []);
        }

        var candidates = pending is not null && pending.Count == count ? pending.Clone() : TimelinePending.Empty(count);
        if (session == 0)
        {
            return new TimelineMergeResult(Merge(existing, incoming), candidates, []);
        }

        var merged = new long[count];
        List<int> corrected = [];
        for (var i = 0; i < count; i++)
        {
            var old = existing[i];
            var seen = incoming[i];
            merged[i] = old;

            if (seen < 0) continue;

            if (old < 0)
            {
                merged[i] = seen;
                candidates.Clear(i);
                continue;
            }

            if (Math.Abs(seen - old) <= AgreeToleranceMs)
            {
                candidates.Clear(i);
                continue;
            }

            var waiting = candidates.Values[i];
            if (waiting >= 0 && candidates.Sessions[i] != session && Math.Abs(seen - waiting) <= AgreeToleranceMs)
            {
                merged[i] = Math.Max(seen, waiting);
                candidates.Clear(i);
                corrected.Add(i);
                continue;
            }

            candidates.Values[i] = seen;
            candidates.Sessions[i] = session;
        }

        return new TimelineMergeResult(KeepLongestNonDecreasing(merged), candidates, corrected);
    }
}

/// <summary>学习器交出来的一轮观测：偏移表 + 这一轮的编号（见 <see cref="TimelineLearner.Session"/>）。</summary>
public sealed record TimelineObservation(IReadOnlyList<long> Offsets, long Session);

/// <summary><see cref="TimelineOffsets.MergeObservation"/> 的结果。<c>Corrected</c> 是被换掉旧值的行号。</summary>
public sealed record TimelineMergeResult(long[] Merged, TimelinePending Pending, IReadOnlyList<int> Corrected);

/// <summary>
/// 每行一个「候补」：一次与库里旧值差 2 秒以上的观测（值 + 它来自哪一轮），等另一轮来印证。
/// 落在 <c>timelines.pending_json</c> 里，长度 = 行数；没有候补的行值为 -1。
/// 只有毫秒与编号，没有歌词。
/// </summary>
public sealed class TimelinePending
{
    private TimelinePending(long[] values, long[] sessions)
    {
        Values = values;
        Sessions = sessions;
    }

    public long[] Values { get; }

    public long[] Sessions { get; }

    public int Count => Values.Length;

    public bool IsEmpty => Array.TrueForAll(Values, v => v < 0);

    public static TimelinePending Empty(int count)
    {
        var values = new long[count];
        Array.Fill(values, -1L);
        return new TimelinePending(values, new long[count]);
    }

    public TimelinePending Clone() => new([.. Values], [.. Sessions]);

    public void Clear(int index)
    {
        Values[index] = -1;
        Sessions[index] = 0;
    }

    /// <summary>落库格式：没有候补时是空串（老库的默认值也是空串）。</summary>
    public string ToJson() =>
        IsEmpty ? string.Empty : System.Text.Json.JsonSerializer.Serialize(new Stored { V = Values, S = Sessions });

    /// <summary>读回来。空串、坏 JSON、两列长度不齐、与 <paramref name="count"/> 不符一律当没有 —— 候补丢了只是晚一遍纠错。</summary>
    public static TimelinePending? Parse(string? json, int count)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            var stored = System.Text.Json.JsonSerializer.Deserialize<Stored>(json);
            if (stored?.V is null || stored.S is null) return null;
            if (stored.V.Length != count || stored.S.Length != count) return null;
            return new TimelinePending(stored.V, stored.S);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private sealed class Stored
    {
        [System.Text.Json.Serialization.JsonPropertyName("v")]
        public long[]? V { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("s")]
        public long[]? S { get; set; }
    }
}
