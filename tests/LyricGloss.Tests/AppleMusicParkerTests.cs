using System.IO;
using System.Runtime.CompilerServices;
using LyricGloss.Bar;
using LyricGloss.Core.Interop;
using LyricGloss.Settings;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 一个按 Win32 规矩模拟的桌面：只有一个 Apple Music 主窗口。
///
/// 几条规矩照真机来（都写在 <see cref="IAppleMusicDesktop"/> 的注释里），假桌面守不住的话测试就是空的：
/// 最小化着时 <c>GetWindowRect</c> 是 -32000 附近的图标框、常规位置才是还原之后在哪；
/// 对最小化着的窗口 <c>SetWindowPos</c> 挪的是图标，不改常规位置；Apple Music 关掉之后它记得自己最后在哪
/// （下次启动回到那里）；对卡死的窗口做同步调用记一次违规。
/// </summary>
internal sealed class FakeAppleMusicDesktop : IAppleMusicDesktop
{
    public static readonly nint Main = 0x1000;
    public static readonly ParkedRect IconRect = new(-32000, -32000, 160, 28);

    public bool Running = true;
    public bool MiniPlayer;
    public bool Hung;
    public bool Iconic;

    /// <summary>GetWindowRect。</summary>
    public ParkedRect Rect;

    /// <summary>常规位置（还原之后在哪）。没最小化时就是 Rect。</summary>
    public ParkedRect Normal;

    public nint Foreground;
    public List<ParkedRect> Screens = [new(0, 0, 1920, 1040)];
    public ParkedRect Primary = new(0, 0, 1920, 1040);
    public readonly List<string> Calls = [];

    /// <summary>对没响应的窗口做了同步调用（SetWindowPlacement）。必须一直是 0。</summary>
    public int SyncCallsWhileHung;

    public FakeAppleMusicDesktop(ParkedRect at)
    {
        Rect = at;
        Normal = at;
    }

    public int VirtualLeft { get; set; }

    /// <summary>用户点了最小化（或者 Win+D）：常规位置记下此刻的位置，矩形缩成图标框。</summary>
    public void Minimize()
    {
        if (Iconic) return;
        Normal = Rect;
        Rect = IconRect;
        Iconic = true;
    }

    /// <summary>用户点了任务栏图标：回到常规位置。</summary>
    public void UserRestores()
    {
        if (!Iconic) return;
        Iconic = false;
        Rect = Normal;
    }

    public nint FindMainWindow() => Running ? Main : 0;

    public bool IsMainWindow(nint hwnd) => Running && hwnd == Main;

    public bool MiniPlayerShowing() => Running && MiniPlayer;

    public bool IsHung(nint hwnd) => Hung;

    public bool IsIconic(nint hwnd) => Iconic;

    public bool TryGetWindowRect(nint hwnd, out ParkedRect rect)
    {
        rect = Rect;
        return Running && hwnd == Main;
    }

    public bool TryGetNormalPosition(nint hwnd, out ParkedRect rect)
    {
        rect = Iconic ? Normal : Rect;
        return Running && hwnd == Main;
    }

    public bool SetNormalPositionMinimized(nint hwnd, ParkedRect normal)
    {
        Calls.Add("placement");
        if (Hung) SyncCallsWhileHung++;
        if (!Running) return false;

        Normal = normal;
        Rect = IconRect;
        Iconic = true;
        return true;
    }

    public void ShowNoActivateAsync(nint hwnd)
    {
        Calls.Add("show");
        UserRestores();
    }

    public void MinimizeNoActivateAsync(nint hwnd)
    {
        Calls.Add("minimize");
        Minimize();
    }

    public bool MoveAsync(nint hwnd, ParkedRect rect, bool resize)
    {
        Calls.Add("move");
        if (!Running) return false;

        // 最小化着：挪的是图标，还原之后它照样回到常规位置。
        if (Iconic) return true;

        Rect = resize ? rect : rect with { Width = Rect.Width, Height = Rect.Height };
        return true;
    }

    public nint ForegroundWindow() => Foreground;

    public IReadOnlyList<ParkedRect> WorkAreas() => Screens;

    public ParkedRect PrimaryWorkArea() => Primary;
}

internal static class TestSettings
{
    /// <summary>一份存到临时文件的配置。并行跑的测试各有各的文件，不会互相覆盖，也碰不到用户真实的 settings.json。</summary>
    public static AppSettings Create()
    {
        var path = Path.Combine(
            Path.GetTempPath(), "lyricgloss-tests-" + Environment.ProcessId, "settings-" + Guid.NewGuid().ToString("N") + ".json");
        return new AppSettings { StorePath = path };
    }

    /// <summary>「重启」：从同一个文件读回来。</summary>
    public static AppSettings Reload(AppSettings settings) => AppSettings.Load(settings.StorePath!);
}

/// <summary>
/// 「把 Apple Music 藏起来」的还原路径。
///
/// 这一批钉的是这套代码自己定为**最不能接受**的那种失败：桌面上留下一个找不回来的 Apple Music 窗口。
/// 它不报错、不闪退，用户只会觉得 Apple Music 打不开了，而且完全想不到是这个程序干的。
/// </summary>
public class AppleMusicParkerTests
{
    private static readonly ParkedRect Original = new(91, 129, 1129, 671);

    private static bool OnScreen(ParkedRect rect) =>
        WindowParking.IsReachable(rect, [new ParkedRect(0, 0, 1920, 1040)]);

    [Fact]
    public void 还原时AppleMusic没在运行就记成待还原_原位留在盘上()
    {
        // 本程序退出时 Apple Music 已经关了（或者强杀后重启时它还没开）。原来这里连标志带矩形一起清掉，
        // 注释说「位置早就被 Apple Music 自己记住并恢复了」—— 可它记住的恰恰是屏幕外那个位置，
        // 下次启动就落在那儿，再没有任何东西去拿它。
        var settings = TestSettings.Create();
        var desktop = new FakeAppleMusicDesktop(Original);
        var parker = new AppleMusicParker(settings, desktop);

        Assert.Equal(ParkOutcome.Parked, parker.Park());
        Assert.False(OnScreen(desktop.Rect));

        desktop.Running = false;
        Assert.Equal(RestoreOutcome.Pending, parker.Restore());

        // 不能还亮着「藏着」：托盘那一项、眼睛、托管器都按它走，窗口却根本不存在。
        Assert.False(settings.AppleMusicHidden);
        Assert.True(settings.AppleMusicRestorePending);
        Assert.Equal([91, 129, 1129, 671], settings.AppleMusicRect!);

        // 必须落了盘：本程序与 Apple Music 谁先启动不一定。
        var reloaded = TestSettings.Reload(settings);
        Assert.True(reloaded.AppleMusicRestorePending);
        Assert.Equal([91, 129, 1129, 671], reloaded.AppleMusicRect!);
    }

    [Fact]
    public void 待还原_认到落在屏幕外的主窗口时拉回原位()
    {
        var settings = TestSettings.Create();
        var desktop = new FakeAppleMusicDesktop(Original);
        var parker = new AppleMusicParker(settings, desktop);
        parker.Park();
        desktop.Running = false;
        parker.Restore();

        // Apple Music 下次启动回到它记住的屏幕外位置。
        desktop.Running = true;
        Assert.False(OnScreen(desktop.Rect));

        Assert.True(parker.TryFinishPendingRestore());

        Assert.Equal(Original, desktop.Rect);
        Assert.False(settings.AppleMusicRestorePending);
        Assert.Null(settings.AppleMusicRect);
    }

    [Fact]
    public void 待还原_它已经在屏幕上就不动它()
    {
        // Apple Music 没记住屏幕外的位置、或者用户自己拖回来了：不该再把它挪到「原位」去。
        var settings = TestSettings.Create();
        settings.AppleMusicRestorePending = true;
        settings.AppleMusicRect = [91, 129, 1129, 671];
        var somewhereElse = new ParkedRect(400, 300, 900, 600);
        var desktop = new FakeAppleMusicDesktop(somewhereElse);
        var parker = new AppleMusicParker(settings, desktop);

        Assert.True(parker.TryFinishPendingRestore());

        Assert.Equal(somewhereElse, desktop.Rect);
        Assert.DoesNotContain("move", desktop.Calls);
        Assert.False(settings.AppleMusicRestorePending);
    }

    [Fact]
    public void 待还原_只露一像素也算够不着()
    {
        // 后台托管藏着时把常规位置设成了只露 1 像素（SliverLeft），Apple Music 记住的可能是那里。
        // 它不「整个在左边界之外」，只按 LooksParked 判就会当成已经在屏幕上、清掉待还原 —— 而它点不着。
        var settings = TestSettings.Create();
        settings.AppleMusicRestorePending = true;
        settings.AppleMusicRect = [91, 129, 1129, 671];
        var sliver = new ParkedRect(WindowParking.SliverLeft(0, 1129), 129, 1129, 671);
        Assert.False(WindowParking.LooksParked(sliver, 0));

        var desktop = new FakeAppleMusicDesktop(sliver);
        var parker = new AppleMusicParker(settings, desktop);

        Assert.True(parker.TryFinishPendingRestore());
        Assert.Equal(Original, desktop.Rect);
    }

    [Fact]
    public void 待还原_最小化着的窗口改常规位置而不是挪图标()
    {
        // 对最小化着的窗口 SetWindowPos 挪的是任务栏图标那个框，用户点任务栏之后它照样回到屏幕外 ——
        // 而待还原已经清了，没人再管它。
        var settings = TestSettings.Create();
        settings.AppleMusicRestorePending = true;
        settings.AppleMusicRect = [91, 129, 1129, 671];
        var desktop = new FakeAppleMusicDesktop(new ParkedRect(-1529, 129, 1129, 671));
        desktop.Minimize();
        var parker = new AppleMusicParker(settings, desktop);

        Assert.True(parker.TryFinishPendingRestore());

        Assert.True(desktop.Iconic);
        Assert.Equal(Original, desktop.Normal);
        desktop.UserRestores();
        Assert.Equal(Original, desktop.Rect);
    }

    [Fact]
    public void 待还原_AppleMusic没响应时先不动()
    {
        // SetWindowPlacement 是同步的，对卡死的窗口调会把本程序一起拖成「未响应」（2026-09-12 实测过同类）。
        var settings = TestSettings.Create();
        settings.AppleMusicRestorePending = true;
        settings.AppleMusicRect = [91, 129, 1129, 671];
        var desktop = new FakeAppleMusicDesktop(new ParkedRect(-1529, 129, 1129, 671)) { Hung = true };
        desktop.Minimize();
        var parker = new AppleMusicParker(settings, desktop);

        Assert.False(parker.TryFinishPendingRestore());

        Assert.True(settings.AppleMusicRestorePending);
        Assert.Empty(desktop.Calls);
        Assert.Equal(0, desktop.SyncCallsWhileHung);
    }

    [Fact]
    public void 藏着的窗口被最小化之后还原_改的是它还原之后的位置()
    {
        // Win+D、任务栏右键最小化，都能让一个藏在屏幕外的窗口进入最小化。这时还原只挪图标的话，
        // 标志清了、用户点任务栏，它回到屏幕外。
        var settings = TestSettings.Create();
        var desktop = new FakeAppleMusicDesktop(Original);
        var parker = new AppleMusicParker(settings, desktop);
        parker.Park();
        desktop.Minimize();
        Assert.False(OnScreen(desktop.Normal));

        Assert.Equal(RestoreOutcome.Restored, parker.Restore());

        desktop.UserRestores();
        Assert.Equal(Original, desktop.Rect);
        Assert.False(settings.AppleMusicHidden);
    }

    [Fact]
    public void AppleMusic最小化着时手动藏起来_原位按常规位置记不按图标框()
    {
        // 原来读到的是 -32000 附近、160×28 的图标框：被判成「本来就在屏幕外」，原位换成兜底位置、宽高却照抄 160×28，
        // 之后任何一次「拿回」都把 Apple Music 挪到主屏左上角、缩成它允许的最小尺寸。
        var settings = TestSettings.Create();
        var desktop = new FakeAppleMusicDesktop(Original);
        desktop.Minimize();
        var parker = new AppleMusicParker(settings, desktop);

        Assert.Equal(ParkOutcome.ParkedFromMinimized, parker.Park());

        Assert.Equal([91, 129, 1129, 671], settings.AppleMusicRect!);
        Assert.True(settings.AppleMusicHidden);

        // 真的藏到了屏幕外（不再最小化着 —— 那样歌词页一行都不在 UIA 树上），尺寸没动。
        Assert.False(desktop.Iconic);
        Assert.False(OnScreen(desktop.Rect));
        Assert.Equal(Original.Width, desktop.Rect.Width);

        Assert.Equal(RestoreOutcome.Restored, parker.Restore());
        Assert.Equal(Original, desktop.Rect);
    }

    [Fact]
    public void 迷你播放器开着时手动藏起来不动主窗口()
    {
        // 迷你播放器模式下主窗口是 Apple Music 自己最小化的。上面那条「最小化着也能藏」会把它还原到屏幕外，
        // 等于把主窗口从迷你播放器模式里硬拽出来（托管那边为此专门等 350ms 看迷你播放器出没出来）。
        var settings = TestSettings.Create();
        var desktop = new FakeAppleMusicDesktop(Original) { MiniPlayer = true };
        desktop.Minimize();
        var parker = new AppleMusicParker(settings, desktop);

        Assert.Equal(ParkOutcome.MiniPlayer, parker.Park());

        Assert.Empty(desktop.Calls);
        Assert.True(desktop.Iconic);
        Assert.False(settings.AppleMusicHidden);
    }

    [Fact]
    public void 待还原时用户又点了藏起来_原位用待还原那一份()
    {
        // Apple Music 已经落在屏幕外（待还原还没来得及办）时用户点「藏起来」：当前位置不能当原位，
        // 兜底位置也不如盘上那份真的原位。
        var settings = TestSettings.Create();
        settings.AppleMusicRestorePending = true;
        settings.AppleMusicRect = [91, 129, 1129, 671];
        var desktop = new FakeAppleMusicDesktop(new ParkedRect(-1529, 129, 1129, 671));
        var parker = new AppleMusicParker(settings, desktop);

        Assert.Equal(ParkOutcome.Parked, parker.Park());

        Assert.Equal([91, 129, 1129, 671], settings.AppleMusicRect!);
        Assert.False(settings.AppleMusicRestorePending);
        Assert.Equal(RestoreOutcome.Restored, parker.Restore());
        Assert.Equal(Original, desktop.Rect);
    }

    [Fact]
    public void AppleMusic没响应时还原不动标志也不发同步调用()
    {
        var settings = TestSettings.Create();
        var desktop = new FakeAppleMusicDesktop(Original);
        var parker = new AppleMusicParker(settings, desktop);
        parker.Park();
        desktop.Minimize();
        desktop.Hung = true;
        desktop.Calls.Clear();

        Assert.Equal(RestoreOutcome.Hung, parker.Restore());

        Assert.True(settings.AppleMusicHidden);
        Assert.Empty(desktop.Calls);
        Assert.Equal(0, desktop.SyncCallsWhileHung);
    }

    /// <summary>
    /// 认窗口不许回到 <c>Process.MainWindowHandle</c>：迷你播放器模式下它返回的是迷你播放器，
    /// 手动「藏起来」原来就因此可能藏的是迷你播放器、还原挪的却是主窗口（还套上迷你播放器的尺寸），
    /// 迷你播放器留在屏幕外、标志却已清掉。按源码扫这三个文件（注释不算）。
    /// </summary>
    [Fact]
    public void 藏起来这一套不许用MainWindowHandle认窗口()
    {
        var src = Path.GetFullPath(Path.Combine(SourceDirectory(), "..", "..", "src", "LyricGloss"));
        string[] files = ["AppleMusicParker.cs", "AppleMusicCustodian.cs", "AppleMusicDesktop.cs"];

        foreach (var file in files)
        {
            var path = Path.Combine(src, file);
            Assert.True(File.Exists(path), $"找不到 {path}");

            var code = File.ReadAllLines(path)
                .Select(line => line.Contains("//", StringComparison.Ordinal) ? line[..line.IndexOf("//", StringComparison.Ordinal)] : line);
            Assert.DoesNotContain(code, line => line.Contains("MainWindowHandle", StringComparison.Ordinal));
        }
    }

    private static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}

/// <summary>
/// 托管器里与「藏起来」相关的几条：被激活就还原不看托管开关、歌词条「×」收起时 Apple Music 不待在屏幕外。
/// 托管器建 DispatcherTimer，所以在 STA 线程上跑；只调 Sync / HandleWinEvent / ConfirmActivation，不装钩子。
/// </summary>
public class CustodianWindowTests
{
    private static readonly ParkedRect Original = new(91, 129, 1129, 671);

    private sealed class Rig
    {
        public readonly AppSettings Settings = TestSettings.Create();
        public readonly FakeAppleMusicDesktop Desktop = new(Original);
        public readonly BarSession Session;
        public readonly AppleMusicParker Parker;
        public readonly AppleMusicCustodian Custodian;
        public long Now = 100_000;
        public int HiddenChanged;

        public Rig(bool custody)
        {
            Settings.AppleMusicCustody = custody;
            Settings.Enabled = true;
            Settings.DisplayMode = DisplayMode.Bar;
            Session = new BarSession(Settings);
            Parker = new AppleMusicParker(Settings, Desktop, () => Now);
            Custodian = new AppleMusicCustodian(
                Settings, Desktop, Parker, Session, new LyricsPageKeeper(), new AppleMusicFavoriteChannel(),
                () => { }, () => HiddenChanged++, () => Now);
        }

        /// <summary>
        /// 用户点了任务栏图标：钩子收到前台事件 → 250ms 后确认。定时器在测试线程上不会自己响，
        /// 所以按「收下了才确认」替它响一次 —— 收都没收下（门挂回托管开关下面）就不该确认。
        /// </summary>
        public void UserActivates()
        {
            Desktop.Foreground = FakeAppleMusicDesktop.Main;
            Custodian.HandleWinEvent(Win32.EVENT_SYSTEM_FOREGROUND, FakeAppleMusicDesktop.Main);
            if (Custodian.ActivationArmed) Custodian.ConfirmActivation();
        }
    }

    private static void OnSta(Action action) => Assert.Null(StaThread.Run(action));

    [Fact]
    public void 托管关着时手动藏起的窗口被激活也会还原() => OnSta(() =>
    {
        // 原来「被激活就还原」挂在托管开关下面（默认关）：默认配置下藏起来之后点任务栏，
        // 用户只得到一个看不见、却抢着键盘输入的前台窗口（空格就是暂停）。
        var rig = new Rig(custody: false);
        Assert.Equal(ParkOutcome.Parked, rig.Parker.Park());
        rig.Now += 10_000;

        rig.UserActivates();

        Assert.False(rig.Settings.AppleMusicHidden);
        Assert.Equal(Original, rig.Desktop.Rect);
        Assert.Equal(1, rig.HiddenChanged);
    });

    [Fact]
    public void 刚藏起来紧跟着的那一下激活不算() => OnSta(() =>
    {
        // 「被激活就还原」不再只给托管用之后，藏完紧跟着的一次激活（托盘菜单收起时系统把前台还回去之类）
        // 不能把刚藏好的窗口又挪回来。
        var rig = new Rig(custody: false);
        rig.Parker.Park();
        rig.Now += AppleMusicCustodian.SelfInflictedMs - 1;

        rig.UserActivates();

        Assert.True(rig.Settings.AppleMusicHidden);
    });

    [Fact]
    public void 待还原_AppleMusic被激活时拉回来_托管关着也一样() => OnSta(() =>
    {
        var rig = new Rig(custody: false);
        rig.Parker.Park();
        rig.Desktop.Running = false;
        rig.Parker.Restore();
        rig.Desktop.Running = true;
        rig.Now += 60_000;

        rig.UserActivates();

        Assert.Equal(Original, rig.Desktop.Rect);
        Assert.False(rig.Settings.AppleMusicRestorePending);
    });

    [Fact]
    public void 点叉收起歌词条时_托管藏着的AppleMusic还成最小化() => OnSta(() =>
    {
        // 歌词条看不见、Apple Music 也在屏幕外，用户手上就一个窗口都没有了。
        // 托管藏的是用户最小化的那一个：还成最小化，它的常规位置必须是原位。
        var rig = new Rig(custody: true);
        rig.Desktop.Minimize();
        rig.Custodian.Sync();
        Assert.True(rig.Settings.AppleMusicHidden);
        Assert.False(OnScreen(rig.Desktop.Rect));

        rig.Session.Hide("测试");
        rig.Custodian.Sync();

        Assert.False(rig.Settings.AppleMusicHidden);
        Assert.True(rig.Desktop.Iconic);
        Assert.Equal(Original, rig.Desktop.Normal);
    });

    [Fact]
    public void 点叉收起歌词条时_手动藏起的AppleMusic挪回屏幕上() => OnSta(() =>
    {
        var rig = new Rig(custody: false);
        rig.Parker.Park();

        rig.Session.Hide("测试");
        rig.Custodian.Sync();

        Assert.False(rig.Settings.AppleMusicHidden);
        Assert.False(rig.Desktop.Iconic);
        Assert.Equal(Original, rig.Desktop.Rect);
    });

    [Fact]
    public void 歌词条收着时不接管最小化_叫回之后照常接管() => OnSta(() =>
    {
        // 收着的时候接管就是又把 Apple Music 藏到屏幕外 —— 两个窗口都看不见。
        var rig = new Rig(custody: true);
        rig.Session.Hide("测试");
        rig.Desktop.Minimize();

        rig.Custodian.Sync();
        Assert.False(rig.Settings.AppleMusicHidden);
        Assert.True(rig.Desktop.Iconic);
        Assert.False(rig.Custodian.CustodyActive);

        rig.Session.Show("测试");
        rig.Custodian.Sync();
        Assert.True(rig.Settings.AppleMusicHidden);
        Assert.False(rig.Desktop.Iconic);
    });

    private static bool OnScreen(ParkedRect rect) =>
        WindowParking.IsReachable(rect, [new ParkedRect(0, 0, 1920, 1040)]);
}
