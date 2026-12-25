namespace LyricGloss.Core.Lyrics;

/// <summary>
/// 每一对（曲目, 指纹）找 lrclib 要时间轴问到哪一步了，以及歌词条上那句提示怎么写。
///
/// 键由调用方给，用 <see cref="TrackLyricPairing.KeyFor"/>，**不要只用指纹**：问 lrclib 靠的是歌名，
/// 换歌那一瞬拿上一首的歌名问到的「没有」，不能算到这份歌词头上 —— 原来就是这样，那首这次运行里再也不问。
/// 参数名仍叫 fingerprint，这里只把它当一个字符串用。
///
/// - 有结论的（采纳了 / 没有 / 对不上）本会话不再问。原来的理由照旧成立：采集每 200ms 一拍，
///   不记住的话一首冷门曲会在一分钟里打出三百次 404。
/// - **这一次没问成的（429 / 5xx / 超时 / 网络错）按 1、5、15 分钟退避再问，最多再问三次**。原来它和「没有」
///   走同一条路，指纹记进去重表就再也不出来 —— lrclib 抽风一下，这首整个会话都只能靠听。
/// - 不自己开定时器：调用方本来就每拍都来问（实时快照每 200ms、歌词页关着时每次采集 ≥ 1s），到点了自然放行。
///   换了歌也不追着旧的那首问 —— 下次放它的时候到点了就问。
///
/// 只在 UI 线程上用，不加锁。全局的 429 冷却不在这里，在 <c>LrcLibClient</c> 上（预热那条路也要守）。
/// </summary>
public sealed class LrcSeedSchedule
{
    /// <summary>第 1、2、3 次没问成之后各等多久；第 4 次还没问成就本会话不再问。</summary>
    public static readonly IReadOnlyList<TimeSpan> Backoff =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15)];

    /// <summary>这一次没问成、还会再问时，歌词条上的那句。</summary>
    public const string UnavailableNotice = "lrclib 暂时不可用，稍后再问";

    public const string NotFoundNotice = "lrclib 上没有这首，只能开着歌词页放一遍";

    public const string MismatchNotice = "lrclib 的版本对不上，只能开着歌词页放一遍";

    /// <summary>退避用完了还是没问成，而且一份都没比过。</summary>
    public const string GaveUpNotice = "lrclib 一直不可用，只能开着歌词页放一遍";

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>现在能不能为这个指纹发请求（不改状态）。</summary>
    public bool IsDue(string fingerprint, DateTimeOffset now) =>
        !_entries.TryGetValue(fingerprint, out var entry)
        || (!entry.InFlight && !entry.Settled && now >= entry.RetryAt);

    /// <summary>能发就记成「正在问」并返回 true；正在问、有结论了、还没到点都返回 false。</summary>
    public bool TryBegin(string fingerprint, DateTimeOffset now)
    {
        if (!IsDue(fingerprint, now)) return false;

        EntryFor(fingerprint).InFlight = true;
        return true;
    }

    /// <summary>
    /// 这一次问完了。更新状态，返回歌词条上那句话（采纳时是空串）与下一次最早什么时候再问（不再问时为 null）。
    /// </summary>
    /// <param name="tried">这一次实际拿来跟快照比过几份；退避用完时据此说「对不上」还是「一直不可用」。</param>
    public LrcSeedFollowUp Complete(string fingerprint, LrcSeedConclusion conclusion, int tried, DateTimeOffset now)
    {
        var entry = EntryFor(fingerprint);
        entry.InFlight = false;

        switch (conclusion)
        {
            case LrcSeedConclusion.Accepted:
                entry.Settled = true;
                return new LrcSeedFollowUp(string.Empty, null, entry.Failures);

            case LrcSeedConclusion.Mismatch:
                entry.Settled = true;
                return new LrcSeedFollowUp(MismatchNotice, null, entry.Failures);

            case LrcSeedConclusion.NotFound:
                entry.Settled = true;
                return new LrcSeedFollowUp(NotFoundNotice, null, entry.Failures);
        }

        entry.Failures++;
        if (entry.Failures > Backoff.Count)
        {
            entry.Settled = true;
            return new LrcSeedFollowUp(tried > 0 ? MismatchNotice : GaveUpNotice, null, entry.Failures);
        }

        entry.RetryAt = now + Backoff[entry.Failures - 1];
        return new LrcSeedFollowUp(UnavailableNotice, entry.RetryAt, entry.Failures);
    }

    private Entry EntryFor(string fingerprint)
    {
        if (!_entries.TryGetValue(fingerprint, out var entry)) _entries[fingerprint] = entry = new Entry();
        return entry;
    }

    private sealed class Entry
    {
        public bool InFlight;
        public bool Settled;
        public int Failures;
        public DateTimeOffset RetryAt;
    }
}

/// <param name="Notice">歌词条上那句（接在「时间轴还不够完整 —— 」之类的后面）；采纳时为空串。</param>
/// <param name="RetryAt">下一次最早什么时候再问；本会话不再问时为 null。</param>
/// <param name="Failures">这首累计没问成几次。</param>
public readonly record struct LrcSeedFollowUp(string Notice, DateTimeOffset? RetryAt, int Failures);
