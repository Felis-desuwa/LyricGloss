using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Threading;
using LyricGloss.Core.Diagnostics;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 没人接的异常。
///
/// 原来一处兜底都没有：任何一条线程上漏一个，整个程序当场消失，日志里一行都没有，
/// Apple Music 还留在屏幕外。
/// </summary>
public class UnhandledErrorTests
{
    // ==================== 日志里写什么 ====================

    private static void ParseSomething() => JsonSerializer.Deserialize<int>("\"一句歌词 sk-secret-key\"");

    private static async Task FailLater()
    {
        await Task.Yield();
        ParseSomething();
    }

    private static Exception Catch(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            return ex;
        }

        throw new InvalidOperationException("本该抛的没抛");
    }

    [Fact]
    public void 摘要里有类型和我们自己的方法_没有异常消息()
    {
        var wrapped = new InvalidOperationException(
            "请求 https://example.com/?key=sk-secret-key 失败：一句歌词", Catch(ParseSomething));

        var digest = ExceptionDigest.Describe(wrapped);

        Assert.StartsWith("InvalidOperationException 0x80131509 ← JsonException", digest);
        Assert.Contains("UnhandledErrorTests.ParseSomething", digest);
        Assert.DoesNotContain("歌词", digest);
        Assert.DoesNotContain("secret", digest);
        Assert.DoesNotContain("example.com", digest);
        Assert.DoesNotContain("System.Text.Json", digest);   // 别人的帧不列，日志一行就够长了
    }

    [Fact]
    public async Task 异步方法和lambda还原成写它的那个方法()
    {
        var error = await Assert.ThrowsAsync<JsonException>(FailLater);
        Assert.Contains("UnhandledErrorTests.ParseSomething < UnhandledErrorTests.FailLater", ExceptionDigest.Describe(error));

        var value = 3;
        Action lambda = () => throw new IOException("C:\\Users\\某人\\secret " + value);
        var digest = ExceptionDigest.Describe(Catch(lambda));
        Assert.Contains("UnhandledErrorTests.异步方法和lambda还原成写它的那个方法", digest);
        Assert.DoesNotContain("某人", digest);
    }

    [Fact]
    public void 没有堆栈_全是别人的帧_空的_都说得出话()
    {
        Assert.Equal("IOException 0x80131620 @ （没有堆栈）", ExceptionDigest.Describe(new IOException("x")));
        Assert.Equal("未知", ExceptionDigest.Describe(null));

        var deep = new AggregateException(new AggregateException(new AggregateException(new AggregateException(new IOException("x")))));
        Assert.Equal(3, ExceptionDigest.Describe(deep).Split('←').Length - 1);
    }

    // ==================== 放过去还是退出 ====================

    private long _now = 1_000_000;

    private UnhandledErrorPolicy Policy() => new(() => _now);

    private static readonly Exception Ordinary = new InvalidOperationException();

    [Fact]
    public void 偶尔一个不带走程序()
    {
        var policy = Policy();
        for (var i = 0; i < 50; i++)
        {
            Assert.Equal(UnhandledErrorVerdict.Continue, policy.Judge(Ordinary, ready: true));
            _now += 60_000;
        }
    }

    [Fact]
    public void 一次点击引出的一小串也放过去()
    {
        var policy = Policy();
        for (var i = 0; i < UnhandledErrorPolicy.BurstCount - 1; i++)
        {
            Assert.Equal(UnhandledErrorVerdict.Continue, policy.Judge(Ordinary, ready: true));
        }
    }

    [Theory]
    [InlineData(30, 1_000)]      // 动效那条 30ms 的定时器
    [InlineData(500, 5_000)]     // 看门狗
    [InlineData(8_000, 300_000)] // 十来秒一次的：短窗看不出来，长窗看得出来
    public void 每拍都抛的定时器_不会一直假活着(int everyMs, int withinMs)
    {
        var policy = Policy();
        var start = _now;
        while (policy.Judge(Ordinary, ready: true) == UnhandledErrorVerdict.Continue)
        {
            _now += everyMs;
            Assert.InRange(_now - start, 0, withinMs);
        }
    }

    [Fact]
    public void 决定退出只说一次_之后的都不用管()
    {
        var policy = Policy();
        Assert.Equal(UnhandledErrorVerdict.Exit, policy.Judge(new OutOfMemoryException(), ready: true));
        Assert.Equal(UnhandledErrorVerdict.AlreadyExiting, policy.Judge(Ordinary, ready: true));
        Assert.Equal(UnhandledErrorVerdict.AlreadyExiting, policy.Judge(new OutOfMemoryException(), ready: true));
    }

    [Fact]
    public void 救不回来的_托盘都还没有的_当场退出()
    {
        var renderThread = new COMException("x", unchecked((int)0x88980406));
        Assert.Equal(UnhandledErrorVerdict.Exit, Policy().Judge(new InvalidOperationException("x", renderThread), ready: true));
        Assert.Equal(UnhandledErrorVerdict.Exit, Policy().Judge(Ordinary, ready: false));
        Assert.Equal(UnhandledErrorVerdict.Continue, Policy().Judge(new COMException("x", unchecked((int)0x80004005)), ready: true));
    }

    // ==================== 接在哪 ====================

    private sealed class Net
    {
        public int Exits;
        public int Rescues;
        public bool Ready = true;
        public readonly ErrorNet It;

        /// <summary>交给 WinForms 的处理函数。只记下来、不真挂：见 <see cref="ErrorNet.Attach(Dispatcher, Action{ThreadExceptionEventHandler})"/>。</summary>
        public readonly List<ThreadExceptionEventHandler> ToForms = [];

        public void Attach(Dispatcher dispatcher) => It.Attach(dispatcher, ToForms.Add);

        public Net(Action? rescue = null) => It = new ErrorNet(
            new UnhandledErrorPolicy(() => 0), () => Ready, () => Exits++, () =>
            {
                Rescues++;
                rescue?.Invoke();
            });
    }

    /// <summary>把消息循环跑到手上的活都做完。</summary>
    private static void Pump(Dispatcher dispatcher)
    {
        var frame = new DispatcherFrame();
        dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    [Fact]
    public void 界面线程上抛一个_消息循环接着跑_反复抛才退出()
    {
        Assert.Null(StaThread.Run(() =>
        {
            var net = new Net();
            var dispatcher = Dispatcher.CurrentDispatcher;
            net.Attach(dispatcher);

            var after = 0;
            dispatcher.BeginInvoke(() => throw new InvalidOperationException());
            dispatcher.BeginInvoke(() => after++);
            Pump(dispatcher);
            Assert.Equal(1, after);
            Assert.Equal(0, net.Exits);

            for (var i = 0; i < 20; i++) dispatcher.BeginInvoke(() => throw new InvalidOperationException());
            Pump(dispatcher);
            Assert.Equal(1, net.Exits);
        }));
    }

    [Fact]
    public void 托盘菜单那一侧的异常也接得到()
    {
        // WinForms 自己先把异常接走，到不了 Dispatcher 那个事件；不挂 ThreadException 的话弹的是框架自带的对话框。
        // **不许真的让 WinForms 的消息循环去抛**：接不住时那个对话框会弹在跑测试的人面前。
        Assert.Null(StaThread.Run(() =>
        {
            var net = new Net { Ready = false };
            net.Attach(Dispatcher.CurrentDispatcher);

            Assert.Single(net.ToForms)(null!, new ThreadExceptionEventArgs(new InvalidOperationException()));
            Assert.Equal(1, net.Exits);
        }));

        // 程序里用的那个入口真的挂到了 WinForms 上，只能按源码看。
        var source = File.ReadAllText(Path.Combine(SourceRoot(), "src", "LyricGloss", "ErrorNet.cs"));
        Assert.Contains("Attach(dispatcher, handler => Forms.Application.ThreadException += handler);", source);
    }

    private static string SourceRoot([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    [Fact]
    public void 收尾那一步自己抛了_兜底不再抛()
    {
        var net = new ErrorNet(new UnhandledErrorPolicy(), () => false, () => throw new InvalidOperationException(), () => { });
        Assert.False(net.OnUi(Ordinary));   // 没处理成，让它照原样往上走
        Assert.True(net.OnUi(Ordinary));    // 已经在退了
    }

    [Fact]
    public void 别的线程上出事_挪回窗口_挪的时候再出错也不抛()
    {
        var net = new Net(rescue: () => throw new InvalidOperationException());
        net.It.OnProcess(Ordinary);
        net.It.OnProcess(null);
        net.It.OnTask(new AggregateException(Ordinary));
        Assert.Equal(2, net.Rescues);
        Assert.Equal(0, net.Exits);
    }

    [Fact]
    public void 别的线程上出事_挪窗口卡住了_不跟着一直卡()
    {
        // 进程反正要没了：Apple Music 那头不回话时，不能变成一个退不掉的进程。
        using var release = new ManualResetEventSlim(false);
        var net = new Net(rescue: () => release.Wait());
        try
        {
            Assert.True(Task.Run(() => net.It.OnProcess(Ordinary)).Wait(10_000));
            Assert.Equal(1, net.Rescues);
        }
        finally
        {
            release.Set();
        }
    }

    // ==================== 一直走着的定时器 ====================

    /// <summary>
    /// 真的 DispatcherTimer：抛一次之后还接着响，每拍都抛会走到退出。
    /// WPF 在 Tick 返回之后才排下一拍，只靠 Dispatcher.UnhandledException 接着的话，抛一次就再也不响了。
    /// </summary>
    [Fact]
    public void 定时器抛过一次照样接着响_每拍都抛才退出()
    {
        Assert.Null(StaThread.Run(() =>
        {
            var net = new Net();
            net.Attach(Dispatcher.CurrentDispatcher);

            var bare = Tick(net, wrapped: false, throwAt: n => n == 2, until: _ => false);
            Assert.Equal(2, bare);   // 前提：不包就真的停了
            Assert.Equal(0, net.Exits);

            Assert.Equal(6, Tick(net, wrapped: true, throwAt: n => n == 2, until: n => n == 6));
            Assert.Equal(0, net.Exits);

            Tick(net, wrapped: true, throwAt: _ => true, until: _ => net.Exits > 0);
            Assert.Equal(1, net.Exits);
        }));
    }

    /// <summary>起一条 10ms 的定时器，最多跑 600ms，返回它响了几次。</summary>
    private static int Tick(Net net, bool wrapped, Func<int, bool> throwAt, Func<int, bool> until)
    {
        var frame = new DispatcherFrame();
        var ticks = 0;
        var timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(10) };
        void Work()
        {
            ticks++;
            if (until(ticks)) frame.Continue = false;
            if (throwAt(ticks)) throw new InvalidOperationException();
        }

        timer.Tick += (_, _) =>
        {
            if (wrapped) ErrorNet.RunTick(Work, net.It.OnUi);
            else Work();
        };

        var stop = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(600) };
        stop.Tick += (_, _) => frame.Continue = false;
        timer.Start();
        stop.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
        stop.Stop();
        return ticks;
    }

    [Fact]
    public void 没人当值时照原样往上抛()
    {
        // 测试里不挂兜底：窗口的定时器出了错要能看见，不能被吞掉。
        Assert.Throws<InvalidOperationException>(() => ErrorNet.RunTick(() => throw new InvalidOperationException(), null));
        Assert.Throws<InvalidOperationException>(() => ErrorNet.RunTick(() => throw new InvalidOperationException(), _ => false));
    }

    /// <summary>
    /// 新加一条一直走着的定时器、忘了包，不会有任何报错，只会在某次出错之后悄悄停掉。按源码守：
    /// 要么包了 Steady，要么一上来就 Stop（一次性的，抛了也没有下一拍可丢）。
    /// </summary>
    [Fact]
    public void 每条定时器要么包了Steady_要么是一次性的()
    {
        // 单独写了处理函数的，函数体第一句就停。
        string[] oneShot = ["OnSizingWatchdog", "EndFavoritePeek()"];
        var steady = 0;
        foreach (var file in Directory.GetFiles(Path.Combine(SourceRoot(), "src", "LyricGloss"), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(@"\obj\", StringComparison.Ordinal)) continue;
            var source = File.ReadAllText(file);
            for (var at = source.IndexOf(".Tick += ", StringComparison.Ordinal); at >= 0; at = source.IndexOf(".Tick += ", at + 1, StringComparison.Ordinal))
            {
                var handler = source.Substring(at + 9, Math.Min(160, source.Length - at - 9));
                if (handler.StartsWith("ErrorNet.Steady(", StringComparison.Ordinal))
                {
                    steady++;
                    continue;
                }

                var first = handler.Split('\n')[0];
                Assert.True(
                    oneShot.Any(first.Contains)
                    || System.Text.RegularExpressions.Regex.IsMatch(handler, @"^\(_, _\) =>\s*\{\s*\w+\.Stop\(\);"),
                    $"{Path.GetFileName(file)}：{first.Trim()}");
            }
        }

        Assert.Equal(6, steady);
    }

    /// <summary>App 起不了，按源码守：关窗时又抛、OnExit 被跳过的那条路，由进程退出那一刻接着。</summary>
    [Fact]
    public void 收尾被跳过时_进程退出那一刻还会把窗口挪回来()
    {
        var source = File.ReadAllText(Path.Combine(SourceRoot(), "src", "LyricGloss", "App.xaml.cs")).ReplaceLineEndings("\n");
        Assert.Contains("""
                    AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                    {
                        if (!_cleanedUp.IsSet) Guarded.RunWithin("把 Apple Music 挪回来", 2000, _parker.Rescue);
                    };
            """.ReplaceLineEndings("\n"), source);

        // 退出前补一次没存进去的，而且排在关歌词条之后（拖到一半被关掉的位置在那一步才存）。
        var exit = source.IndexOf("protected override void OnExit(", StringComparison.Ordinal);
        var closeBar = source.IndexOf("Guarded.Run(\"关掉歌词条\", DestroyBar);", exit, StringComparison.Ordinal);
        Assert.InRange(source.IndexOf("if (_settings.HasUnsaved) _settings.Save();", exit, StringComparison.Ordinal), closeBar, closeBar + 400);

        // 关歌词条时不存位置：存盘途中换回盘上那份设置时，旧窗口的默认位置会把它盖掉。
        var start = source.IndexOf("private void DestroyBar()", StringComparison.Ordinal);
        Assert.DoesNotContain("SaveBarGeometry(", source[start..source.IndexOf("\n    }", start, StringComparison.Ordinal)]);
    }

    // ==================== 收尾 ====================

    [Fact]
    public void 收尾时一步出错_后面的照做()
    {
        var done = new List<string>();
        Assert.False(Guarded.Run("甲", () => throw new InvalidOperationException()));
        Assert.True(Guarded.Run("乙", () => done.Add("乙")));
        Assert.Equal(["乙"], done);
    }

    [Fact]
    public void 限时的收尾_卡住了不跟着卡()
    {
        using var release = new ManualResetEventSlim(false);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(Guarded.RunWithin("卡住的", 100, () => release.Wait()));
        Assert.InRange(clock.ElapsedMilliseconds, 50, 5_000);
        release.Set();

        Assert.True(Guarded.RunWithin("正常的", 5_000, () => { }));
        Assert.False(Guarded.RunWithin("抛的", 5_000, () => throw new InvalidOperationException()));
    }

    // ==================== 启动提示合成一条 ====================

    [Fact]
    public void 几条提示合成一条气泡_空的跳过()
    {
        Assert.Null(StartupNotices.Compose());
        Assert.Null(StartupNotices.Compose(null, "", "  "));
        Assert.Equal("甲", StartupNotices.Compose(null, "甲", null));
        Assert.Equal("甲\n乙", StartupNotices.Compose("甲", null, " 乙 "));
    }

    [Fact]
    public void 放不下时整条不放_说还有几条()
    {
        var first = new string('一', 200);
        var composed = StartupNotices.Compose(first, new string('二', 100), "三")!;
        Assert.Equal(first + "\n还有 2 条提示，见日志。", composed);

        // 刚好放得下就不该少说一条。
        var exact = StartupNotices.Compose(new string('一', 200), new string('二', 54))!;
        Assert.Equal(StartupNotices.MaxLength, exact.Length);
        Assert.DoesNotContain("还有", exact);

        // 第一条自己就太长：截它，不能一条都不说。
        var huge = StartupNotices.Compose(new string('一', 400), "二")!;
        Assert.Equal(StartupNotices.MaxLength, huge.Length);
        Assert.EndsWith("…\n还有 1 条提示，见日志。", huge);
    }
}
