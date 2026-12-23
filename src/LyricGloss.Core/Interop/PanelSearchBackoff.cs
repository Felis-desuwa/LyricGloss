namespace LyricGloss.Core.Interop;

/// <summary>
/// 找歌词面板的节流。
///
/// 找面板是对 Apple Music 整个窗口做一次 <c>TreeScope.Descendants</c> 的 UIA 搜索，
/// 是我们对它最重的一种调用，而它最需要做的时候恰恰是它最忙的时候：切歌时歌词视图被拆掉重建，
/// 面板矩形变空，原来是每一拍都重搜一遍。
///
/// 实测 2026-09-12：Apple Music 在屏幕外（假关闭）切歌，15:29:16 面板消失、17 秒回来、
/// 19 秒又消失，3 秒里我们搜了 3 次（146ms / 99ms / 244ms），下一拍起它再也没回过话，
/// 此后每一拍都在 UIA 里等满 120 秒超时，一直卡到被结束。**这是相关，不是因果** ——
/// 也可能是它自己在屏幕外切歌就会卡。但在它最脆弱的那一秒去翻它的整棵树不是好主意，
/// 所以面板刚消失时先等它重建完，搜不到再按 0.5 → 1 → 2 → 4 秒退避。
///
/// 换宿主不受影响：每个窗口各有一个节流器，主窗口的面板消失时迷你播放器那边照样立刻搜。
/// </summary>
public sealed class PanelSearchBackoff
{
    /// <summary>面板刚消失时先等这么久：让 Apple Music 把歌词视图重建完。</summary>
    public const long SettleMs = 500;

    /// <summary>搜不到时退避的上限。再长的话打开歌词页之后要等太久才接上。</summary>
    public const long MaxDelayMs = 4000;

    /// <summary>
    /// Apple Music 明说「这首没有歌词」时多久再看一次。
    ///
    /// 这时歌词页是开着的，只是这首没词 —— 切到下一首有词的歌时面板马上就会出来，
    /// 退避到 4 秒的话新歌开头那几句就没了。一秒一次只是沿固定路径看十几个节点。
    /// </summary>
    public const long UnavailableRecheckMs = 1000;

    private long _delayMs;
    private long _notBeforeMs;

    /// <summary>这一拍可不可以搜。</summary>
    public bool MayAttempt(long nowMs) => nowMs >= _notBeforeMs;

    /// <summary>下一次最早什么时候可以搜。测试用。</summary>
    public long NotBeforeMs => _notBeforeMs;

    public void OnFound()
    {
        _delayMs = 0;
        _notBeforeMs = 0;
    }

    public void OnMissing(long nowMs)
    {
        _delayMs = _delayMs <= 0 ? SettleMs : Math.Min(_delayMs * 2, MaxDelayMs);
        _notBeforeMs = nowMs + _delayMs;
    }

    /// <summary>面板不在，但 Apple Music 在那个位置写着「此歌曲的歌词不可用」。</summary>
    public void OnUnavailable(long nowMs)
    {
        _delayMs = UnavailableRecheckMs;
        _notBeforeMs = nowMs + UnavailableRecheckMs;
    }

    /// <summary>面板原本在、刚刚没了（矩形变空）。多半是切歌重建，先等一等。</summary>
    public void OnPanelLost(long nowMs)
    {
        _delayMs = SettleMs;
        _notBeforeMs = nowMs + SettleMs;
    }
}
