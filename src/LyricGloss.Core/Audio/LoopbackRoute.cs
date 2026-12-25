using LyricGloss.Core.Diagnostics;

namespace LyricGloss.Core.Audio;

/// <summary>
/// 环回分给某一个消费方的那一路是开着还是停了。样本每 10 毫秒来一批，一直出错的那一路接着喂没有意义，
/// 只会每批抛一次、白花 CPU。
///
/// 停掉记在这里、不去置空 hub 上的引用：控制器每拍都会把引用重新赋一遍，置空了下一拍又回来。
/// 消费方摘下再接上（暂停、关开关再打开）、或者换了一个，就再给一次机会。
/// </summary>
internal sealed class LoopbackRoute
{
    /// <summary>
    /// 出错一次加这么多、好一次减一，到 <see cref="StopAt"/> 就停。连着错是 20 批（约 0.2 秒）；
    /// 错一批好一批也会停；五批里错不到一批的不停 —— 那多半是某段声音触发的，停掉整个功能更亏。
    /// </summary>
    private const int PerFailure = 4;
    private const int StopAt = 80;

    private readonly string _channel;
    private readonly string _name;
    private object? _consumer;
    private int _score;
    private volatile bool _stopped;

    public LoopbackRoute(string channel, string name)
    {
        _channel = channel;
        _name = name;
    }

    /// <summary>还收样本。</summary>
    public bool Open => !_stopped;

    /// <summary>
    /// 消费方换成了谁（null = 摘下）。每拍都会调，同一个就什么都不做。
    /// 委托按相等比：同一个方法每次转成的委托是不同的对象。
    /// </summary>
    public void Attach(object? consumer)
    {
        if (Equals(_consumer, consumer)) return;
        _consumer = consumer;
        Volatile.Write(ref _score, 0);
        _stopped = false;
    }

    /// <summary>这一批处理好了。在捕获线程上调。</summary>
    public void Fine()
    {
        if (_score > 0) _score--;
    }

    /// <summary>这一批抛了。在捕获线程上调。</summary>
    public void Failed(Exception ex)
    {
        Log.WriteDeduped(_channel, $"{_name} 处理样本失败：{ExceptionDigest.Describe(ex)}");

        _score += PerFailure;
        if (_score < StopAt) return;

        _stopped = true;
        Log.Write($"{_channel} {_name} 一直出错，停掉这一路（另外两路照常）；暂停再放、或者关掉开关再打开会重试");
    }
}

/// <summary>
/// 捕获线程起来之后又因为异常退出了几次。活得够久的不算「连着」：那是偶发的，重开就好。
/// </summary>
internal sealed class LoopbackCrashes
{
    /// <summary>连着这么多次一开就出错，这次运行里不再开。</summary>
    public const int Limit = 5;

    /// <summary>活过这么久就当这一次是好的，从头数。</summary>
    private const long HealthyMs = 30_000;

    private int _count;

    /// <param name="livedMs">这条线程从起来到出错活了多久。</param>
    /// <returns>该放弃了。</returns>
    public bool GiveUpAfter(long livedMs)
    {
        if (livedMs >= HealthyMs) Interlocked.Exchange(ref _count, 0);
        return Interlocked.Increment(ref _count) >= Limit;
    }
}
