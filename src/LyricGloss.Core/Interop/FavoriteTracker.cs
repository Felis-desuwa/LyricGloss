namespace LyricGloss.Core.Interop;

/// <summary>读到的一次「喜爱」对歌词条上那颗星的影响。</summary>
public enum FavoriteApply
{
    /// <summary>采信了，显示的状态没变。</summary>
    Unchanged,

    /// <summary>采信了，显示的状态变了（Apple Music 里被改过、刚读到这首的、读不到了……）。</summary>
    Changed,

    /// <summary>点下去之后 Apple Music 画成了预期的样子：确认。</summary>
    Confirmed,

    /// <summary>点下去之后等满了确认时限它还是原样：当这一下没生效，退回它画着的样子。</summary>
    Reverted,

    /// <summary>点下去之后它还没画成新样子，还在确认时限里：先不信，稍后再读。</summary>
    Waiting,

    /// <summary>读到的是别的歌（顶栏还没换过来 / SMTC 还没报新曲目）：不采信，稍后再读。</summary>
    Stale,
}

/// <summary>
/// 歌词条上那颗「喜爱」星此刻该显示什么。纯状态机，不碰 UIA、不碰时钟（时刻由调用方传进来），可测。
///
/// 三条规则：
/// <list type="bullet">
///   <item>**读到的必须是此刻这首。** Apple Music 顶栏那块的名字是「曲名 + 空格 + 艺人 — 专辑」，以当前曲名开头才采信；
///         换歌那一瞬它或 SMTC 总有一个慢半拍，采信了就是把上一首的状态贴到这一首上。同一个对不上的名字持续
///         <see cref="StaleAcceptMs"/> 以上就认了 —— 那说明两边对曲名的写法本来就不同，而不是还在换。</item>
///   <item>**点了先翻。** 替用户点完要等 Apple Music 重画、再截图读回来，少说几百毫秒；让星先亮，
///         <see cref="ConfirmWindowMs"/> 里读到旧样子不算数（它还没画完），读到新样子算确认；
///         时限过了还是旧样子就退回它画着的样子（这一下没生效）。</item>
///   <item>**读不到就是读不到。** 最小化、迷你播放器、找不到那颗星：显示「读不到」，不猜，也不许点。</item>
/// </list>
/// </summary>
public sealed class FavoriteTracker
{
    /// <summary>点下去之后，最多等这么久它画成新样子。实测 1.5 秒内就画好了。</summary>
    public const long ConfirmWindowMs = 2500;

    /// <summary>同一个对不上曲名的顶栏名字持续这么久就认了。</summary>
    public const long StaleAcceptMs = 4000;

    private string _title = string.Empty;
    private FavoriteState? _expected;
    private long _expectedUntil;
    private long _toggledAt;
    private string _staleLcd = string.Empty;
    private long _staleSince;

    /// <summary>此刻该显示的状态。</summary>
    public FavoriteState Shown { get; private set; }

    /// <summary>点过、还在等确认。</summary>
    public bool Pending => _expected is not null;

    /// <summary>上一次确认离点下去过了多久（毫秒），日志用。</summary>
    public long LastConfirmMs { get; private set; }

    /// <summary>换歌了（或者歌词条刚接上）。<paramref name="title"/> 是 SMTC 报的曲名。</summary>
    public void TrackChanged(string? title)
    {
        _title = (title ?? string.Empty).Trim();
        Shown = FavoriteState.Unknown;
        _expected = null;
        _staleLcd = string.Empty;
    }

    /// <summary>用户点了星：状态先翻过去。读不到状态时不许点（不知道这一下是喜爱还是取消），返回 false。</summary>
    public bool BeginToggle(long nowMs)
    {
        if (Shown == FavoriteState.Unknown) return false;

        Shown = Shown == FavoriteState.Yes ? FavoriteState.No : FavoriteState.Yes;
        _expected = Shown;
        _expectedUntil = nowMs + ConfirmWindowMs;
        _toggledAt = nowMs;
        return true;
    }

    /// <summary>那一下没点出去（找不到星、UIA 失败）：翻回来。</summary>
    public void ToggleFailed()
    {
        if (_expected is null) return;
        Shown = Shown == FavoriteState.Yes ? FavoriteState.No : FavoriteState.Yes;
        _expected = null;
    }

    public FavoriteApply Apply(FavoriteReading reading, long nowMs)
    {
        if (reading.State == FavoriteState.Unknown)
        {
            _expected = null;
            return Set(FavoriteState.Unknown);
        }

        if (!Matches(reading.Lcd, nowMs)) return FavoriteApply.Stale;

        if (_expected is { } expected)
        {
            if (reading.State == expected)
            {
                _expected = null;
                LastConfirmMs = nowMs - _toggledAt;
                Shown = expected;
                return FavoriteApply.Confirmed;
            }

            if (nowMs < _expectedUntil) return FavoriteApply.Waiting;

            _expected = null;
            Shown = reading.State;
            return FavoriteApply.Reverted;
        }

        return Set(reading.State);
    }

    private FavoriteApply Set(FavoriteState state)
    {
        if (Shown == state) return FavoriteApply.Unchanged;
        Shown = state;
        return FavoriteApply.Changed;
    }

    private bool Matches(string lcd, long nowMs)
    {
        var name = (lcd ?? string.Empty).Trim();
        if (_title.Length == 0) return true;
        if (name.StartsWith(_title, StringComparison.OrdinalIgnoreCase))
        {
            _staleLcd = string.Empty;
            return true;
        }

        if (name.Length == 0) return false;
        if (!string.Equals(name, _staleLcd, StringComparison.Ordinal))
        {
            _staleLcd = name;
            _staleSince = nowMs;
            return false;
        }

        return nowMs - _staleSince >= StaleAcceptMs;
    }
}
