using LyricGloss.Core.Interop;

namespace LyricGloss.Core.Lyrics;

/// <summary>
/// 「此刻放的是这首歌」与「歌词页上是这份歌词」说的是不是同一首。
///
/// 两边各走各的：歌名、时长来自系统媒体接口（SMTC，最慢一秒才轮询到），歌词来自歌词页（UIA）。
/// 换歌那一瞬总有一边先换，这时把两边凑成一对存下来，就是把一首歌的词记到另一首名下 ——
/// 实测 2026-10-04：一首 243 秒的歌名下存进了另一首（211 秒）的 45 行歌词，一秒后才存进自己的 65 行。
/// 关着歌词页放前一首时，歌词条整首都是别的歌。
///
/// 所以归档、刷新「最近确认过」、拿歌名去问 lrclib 之前，都要先在这里站稳：
/// <list type="bullet">
///   <item>**两边都换了**（或者还没有上一对）：连着看到同一对 <see cref="FreshMs"/>；</item>
///   <item>**只换了一边**：要站 <see cref="HalfChangedMs"/>。换歌换到一半就是这个样子；
///   主窗口换到迷你播放器（同一首、两份行数不同的排版）也是这个样子，那时只是晚一会儿归档。
///   连着切两首时，「两边和上一对都不一样」也可能是只换了一半（歌名已经是第三首，歌词还停在第二首），
///   所以还要数各自换了几次、最后一次隔了多久，见 <see cref="NeededMs"/>；</item>
///   <item>**这次运行里确认过的一对**：当场算数。单曲循环、切回上一首、在两个窗口之间来回，都不用重新等。</item>
/// </list>
///
/// 只算**在放的时间**：暂停着切歌时，歌词页什么时候跟上没量过，钟走着就可能把旧歌词站成新歌的。
/// 看不见歌词（歌词页关了、最小化）超过 <see cref="MaxGapMs"/> 就从头算。
///
/// 纯逻辑、不读时钟，只在 UI 线程上用。错了不会报错，只会在几天之后显示别的歌，所以单独拆出来测。
/// </summary>
public sealed class TrackLyricPairing
{
    /// <summary>两边都换了时要站多久。上面那次实测里歌词页晚了约 1 秒，歌名那一侧最慢也是一秒轮询到。</summary>
    public const long FreshMs = 3_000;

    /// <summary>
    /// 只换了一边时要站多久。SMTC 有过晚约 10 秒才报的记录（从外面按暂停时的播放状态），取比它长的。
    /// 等久了只是晚一点归档，等短了是存错。
    /// </summary>
    public const long HalfChangedMs = 12_000;

    /// <summary>两次看到之间超过它就不算连续。采集常态 200ms 一拍，没有歌词面板时 1 秒一拍。</summary>
    public const long MaxGapMs = 2_000;

    private readonly HashSet<Pair> _confirmed = [];
    private Pair _settled;
    private Pair _candidate;
    private long _heldMs;
    private long _seenAtMs;

    // 从上一次站稳起，两边各换了几次、最后一次换是什么时候。
    // 时刻按**在放的累计时间**记：暂停多久都不算「隔了很久」，否则暂停着切歌的那一首要多等。
    private string _trackKey = string.Empty;
    private string _fingerprint = string.Empty;
    private int _trackChanges;
    private int _fingerprintChanges;
    private long _trackChangedAt;
    private long _fingerprintChangedAt;
    private long _playedMs;
    private long _clockAtMs;

    private readonly record struct Pair(string TrackKey, string Fingerprint);

    /// <summary>
    /// 只看歌名。手上没有歌词的那些拍子也要调：中间隔着一首没有歌词的歌时，歌名换过这件事只有这里看得见。
    /// 不能拿空指纹去喂 <see cref="Observe"/> 代替，那会把正在计的时清掉。
    /// </summary>
    public void SeeTrack(TrackInfo track, bool playing, long nowMs)
    {
        if (playing) _playedMs += Math.Clamp(nowMs - _clockAtMs, 0, MaxGapMs);
        _clockAtMs = nowMs;

        if (!track.IsEmpty) Note(TrackIdentity.KeyFor(track.Title, track.Artist), ref _trackKey, ref _trackChanges, ref _trackChangedAt);
    }

    private void Note(string value, ref string last, ref int changes, ref long changedAt)
    {
        if (string.Equals(value, last, StringComparison.Ordinal)) return;
        last = value;
        changes++;
        changedAt = _playedMs;
    }

    /// <summary>
    /// 看到一次。每一拍都要喂（不管这一拍要不要归档），它靠连续看到来计时。
    /// </summary>
    /// <param name="playing">此刻在不在放。</param>
    /// <param name="nowMs">单调的毫秒时钟。</param>
    /// <returns>这一对可以当真了。</returns>
    public bool Observe(TrackInfo track, string fingerprint, bool playing, long nowMs)
    {
        SeeTrack(track, playing, nowMs);
        if (fingerprint.Length > 0) Note(fingerprint, ref _fingerprint, ref _fingerprintChanges, ref _fingerprintChangedAt);

        if (track.IsEmpty || fingerprint.Length == 0)
        {
            _candidate = default;
            _heldMs = 0;
            return false;
        }

        var pair = new Pair(TrackIdentity.KeyFor(track.Title, track.Artist), fingerprint);
        var gap = nowMs - _seenAtMs;
        _seenAtMs = nowMs;

        if (pair != _candidate || gap < 0 || gap > MaxGapMs)
        {
            _candidate = pair;
            _heldMs = 0;
        }
        else if (playing)
        {
            _heldMs += gap;
        }

        if (!_confirmed.Contains(pair))
        {
            if (_heldMs < NeededMs(pair)) return false;
            _confirmed.Add(pair);
        }

        _settled = pair;
        _trackChanges = 0;
        _fingerprintChanges = 0;
        return true;
    }

    /// <summary>
    /// 换到一半的样子有三种，都要站久一点：
    /// 有一边还是上一对的；两边换的次数不一样（切了两首，一边跟上了两次、另一边只跟上一次）；
    /// 两边最后一次换隔得太久（中间夹着一首没有歌词的歌，次数恰好凑成一样）。
    /// 正常换一首歌是两边各换一次、前后差几秒，只等 <see cref="FreshMs"/>。
    /// 前一首没有歌词的话，歌名会多换一次，那一首也多等一会儿 —— 和切了两首分不开，宁可晚归档。
    /// </summary>
    private long NeededMs(Pair pair)
    {
        if (string.Equals(pair.TrackKey, _settled.TrackKey, StringComparison.Ordinal)
            || string.Equals(pair.Fingerprint, _settled.Fingerprint, StringComparison.Ordinal))
        {
            return HalfChangedMs;
        }

        // 这次运行里还没站稳过一对：没有「上一首」可混，程序刚启动时两边本来就不是一起出现的。
        if (_settled == default) return FreshMs;

        return _trackChanges != _fingerprintChanges || Math.Abs(_trackChangedAt - _fingerprintChangedAt) > HalfChangedMs
            ? HalfChangedMs
            : FreshMs;
    }

    /// <summary>
    /// 去重表用的键：同一份歌词挂在两首歌名下是两回事。原来归档与问 lrclib 都只按指纹去重 ——
    /// 换歌那一瞬按错的歌名处理过一次之后，轮到对的歌名时就被当成「已经做过了」，这次运行里再也纠正不回来。
    /// </summary>
    public static string KeyFor(TrackInfo track, string fingerprint) =>
        TrackIdentity.KeyFor(track.Title, track.Artist) + '\u0002' + fingerprint;
}
