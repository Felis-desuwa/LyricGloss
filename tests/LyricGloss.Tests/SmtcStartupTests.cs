using LyricGloss.Core.Interop;
using Windows.Media.Control;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 向系统要播放信息，第一次没要到不能就算了。
///
/// 原来只试一次：开机自启撞上系统的媒体服务还没起来，这次运行里就一直没有歌名、封面、播放状态，
/// 日志还写着「歌词采集不受影响」。这里**不向系统要真的会话**（会挂到用户正在用的 Apple Music 上），成功那一侧用替身。
/// </summary>
public class SmtcStartupTests
{
    /// <summary>不真的等：记下要等多久，手动放行。</summary>
    private sealed class FakeDelay
    {
        public readonly List<double> Waits = [];
        private TaskCompletionSource _gate = new();

        public async Task Wait(TimeSpan span, CancellationToken stop)
        {
            TaskCompletionSource gate;
            lock (Waits)
            {
                Waits.Add(span.TotalSeconds);
                gate = _gate = new TaskCompletionSource();
            }

            await gate.Task.WaitAsync(stop);
        }

        /// <summary>第 <paramref name="count"/> 次等待开始之后放行它。</summary>
        public async Task Release(int count)
        {
            await Until(() => Count >= count);
            lock (Waits) _gate.TrySetResult();
        }

        public int Count
        {
            get
            {
                lock (Waits) return Waits.Count;
            }
        }
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    [Fact]
    public async Task 第一次没成_按退避接着试_成了就停()
    {
        var delay = new FakeDelay();
        var attempts = 0;
        var recovered = -1;
        using var retry = new StartupRetry(
            _ => ++attempts <= 7 ? throw new InvalidOperationException() : Task.CompletedTask,
            delay.Wait, (_, _, _) => { }, n => recovered = n);

        await retry.StartAsync().WaitAsync(TimeSpan.FromSeconds(10));   // 第一次的结果出来就返回，不等到成功为止
        for (var i = 1; i <= 7; i++) await delay.Release(i);
        await Until(() => recovered == 7);

        Assert.Equal(8, attempts);
        Assert.Equal([1, 2, 5, 10, 30, 60, 60], delay.Waits);

        // 成功之后不再试，再叫一次开始也不会起第二条。
        await retry.StartAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(50);
        Assert.Equal(8, attempts);
    }

    [Fact]
    public async Task 一次就成_不等也不说恢复()
    {
        var delay = new FakeDelay();
        var noise = 0;
        using var retry = new StartupRetry(_ => Task.CompletedTask, delay.Wait, (_, _, _) => noise++, _ => noise++);
        await retry.StartAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, delay.Count);
        Assert.Equal(0, noise);
    }

    [Fact]
    public async Task 停掉之后不再试_等到一半也停()
    {
        var delay = new FakeDelay();
        var attempts = 0;
        var retry = new StartupRetry(
            _ =>
            {
                attempts++;
                throw new InvalidOperationException();
            }, delay.Wait, (_, _, _) => { }, _ => { });
        await retry.StartAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await Until(() => delay.Count == 1);

        retry.Dispose();
        await delay.Release(1);
        await Task.Delay(50);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task 系统那边一直失败_启动不抛_接着要()
    {
        var delay = new FakeDelay();
        var requests = 0;
        using var watcher = new SmtcWatcher(
            () =>
            {
                requests++;
                return Task.FromException<GlobalSystemMediaTransportControlsSessionManager>(
                    new System.Runtime.InteropServices.COMException("x", unchecked((int)0x80040154)));
            }, delay.Wait);

        await watcher.StartAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await delay.Release(1);
        await delay.Release(2);
        await Until(() => delay.Count == 3);
        Assert.Equal(3, requests);
        Assert.True(watcher.CurrentTrack.IsEmpty);

        watcher.Dispose();
        await Task.Delay(50);
        Assert.Equal(3, requests);
    }

    [Fact]
    public async Task 系统那边一直不回_不越压越多_也不超过调用方给的五秒()
    {
        var delay = new FakeDelay();
        var requests = 0;
        var never = new TaskCompletionSource<GlobalSystemMediaTransportControlsSessionManager>();
        using var watcher = new SmtcWatcher(
            () =>
            {
                requests++;
                return never.Task;
            }, delay.Wait) { AttemptTimeout = TimeSpan.FromMilliseconds(100) };

        // 调用方给启动留 5 秒，一次尝试要在那之前自己收场。比的是两个数，不真的拿 4 秒去卡 5 秒：
        // 整套并行时线程池一忙，差的那 1 秒不够用，会误报。
        Assert.InRange(SmtcWatcher.DefaultAttemptTimeout, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4.5));
        await watcher.StartAsync().WaitAsync(TimeSpan.FromSeconds(30));

        // 第二次尝试要等很久：销毁不许陪着它等完。
        watcher.AttemptTimeout = TimeSpan.FromMinutes(1);
        await delay.Release(1);
        await Task.Delay(100);
        Assert.Equal(1, requests);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        watcher.Dispose();
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task 退避睡到一半_挂着的请求有结果了_马上接着试()
    {
        // 系统媒体服务慢过一次尝试（4 秒）才应答：只按固定时长睡的话，歌名、封面还要空着，最多再等一分钟。
        var delay = new FakeDelay();
        var requests = 0;
        var slow = new TaskCompletionSource<GlobalSystemMediaTransportControlsSessionManager>();
        using var watcher = new SmtcWatcher(
            () => ++requests == 1
                ? slow.Task
                : Task.FromException<GlobalSystemMediaTransportControlsSessionManager>(new InvalidOperationException()), delay.Wait);

        await watcher.StartAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await Until(() => delay.Count == 1);

        // 用「失败了」代替「成了」：真的会话管理器会挂到用户正在用的 Apple Music 上。两样走的是同一条路。
        slow.SetException(new InvalidOperationException());
        await Until(() => delay.Count == 2);   // 没有放行第一次等待，也进了下一次尝试
        Assert.Equal(1, requests);             // 取走的就是挂着的那个，没有另发

        // 挂着的用完了：之后老老实实等满，不许空转。
        await Task.Delay(100);
        Assert.Equal(2, delay.Count);
        await delay.Release(2);
        await Until(() => delay.Count == 3);
        Assert.Equal(2, requests);
        Assert.Equal([1, 2, 5], delay.Waits);
    }

    // ==================== 回来得乱的读取 ====================

    /// <summary>不调 StartAsync，不碰系统会话。</summary>
    private static SmtcWatcher Idle() => new(() => throw new InvalidOperationException(), Task.Delay);

    [Fact]
    public void 连按几次下一首_先发起的晚回来_歌名不退回去()
    {
        using var watcher = Idle();
        var changes = new List<string>();
        watcher.TrackChanged += track => changes.Add(track.Title);

        Assert.True(watcher.UpdateTrack(New, 2));
        Assert.False(watcher.UpdateTrack(Old, 1));

        Assert.Equal(New.Title, watcher.CurrentTrack.Title);
        Assert.Equal([New.Title], changes);
    }

    [Fact]
    public void 同一首的旧图晚回来_不盖掉新图()
    {
        using var watcher = Idle();
        var images = new List<byte[]?>();
        watcher.ArtworkChanged += images.Add;

        watcher.UpdateTrack(New, 1);
        watcher.OnArtworkRead([2], New, 3);
        watcher.OnArtworkRead([1], New, 2);
        watcher.OnArtworkRead([9], Old, 4);   // 别的歌的，多晚发起都不要

        Assert.Equal([2], Assert.Single(images)!);
    }

    private static readonly TrackInfo Old = new("旧歌", "甲", "专辑一");
    private static readonly TrackInfo New = new("新歌", "乙", "专辑二");

    [Fact]
    public void 先发起的曲目读取晚回来_不算()
    {
        var order = new MediaReadOrder();
        var first = order.Begin();
        var second = order.Begin();

        Assert.True(order.AcceptTrack(second));
        Assert.False(order.AcceptTrack(first));
        Assert.True(order.AcceptTrack(order.Begin()));
    }

    [Fact]
    public void 上一首的封面晚到_不盖到这一首上()
    {
        var order = new MediaReadOrder();
        var old = order.Begin();
        var fresh = order.Begin();

        // 新歌的封面还没回来，光看先后挡不住它。
        Assert.False(order.AcceptArtwork(old, Old, current: New));
        Assert.True(order.AcceptArtwork(fresh, New, current: New));
        Assert.False(order.AcceptArtwork(old, Old, current: New));
    }

    [Fact]
    public void 同一首的封面读了两次_后发起的那次说了算()
    {
        // 第一次读到的常常是空的或者旧图，补读的那次才是对的；第一次晚回来不能盖回去。
        var order = new MediaReadOrder();
        var first = order.Begin();
        var retry = order.Begin();
        Assert.True(order.AcceptArtwork(retry, New, New));
        Assert.False(order.AcceptArtwork(first, New, New));

        // 转一圈换回原来那首：以前读的一样不算。
        Assert.False(order.AcceptArtwork(first, Old, Old));
    }

    [Fact]
    public void 会话字段只许抄出来用()
    {
        // 判完空再读一次字段，中间会话被别的线程摘掉就是空引用（Apple Music 正好退出的那一刻）。
        // 造不出假的系统会话，只能按源码看：除了挂上与摘掉，字段只出现在「抄到局部变量」和比较里。
        var source = System.IO.File.ReadAllText(System.IO.Path.Combine(SourceRoot(), "src", "LyricGloss.Core", "Interop", "SmtcWatcher.cs"));
        Assert.DoesNotContain("_session.", source);
    }

    private static string SourceRoot()
    {
        var at = AppContext.BaseDirectory;
        while (at is not null && !System.IO.File.Exists(System.IO.Path.Combine(at, "LyricGloss.sln"))) at = System.IO.Path.GetDirectoryName(at);
        return at!;
    }
}
