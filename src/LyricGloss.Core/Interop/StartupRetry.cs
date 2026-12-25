using LyricGloss.Core.Diagnostics;

namespace LyricGloss.Core.Interop;

/// <summary>
/// 起一样依赖系统服务的东西：没起来就按退避接着试，直到成功或被停掉。同一时刻只有一次尝试在跑，成功之后再不会调它。
/// </summary>
internal sealed class StartupRetry : IDisposable
{
    /// <summary>
    /// 头几次密一点：开机自启撞上系统服务还没起来，几秒之内就好了。之后每分钟一次，一直试 ——
    /// 只是向系统问一句，不碰 Apple Music，而放弃就等于要用户自己想到重开程序。
    /// </summary>
    internal static readonly IReadOnlyList<TimeSpan> Backoff =
    [
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60),
    ];

    private readonly Func<CancellationToken, Task> _attempt;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Action<Exception, int, TimeSpan> _failed;
    private readonly Action<int> _recovered;
    private readonly CancellationTokenSource _stop = new();
    private Task? _first;

    /// <param name="attempt">试一次。失败时要自己把做了一半的撤掉再抛。</param>
    /// <param name="failed">（原因、累计失败几次、多久之后再试）</param>
    /// <param name="recovered">失败过之后终于成了（之前失败了几次）。</param>
    public StartupRetry(
        Func<CancellationToken, Task> attempt, Func<TimeSpan, CancellationToken, Task> delay,
        Action<Exception, int, TimeSpan> failed, Action<int> recovered)
    {
        _attempt = attempt;
        _delay = delay;
        _failed = failed;
        _recovered = recovered;
    }

    /// <summary>第一次有结果就完成，成没成都不抛。重复调用不会起第二条。</summary>
    public Task StartAsync()
    {
        if (_first is { } running) return running;

        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _first = first.Task;
        _ = RunAsync(first);
        return first.Task;
    }

    private async Task RunAsync(TaskCompletionSource first)
    {
        try
        {
            for (var failures = 0; !_stop.IsCancellationRequested;)
            {
                TimeSpan wait;
                try
                {
                    await _attempt(_stop.Token);
                    if (failures > 0) _recovered(failures);
                    return;
                }
                catch (Exception ex) when (!_stop.IsCancellationRequested && !UnhandledErrorPolicy.IsFatal(ex))
                {
                    wait = Backoff[Math.Min(failures, Backoff.Count - 1)];
                    failures++;
                    _failed(ex, failures, wait);
                }

                first.TrySetResult();
                await _delay(wait, _stop.Token);
            }
        }
        catch (Exception) when (_stop.IsCancellationRequested)
        {
            // 停掉了：等到一半、试到一半都从这里出去。
        }
        finally
        {
            first.TrySetResult();
        }
    }

    public void Dispose() => _stop.Cancel();
}
