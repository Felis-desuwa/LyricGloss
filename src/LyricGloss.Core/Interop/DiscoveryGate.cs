namespace LyricGloss.Core.Interop;

/// <summary>
/// 什么时候重新枚举 Apple Music 的顶层窗口（<see cref="HostArbiter"/> 的 Discover —— 一次 UIA <c>FindAll</c>，
/// 要去问 Apple Music 的提供者）。拆出来是为了能按假时钟测：错了不报错，只会多问 Apple Music 几百次。
///
/// 三个来由：定时（<see cref="RediscoverInterval"/>）、手上一个宿主都没有、外部事件登记了一次（<see cref="Invalidate"/>）。
/// 不管哪个来由，两次之间至少隔 <see cref="MinGap"/>。
///
/// **原来「外部事件登记」是把上次枚举的时刻清成 MinValue**，于是那道 250ms 的闸对它永远放行：
/// 每一个窗口事件都引出一次枚举，而那时钩子还没按进程过滤，桌面上任何程序开关窗口都算（见 <see cref="WindowEventFilter"/>）。
/// 原注释写着「有这道闸，最坏也就每秒枚举四回」，代码并不是这样。现在登记只置一个待办标志，闸对它同样生效。
///
/// 线程：<see cref="Invalidate"/> 任何线程都能调；其余只在采集线程上调。
/// </summary>
public sealed class DiscoveryGate
{
    /// <summary>顶层窗口枚举的代价不低，没有外部事件提示时按这个间隔重新发现。</summary>
    public static readonly TimeSpan RediscoverInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 两次枚举之间的最小间隔。窗口事件再密（Apple Music 自己一阵弹出 / 收起几十个浮层也一样），
    /// 枚举最多每秒四回。
    /// </summary>
    public static readonly TimeSpan MinGap = TimeSpan.FromMilliseconds(250);

    private DateTimeOffset _last = DateTimeOffset.MinValue;
    private int _pending;

    /// <summary>有一次登记了、还没枚举的重新枚举。</summary>
    public bool IsPending => Volatile.Read(ref _pending) != 0;

    /// <summary>
    /// 外部事件（窗口显隐 / 销毁 / 最小化 / 前台）登记一次重新枚举。返回 true 表示这是从「没有待办」到「有待办」——
    /// 调用方只在这时才需要叫醒采集线程，已经登记过的再来多少次都不必再叫。
    /// </summary>
    public bool Invalidate() => Interlocked.Exchange(ref _pending, 1) == 0;

    /// <summary>这一拍要不要枚举（常规那一条）。</summary>
    public bool ShouldDiscover(DateTimeOffset now, bool noHosts)
    {
        var since = Since(now);
        return (since >= RediscoverInterval || noHosts || IsPending) && since >= MinGap;
    }

    /// <summary>现任刚失格、接班的窗口可能这一刻才出现：只要隔够了最小间隔就枚举。</summary>
    public bool MayDiscoverNow(DateTimeOffset now) => Since(now) >= MinGap;

    /// <summary>
    /// 距上次枚举多久。系统时间被往回校过（比上次还早）时当作早就隔够了 —— 否则往回校一小时，就一小时不枚举。
    /// </summary>
    private TimeSpan Since(DateTimeOffset now)
    {
        var since = now - _last;
        return since < TimeSpan.Zero ? TimeSpan.MaxValue : since;
    }

    /// <summary>
    /// 这一拍要枚举了（在 Discover **之前**调）：待办清掉 —— 枚举途中又来的事件会重新登记、下一次补上，不会被这一次吞掉。
    /// </summary>
    public void Discovering(DateTimeOffset now)
    {
        Volatile.Write(ref _pending, 0);
        _last = now;
    }

    /// <summary>有待办时还要等多久才能枚举（隔够最小间隔为止）；没有待办时为 null。采集线程按它定这一拍睡多久。</summary>
    public TimeSpan? PendingDueIn(DateTimeOffset now)
    {
        if (!IsPending) return null;

        var since = Since(now);
        return since >= MinGap ? TimeSpan.Zero : MinGap - since;
    }
}
