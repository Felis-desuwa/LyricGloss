using System.Diagnostics;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Overlay;
using Xunit;
using Xunit.Abstractions;

namespace LyricGloss.Tests;

/// <summary>
/// WinEvent 钩子按进程筛、重新枚举的 250ms 闸真的生效（<see cref="WindowEventFilter"/>、<see cref="DiscoveryGate"/>）。
///
/// 这一批错了都不报错：采集线程只是多跑几拍、多问几次 Apple Music 的 UIA 提供者。
/// 原来就是这样 —— 实测 Apple Music 关着的 9.57 小时平均 1.78 拍/秒（空闲档该是 1），
/// 开着、没有宿主时最密约 235 拍/秒，日志里看着一切正常。
/// </summary>
public class WindowEventFilterTests
{
    private const uint AppleMusicPid = 4242;
    private const nint MainWindow = 0x1001;
    private const nint MiniPlayer = 0x1002;
    private const nint Flyout = 0x1003;
    private const nint Browser = 0x2001;

    private static readonly uint[] HostSetEvents =
    [
        Win32.EVENT_SYSTEM_FOREGROUND, Win32.EVENT_SYSTEM_MINIMIZESTART, Win32.EVENT_SYSTEM_MINIMIZEEND,
        Win32.EVENT_OBJECT_DESTROY, Win32.EVENT_OBJECT_SHOW, Win32.EVENT_OBJECT_HIDE,
    ];

    private static uint Owner(nint hwnd) => hwnd switch
    {
        MainWindow or MiniPlayer or Flyout => AppleMusicPid,
        Browser => 777,
        _ => 0, // 已经销毁：查不到
    };

    private static readonly AppleMusicWindowSet Running =
        new(AppleMusicPid, MainWindow, [MainWindow, MiniPlayer]);

    /// <summary>
    /// 别的程序的窗口开关、最小化、到前台：一律不碰采集线程。原来这些都会清掉枚举闸、多跑一拍、去问 Apple Music。
    /// </summary>
    [Fact]
    public void 别的程序的窗口事件一律丢掉()
    {
        foreach (var type in HostSetEvents)
        {
            Assert.Equal(WindowEventAction.Ignore,
                WindowEventFilter.Classify(type, Win32.OBJID_WINDOW, Browser, Running, Owner));
        }

        Assert.Equal(WindowEventAction.Ignore,
            WindowEventFilter.Classify(Win32.EVENT_OBJECT_LOCATIONCHANGE, Win32.OBJID_WINDOW, Browser, Running, Owner));
    }

    /// <summary>
    /// Apple Music 不在（或还没巡检到）：什么都不放进来，连「这窗口属于谁」都不去查 ——
    /// 它启动之后靠空闲档每秒一次的巡检发现，最多晚一秒。
    /// </summary>
    [Fact]
    public void Apple_Music不在时一律丢掉_也不去查窗口属于谁()
    {
        var asked = 0;
        uint Counting(nint hwnd)
        {
            asked++;
            return Owner(hwnd);
        }

        foreach (var type in HostSetEvents.Append(Win32.EVENT_OBJECT_LOCATIONCHANGE))
        {
            foreach (var hwnd in new[] { MainWindow, Browser, (nint)0x9999 })
            {
                Assert.Equal(WindowEventAction.Ignore,
                    WindowEventFilter.Classify(type, Win32.OBJID_WINDOW, hwnd, AppleMusicWindowSet.Empty, Counting));
            }
        }

        Assert.Equal(0, asked);
    }

    /// <summary>
    /// Apple Music 自己的窗口（主窗口、迷你播放器、它的浮层）显隐 / 最小化 / 到前台：照旧登记重新枚举 ——
    /// 切到迷你播放器靠的就是这几个事件（「切过去要等好几秒才出译文」那条）。
    /// </summary>
    [Fact]
    public void Apple_Music的窗口事件照旧登记重新枚举()
    {
        foreach (var type in HostSetEvents)
        {
            foreach (var hwnd in new[] { MainWindow, MiniPlayer, Flyout })
            {
                Assert.Equal(WindowEventAction.HostSetChanged,
                    WindowEventFilter.Classify(type, Win32.OBJID_WINDOW, hwnd, Running, Owner));
            }
        }
    }

    /// <summary>
    /// DESTROY 到的时候窗口多半已经没了，查进程号得 0：已知的宿主窗口按句柄认，别的（查不到是谁的）丢掉。
    /// 只按进程号认的话，Apple Music 关掉时宿主窗口销毁这一下会被筛掉，要等巡检才发现它没了。
    /// </summary>
    [Fact]
    public void 已经销毁的宿主窗口按句柄认()
    {
        const nint destroyedMini = 0x1005;
        var set = new AppleMusicWindowSet(AppleMusicPid, MainWindow, [MainWindow, destroyedMini]);

        Assert.Equal(WindowEventAction.HostSetChanged,
            WindowEventFilter.Classify(Win32.EVENT_OBJECT_DESTROY, Win32.OBJID_WINDOW, destroyedMini, set, Owner));
        Assert.Equal(WindowEventAction.Ignore,
            WindowEventFilter.Classify(Win32.EVENT_OBJECT_DESTROY, Win32.OBJID_WINDOW, 0x7777, set, Owner));
    }

    /// <summary>
    /// 挪窗口只认现任宿主：别的程序挪窗口、Apple Music 别的窗口挪了、没有宿主时，一律不唤醒。
    /// 原来有宿主而 Apple Music 自己没挪时，平移快路径不成立（dx = dy = 0），每一下都退回一次真正的 UIA + PrintWindow 采集。
    /// </summary>
    [Fact]
    public void 挪窗口只认现任宿主()
    {
        var move = Win32.EVENT_OBJECT_LOCATIONCHANGE;

        Assert.Equal(WindowEventAction.Geometry,
            WindowEventFilter.Classify(move, Win32.OBJID_WINDOW, MainWindow, Running, Owner));
        Assert.Equal(WindowEventAction.Ignore,
            WindowEventFilter.Classify(move, Win32.OBJID_WINDOW, MiniPlayer, Running, Owner));
        Assert.Equal(WindowEventAction.Ignore,
            WindowEventFilter.Classify(move, Win32.OBJID_WINDOW, Browser, Running, Owner));

        var noHost = Running with { ActiveHost = 0 };
        Assert.Equal(WindowEventAction.Ignore,
            WindowEventFilter.Classify(move, Win32.OBJID_WINDOW, MainWindow, noHost, Owner));
    }

    /// <summary>控件级事件（idObject ≠ OBJID_WINDOW）量极大，哪怕是现任宿主的也丢掉。</summary>
    [Fact]
    public void 控件级事件丢掉()
    {
        Assert.Equal(WindowEventAction.Ignore,
            WindowEventFilter.Classify(Win32.EVENT_OBJECT_LOCATIONCHANGE, -4, MainWindow, Running, Owner));
        Assert.Equal(WindowEventAction.Ignore,
            WindowEventFilter.Classify(Win32.EVENT_OBJECT_SHOW, -4, MainWindow, Running, Owner));
    }

    /// <summary>
    /// 钩子只挂要用的事件。原来一个钩子挂 FOREGROUND..MINIMIZEEND 整段（0x0003–0x0017），里面菜单、拖动、对话框、
    /// 切换任务等十几种事件全系统都投递到 UI 线程上来再丢掉；托管器那边早就拆成了单个钩子，两处写法互相矛盾。
    /// 这里逐个检查每个钩子范围里的每一个事件，都得是筛子会放行的那几种。
    /// </summary>
    [Fact]
    public void 钩子只挂要用的事件()
    {
        var handled = HostSetEvents.Append(Win32.EVENT_OBJECT_LOCATIONCHANGE).ToHashSet();

        Assert.NotEmpty(WindowEventTracker.HookRanges);
        foreach (var (min, max) in WindowEventTracker.HookRanges)
        {
            for (var type = min; type <= max; type++)
            {
                Assert.True(handled.Contains(type), $"钩子范围 0x{min:X4}–0x{max:X4} 里有用不上的事件 0x{type:X4}");
            }
        }

        foreach (var type in handled)
        {
            Assert.Contains(WindowEventTracker.HookRanges, r => r.Min <= type && type <= r.Max);
        }
    }
}

/// <summary>重新枚举的闸（假时钟）。</summary>
public class DiscoveryGateTests
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 17, 14, 9, 1, TimeSpan.Zero);

    private static DateTimeOffset Ms(double ms) => T0 + TimeSpan.FromMilliseconds(ms);

    /// <summary>
    /// 登记只在「没有待办 → 有待办」那一下要求叫醒采集线程；登记着的再来多少次都不叫 ——
    /// 否则一阵事件就是一阵空拍。
    /// </summary>
    [Fact]
    public void 登记着的再来多少次都只叫醒一次()
    {
        var gate = new DiscoveryGate();
        Assert.True(gate.Invalidate());
        Assert.False(gate.Invalidate());
        Assert.False(gate.Invalidate());

        gate.Discovering(Ms(0));
        Assert.True(gate.Invalidate());
    }

    /// <summary>
    /// 刚枚举完 10ms 又来了一次登记：要等隔够 250ms 才枚举。原来登记是把上次枚举的时刻清成 MinValue，
    /// 这道闸对它永远放行 —— 注释里写着「最坏也就每秒枚举四回」，实际是来一个事件枚举一次。
    /// </summary>
    [Fact]
    public void 登记不绕过250ms的闸()
    {
        var gate = new DiscoveryGate();
        gate.Discovering(Ms(0));

        gate.Invalidate();
        Assert.False(gate.ShouldDiscover(Ms(10), noHosts: false));
        Assert.Equal(TimeSpan.FromMilliseconds(240), gate.PendingDueIn(Ms(10)));

        Assert.True(gate.ShouldDiscover(Ms(250), noHosts: false));
        Assert.Equal(TimeSpan.Zero, gate.PendingDueIn(Ms(400)));
    }

    /// <summary>
    /// 枚举途中又来的登记不会被这一次吞掉：待办在枚举**之前**清，途中再登记就留到下一次。
    /// 吞掉的话，迷你播放器恰好在主窗口那次枚举途中出现，要等 2 秒巡检才被发现。
    /// </summary>
    [Fact]
    public void 枚举途中又来的登记留到下一次()
    {
        var gate = new DiscoveryGate();
        gate.Invalidate();
        Assert.True(gate.ShouldDiscover(Ms(1000), noHosts: false));

        gate.Discovering(Ms(1000));
        gate.Invalidate(); // Discover 还没返回，这一刻迷你播放器 SHOW 了

        Assert.True(gate.IsPending);
        Assert.True(gate.ShouldDiscover(Ms(1250), noHosts: false));
    }

    /// <summary>定时巡检（2 秒）与「手上一个宿主都没有」照旧；没有待办时不报要等多久。</summary>
    [Fact]
    public void 定时与没有宿主照旧()
    {
        var gate = new DiscoveryGate();
        Assert.True(gate.ShouldDiscover(Ms(0), noHosts: false));
        gate.Discovering(Ms(0));

        Assert.False(gate.ShouldDiscover(Ms(1999), noHosts: false));
        Assert.True(gate.ShouldDiscover(Ms(2000), noHosts: false));

        Assert.False(gate.ShouldDiscover(Ms(200), noHosts: true));
        Assert.True(gate.ShouldDiscover(Ms(250), noHosts: true));

        Assert.Null(gate.PendingDueIn(Ms(300)));
        Assert.True(gate.MayDiscoverNow(Ms(250)));
        Assert.False(gate.MayDiscoverNow(Ms(249)));
    }

    /// <summary>
    /// 每毫秒登记一次、连着 10 秒：枚举最多每秒四回。按采集线程的做法模拟 —— 有待办就睡到它能做的那一刻。
    /// </summary>
    [Fact]
    public void 登记风暴里每秒最多枚举四回()
    {
        var gate = new DiscoveryGate();
        var discoveries = 0;

        for (var t = 0; t < 10_000; t++)
        {
            gate.Invalidate();
            if (gate.ShouldDiscover(Ms(t), noHosts: false))
            {
                gate.Discovering(Ms(t));
                discoveries++;
            }
        }

        Assert.InRange(discoveries, 39, 41);
    }
}

/// <summary>
/// 采集线程在窗口事件风暴里真正跑多少拍。用真的 <see cref="UiaCaptureScheduler"/> 与 <see cref="HostArbiter"/>，
/// 但进程名换成一个不存在的 —— 仲裁找不到 Apple Music，一次 UIA 调用都不发；钩子回调直接调
/// <see cref="WindowEventTracker"/> 的 Dispatch，不挂真钩子。
///
/// 改之前的数（同一套假事件）：每个事件一拍，几秒里数百拍。
/// </summary>
public class CaptureWakeTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Storm = TimeSpan.FromSeconds(2.5);

    private const uint FakeAppleMusicPid = 4242;

    private static readonly uint[] AllEvents =
    [
        Win32.EVENT_SYSTEM_FOREGROUND, Win32.EVENT_SYSTEM_MINIMIZESTART, Win32.EVENT_SYSTEM_MINIMIZEEND,
        Win32.EVENT_OBJECT_DESTROY, Win32.EVENT_OBJECT_SHOW, Win32.EVENT_OBJECT_HIDE,
        Win32.EVENT_OBJECT_LOCATIONCHANGE,
    ];

    private sealed class Rig : IDisposable
    {
        private readonly ManualResetEventSlim _ticked = new(false);
        private int _ticks;

        public Rig(Func<AppleMusicWindowSet>? appleMusic, Func<nint, uint> ownerOf)
        {
            Arbiter = new HostArbiter(new LyricSelectors { ProcessName = "LyricGloss.Tests.没有这个进程" });
            Scheduler = new UiaCaptureScheduler(Arbiter);
            Scheduler.Captured += _ =>
            {
                Interlocked.Increment(ref _ticks);
                _ticked.Set();
            };

            Tracker = new WindowEventTracker(
                Scheduler.InvalidateHosts, Scheduler.RequestReposition, appleMusic ?? (() => Arbiter.Windows), ownerOf);

            Scheduler.Start();
            Assert.True(_ticked.Wait(TimeSpan.FromSeconds(5)), "采集线程没起来");
        }

        public HostArbiter Arbiter { get; }
        public UiaCaptureScheduler Scheduler { get; }
        public WindowEventTracker Tracker { get; }

        public int Ticks => Volatile.Read(ref _ticks);

        /// <summary>从现在起重新数拍。</summary>
        public void ResetCount()
        {
            Interlocked.Exchange(ref _ticks, 0);
            _ticked.Reset();
        }

        /// <summary>等下一拍，返回等了多久。</summary>
        public TimeSpan WaitNextTick()
        {
            var clock = Stopwatch.StartNew();
            Assert.True(_ticked.Wait(TimeSpan.FromSeconds(5)), "等不到下一拍");
            return clock.Elapsed;
        }

        /// <summary>在 <paramref name="duration"/> 里不停地往回调里灌事件，返回灌了多少个。</summary>
        public int Flood(TimeSpan duration, Func<int, nint> hwndOf)
        {
            var sent = 0;
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < duration)
            {
                foreach (var type in AllEvents)
                {
                    Tracker.Dispatch(type, hwndOf(sent), Win32.OBJID_WINDOW);
                    sent++;
                }

                Thread.Sleep(1);
            }

            return sent;
        }

        public void Dispose()
        {
            Tracker.Dispose();
            Scheduler.Dispose();
            Arbiter.Dispose();
            _ticked.Dispose();
        }
    }

    /// <summary>
    /// Apple Music 不在：别的程序的窗口事件灌几千个，采集线程照样空闲档一秒一拍。
    /// 原来每个事件一拍（挪窗口那种直接叫醒，显隐那几种清掉枚举闸再叫醒），日志里平均 1.78 拍/秒、最密 372 拍 / 10.7 秒。
    /// </summary>
    [Fact]
    public void Apple_Music不在时别的程序的窗口事件不多跑一拍()
    {
        using var rig = new Rig(appleMusic: null, ownerOf: hwnd => 1000 + (uint)(hwnd % 7));
        rig.ResetCount();

        var sent = rig.Flood(Storm, i => 0x3000 + i);

        output.WriteLine($"Apple Music 不在：{Storm.TotalSeconds}s 灌 {sent} 个事件，{rig.Ticks} 拍");
        Assert.True(sent > 500, $"只灌了 {sent} 个事件，不够说明问题");
        Assert.True(rig.Ticks <= 4, $"{Storm.TotalSeconds} 秒里跑了 {rig.Ticks} 拍（空闲档该是两三拍），灌了 {sent} 个事件");
    }

    /// <summary>
    /// Apple Music 开着、没有宿主（歌词页关着 —— 用户平时就是这样用歌词条的）：别的程序的窗口事件照样不多跑一拍。
    /// 日志里最密的风暴就出在这种时候：2393 拍 / 10.2 秒（约 235 拍/秒），每一拍都去问一次 Apple Music。
    /// 这一条要进到「比进程号」那一步（上一条 PID 是 0，在那之前就丢了）。
    /// </summary>
    [Fact]
    public void Apple_Music开着没宿主时别的程序的窗口事件不多跑一拍()
    {
        using var rig = new Rig(
            appleMusic: () => new AppleMusicWindowSet(FakeAppleMusicPid, 0, [0x1001]),
            ownerOf: hwnd => 1000 + (uint)(hwnd % 7));
        rig.ResetCount();

        var sent = rig.Flood(Storm, i => 0x3000 + i);

        output.WriteLine($"Apple Music 开着、没宿主：{Storm.TotalSeconds}s 灌 {sent} 个别的程序的事件，{rig.Ticks} 拍");
        Assert.True(sent > 500, $"只灌了 {sent} 个事件，不够说明问题");
        Assert.True(rig.Ticks <= 4, $"{Storm.TotalSeconds} 秒里跑了 {rig.Ticks} 拍（空闲档该是两三拍），灌了 {sent} 个事件");
    }

    /// <summary>
    /// Apple Music 自己的窗口一阵阵显隐（浮层、提示）：每一个都要重新枚举，但闸在 —— 多出来的拍最多每秒四次。
    /// 也不能少：登记了就得在隔够 250ms 的那一刻醒来枚举，而不是等满空闲档那一秒（下限守这一侧）。
    /// </summary>
    [Fact]
    public void Apple_Music自己的窗口事件再密_多出来的拍每秒不超过四次()
    {
        using var rig = new Rig(
            appleMusic: () => new AppleMusicWindowSet(FakeAppleMusicPid, 0, []),
            ownerOf: _ => FakeAppleMusicPid);
        rig.ResetCount();

        var sent = rig.Flood(Storm, i => 0x3000 + i);

        var limit = (int)(Storm.TotalSeconds * 4) + 2;
        output.WriteLine($"Apple Music 自己的事件：{Storm.TotalSeconds}s 灌 {sent} 个事件，{rig.Ticks} 拍");
        Assert.True(sent > 500, $"只灌了 {sent} 个事件，不够说明问题");
        Assert.InRange(rig.Ticks, 5, limit);
    }

    /// <summary>
    /// 安静了一阵之后来一个 Apple Music 的窗口事件（主窗口切迷你播放器那一下）：当场醒来枚举，
    /// 不能因为「只登记、不叫醒」就等到空闲档那一秒 —— 那是移交延迟，用户看得见。
    /// </summary>
    [Fact]
    public void 隔够了就当场醒来枚举()
    {
        using var rig = new Rig(
            appleMusic: () => new AppleMusicWindowSet(FakeAppleMusicPid, 0, []),
            ownerOf: _ => FakeAppleMusicPid);

        Thread.Sleep(400);
        rig.ResetCount();

        rig.Tracker.Dispatch(Win32.EVENT_OBJECT_SHOW, 0x1002, Win32.OBJID_WINDOW);
        var waited = rig.WaitNextTick();
        output.WriteLine($"登记之后 {waited.TotalMilliseconds:0.0}ms 醒来");

        Assert.True(waited < TimeSpan.FromMilliseconds(300), $"登记之后等了 {waited.TotalMilliseconds:0}ms 才醒（空闲档那一拍在 600ms 之后）");
    }
}
