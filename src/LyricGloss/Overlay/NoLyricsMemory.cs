using LyricGloss.Core.Interop;

namespace LyricGloss.Overlay;

/// <summary>
/// 记住 Apple Music 说过「此歌曲的歌词不可用」的那几首，歌词条拿它顶替「这首还没听过」那句提示。
///
/// 没歌词的歌照搬 Apple Music 的那句话，代替「这首还没听过」那条提示，不是代替歌词。
/// 没词的歌永远不会有档案，原来那句「开着歌词页放一遍就有了」是在叫用户做一件做不成的事。
///
/// 单独成类是为了能测，错了都不报错：
/// <list type="bullet">
///   <item>把上一首的结论安到这一首头上 —— 有词的歌开头挂着一句「歌词不可用」。
///         所以结论必须是**切到这首之后**、再过 <see cref="SettleMs"/> 才亲眼看到的
///         （面板搜索有退避，手上那句可能是切歌前看的；切歌那一下 Apple Music 也还没换完）；</item>
///   <item>记住了就不放 —— Apple Music 后来给这首补了歌词，这边还一直说没有。
///         所以实时链路一读到这首的歌词行就忘掉（<see cref="ForgetCurrent"/>）。</item>
/// </list>
/// 只在进程里记，不落盘：失败的结论不该比这次运行活得更久。
/// </summary>
internal sealed class NoLyricsMemory
{
    /// <summary>切到这首之后，要过这么久看到的「没有歌词」才算这首的。</summary>
    public const long SettleMs = 1000;

    private readonly Dictionary<string, string> _notices = new(StringComparer.Ordinal);
    private string _currentKey = string.Empty;
    private long _currentSinceMs;

    /// <summary>此刻在放的是哪首。每次用之前先报一下，换歌的时刻就是第一次报到新歌的那一刻。</summary>
    public void Track(TrackInfo track, long nowMs)
    {
        var key = KeyOf(track);
        if (string.Equals(key, _currentKey, StringComparison.Ordinal)) return;

        _currentKey = key;
        _currentSinceMs = nowMs;
    }

    /// <summary>
    /// 采集那边说歌词页上写着没有歌词。返回 true 表示这是**新**记下的（写日志用）。
    /// </summary>
    /// <param name="observedMs">那句话是什么时候亲眼确认的，与 <see cref="Track"/> 用同一个时钟。</param>
    public bool Observe(string notice, long observedMs)
    {
        if (_currentKey.Length == 0 || notice.Length == 0) return false;
        if (observedMs < _currentSinceMs + SettleMs) return false;

        var fresh = !_notices.ContainsKey(_currentKey);
        _notices[_currentKey] = notice;
        return fresh;
    }

    /// <summary>实时链路读到了这首的歌词行：它有词。</summary>
    public void ForgetCurrent()
    {
        if (_currentKey.Length > 0) _notices.Remove(_currentKey);
    }

    /// <summary>这首 Apple Music 说过没有歌词的话，就是它那句原话；否则空串。</summary>
    public string CurrentNotice =>
        _notices.TryGetValue(_currentKey, out var notice) ? notice : string.Empty;

    /// <summary>
    /// 只用曲名 + 艺人。专辑与时长都不要：SMTC 的时长换歌时会晚到（见 <c>SmtcWatcher</c>），
    /// 拿它当键的话同一首会先后变成两个键。
    /// </summary>
    private static string KeyOf(TrackInfo track) =>
        track.IsEmpty ? string.Empty : $"{track.Title}{track.Artist}";
}
