using LyricGloss.Core.Interop;
using LyricGloss.Core.Translation;

namespace LyricGloss.Core.Lyrics;

/// <summary>问 lrclib 要一张时间轴，一次的结论。</summary>
public enum LrcSeedConclusion
{
    /// <summary>某一份逐行相符、时长也对得上，采纳它的时间戳。</summary>
    Accepted,

    /// <summary>lrclib 有这首，但没有一份与 Apple Music 逐行相符、时长也对得上。本会话不必再问。</summary>
    Mismatch,

    /// <summary>lrclib 两个接口都明确答了「没有」。本会话不必再问。</summary>
    NotFound,

    /// <summary>至少有一个接口这一次没问成（429 / 5xx / 超时 / 网络错 / 冷却中），**不说明它有没有**。过一阵再问。</summary>
    Unavailable,
}

/// <param name="Verdict">采纳时是那一份的判据；没采纳时是**最后一份**候选的判据，一份都没比过时是概括的一句。</param>
/// <param name="Tried">实际拿来跟快照比过几份。</param>
/// <param name="Detail">两个接口各自的结果（状态码、份数、异常类型），只进日志。</param>
public sealed record LrcSeedAttempt(LrcSeedConclusion Conclusion, LrcSeedResult Verdict, int Tried, string Detail);

/// <summary>
/// 播种那一趟：先问 /api/get，不中再搜多候选，每一份都单独过 <see cref="LrcTimelineSeed.Evaluate"/>（**闸门一点不放松**）。
/// 原样从控制器里搬出来，好在测试里拿假的 HttpMessageHandler 钉住「什么算没有、什么算这一次没问成」。
///
/// 只改了「请求失败怎么算」：原来 get / search 出错都返回 null / 空表，被判成「lrclib 没有这首」，
/// 指纹在发请求之前就记进了去重表、整个会话不清 —— 一次 429 / 503 就等于这首本会话再也不问，
/// 歌词条上还写着「lrclib 上没有这首」。实测 2026-10-15 / 10-17：播种 13 次、采纳 0 次，其中 12 次是服务端错误。
/// </summary>
public static class LrcTimelineSeeder
{
    private const string LogTag = "[时间轴]";

    /// <summary>
    /// 现在能不能去问：时长没定下来就先不问（SMTC 换歌后 1–2 秒报 0）。调用方在占重试次数**之前**问这一句，
    /// 时长一到下一拍自然就问了。不能拿档案里记着的时长顶替 —— 正在放的可能恰好是另一个版本，那正是要核对的东西。
    /// </summary>
    public static bool CanAsk(TimeSpan duration) => duration > TimeSpan.Zero;

    public static async Task<LrcSeedAttempt> TryAsync(
        LrcLibClient client, TrackInfo track, TimeSpan duration, IReadOnlyList<string> lines, CancellationToken ct)
    {
        // 调用方没先问 CanAsk 时的兜底：一个请求都不发，也不下「没有」「对不上」这种本会话不再问的结论。
        if (!CanAsk(duration))
        {
            return new LrcSeedAttempt(
                LrcSeedConclusion.Unavailable, new LrcSeedResult(null, "还不知道这首有多长"), 0, "没问");
        }

        var tried = 0;
        LrcSeedResult? last = null;

        // 先试 /api/get 那一份（lrclib 自己认为最好的），不中再搜多候选。
        // 同一首歌常有好几份转写 —— 罗马字、假名、不同版本 ——
        // 而判据是逐行完全相等，只试一份等于把命中率交给运气。
        var get = await client
            .FetchAsync(track.Title, track.Artist, track.Album, duration, LogTag, ct)
            .ConfigureAwait(false);

        if (get.Status == LrcLibStatus.Found)
        {
            tried++;
            var verdict = LrcTimelineSeed.Evaluate(get.Lyrics, lines, duration);
            if (verdict.Accepted) return new LrcSeedAttempt(LrcSeedConclusion.Accepted, verdict, tried, $"get {get.Detail}");
            last = verdict;
        }

        // get 没问成也照样搜：实测 2026-10-17 有两次 get 回 503，同一秒 search 正常（约 190ms）。
        // 回的是 429 的话客户端已经进了冷却，这一下不会真发出去。
        var search = await client
            .SearchAsync(track.Title, track.Artist, LogTag, ct)
            .ConfigureAwait(false);

        foreach (var candidate in search.Candidates)
        {
            tried++;
            var verdict = LrcTimelineSeed.Evaluate(candidate, lines, duration);
            if (verdict.Accepted)
            {
                return new LrcSeedAttempt(LrcSeedConclusion.Accepted, verdict, tried, $"get {get.Detail}，search {search.Detail}");
            }

            // 记最后一份的判据。原来这里只在采纳时才更新，日志里「最后一条判据」其实是 get 那一份的。
            last = verdict;
        }

        var conclusion = Conclude(get.Status, search.Status);
        var summary = last ?? new LrcSeedResult(
            null, conclusion == LrcSeedConclusion.Unavailable ? "lrclib 暂时不可用" : "lrclib 没有这首");

        return new LrcSeedAttempt(conclusion, summary, tried, $"get {get.Detail}，search {search.Detail}");
    }

    /// <summary>
    /// 一份都没采纳时算哪种结局。**有一个接口没问成就算「这一次没问成」**，哪怕另一个答了：
    /// /api/get 按专辑与时长挑（按 lrclib 的 API 说明，库里没有时还会去外部来源找 —— 没实测），
    /// search 只按曲名 + 艺人、我们也只取前几份带时间戳的 —— 两边谁都不是谁的全集，缺了一边就不能说「没有」或「对不上」。
    /// 代价是 get 那个接口一直坏着时，搜得到却对不上的歌会按退避多问几次（最多再问三次，见 <see cref="LrcSeedSchedule"/>）。
    /// </summary>
    internal static LrcSeedConclusion Conclude(LrcLibStatus get, LrcLibStatus search)
    {
        if (get == LrcLibStatus.Unavailable || search == LrcLibStatus.Unavailable) return LrcSeedConclusion.Unavailable;
        if (get == LrcLibStatus.Found || search == LrcLibStatus.Found) return LrcSeedConclusion.Mismatch;
        return LrcSeedConclusion.NotFound;
    }
}
