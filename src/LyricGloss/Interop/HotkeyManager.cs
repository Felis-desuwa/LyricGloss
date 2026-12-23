using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using System.Windows.Threading;
using LyricGloss.Core.Diagnostics;

namespace LyricGloss.Interop;

/// <summary>快捷键能触发的动作。取值用于生成热键 ID，**只能往后追加，不要重排**。</summary>
public enum HotkeyAction
{
    ToggleOverlay,
    RetranslateCurrent,
    OpenSettings,

    /// <summary>在「贴在歌词下方」与「独立歌词条」之间切换。</summary>
    ToggleBar,

    /// <summary>锁定 / 解锁歌词条。锁定后整条点击穿透，解锁只能靠这里或托盘。</summary>
    LockBar,
}

/// <summary>
/// 全局快捷键。Win32 <c>RegisterHotKey</c> + <c>WM_HOTKEY</c>。
///
/// 收消息的窗口是一个 message-only 窗口（父窗口 HWND_MESSAGE），而不是借用叠加层或
/// 设置窗口的句柄 —— 那两个窗口会被关闭、重建（切换宿主、改字体重开设置），句柄一失效
/// 热键就静默失灵，而且用户完全看不出来。message-only 窗口跟着本对象的生命周期走，
/// 不参与 Z 序也不接受输入焦点，是最省心的宿主。
///
/// 线程约定：<see cref="Apply"/> 与 <see cref="Dispose"/> 只能在创建本对象的那个线程
/// （UI 线程）上调用 —— RegisterHotKey 把热键绑定在调用线程上，WM_HOTKEY 也只投递到
/// 那个线程的消息队列。因为 HwndSource 建在 UI 线程，它的窗口过程也就跑在 UI 线程，
/// <see cref="Triggered"/> 自然是在 UI 线程上触发的，订阅方不需要再 Dispatcher.Invoke。
/// </summary>
// partial 是给嵌套的 NativeMethods 用的：LibraryImport 源生成器要求所有外层类型都是 partial。
public sealed partial class HotkeyManager : IDisposable
{
    private const int WM_HOTKEY = 0x0312;

    /// <summary>HWND_MESSAGE：把窗口创建成只收消息、不显示的 message-only 窗口。</summary>
    private static readonly nint HwndMessage = -3;

    /// <summary>热键 ID 必须落在 0x0000–0xBFFF（0xC000 以上留给 DLL 用 GlobalAddAtom 申请的）。</summary>
    private const int HotkeyIdBase = 0x5A00;

    /// <summary>RegisterHotKey 返回这个错误码时，键位是被别的进程抢走了，不是我们写错了。</summary>
    private const int ERROR_HOTKEY_ALREADY_REGISTERED = 1409;

    /// <summary>构造时所在的线程，也就是后面必须一直待着的那个线程（应在 UI 线程 new 本对象）。</summary>
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Dictionary<HotkeyAction, Registration> _registered = new();
    private readonly Dictionary<HotkeyAction, string> _failures = new();

    private HwndSource? _source;
    private bool _disposed;

    /// <summary>热键按下时触发。在 UI 线程上，见类型注释里的线程约定。</summary>
    public event Action<HotkeyAction>? Triggered;

    /// <summary>
    /// 上一次 <see cref="Apply"/> 中注册失败的动作及原因文本，供设置界面提示用户。
    /// 静默失败是最糟的结果 —— 用户会以为是功能坏了，而不是键位撞车。
    /// </summary>
    public IReadOnlyDictionary<HotkeyAction, string> Failures => _failures;

    /// <summary>
    /// 一次性设定全部绑定：先注销旧的再注册新的，所以用户在设置里改完直接再调一次即可。
    /// 值为空字符串（或缺项）表示该动作不绑定快捷键，这是合法状态，不算失败。
    /// </summary>
    public void Apply(IReadOnlyDictionary<HotkeyAction, string> bindings)
    {
        EnsureUiThread();
        ObjectDisposedException.ThrowIf(_disposed, this);

        EnsureHost();
        UnregisterAll();
        _failures.Clear();

        foreach (var action in Enum.GetValues<HotkeyAction>())
        {
            var text = bindings.TryGetValue(action, out var raw) ? raw?.Trim() ?? "" : "";
            if (text.Length == 0) continue;

            if (!TryParse(text, out var modifiers, out var virtualKey))
            {
                Fail(action, $"无法识别的快捷键写法：{text}");
                continue;
            }

            // 同一组合被本程序的两个动作同时占用时，第二次 RegisterHotKey 也会失败，
            // 但报出来的错误码跟"被别的程序占用"一样，会把用户引到错误的方向上，
            // 所以这一种先自己判掉，给一条能直接照做的提示。
            var clash = _registered.FirstOrDefault(
                kv => kv.Value.Modifiers == modifiers && kv.Value.VirtualKey == virtualKey);
            if (clash.Value is not null)
            {
                Fail(action, $"{Format(modifiers, virtualKey)} 已被“{Describe(clash.Key)}”占用");
                continue;
            }

            var id = HotkeyIdBase + (int)action;

            // MOD_NOREPEAT：不加的话按住不放会按键盘自动重复的频率反复触发，
            // 对"切换显示"这种开关型动作就是疯狂闪烁。
            if (!NativeMethods.RegisterHotKey(
                    _source!.Handle, id, modifiers | NativeMethods.MOD_NOREPEAT, virtualKey))
            {
                var error = Marshal.GetLastWin32Error();
                var reason = error == ERROR_HOTKEY_ALREADY_REGISTERED
                    ? "已被其它程序占用"
                    : $"系统拒绝注册（错误码 {error}），可能已被其它程序占用";
                Fail(action, $"{Format(modifiers, virtualKey)} 注册失败：{reason}");
                continue;
            }

            _registered[action] = new Registration(id, modifiers, virtualKey);
            Log.Write($"[热键] {action} 绑定 {Format(modifiers, virtualKey)}");
        }
    }

    public void Dispose()
    {
        EnsureUiThread();
        if (_disposed) return;
        _disposed = true;

        UnregisterAll();

        if (_source is not null)
        {
            _source.RemoveHook(OnWindowMessage);
            _source.Dispose();
            _source = null;
        }
    }

    // ---- 解析与反解析 ----

    /// <summary>
    /// 解析 <c>Ctrl+Alt+L</c> 这类文本。宽容：大小写不敏感、空白随意、Control/Ctrl 都认、
    /// 连写的 <c>Ctrl++</c> 表示加号键。但认不出来就明确返回 false —— 猜成别的键比不注册更糟，
    /// 用户会在完全无关的键位上触发动作。
    /// </summary>
    public static bool TryParse(string text, out uint modifiers, out uint virtualKey)
    {
        modifiers = 0;
        virtualKey = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var hasKey = false;
        foreach (var token in Tokenize(text))
        {
            switch (token.ToLowerInvariant())
            {
                case "ctrl" or "control" or "ctl":
                    modifiers |= NativeMethods.MOD_CONTROL;
                    continue;
                case "alt":
                    modifiers |= NativeMethods.MOD_ALT;
                    continue;
                case "shift":
                    modifiers |= NativeMethods.MOD_SHIFT;
                    continue;
                case "win" or "windows" or "meta" or "super" or "cmd":
                    modifiers |= NativeMethods.MOD_WIN;
                    continue;
            }

            // 主键只允许有一个："Ctrl+A+B" 是写错了，不要挑一个用。
            if (hasKey || !NameToKey.TryGetValue(token, out virtualKey))
            {
                modifiers = 0;
                virtualKey = 0;
                return false;
            }

            hasKey = true;
        }

        if (!hasKey)
        {
            modifiers = 0;
            return false;
        }

        // 不强制要求带修饰键：F9 这类单键全局热键是用户可能真想要的写法。
        return true;
    }

    /// <summary>
    /// 反解析成显示文本。修饰键顺序对齐系统自身的写法（Win+Ctrl+Shift+B），
    /// 保证 TryParse(Format(x)) 还能得回原值。
    /// </summary>
    public static string Format(uint modifiers, uint virtualKey)
    {
        if (!KeyToName.TryGetValue(virtualKey, out var key)) return "";

        var builder = new StringBuilder();
        if ((modifiers & NativeMethods.MOD_WIN) != 0) builder.Append("Win+");
        if ((modifiers & NativeMethods.MOD_CONTROL) != 0) builder.Append("Ctrl+");
        if ((modifiers & NativeMethods.MOD_ALT) != 0) builder.Append("Alt+");
        if ((modifiers & NativeMethods.MOD_SHIFT) != 0) builder.Append("Shift+");
        return builder.Append(key).ToString();
    }

    /// <summary>
    /// 按 '+' 切分。加号本身也可能是键，所以不能直接 Split：只有在已经攒到内容时
    /// '+' 才算分隔符，紧跟在分隔符后面的 '+' 就是键本身（"Ctrl++"）。
    /// </summary>
    private static List<string> Tokenize(string text)
    {
        List<string> tokens = [];
        var buffer = new StringBuilder();

        foreach (var c in text)
        {
            if (c == '+' && buffer.ToString().Trim().Length > 0)
            {
                tokens.Add(buffer.ToString().Trim());
                buffer.Clear();
                continue;
            }

            if (c == '+' || !char.IsWhiteSpace(c) || buffer.Length > 0) buffer.Append(c);
        }

        var tail = buffer.ToString().Trim();
        if (tail.Length > 0) tokens.Add(tail);
        return tokens;
    }

    // ---- 内部 ----

    private void EnsureHost()
    {
        if (_source is not null) return;

        // 7 参构造：classStyle/style/exStyle 全 0 —— message-only 窗口不需要任何样式，
        // 用 HwndSourceParameters 反而会带上默认的可见样式。
        _source = new HwndSource(0, 0, 0, 0, 0, "LyricGloss.HotkeyHost", HwndMessage);
        _source.AddHook(OnWindowMessage);
    }

    private nint OnWindowMessage(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg != WM_HOTKEY) return 0;

        var id = (int)wParam;
        foreach (var (action, registration) in _registered)
        {
            if (registration.Id != id) continue;

            handled = true;
            try
            {
                Triggered?.Invoke(action);
            }
            catch (Exception ex)
            {
                // 这里是窗口过程，异常会顺着消息泵冒到 Dispatcher 未处理异常上，
                // 直接把整个应用带走。热键的副作用再重要也不值这个代价，
                // 所以这一处是有意兜住全部异常的。
                Log.Write($"[热键] {action} 处理器抛出 {ex.GetType().Name}");
            }

            break;
        }

        return 0;
    }

    private void UnregisterAll()
    {
        if (_source is null) return;

        foreach (var registration in _registered.Values)
        {
            NativeMethods.UnregisterHotKey(_source.Handle, registration.Id);
        }

        _registered.Clear();
    }

    private void Fail(HotkeyAction action, string reason)
    {
        _failures[action] = reason;
        Log.Write($"[热键] {Describe(action)}：{reason}");
    }

    private static string Describe(HotkeyAction action) => action switch
    {
        HotkeyAction.ToggleOverlay => "切换译文显示",
        HotkeyAction.RetranslateCurrent => "重译当前曲",
        HotkeyAction.OpenSettings => "打开设置",
        _ => action.ToString()
    };

    private void EnsureUiThread()
    {
        // 热键绑定在调用 RegisterHotKey 的线程上，跨线程调用会注册到一个收不到
        // WM_HOTKEY 的线程去，表现为"注册成功但永远不触发"，极难查。宁可直接炸。
        if (!_dispatcher.CheckAccess())
        {
            throw new InvalidOperationException(
                "HotkeyManager 只能在创建它的 UI 线程上调用 Apply/Dispose。");
        }
    }

    private sealed record Registration(int Id, uint Modifiers, uint VirtualKey);

    // ---- 键名表 ----

    private static readonly Dictionary<string, uint> NameToKey =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<uint, string> KeyToName = new();

    static HotkeyManager()
    {
        // 第一次登记的名字即为 Format 的输出，后续同一 VK 的登记只作为解析别名。
        for (var c = 'A'; c <= 'Z'; c++) Add(c.ToString(), (uint)c);
        for (var d = '0'; d <= '9'; d++) Add(d.ToString(), (uint)d);
        for (var i = 1; i <= 24; i++) Add($"F{i}", (uint)(0x70 + i - 1));

        Add("Space", 0x20);
        Add("Enter", 0x0D);
        Add("Return", 0x0D);
        Add("Tab", 0x09);
        Add("Esc", 0x1B);
        Add("Escape", 0x1B);
        Add("Backspace", 0x08);
        Add("Back", 0x08);
        Add("Insert", 0x2D);
        Add("Ins", 0x2D);
        Add("Delete", 0x2E);
        Add("Del", 0x2E);
        Add("Home", 0x24);
        Add("End", 0x23);
        Add("PageUp", 0x21);
        Add("PgUp", 0x21);
        Add("PageDown", 0x22);
        Add("PgDn", 0x22);
        Add("Left", 0x25);
        Add("Up", 0x26);
        Add("Right", 0x27);
        Add("Down", 0x28);
        Add("PrintScreen", 0x2C);
        Add("PrtSc", 0x2C);
        Add("Pause", 0x13);
        Add("CapsLock", 0x14);
        Add("NumLock", 0x90);
        Add("ScrollLock", 0x91);
        Add("Apps", 0x5D);

        for (var i = 0; i <= 9; i++)
        {
            Add($"NumPad{i}", (uint)(0x60 + i));
            Add($"Num{i}", (uint)(0x60 + i));
        }

        Add("NumPadMultiply", 0x6A);
        Add("NumPadAdd", 0x6B);
        Add("NumPadSubtract", 0x6D);
        Add("NumPadDecimal", 0x6E);
        Add("NumPadDivide", 0x6F);

        // OEM 键：VK 值只对美式键盘布局成立，但 RegisterHotKey 本来就按 VK 注册，
        // 用户在设置里填什么符号就按什么符号注册，与布局的偏差由用户自己看到并调整。
        Add("`", 0xC0);
        Add("-", 0xBD);
        Add("=", 0xBB);
        Add("[", 0xDB);
        Add("]", 0xDD);
        Add("\\", 0xDC);
        Add(";", 0xBA);
        Add("'", 0xDE);
        Add(",", 0xBC);
        Add(".", 0xBE);
        Add("/", 0xBF);
        // 主键盘上的 '+' 与 Shift+'=' 同一个物理键，写 "Ctrl++" 时落到这里。
        Add("+", 0xBB);

        static void Add(string name, uint vk)
        {
            NameToKey[name] = vk;
            if (!KeyToName.ContainsKey(vk)) KeyToName[vk] = name;
        }
    }

    /// <summary>
    /// 本文件自用的 P/Invoke。Core 里的 Win32 是共享的互操作面，热键属于 WPF 宿主层的
    /// 局部需求，没必要往那边加。
    /// </summary>
    private static partial class NativeMethods
    {
        public const uint MOD_ALT = 0x0001;
        public const uint MOD_CONTROL = 0x0002;
        public const uint MOD_SHIFT = 0x0004;
        public const uint MOD_WIN = 0x0008;

        /// <summary>按住不放时只触发一次。</summary>
        public const uint MOD_NOREPEAT = 0x4000;

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool UnregisterHotKey(nint hWnd, int id);
    }
}
