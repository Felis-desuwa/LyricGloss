namespace LyricGloss.Core.Discord;

/// <summary>
/// 往 Discord 发状态的节流。纯算术，时刻由调用方给（测试里是假的钟）。
///
/// 两条：
/// <list type="bullet">
///   <item>任意 <see cref="WindowMs"/> 毫秒里最多发 <see cref="MaxPerWindow"/> 次。这是 Discord 自己写在 Game SDK 文档里的限额
///   （UpdateActivity「5 次 / 20 秒」）；IPC 这一路它没写，超了会发生什么也没写，所以按那个数守着，不去试。</item>
///   <item>只换了一句歌词（<see cref="DiscordChange.Text"/>）时，离上一次发送至少 <see cref="TextGapMs"/> 毫秒。
///   一句歌词三四秒，照它的节奏发就是每 20 秒五次、把额度吃光 —— 那时候换歌、暂停要排到窗口滚过去才发得出去。
///   隔 5 秒发一次，歌词最多占 4 次。中间那几句被跳过：封面悬停文字晚几秒，只滞后、不抢跑。</item>
///   <item>窗口里已经有 <see cref="MaxPerWindow"/> − 1 次时，最后那一次只给要紧的变化（换歌、暂停、拖进度），歌词等窗口滚过去。
///   光靠上一条留不住：新歌开头常是三次要紧的（第一份、封面晚到、补上终点），再来两句歌词就满了，
///   接着换歌要等七八秒，Discord 上一直挂着上一首（代码审查查出来的）。</item>
/// </list>
/// </summary>
public sealed class DiscordRateLimiter
{
    public const long WindowMs = 20_000;
    public const int MaxPerWindow = 5;
    public const long TextGapMs = 5_000;

    private readonly Queue<long> _sent = new();

    /// <summary>最早什么时候能发（≥ <paramref name="nowMs"/>）。</summary>
    public long NextAllowedMs(long nowMs, DiscordChange change)
    {
        Prune(nowMs);

        var next = nowMs;
        if (_sent.Count >= MaxPerWindow) next = Math.Max(next, _sent.Peek() + WindowMs);
        if (change == DiscordChange.Text && _sent.Count > 0) next = Math.Max(next, LastSentMs + TextGapMs);
        if (change == DiscordChange.Text && _sent.Count >= MaxPerWindow - 1) next = Math.Max(next, _sent.Peek() + WindowMs);
        return next;
    }

    /// <summary>发出去了一次。</summary>
    public void Record(long nowMs)
    {
        Prune(nowMs);
        _sent.Enqueue(nowMs);
        LastSentMs = nowMs;
    }

    /// <summary>
    /// 上一次发送的时刻。断线重连时**不清**节流记录：重连可能就在几秒之内，Discord 的额度按什么算（连接、进程还是账号）没写，
    /// 按最严的那种守。
    /// </summary>
    public long LastSentMs { get; private set; } = long.MinValue / 2;

    private void Prune(long nowMs)
    {
        while (_sent.Count > 0 && nowMs - _sent.Peek() >= WindowMs) _sent.Dequeue();
    }
}
