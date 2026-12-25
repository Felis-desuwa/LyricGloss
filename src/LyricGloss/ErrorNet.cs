using System.Windows.Threading;
using LyricGloss.Core.Diagnostics;
using Forms = System.Windows.Forms;

namespace LyricGloss;

/// <summary>
/// 没人接的异常的总兜底：四个入口都接到这里，怎么办由 <see cref="UnhandledErrorPolicy"/> 定。
///
/// <list type="bullet">
///   <item>WPF 的消息循环（<see cref="Dispatcher.UnhandledException"/>）：定时器、按钮、BeginInvoke 投过来的活；</item>
///   <item>WinForms 的（<see cref="Forms.Application.ThreadException"/>）：托盘菜单与托盘图标。它们的异常 WinForms 自己先接走，
///         到不了上面那一个；不挂的话弹的是框架自带的「继续 / 退出」对话框，里面是整段堆栈；</item>
///   <item>别的线程（<see cref="AppDomain.UnhandledException"/>）：进程一定会没，只来得及做最少的事；</item>
///   <item>没人等的 Task：.NET 本来就不会因此退出，只是记一行，否则后台的失败谁也不知道。</item>
/// </list>
///
/// **一直走着的定时器不能只靠它**：WPF 在 Tick 返回之后才排下一拍，异常越过了那一步，那条定时器就再也不响了
/// （<c>IsEnabled</c> 还是 true，再 <c>Start</c> 也没用）。那些定时器的 Tick 一律包一层 <see cref="Steady"/>。
///
/// 日志里只有类型与方法名（<see cref="ExceptionDigest"/>）。兜底自己不许再抛。
/// </summary>
internal sealed class ErrorNet
{
    /// <summary>别的线程上出了事、进程马上要没掉时，留给「把 Apple Music 挪回来」的时间。</summary>
    private const int RescueMs = 2000;

    private readonly UnhandledErrorPolicy _policy;
    private readonly Func<bool> _ready;
    private readonly Action _exit;
    private readonly Action _rescue;

    /// <param name="ready">程序起来了、也还没在退（见 <see cref="UnhandledErrorPolicy.Judge"/>）。</param>
    /// <param name="exit">收尾退出，在界面线程上调，只调一次。</param>
    /// <param name="rescue">进程要没了，把藏着的窗口挪回来。在另一条线程上调。</param>
    public ErrorNet(UnhandledErrorPolicy policy, Func<bool> ready, Action exit, Action rescue)
    {
        _policy = policy;
        _ready = ready;
        _exit = exit;
        _rescue = rescue;
    }

    /// <summary>当值的那一个的 <see cref="OnUi"/>。没挂（测试里）是 null，异常照原样往上走。</summary>
    private static Func<Exception, bool>? _onDuty;

    /// <summary>
    /// 一直走着的定时器的 Tick：这一拍抛了照样有下一拍，要不要收尾退出由同一本账定。
    ///
    /// 不包的话，抛一次就永远停住，而程序看着还在 —— 看门狗停了，Discord 上一直挂着那首歌、环回捕获不再跟着播放起停；
    /// 「短时间里反复抛就退出」也永远数不到第二次。先 <c>Stop</c> 再干活的一次性定时器不用包。
    /// </summary>
    public static EventHandler Steady(Action tick) => (_, _) => RunTick(tick, _onDuty);

    internal static void RunTick(Action tick, Func<Exception, bool>? onDuty)
    {
        try
        {
            tick();
        }
        catch (Exception ex)
        {
            if (onDuty?.Invoke(ex) != true) throw;
        }
    }

    /// <summary>在界面线程上调（WinForms 那一个是按线程记的）。</summary>
    public void Attach(Dispatcher dispatcher)
    {
        _onDuty = OnUi;
        Attach(dispatcher, handler => Forms.Application.ThreadException += handler);
    }

    /// <param name="toForms">
    /// 把处理函数交给 WinForms。测试里换成只记账的：真让 WinForms 的消息循环去抛，哪天没接上，
    /// 弹出来的就是上面说的那个对话框 —— 弹在正在用电脑的人面前，测试进程还一直挂着等人点。
    /// </param>
    internal void Attach(Dispatcher dispatcher, Action<ThreadExceptionEventHandler> toForms)
    {
        dispatcher.UnhandledException += (_, e) => e.Handled = OnUi(e.Exception);
        toForms((_, e) => OnUi(e.Exception));
        AppDomain.CurrentDomain.UnhandledException += (_, e) => OnProcess(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            OnTask(e.Exception);
            e.SetObserved();
        };
    }

    /// <returns>异常算处理过了。兜底自己出了错才是 false：那就让它照原样往上走。</returns>
    internal bool OnUi(Exception ex)
    {
        try
        {
            var verdict = _policy.Judge(ex, _ready());
            if (verdict == UnhandledErrorVerdict.AlreadyExiting) return true;

            // 每拍都抛的那种内容一样，去重通道会合成「共重复 N 次」。
            Log.WriteDeduped("[异常]", "界面线程上没人接的异常：" + ExceptionDigest.Describe(ex));
            if (verdict != UnhandledErrorVerdict.Exit) return true;

            Log.Write("[异常] 没法继续了，收尾退出");
            _exit();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal void OnProcess(Exception? ex)
    {
        try
        {
            Log.Write("[异常] 别的线程上没人接的异常，进程要没了：" + ExceptionDigest.Describe(ex));
        }
        catch (Exception)
        {
            // 日志写不了也得把窗口拿回来。
        }

        try
        {
            Guarded.RunWithin("把 Apple Music 挪回来", RescueMs, _rescue);
        }
        catch (Exception)
        {
            // 连线程都起不来（内存不够）。标志还在盘上，下次启动会还。
        }
    }

    internal void OnTask(Exception ex)
    {
        try
        {
            Log.WriteDeduped("[异常]", "没人等的后台任务失败了：" + ExceptionDigest.Describe(ex));
        }
        catch (Exception)
        {
            // 这里在终结器线程上，抛出去就是整个进程。
        }
    }
}
