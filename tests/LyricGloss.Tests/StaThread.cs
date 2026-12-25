using System.Runtime.ExceptionServices;
using System.Windows.Threading;

namespace LyricGloss.Tests;

/// <summary>
/// 在一条 STA 线程上跑一段 WPF 代码（xunit 默认 MTA，WPF 控件只能在 STA 线程上建），
/// 返回它抛出的异常，没抛为 null。
///
/// **超时要当失败，不能当通过。** 原来四份各抄一遍的辅助方法都是 <c>Join(超时)</c> 之后不看返回值：
/// 线程卡住（渲染死锁、弹了模态框、某个调用在没有消息泵的线程上永远等不到）时捕获的异常仍是 null，
/// 外层 <c>Assert.Null(error)</c> 照样绿 —— 里面的断言一条都没跑，只是整套测试莫名慢了一分钟。
///
/// **同一时刻只许一条 STA 线程碰 WPF，所以全进程一把锁。** xunit 按测试类并行跑，每个窗口测试类
/// 各起各的 STA 线程，于是好几个窗口同时在不同线程上 <c>InitializeComponent</c>。WPF 读 BAML 那一路
/// 有进程级共享、又不加锁的状态：程序集资源包里那个 <c>PackagePart</c> 的已打开流列表、
/// XAML 架构上下文里的属性缓存。实测 2026-09-29：Release 连跑约 40 遍，五遍里挂一遍，每次挂的测试都不一样 ——
/// <c>PackagePart.CleanUpRequestedStreamsList</c> 里 <c>List.RemoveAt</c> 越界 / 空引用，
/// 或者 <c>The given key 'SnapsToDevicePixels' / 'StrokeStartLineCap' was not present in the dictionary</c>。
/// 而且坏掉的是共享状态本身：一遍里只要挂了一次，之后这一遍所有的窗口构造全挂（有一遍挂了约 40 条）。
///
/// 为什么是锁、不是给测试类挂 <c>[Collection]</c>：碰 WPF 的测试类有十几个、分在七八个文件里，
/// 新加一个类忘了挂特性不会报错，只会让这套测试回到「偶尔红一下」；而要碰 WPF 就必须要一条 STA 线程，
/// 锁放在这里就一个都漏不掉。<c>StaThreadTests.别处不许自己起STA线程</c> 守着「不许在别处自己起 STA 线程」
/// （原来有五份手抄的：三个截图类、字体表、译文缩排）。
///
/// 锁拿在调用方线程上、围着「起线程 + 等它结束」，不拿在 STA 线程里：那条线程卡死超时的话，
/// 锁在 STA 线程里就永远还不回来，之后每个窗口测试都要白等满超时；拿在外面的话超时照样放手，
/// 那条卡住的线程还挂着（它本来就是一条失败），后面的测试照常跑。
/// </summary>
internal static class StaThread
{
    private static readonly object Gate = new();

    /// <summary>当前线程是不是本类起的 STA 线程。见 <see cref="Run"/> 里的重入处理。</summary>
    [ThreadStatic]
    private static bool _inside;

    public static Exception? Run(Action action, int timeoutSeconds = 60)
    {
        // 已经在本类起的 STA 线程上（辅助方法里又调了一次）：锁在外层调用方手里，这里再去拿
        // 就是自己等自己 —— 外层在 Join 这条线程，这条线程在等外层放锁，只能熬到超时。原地跑即可。
        if (_inside)
        {
            try
            {
                action();
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        lock (Gate)
        {
            Exception? captured = null;
            var thread = new Thread(() =>
            {
                _inside = true;
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    captured = ex;
                }

                // 线程结束之前把 Dispatcher 正常关掉：WPF 在那一刻才让输入法离开这条线程。不关的话第三方输入法
                // 塞进来的窗口一个都不还，后来的线程还越塞越多 —— 实测 2026-12-24 一遍攒到一千多个，
                // 几遍同时跑时有一遍报「窗口句柄用完了」（1158），之后所有建窗口的测试全红。
                // 程序本身只有一条界面线程，没有这个问题：反复开关设置窗 60 次句柄数不变。
                try
                {
                    Dispatcher.FromThread(Thread.CurrentThread)?.InvokeShutdown();
                }
                catch (Exception ex)
                {
                    captured ??= ex;
                }
            })
            {
                // 超时之后还挂着的那条线程不能把 testhost 拖着不退。
                IsBackground = true,
            };

            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            if (!thread.Join(TimeSpan.FromSeconds(timeoutSeconds)))
            {
                return new TimeoutException($"STA 线程 {timeoutSeconds} 秒内没有跑完，里面的断言没有执行");
            }

            return captured;
        }
    }

    /// <summary>
    /// 在 STA 线程上算一个值带回来；里面抛了就在调用方原样抛（保留原来的调用栈），超时抛 <see cref="TimeoutException"/>。
    /// 给那些「只是要在 STA 上量一个数」的测试用（字体表、排版缩字号）。
    /// </summary>
    public static T Call<T>(Func<T> func, int timeoutSeconds = 60)
    {
        T result = default!;
        var error = Run(() => result = func(), timeoutSeconds);
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
        return result;
    }
}
