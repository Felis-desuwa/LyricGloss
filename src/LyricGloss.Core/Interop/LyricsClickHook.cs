using System.Runtime.InteropServices;
using System.Windows;

namespace LyricGloss.Core.Interop;

/// <summary>
/// 全局低级鼠标钩子：检测"用户点了歌词面板里的某一行"，用于立刻触发急速采集。
///
/// 为什么需要它：点击相邻行造成的滚动幅度很小，UIA 的矩形变化事件未必及时；
/// 而用户对"我点了这句，译文却慢半拍"最敏感。这条通道补上了那个缺口。
///
/// 性能红线：钩子回调运行在系统输入路径上，任何阻塞都会让整机鼠标发涩。
/// 因此回调内只做一次矩形命中判断和一次委托调用，**绝不触碰 UIA、IO 或锁**。
/// </summary>
public sealed class LyricsClickHook : IDisposable
{
    private readonly Action _onLyricsClicked;
    private readonly Win32Hook.LowLevelMouseProc _proc;

    private Thread? _thread;
    private uint _threadId;
    private nint _hook;
    private volatile bool _disposed;

    // 命中矩形用四个 double 字段保存而非 Rect 结构，避免回调里读到撕裂的中间状态。
    private double _left, _top, _right, _bottom;

    public LyricsClickHook(Action onLyricsClicked)
    {
        _onLyricsClicked = onLyricsClicked;
        // 必须持有委托的强引用，否则 GC 回收后系统回调会撞进已释放的 thunk。
        _proc = HookProc;
    }

    /// <summary>是否成功安装。安装失败时上层仍可依赖 UIA 事件与兜底轮询。</summary>
    public bool IsInstalled => _hook != 0;

    /// <summary>
    /// 更新命中区域为当前活动宿主的歌词面板矩形（物理像素屏幕坐标）。
    /// 传 <see cref="Rect.Empty"/> 表示当前没有可点击的歌词面板，钩子会直接放行所有点击。
    /// </summary>
    public void SetHitRect(Rect rect)
    {
        if (rect.IsEmpty)
        {
            _left = _top = _right = _bottom = double.NaN;
            return;
        }

        _left = rect.Left;
        _top = rect.Top;
        _right = rect.Right;
        _bottom = rect.Bottom;
    }

    public void Start()
    {
        if (_thread is not null) return;

        var ready = new ManualResetEventSlim(false);
        _thread = new Thread(() => MessageLoop(ready))
        {
            IsBackground = true,
            Name = "LyricGloss.MouseHook",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        ready.Wait(TimeSpan.FromSeconds(2));
    }

    /// <summary>低级钩子要求安装它的线程持续泵消息，否则系统会在超时后静默摘掉钩子。</summary>
    private void MessageLoop(ManualResetEventSlim ready)
    {
        _threadId = Win32Hook.GetCurrentThreadId();
        _hook = Win32Hook.SetWindowsHookExW(
            Win32Hook.WH_MOUSE_LL, _proc, Win32Hook.GetModuleHandle(null), 0);
        ready.Set();

        if (_hook == 0) return;

        while (!_disposed && Win32Hook.GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            if (msg.message == Win32Hook.WM_QUIT) break;
        }

        if (_hook == 0) return;
        Win32Hook.UnhookWindowsHookEx(_hook);
        _hook = 0;
    }

    private nint HookProc(int nCode, nint wParam, nint lParam)
    {
        // nCode < 0 时按文档必须原样传递，不得处理。
        if (nCode < 0 || wParam != Win32Hook.WM_LBUTTONUP)
        {
            return Win32Hook.CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        var left = _left;
        if (!double.IsNaN(left))
        {
            var data = Marshal.PtrToStructure<Win32Hook.MSLLHOOKSTRUCT>(lParam);
            if (data.pt.X >= left && data.pt.X <= _right &&
                data.pt.Y >= _top && data.pt.Y <= _bottom)
            {
                // 只置标志位 / 唤醒采集线程，不在这里做任何实际工作。
                _onLyricsClicked();
            }
        }

        return Win32Hook.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_threadId != 0) Win32Hook.PostThreadMessageW(_threadId, Win32Hook.WM_QUIT, 0, 0);
        _thread?.Join(TimeSpan.FromSeconds(2));
        _thread = null;
    }
}
