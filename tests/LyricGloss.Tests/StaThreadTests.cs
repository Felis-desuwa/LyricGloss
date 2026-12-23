using System.IO;
using System.Runtime.CompilerServices;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// <see cref="StaThread"/> 那把全进程锁本身。
///
/// 它错了不会当场报错：锁不住的话，窗口测试回到「五遍红一遍、每次红的不一样」，
/// 而且红的总是窗口测试自己，看起来像是被测的窗口有问题；有人在别处又手抄一个起 STA 线程的辅助方法，
/// 那个类就悄悄绕开了锁。
/// </summary>
public class StaThreadTests
{
    /// <summary>
    /// 几个测试同时要 STA 线程时，同一时刻只有一条在跑。
    /// xunit 在这个类里是串行的，所以自己从线程池同时发几个。
    /// </summary>
    [Fact]
    public void 同一时刻只有一条STA线程在跑()
    {
        var running = 0;
        var peak = 0;

        var callers = Enumerable.Range(0, 4).Select(_ => Task.Run(() => StaThread.Run(() =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref peak, now);
            Thread.Sleep(30);
            Interlocked.Decrement(ref running);
        }))).ToArray();

        Task.WaitAll(callers);
        Assert.All(callers, c => Assert.Null(c.Result));
        Assert.Equal(1, peak);
    }

    /// <summary>
    /// STA 线程里的辅助方法又调了一次 <see cref="StaThread.Run"/>：原地跑，不能自己等自己。
    /// 锁在外层调用方手里、外层在等这条线程结束 —— 再去拿锁就只能熬到超时。
    /// </summary>
    [Fact]
    public void 嵌套调用原地跑_不会自己等自己()
    {
        var outer = -1;
        var inner = -2;

        var error = StaThread.Run(
            () =>
            {
                outer = Environment.CurrentManagedThreadId;
                var nested = StaThread.Run(() => inner = Environment.CurrentManagedThreadId, timeoutSeconds: 5);
                Assert.Null(nested);
            },
            timeoutSeconds: 10);

        Assert.Null(error);
        Assert.Equal(outer, inner);
    }

    [Fact]
    public void Call把值带回来_把异常原样抛回来()
    {
        Assert.Equal(ApartmentState.STA, StaThread.Call(() => Thread.CurrentThread.GetApartmentState()));

        var thrown = Assert.Throws<InvalidOperationException>(() => StaThread.Call<int>(() => throw new InvalidOperationException("里面抛的")));
        Assert.Equal("里面抛的", thrown.Message);
    }

    /// <summary>
    /// 测试项目里除了 <see cref="StaThread"/> 自己，不许有第二处起 STA 线程 ——
    /// 原来有五份手抄的辅助方法（三个截图类、字体表、译文缩排），它们都绕开了锁。
    /// 按源码扫：测试是在本机从源码构建的，<see cref="CallerFilePathAttribute"/> 给的就是这个目录。
    /// </summary>
    [Fact]
    public void 别处不许自己起STA线程()
    {
        var directory = SourceDirectory();
        var files = Directory.GetFiles(directory, "*.cs");
        Assert.Contains(files, f => Path.GetFileName(f) == "StaThread.cs");

        var needle = "SetApartmentState" + "(ApartmentState.STA)";
        var offenders = files
            .Where(f => Path.GetFileName(f) != "StaThread.cs")
            .Where(f => File.ReadAllText(f).Contains(needle, StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ToList();

        Assert.True(offenders.Count == 0, $"这些文件自己起了 STA 线程，改用 StaThread.Run / StaThread.Call：{string.Join("、", offenders)}");
    }

    private static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    private static void InterlockedMax(ref int target, int value)
    {
        var current = Volatile.Read(ref target);
        while (value > current)
        {
            var seen = Interlocked.CompareExchange(ref target, value, current);
            if (seen == current) return;
            current = seen;
        }
    }
}
