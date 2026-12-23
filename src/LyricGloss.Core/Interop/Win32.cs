using System.Runtime.InteropServices;

namespace LyricGloss.Core.Interop;

/// <summary>Win32 / DWM 互操作。窗口状态查询、Z 序控制、事件钩子。</summary>
public static partial class Win32
{
    // ---- 窗口状态 ----

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindowVisible(nint hWnd);

    /// <summary>窗口是否处于最小化状态。这是宿主仲裁的关键输入之一。</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsIconic(nint hWnd);

    [LibraryImport("user32.dll")]
    public static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetWindowRect(nint hWnd, out RECT lpRect);

    /// <summary>物理像素坐标，与 UIA 返回的矩形同一坐标系。POINT 定义在 Win32Hook 里。</summary>
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetCursorPos(out Win32Hook.POINT lpPoint);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    // ---- 扩展窗口样式 ----

    public const int GWL_STYLE = -16;
    public const int GWL_EXSTYLE = -20;

    // 亚克力壳要留着 WS_CAPTION | WS_THICKFRAME（DWM 靠它才有"框"可以扩展成整张玻璃），
    // 但这三个必须剥掉，否则系统会在右上角画出标题按钮 —— 歌词条上不该有那个东西。
    public const int WS_SYSMENU = 0x00080000;
    public const int WS_MINIMIZEBOX = 0x00020000;
    public const int WS_MAXIMIZEBOX = 0x00010000;

    public const int WS_EX_TRANSPARENT = 0x00000020;  // 点击穿透
    public const int WS_EX_LAYERED = 0x00080000;      // 分层窗口（支持逐像素透明）
    public const int WS_EX_NOACTIVATE = 0x08000000;   // 永不获取焦点
    public const int WS_EX_TOOLWINDOW = 0x00000080;   // 不出现在 Alt+Tab 与任务栏

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    public static partial nint GetWindowLongPtr(nint hWnd, int nIndex);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    public static partial nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

    // ---- Z 序 ----

    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_NOOWNERZORDER = 0x0200;
    public const uint SWP_SHOWWINDOW = 0x0040;
    public const uint SWP_HIDEWINDOW = 0x0080;

    /// <summary>
    /// 把请求**投递**给窗口所属线程就返回，不等它处理完。
    ///
    /// 对**别的进程**的窗口调 <c>SetWindowPos</c> 时，不带这一位就会同步给对方的 UI 线程
    /// 发 WM_WINDOWPOSCHANGING / CHANGED 并一直等它回 —— 对方卡死，我们就跟着卡死。
    /// 实测 2026-09-12：Apple Music 1.6.4.90 自己卡住了一分多钟，我们 UI 线程上那一句
    /// 挪窗口的调用跟着一起等，系统把**我们**判成「未响应」（WER AppHangXProcB1，
    /// 等待对象 AppleMusic.exe），用户只能把我们关掉。
    ///
    /// 代价是返回 true 只说明「投递成功」，不说明「已经挪过去了」。
    /// </summary>
    public const uint SWP_ASYNCWINDOWPOS = 0x4000;

    /// <summary>
    /// 窗口所属线程是否已经超过 5 秒没处理消息。只读内核状态，**不给对方发消息**，
    /// 所以对方卡死时调它也不会把自己卡住。
    /// </summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsHungAppWindow(nint hWnd);

    /// <summary>Z 序里紧邻在前（更靠上）的那个窗口。</summary>
    public const uint GW_HWNDPREV = 3;

    // ---- 无边框窗口的命中测试 ----
    //
    // WindowStyle=None + AllowsTransparency=True 之下 WPF **不**提供可抓的缩放边：
    // 窗口没有非客户区，ResizeMode=CanResize 也就无处生效。
    // 歌词条要能拖能缩，只能自己回 WM_NCHITTEST 告诉系统哪儿是边。
    //
    // 移动刻意回 HTCLIENT 再走 DragMove，而不是回 HTCAPTION：
    // HTCAPTION 会顺带把双击标题栏最大化也带进来，而一个最大化的歌词条毫无意义。
    public const int WM_NCHITTEST = 0x0084;

    // ---- 系统的模态缩放/移动循环 ----
    //
    // 拖边缩放时 HWND 的矩形由 DefWindowProc 的循环**当帧**改掉，而分层窗口
    // （AllowsTransparency=True → UpdateLayeredWindow）的那张表面要晚若干帧才推上去。
    // 往里收的那些帧，滞后的旧表面被新的窗口矩形**直着**裁掉，画在内容里的圆角
    // 就成了直角，下一帧追上又变回来 —— 肉眼看到的是「圆角一下有一下没有」。
    //
    // 解法是在循环期间给 HWND 挂一个圆角区域：区域是 HWND 自己的属性，跟 SetWindowPos
    // 同帧生效，于是**裁刀本身是圆的**。稳态下它整个落在 Plate 之外，什么都不裁。
    //
    // **只能在循环期间挂。** 区域同时参与命中测试，常驻会让四个角的
    // HTTOPLEFT/HTBOTTOMRIGHT 抓不到；而循环里鼠标已被系统捕获，命中测试不起作用，
    // 所以这段时间挂它是免费的。
    public const int WM_SIZE = 0x0005;

    /// <summary>
    /// 模态循环里发的"矩形**将要**变成这样"，lParam 指向一个可改写的 RECT。
    /// 挂区域必须挂在它上面而不是 WM_SIZE 上 —— 后者是改完之后才发的，
    /// 那样区域永远晚一步，往里收的时候裁刀就退化成方角的窗口矩形本身。
    /// </summary>
    public const int WM_SIZING = 0x0214;
    /// <summary>模态循环里拖着移动时发（lParam 指向将要去的 RECT）。只用来给缩放看门狗续命。</summary>
    public const int WM_MOVING = 0x0216;
    public const int WM_ENTERSIZEMOVE = 0x0231;
    public const int WM_EXITSIZEMOVE = 0x0232;

    /// <summary>
    /// 圆角矩形区域。最后两个参数是**椭圆的宽高**，也就是圆角半径的两倍；
    /// 右/下边界是开区间，所以要 +1 才盖满窗口。
    /// </summary>
    [LibraryImport("gdi32.dll")]
    public static partial nint CreateRoundRectRgn(
        int nLeftRect, int nTopRect, int nRightRect, int nBottomRect,
        int nWidthEllipse, int nHeightEllipse);

    /// <summary>
    /// 给窗口装 / 卸区域。传 <c>nint.Zero</c> 是卸掉。
    ///
    /// **成功之后区域归系统所有，不要再 DeleteObject** —— 这是这个 API 最容易写反的一处，
    /// 写反了就是每帧漏一个 GDI 对象。只有返回 0（失败）时那个区域才还是我们的。
    /// </summary>
    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial int SetWindowRgn(nint hWnd, nint hRgn, [MarshalAs(UnmanagedType.Bool)] bool bRedraw);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeleteObject(nint hObject);


    // ---- DWM 系统背景（歌词条的亚克力） ----
    //
    // 真亚克力是 DWM 合成出来的，WPF 画不出来。代价是它要求窗口**不能**开
    // AllowsTransparency（那是 WPF 自己的分层窗口透明），而那个属性在句柄创建之后就改不了了
    // —— 所以「封面渐变」与「亚克力」是两套窗口壳，换背景等于重建窗口。
    //
    // 需要 Windows 11 22H2（build 22621）以上。更早的系统上 DwmSetWindowAttribute
    // 会返回失败的 HRESULT，调用方据此降级成纯色，而不是留一个空窗口。
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    public const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

    /// <summary>DWMWCP_ROUND。圆角半径由系统定，用户设的那个数在亚克力模式下不生效。</summary>
    public const int DWMWCP_ROUND = 2;

    /// <summary>DWMSBT_TRANSIENTWINDOW —— 就是「亚克力」。MAINWINDOW(2) 是 Mica，不透且更淡。</summary>
    public const int DWMSBT_TRANSIENTWINDOW = 3;

    [StructLayout(LayoutKind.Sequential)]
    public struct MARGINS
    {
        public int cxLeftWidth;
        public int cxRightWidth;
        public int cyTopHeight;
        public int cyBottomHeight;
    }

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    /// <summary>
    /// 四边传 -1 表示「整张玻璃」：整个客户区都交给 DWM 合成，
    /// WPF 没画到的像素就显示系统背景。不做这一步，亚克力会被 WPF 的底色整个盖住。
    /// </summary>
    [DllImport("dwmapi.dll")]
    public static extern int DwmExtendFrameIntoClientArea(nint hwnd, ref MARGINS margins);

    /// <summary>
    /// 命中测试回它表示"这一块不归我"，鼠标消息交给下面的窗口。
    ///
    /// 与 <see cref="WS_EX_TRANSPARENT"/> 的区别是**粒度**：那个是整窗穿透、一刀切，
    /// 这个可以逐点决定。歌词条锁定后要留一颗能点的解锁按钮，靠的就是这个差别。
    /// </summary>
    public const int HTTRANSPARENT = -1;

    public const int HTCLIENT = 1;
    public const int HTLEFT = 10;
    public const int HTRIGHT = 11;
    public const int HTTOP = 12;
    public const int HTTOPLEFT = 13;
    public const int HTTOPRIGHT = 14;
    public const int HTBOTTOM = 15;
    public const int HTBOTTOMLEFT = 16;
    public const int HTBOTTOMRIGHT = 17;

    /// <summary>SetWindowPos 的特殊 hWndInsertAfter：置于非置顶层的最前。</summary>
    public static readonly nint HWND_TOP = 0;

    [LibraryImport("user32.dll")]
    public static partial nint GetWindow(nint hWnd, uint uCmd);

    /// <summary>
    /// 注意 <paramref name="hWndInsertAfter"/> 的语义是"把本窗口放到它**之后**"，
    /// 也就是**下方**。想让 A 盖在 B 上面，不能传 B —— 那会把 A 压到 B 底下。
    /// 正确做法见 <c>OverlayWindow.EnsurePanelBounds</c>。
    /// </summary>
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWindowPos(
        nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    // ---- 显示状态（后台托管用）----

    /// <summary>
    /// 读窗口标题，**不给对方发消息**（GetWindowText 对别的进程的窗口会发 WM_GETTEXT，对方卡死就跟着等）。
    /// </summary>
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int InternalGetWindowText(nint hWnd, [Out] char[] text, int maxCount);

    public static string WindowTitle(nint hwnd)
    {
        var buffer = new char[256];
        var length = InternalGetWindowText(hwnd, buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, length) : string.Empty;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetForegroundWindow(nint hWnd);

    /// <summary>
    /// 把两个线程的输入状态接在一起。接上前台线程之后本线程就有权改前台 ——
    /// 后台托管替用户点完歌词按钮、焦点被 Apple Music 拿走时，靠它把焦点还回去。
    /// 不发消息，但接上一个卡死的线程会让本线程的输入处理跟着卡：调之前先问 IsHungAppWindow。
    /// </summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

    /// <summary>Alt+Tab 走的那条路。文档说「不供一般使用」，但它对前台锁的限制比 SetForegroundWindow 宽。</summary>
    [LibraryImport("user32.dll")]
    public static partial void SwitchToThisWindow(nint hWnd, [MarshalAs(UnmanagedType.Bool)] bool fAltTab);

    [LibraryImport("user32.dll")]
    public static partial void keybd_event(byte bVk, byte bScan, uint dwFlags, nuint dwExtraInfo);

    public const byte VK_MENU = 0x12;
    public const uint KEYEVENTF_KEYUP = 0x0002;

    public delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool EnumWindows(EnumWindowsProc callback, nint lParam);

    /// <summary>某个进程的所有顶层窗口。只读内核状态，不发消息。</summary>
    public static List<nint> TopLevelWindowsOf(uint processId)
    {
        var result = new List<nint>();
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == processId) result.Add(hwnd);
            return true;
        }, 0);
        return result;
    }

    public const int SW_SHOWNOACTIVATE = 4;
    public const int SW_SHOWMINNOACTIVE = 7;

    /// <summary>
    /// 只投递、不等回复 —— 对别的进程的窗口必须用这个而不是 ShowWindow，理由同 SWP_ASYNCWINDOWPOS。
    /// </summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ShowWindowAsync(nint hWnd, int nCmdShow);

    /// <summary>窗口的常规位置（工作区坐标）与显示状态。最小化着的窗口也读得到它还原后该在哪。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct WINDOWPLACEMENT
    {
        public int Length;
        public int Flags;
        public int ShowCmd;
        public int MinX;
        public int MinY;
        public int MaxX;
        public int MaxY;
        public RECT NormalPosition;

        public static WINDOWPLACEMENT Create() => new() { Length = Marshal.SizeOf<WINDOWPLACEMENT>() };
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetWindowPlacement(nint hWnd, ref WINDOWPLACEMENT lpwndpl);

    /// <summary>
    /// **会同步给对方窗口发消息**，调之前必须先问 <see cref="IsHungAppWindow"/>。
    /// 另外它会把「完全在屏幕外」的常规位置自动拉回屏幕里（实测落到 x=0）——
    /// 想把窗口还原到屏幕外，要先还原到只露 1 像素的地方，再用 SetWindowPos 挪走。
    /// </summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWindowPlacement(nint hWnd, ref WINDOWPLACEMENT lpwndpl);

    // ---- 屏幕度量 ----

    /// <summary>虚拟桌面（所有显示器合起来）的左边界。用来算一个真正在所有屏幕之外的位置。</summary>
    public const int SM_XVIRTUALSCREEN = 76;

    [LibraryImport("user32.dll")]
    public static partial int GetSystemMetrics(int nIndex);

    // ---- WinEvent 钩子（窗口移动 / 最小化 / 前台切换）----

    public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    public const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
    public const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;
    public const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
    public const uint EVENT_OBJECT_DESTROY = 0x8001;
    public const uint EVENT_OBJECT_SHOW = 0x8002;
    public const uint EVENT_OBJECT_HIDE = 0x8003;

    public const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    public const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    public const int OBJID_WINDOW = 0;

    public delegate void WinEventProc(
        nint hWinEventHook, uint eventType, nint hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern nint SetWinEventHook(
        uint eventMin, uint eventMax, nint hmodWinEventProc,
        WinEventProc lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UnhookWinEvent(nint hWinEventHook);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;

        public readonly System.Windows.Rect ToRect() =>
            Width <= 0 || Height <= 0
                ? System.Windows.Rect.Empty
                : new System.Windows.Rect(Left, Top, Width, Height);
    }
}

/// <summary>低级鼠标钩子相关的 P/Invoke，单独一段以便与窗口相关的 API 区分。</summary>
public static partial class Win32Hook
{
    public const int WH_MOUSE_LL = 14;
    public const int WM_LBUTTONUP = 0x0202;
    public const int WM_QUIT = 0x0012;

    public delegate nint LowLevelMouseProc(int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern nint SetWindowsHookExW(
        int idHook, LowLevelMouseProc lpfn, nint hMod, uint dwThreadId);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UnhookWindowsHookEx(nint hhk);

    [LibraryImport("user32.dll")]
    public static partial nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint GetModuleHandle(string? lpModuleName);

    [LibraryImport("kernel32.dll")]
    public static partial uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    public static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PostThreadMessageW(uint idThread, uint Msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public POINT pt;
        public uint lPrivate;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    /// <summary>WH_MOUSE_LL 的 lParam 指向的结构。只用到 pt。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public nuint dwExtraInfo;
    }
}
