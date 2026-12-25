using LyricGloss.Core.Audio;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 捕获线程上的异常不带走进程，一路出错不连累另外两路。
///
/// 原来捕获线程按类型列名单接异常，频谱那一路又没有自己包着：空引用、越界这类一冒出来，
/// 整个程序当场消失（那条线程上没有别的人接）。
/// </summary>
public class LoopbackFaultTests
{
    private static readonly float[] Batch = new float[480];

    /// <summary>不是正数的采样率会让频谱分析器抛 —— 拿它当「频谱这一路出错」。</summary>
    private const int BadRate = 0;

    [Fact]
    public void 频谱那一路抛了_不冒出去_和声轮廓照样收到()
    {
        using var hub = new LoopbackHub();
        using var spectrum = new SpectrumMonitor();
        Assert.ThrowsAny<Exception>(() => spectrum.OnSamples(Batch, BadRate));   // 前提：它真的会抛

        var received = 0;
        hub.Spectrum = spectrum;
        hub.Structure = (mono, _, _) => received += mono.Length;

        hub.OnSamples(Batch, BadRate);

        Assert.Equal(480, received);
    }

    [Fact]
    public void 一直抛的那一路停掉_另外两路照常_控制器每拍重新赋值也不复活()
    {
        using var hub = new LoopbackHub();
        using var spectrum = new SpectrumMonitor();
        var kicks = new KickFeed();
        var calls = 0;
        LoopbackTap broken = (_, _, _) =>
        {
            calls++;
            throw new InvalidOperationException();
        };

        hub.Spectrum = spectrum;
        hub.Kicks = kicks;
        for (var i = 0; i < 300; i++)
        {
            hub.Structure = broken;   // 控制器每拍都会这么写一遍
            hub.OnSamples(Batch, 48_000);
        }

        Assert.InRange(calls, 1, 30);
        var frames = spectrum.FrameCount;
        Assert.True(frames > 100);

        // 摘下再接上（暂停、关开关再打开）：再给一次机会。
        hub.Structure = null;
        hub.Structure = broken;
        var before = calls;
        hub.OnSamples(Batch, 48_000);
        Assert.Equal(before + 1, calls);

        // 换一个好的：照常收。
        var received = 0;
        hub.Structure = (_, _, _) => received++;
        for (var i = 0; i < 50; i++) hub.OnSamples(Batch, 48_000);
        Assert.Equal(50, received);
    }

    [Fact]
    public void 频谱一直抛也停掉_接着的好样本不再给它()
    {
        using var hub = new LoopbackHub();
        using var spectrum = new SpectrumMonitor();
        hub.Spectrum = spectrum;
        for (var i = 0; i < 100; i++) hub.OnSamples(Batch, BadRate);

        for (var i = 0; i < 100; i++) hub.OnSamples(Batch, 48_000);
        Assert.Equal(0, spectrum.FrameCount);

        hub.Spectrum = null;
        hub.Spectrum = spectrum;
        for (var i = 0; i < 100; i++) hub.OnSamples(Batch, 48_000);
        Assert.True(spectrum.FrameCount > 0);
    }

    /// <summary>
    /// 认底鼓那一路同样。它自己挡得很严、造不出每批都抛的输入，所以把里面的检测器拆掉来演：
    /// 停掉之后换回好的也不再收，要重新接上才再给一次机会。
    /// </summary>
    [Fact]
    public void 认底鼓一直抛也停掉_重新接上才再开()
    {
        var samples = KickSynth.FourOnTheFloor(48_000, 10).Samples;
        using var hub = new LoopbackHub();
        var kicks = new KickFeed();
        var heard = 0;
        kicks.Kicked += () => heard++;
        hub.Kicks = kicks;

        int Play()
        {
            heard = 0;
            for (var at = 0; at + 480 <= samples.Length; at += 480) hub.OnSamples(samples.AsSpan(at, 480).ToArray(), 48_000);
            return heard;
        }

        Assert.True(Play() > 5);

        var field = typeof(KickFeed).GetField("_detector", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var detector = field.GetValue(kicks);
        field.SetValue(kicks, null);
        for (var i = 0; i < 100; i++) hub.OnSamples(Batch, 48_000);
        field.SetValue(kicks, detector);

        hub.Kicks = kicks;   // 控制器每拍都会这么写一遍，不算重新接上
        Assert.Equal(0, Play());

        hub.Kicks = null;
        hub.Kicks = kicks;
        Assert.True(Play() > 5);
    }

    [Fact]
    public void 偶尔抛一次的不停()
    {
        using var hub = new LoopbackHub();
        var calls = 0;
        hub.Structure = (_, _, _) =>
        {
            if (++calls % 10 == 0) throw new InvalidOperationException();
        };
        for (var i = 0; i < 1000; i++) hub.OnSamples(Batch, 48_000);
        Assert.Equal(1000, calls);
    }

    [Fact]
    public void 捕获线程上冒出名单以外的异常_按起不来处理_进程还在()
    {
        // 找「该听谁」这一步要枚举别的进程，什么都可能抛。原来空引用、Win32Exception 都不在名单里。
        using var capture = new LoopbackCapture((_, _) => { }, () => throw new NullReferenceException());
        Assert.True(capture.Start());
        Assert.True(SpinWait.SpinUntil(() => capture.Failed, 5000));
        Assert.False(capture.IsRunning);
    }

    [Fact]
    public void 一开就出错的捕获不会每拍重开()
    {
        var crashes = new LoopbackCrashes();
        for (var i = 1; i < LoopbackCrashes.Limit; i++) Assert.False(crashes.GiveUpAfter(livedMs: 20));
        Assert.True(crashes.GiveUpAfter(livedMs: 20));

        // 活得够久的从头数：放了一晚上的歌、隔几个小时出一次错，不该把功能关掉。
        var rare = new LoopbackCrashes();
        for (var i = 0; i < 50; i++) Assert.False(rare.GiveUpAfter(livedMs: 60_000));
    }

    [Fact]
    public void 真的开起来的捕获_回调一直抛_重开几次之后放弃()
    {
        // 按进程捕获要 build 20348 及以上，见 LoopbackSourceTests 里那条；对准的是测试进程自己。
        if (Environment.OSVersion.Version.Build < 20348) return;

        var calls = 0;
        using var capture = new LoopbackCapture(
            (_, _) =>
            {
                Interlocked.Increment(ref calls);
                throw new NullReferenceException();
            },
            () => new LoopbackTarget(Environment.ProcessId, "testhost", "测试"));

        // hub 的 Ensure 就是这么每拍拉一次的。
        Assert.True(SpinWait.SpinUntil(() =>
        {
            if (!capture.Failed && !capture.IsRunning) capture.Start();
            Thread.Sleep(20);
            return capture.Failed;
        }, 20_000));

        Assert.True(capture.Target.IsProcess);
        Assert.Equal(LoopbackCrashes.Limit, calls);
    }
}
