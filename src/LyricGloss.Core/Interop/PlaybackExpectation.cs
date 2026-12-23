namespace LyricGloss.Core.Interop;

/// <summary><see cref="PlaybackExpectation.Judge"/> 的结论。</summary>
public enum PlaybackVerdict
{
    /// <summary>没有在等什么：照 SMTC 报的算。</summary>
    Accept,

    /// <summary>SMTC 报的就是我们等的那个状态：确认，照它算，不再等了。</summary>
    Confirmed,

    /// <summary>还在等，SMTC 报的是命令之前的旧状态：不采信，保持我们翻过去的那个。</summary>
    Stale,

    /// <summary>等太久了，SMTC 还是旧状态：当命令没生效，照它算。</summary>
    Expired,
}

/// <summary>
/// 按了播放 / 暂停之后，先按命令把状态翻过去，等 Apple Music 的 SMTC 追上来。
///
/// **为什么要先翻。** 实测 2026-09-23：点歌词条的播放键，Apple Music 当场就停了（用户确认「音乐当场就停了，
/// 只是歌词条慢」），`TryTogglePlayPauseAsync` 1ms 返回 true，而 SMTC 报的播放状态**过了 10 秒**才变成 Paused
/// （每秒轮询一次，这 10 秒里读到的一直是 Playing）。只照 SMTC 的话，歌词条的播放键、纯音乐动效、
/// 离线推算的歌词位置全都晚 10 秒，用户看到的就是「按了没反应」。在 Apple Music 自己的界面上点暂停 / 播放时
/// SMTC 是当场报的（同一次日志里 47ms 内跟上），慢的只是从外面发过去的命令。
///
/// 所以只在**我们自己发了命令、而且 Apple Music 接受了**之后才先翻；等不到确认就退回去 ——
/// Apple Music 接受了却没照做（比如它正卡着）时，界面不能一直停在一个假状态上。
/// 单独成类是为了能测：错了都不报错，只会让播放键翻来翻去。
/// </summary>
public sealed class PlaybackExpectation
{
    /// <summary>最多等多久（毫秒）。实测晚了 10 秒，留一点余量。</summary>
    public const long WindowMs = 12_000;

    private bool? _expected;
    private long _since;
    private long _until;

    /// <summary>正在等的那个状态；没在等时为 null。</summary>
    public bool? Expected => _expected;

    /// <summary>从发命令到确认 / 放弃，等了多久（毫秒）。只在 <see cref="Judge"/> 返回确认或放弃之后有意义。</summary>
    public long LastWaitMs { get; private set; }

    /// <summary>发了命令、Apple Music 接受了：从现在起等它报 <paramref name="playing"/>。再按一次就重新等。</summary>
    public void Expect(bool playing, long nowMs)
    {
        _expected = playing;
        _since = nowMs;
        _until = nowMs + WindowMs;
    }

    /// <summary>SMTC 报了一个状态，这回该不该采信。</summary>
    public PlaybackVerdict Judge(bool reportedPlaying, long nowMs)
    {
        if (_expected is not { } expected) return PlaybackVerdict.Accept;

        if (reportedPlaying == expected)
        {
            LastWaitMs = nowMs - _since;
            _expected = null;
            return PlaybackVerdict.Confirmed;
        }

        if (nowMs < _until) return PlaybackVerdict.Stale;

        LastWaitMs = nowMs - _since;
        _expected = null;
        return PlaybackVerdict.Expired;
    }

    /// <summary>换了会话、会话没了：不再等。</summary>
    public void Clear() => _expected = null;
}
