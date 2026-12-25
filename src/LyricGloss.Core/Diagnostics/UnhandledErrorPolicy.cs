using System.Runtime.InteropServices;

namespace LyricGloss.Core.Diagnostics;

/// <summary>界面线程上冒出来一个没人接的异常，接下来怎么办。</summary>
public enum UnhandledErrorVerdict
{
    /// <summary>记一行日志，接着跑。</summary>
    Continue,

    /// <summary>收尾退出，并告诉用户为什么。只会给一次。</summary>
    Exit,

    /// <summary>已经在退了，这一个不用管。</summary>
    AlreadyExiting,
}

/// <summary>
/// 没人接的异常是放过去还是收尾退出。纯判断，不碰界面。
///
/// 放过去是对的默认：这是个常驻托盘的小工具，某一帧画错、某一次点击没处理好，不该让整个程序没掉
/// （没掉的时候 Apple Music 可能还藏在屏幕外）。但有三种情形放过去更糟：
/// <list type="bullet">
///   <item>**反复抛**：定时器每拍都抛，程序看着还在、其实什么都没干，日志被刷满。短时间里 <see cref="BurstCount"/> 次，
///         或者慢一点、但几分钟里 <see cref="SlowCount"/> 次；</item>
///   <item>**救不回来的**：内存不够、WPF 的渲染线程没了（之后每一帧都会抛，窗口再也不更新）；</item>
///   <item>**还没起来**：托盘图标都没有时放过去，留下的是一个看不见、也关不掉的进程。</item>
/// </list>
/// </summary>
public sealed class UnhandledErrorPolicy
{
    /// <summary>
    /// 看门狗 500ms 一跳、动效 30ms 一拍：每拍都抛的话几秒之内就到（前提是抛了还有下一拍，见界面那边的 <c>ErrorNet.Steady</c>）。
    /// 偶发的连着两三个（一次点击引出一串）到不了。
    /// </summary>
    public const int BurstCount = 8;
    public const long BurstMs = 10_000;

    /// <summary>几秒、十几秒一次的定时器每次都抛：上面那条看不出来。</summary>
    public const int SlowCount = 30;
    public const long SlowMs = 5 * 60_000;

    /// <summary>UCEERR_RENDERTHREADFAILURE：WPF 的渲染线程出错（显卡驱动重置、显存耗尽时见得到），之后不会自己恢复。</summary>
    private const int RenderThreadFailure = unchecked((int)0x88980406);

    private readonly Func<long> _clock;
    private readonly Queue<long> _recent = new();
    private bool _exiting;

    public UnhandledErrorPolicy(Func<long>? clock = null) => _clock = clock ?? (() => Environment.TickCount64);

    /// <param name="ready">程序已经起来了（托盘图标在，用户有地方退出）。</param>
    public UnhandledErrorVerdict Judge(Exception ex, bool ready)
    {
        if (_exiting) return UnhandledErrorVerdict.AlreadyExiting;

        var now = _clock();
        _recent.Enqueue(now);
        while (_recent.Count > 0 && now - _recent.Peek() > SlowMs) _recent.Dequeue();

        var burst = _recent.Count(at => now - at <= BurstMs) >= BurstCount;
        if (ready && !burst && _recent.Count < SlowCount && !IsHopeless(ex)) return UnhandledErrorVerdict.Continue;

        _exiting = true;
        return UnhandledErrorVerdict.Exit;
    }

    /// <summary>
    /// 进程本身已经不可信、不该接着跑的那几种。后台线程上「兜得住的一律兜住」的写法拿它当例外：
    /// <c>catch (Exception ex) when (!UnhandledErrorPolicy.IsFatal(ex))</c>。
    /// （栈溢出与访问冲突 .NET 根本不会交给 catch，写在这里只是说清楚意思。）
    /// </summary>
    public static bool IsFatal(Exception ex) =>
        ex is OutOfMemoryException or StackOverflowException or AccessViolationException;

    private static bool IsHopeless(Exception ex)
    {
        for (var at = ex; at is not null; at = at.InnerException)
        {
            if (IsFatal(at) || at is COMException { HResult: RenderThreadFailure }) return true;
        }

        return false;
    }
}
