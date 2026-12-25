using LyricGloss.Core.Interop;

namespace LyricGloss.Core.Discord;

/// <summary>
/// Discord 状态卡上「此刻这一句」记在手上的那一份：显示链路报上来就记，换歌、跳转作废，久不再报就扔。
/// 纯状态 + 外面给的钟（控制器用 <see cref="Environment.TickCount64"/>，测试用假的），只在 UI 线程上用。
///
/// 规矩只有一条：**只滞后、不抢跑**。宁可悬停文字退回专辑名几秒，也不挂一句这一遍还没唱到的。
/// </summary>
public sealed class DiscordLineMemory
{
    /// <summary>
    /// 记下的那一句多久没再出现就不用了（悬停文字退回专辑名）。歌词条模式下停住的那一句每一拍都会重新报一次，
    /// 所以这只挡「显示链路停了」的情形：叠加层模式下歌词页关了、Apple Music 卡住了。
    /// 暂停时不算时间 —— 但只给暂停那一刻还没过期的续命，过期了就扔掉。
    /// </summary>
    public const long StaleMs = 10_000;

    /// <summary>
    /// 换歌、跳转之后这么久里，报上来的那一句不信：歌词页上可能还是上一首（或跳之前那一句）的高亮
    /// （Apple Music 重建面板、滚过去要几百毫秒），而帧上的曲目已经是新的。晚一点只是滞后。
    /// </summary>
    public const long BlockAfterResetMs = 1_500;

    private TrackInfo _track = TrackInfo.Unknown;
    private string _text = string.Empty;
    private long _at;
    private long _blockedUntil = long.MinValue;

    /// <summary>
    /// 显示链路报「此刻显示的那一句原文」。空的不覆盖手上那一句 —— 句间、判不出高亮时停在刚唱过的那句（只滞后）。
    /// </summary>
    public void Note(TrackInfo track, string? original, long nowMs)
    {
        if (string.IsNullOrWhiteSpace(original) || track.IsEmpty) return;
        if (nowMs < _blockedUntil) return;

        _track = track;
        _text = original;
        _at = nowMs;
    }

    /// <summary>
    /// 换歌、跳转：手上那一句作废，接下来 <see cref="BlockAfterResetMs"/> 里报上来的也不信。
    /// 跳转也要清：往回拖、按「上一首」从头重放、单曲循环回到开头时曲目没变，不清的话 Discord 上 0:03 的进度配着第 30 句。
    /// </summary>
    public void Forget(long nowMs)
    {
        Clear();
        _blockedUntil = nowMs + BlockAfterResetMs;
    }

    /// <summary>扔掉手上那一句（不挡之后报上来的）。</summary>
    public void Clear()
    {
        _text = string.Empty;
        _track = TrackInfo.Unknown;
    }

    /// <summary>
    /// 这一拍要挂到 Discord 上的那一句；没有 / 不是这一首的 / 过期了返回 null。过期的当场扔掉。
    /// 暂停时还没过期的那一句不过期（歌词条上它也一直停在那儿）；暂停那一刻已经过期的不会被续回来。
    /// </summary>
    public string? Current(TrackInfo track, bool playing, long nowMs)
    {
        if (_text.Length == 0 || !_track.SameTrackAs(track)) return null;

        if (nowMs - _at > StaleMs)
        {
            Clear();
            return null;
        }

        if (!playing) _at = nowMs;
        return _text;
    }
}

/// <summary>
/// 暂停满一分钟就把 Discord 上那张卡撤掉，接着放再挂回去。纯状态 + 外面给的钟，只在 UI 线程上用。
///
/// 只认「在不在放」，不看是哪一首：暂停着切歌、Apple Music 关掉又打开（还没点播放）都不重新计时 ——
/// 不然人早就不听了，卡片又冒出来一分钟。
/// </summary>
public sealed class DiscordPauseTimer
{
    public const long HideAfterMs = 60_000;

    private long? _pausedAt;

    /// <summary>暂停够久了，Discord 上不显示。</summary>
    public bool Hidden { get; private set; }

    /// <summary>每拍调一次，返回 <see cref="Hidden"/>。</summary>
    public bool Update(bool playing, long nowMs)
    {
        if (playing)
        {
            Reset();
            return false;
        }

        _pausedAt ??= nowMs;
        return Hidden = nowMs - _pausedAt.Value >= HideAfterMs;
    }

    /// <summary>从头计时（功能关掉时）。</summary>
    public void Reset()
    {
        _pausedAt = null;
        Hidden = false;
    }
}

/// <summary>Discord 那一路几个「什么时候」的判断（纯函数，控制器每 500ms 问一次）。</summary>
public static class DiscordPresenceTiming
{
    /// <summary>
    /// 换歌之后等封面查询与时长最多这么久，再发第一份。不等的话一首新歌要连发三次（先没封面、再有封面、再补上终点），
    /// 吃掉三次额度；等的这一两秒 Discord 上还是上一首 —— 滞后的一侧。
    /// </summary>
    public const long SettleMs = 2_500;

    /// <summary>
    /// 换歌之后等时长定下来再去查封面，最多等这么久。SMTC 换歌后 1–2 秒里时长是 0（1.5 秒时补采一次），
    /// 拿 0 去查的话「按时长挑版本」那一段整个用不上（同名的现场版 / 专辑版只能取搜索排第一的），而结论按本次运行记住、不再重挑。
    /// </summary>
    public const long CoverWaitForDurationMs = 1_500;

    /// <summary>
    /// 要不要用封面（也就是要不要去 Apple 查）：开关开着，而且**此刻连着 Discord**。
    /// Discord 没开、应用 ID 不对时查到了也显示不出来，等于每换一首就白白把曲名艺人发给 Apple（代码审查查出来的）；
    /// 连上之后当场补查正在放的这首。
    /// </summary>
    public static bool WantsCover(bool coverSetting, DiscordLinkState state) =>
        coverSetting && state == DiscordLinkState.Connected;

    /// <summary>这一拍该不该发起封面查询。</summary>
    /// <param name="sinceTrackMs">看见这首歌之后过了多久。</param>
    public static bool ShouldLookUpCover(
        bool wantsCover, bool pending, long nowMs, long retryAtMs, AppleCatalogStatus? status, TimeSpan duration, long sinceTrackMs) =>
        wantsCover
        && !pending
        && nowMs >= retryAtMs
        && (status is null or AppleCatalogStatus.Unavailable)
        && (duration > TimeSpan.Zero || sinceTrackMs >= CoverWaitForDurationMs);

    /// <summary>
    /// 换歌之后这一拍先别发：封面还没有结论（在查、或者在等时长再查），或者在放而时长还没定下来（SMTC 换歌后 1–2 秒里时长是 0）。
    /// 最多等 <see cref="SettleMs"/>。
    /// </summary>
    public static bool IsSettling(
        long sinceTrackMs, bool wantsCover, bool pending, AppleCatalogStatus? status, bool playing, TimeSpan duration) =>
        sinceTrackMs < SettleMs
        && ((wantsCover && (pending || status is null)) || (playing && duration <= TimeSpan.Zero));

    /// <summary>
    /// 设置页那一行报什么。刚打开、或者刚换歌在等封面与时长（最多 2.5 秒）时还没交出任何东西，客户端报的是「没东西要显示」：
    /// 有歌在放就说「正在连」，不说「此刻没在放歌」—— 那正是用户盯着看它灵不灵的时候（代码审查查出来的）。
    /// </summary>
    /// <param name="hasClientId">填了应用 ID 没有：没填就不连，那一行要说清楚差的是这个，不是 Discord 没开。</param>
    /// <param name="pausedOut">暂停太久、卡片撤掉了（<see cref="DiscordPauseTimer"/>）：连着也说「没在放歌，不显示」，不说「正在连」。</param>
    public static DiscordLinkState Reported(
        DiscordLinkState state, bool featureOn, bool hasClientId, bool hasTrack, bool pausedOut = false) =>
        featureOn && !hasClientId ? DiscordLinkState.NeedsClientId
        : pausedOut && featureOn && state is DiscordLinkState.Idle or DiscordLinkState.Connected ? DiscordLinkState.Idle
        : state == DiscordLinkState.Idle && featureOn && hasTrack ? DiscordLinkState.Connecting
        : state;
}
