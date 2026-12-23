using System.Globalization;
using System.IO;
using System.IO.Pipes;
using LyricGloss.Core.Diagnostics;

namespace LyricGloss.Core.Discord;

/// <summary>和本机 Discord 的连接此刻是什么状况（给设置页那一行说明，以及日志）。</summary>
public enum DiscordLinkState
{
    /// <summary>功能关着。</summary>
    Off,

    /// <summary>开着，但此刻没东西要显示（没在放歌、Apple Music 没开），也就没去连。</summary>
    Idle,

    Connecting,

    /// <summary>本机没有在运行的 Discord（没找到它的管道，或者连不上）。每 15 秒再找一次。</summary>
    NoDiscord,

    Connected,

    /// <summary>Discord 不认这个应用 ID（握手被拒，code 4000）。60 秒后再试，改了 ID 立刻再试。</summary>
    Rejected,

    /// <summary>
    /// 管道连得上，但 Discord 没在 5 秒里回 READY、或者握手时因为别的原因（不是应用 ID）关了连接 ——
    /// 多半是它还在启动、登录。15 秒后再试。原来这种情形报成「没找到 Discord」或「应用 ID 不对」，两样都不对。
    /// </summary>
    NotReady,

    /// <summary>功能开着，但还没填应用 ID：不连。</summary>
    NeedsClientId,
}

/// <summary>
/// 往本机 Discord 发「正在听」。
///
/// 一条自己的后台循环，**不碰 UI 线程**：UI 那边只调 <see cref="Offer"/>（拿把锁记下想发什么）与 <see cref="Configure"/>。
/// 连接、握手、节流、断线重连全在循环里。
///
/// <list type="bullet">
///   <item>连的是 <c>\\.\pipe\discord-ipc-0..9</c>（稳定版、PTB、Canary 各占一个号）。先按名字列一遍现有的管道，
///   只去连真有的那几个 —— 对一个不存在的管道调 Connect 会原地等满超时，Discord 没开时每 15 秒白等好几秒。</item>
///   <item>没东西要显示就不连（也不扫管道）。显示过的东西撤掉时发一次清空，连接留着。</item>
///   <item>本程序退出、或者功能关掉：关掉管道。Discord 看见连接没了会自己把我们的状态撤掉，不必等一个清空发出去。</item>
///   <item>节流见 <see cref="DiscordRateLimiter"/>；发什么、什么时候算变了见 <see cref="DiscordActivity.Compare"/>。</item>
/// </list>
///
/// 日志只有数字与状态（<c>[Discord]</c>）：不写歌名、歌词，也不写 Discord 回来的用户资料。
/// </summary>
public sealed class DiscordPresenceClient : IDisposable
{
    internal const string DefaultPipePrefix = "discord-ipc-";
    internal const int PipeCount = 10;

    /// <summary>连一个（列出来确实存在的）管道最多等多久。Discord 自己的客户端库用的也是几百毫秒这个量级。</summary>
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>握手之后等 READY 多久。Discord 刚启动、还在登录时会慢一些。</summary>
    internal static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(5);

    internal const long RetryNoDiscordMs = 15_000;
    internal const long RetryRejectedMs = 60_000;
    internal const long RetryBrokenMs = 3_000;

    /// <summary>Discord 握手时回「应用 ID 不对」的关闭码（INVALID_CLIENTID）。别的关闭码（限流、版本……）不算 ID 的错。</summary>
    internal const int InvalidClientIdCode = 4000;

    private readonly object _gate = new();
    private readonly string _pipePrefix;
    private readonly Func<long> _clock;
    private readonly int _pid;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly DiscordRateLimiter _limiter = new();
    private readonly Task _loop;

    // 下面四样只有 UI 线程写、循环读，都在 _gate 里。
    private string? _clientId;
    private DiscordActivity? _desired;
    private bool _configured;
    private long _idGeneration;

    // 下面这些只有循环自己碰（await 是串行的，不会两处同时走）。
    private DiscordLink? _link;
    private DiscordActivity? _sent;
    private long _retryAtMs;

    // 正在退避的是哪一种失败：等的这段时间设置页报它。中途变成「没东西要显示」（报 Idle）再回来时要报回去，
    // 不然应用 ID 不对、而有歌在放的那一分钟里设置页说「此刻没在放歌」（代码审查查出来的）。
    private DiscordLinkState _backoffState = DiscordLinkState.Connecting;
    private long _nonce;
    private long _linkGeneration;

    private int _state = (int)DiscordLinkState.Off;
    private int _disposed;

    public DiscordPresenceClient() : this(DefaultPipePrefix, null, Environment.ProcessId)
    {
    }

    /// <param name="pipePrefix">测试里换成一个只有测试自己知道的名字（起一个假的 Discord 管道服务端），绝不连真的 Discord。</param>
    internal DiscordPresenceClient(string pipePrefix, Func<long>? clock, int pid)
    {
        _pipePrefix = pipePrefix;
        _clock = clock ?? (() => Environment.TickCount64);
        _pid = pid;
        _loop = Task.Run(() => RunAsync(_stop.Token));
    }

    public DiscordLinkState State => (DiscordLinkState)Volatile.Read(ref _state);

    /// <summary>状态变了（在后台线程上触发，订阅方自己 marshal）。</summary>
    public event Action<DiscordLinkState>? StateChanged;

    /// <summary>发出去了几次（给测试与日志）。</summary>
    public int SentCount => Volatile.Read(ref _sentCount);
    private int _sentCount;

    /// <summary>
    /// 开 / 关，以及用哪个应用 ID。传 null 或空白 = 关（撤掉状态、断开）。
    /// 应用 ID 换了：断开、用新的立刻再连（不等上一次失败的退避）。
    /// </summary>
    public void Configure(string? clientId)
    {
        var id = string.IsNullOrWhiteSpace(clientId) ? null : clientId.Trim();
        lock (_gate)
        {
            if (_configured && string.Equals(_clientId, id, StringComparison.Ordinal)) return;
            _configured = true;
            _clientId = id;
            _idGeneration++;
        }

        Wake();
    }

    /// <summary>此刻想让 Discord 上显示的那一份。null = 什么都不显示。可以每拍都调：没变就什么也不做。</summary>
    public void Offer(DiscordActivity? activity)
    {
        lock (_gate)
        {
            if (Equals(_desired, activity)) return;
            _desired = activity;
        }

        Wake();
    }

    private void Wake()
    {
        try
        {
            if (_wake.CurrentCount == 0) _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // 两边同时叫醒，已经醒着了。
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task RunAsync(CancellationToken stop)
    {
        long seenGeneration = 0;

        while (!stop.IsCancellationRequested)
        {
            string? clientId;
            DiscordActivity? desired;
            long generation;
            lock (_gate)
            {
                clientId = _clientId;
                desired = _desired;
                generation = _idGeneration;
            }

            try
            {
                if (generation != seenGeneration)
                {
                    seenGeneration = generation;
                    _retryAtMs = 0;
                    if (_link is not null) await CloseLinkAsync(clear: true, "换了应用 ID 或关掉了").ConfigureAwait(false);
                }

                if (clientId is null)
                {
                    SetState(DiscordLinkState.Off);
                    await WaitAsync(Timeout.Infinite, stop).ConfigureAwait(false);
                    continue;
                }

                var now = _clock();

                if (_link is { Broken: true })
                {
                    await CloseLinkAsync(clear: false, _link.BrokenReason).ConfigureAwait(false);
                    _retryAtMs = now + RetryBrokenMs;

                    // 断了就不再是「已连上」：原来等重连的 3 秒里设置页一直说已连上。
                    _backoffState = DiscordLinkState.Connecting;
                }

                if (_link is null)
                {
                    // 没东西要显示就不连，也不去扫管道。
                    if (desired is null)
                    {
                        SetState(DiscordLinkState.Idle);
                        await WaitAsync(Timeout.Infinite, stop).ConfigureAwait(false);
                        continue;
                    }

                    if (now < _retryAtMs)
                    {
                        SetState(_backoffState);
                        await WaitAsync(_retryAtMs - now, stop).ConfigureAwait(false);
                        continue;
                    }

                    _link = await ConnectAsync(clientId, stop).ConfigureAwait(false);
                    if (_link is null) continue;

                    // 新连接上 Discord 那边没有我们的状态。
                    _sent = null;

                    // 回到开头重新读一遍想发什么：连接（握手最多等 5 秒）的这段时间里功能可能被关掉了、ID 可能换了、歌可能换了。
                    // 原来接着拿连之前读到的那份发出去 —— 关掉功能之后照样把一首歌公开在资料上一次（代码审查查出来的）。
                    continue;
                }

                var change = DiscordActivity.Compare(_sent, desired);
                if (change == DiscordChange.None)
                {
                    await WaitAsync(Timeout.Infinite, stop).ConfigureAwait(false);
                    continue;
                }

                var next = _limiter.NextAllowedMs(now, change);
                if (next > now)
                {
                    await WaitAsync(next - now, stop).ConfigureAwait(false);
                    continue;
                }

                var nonce = (++_nonce).ToString(CultureInfo.InvariantCulture);
                await _link.SendAsync(DiscordOpcode.Frame, DiscordActivity.BuildSetActivity(desired, _pid, nonce), stop)
                    .ConfigureAwait(false);
                _limiter.Record(now);
                _sent = desired;
                Interlocked.Increment(ref _sentCount);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException
                                           or UnauthorizedAccessException or TimeoutException or InvalidDataException)
            {
                _link?.MarkBroken("写入失败：" + ex.GetType().Name);
            }
            catch (Exception ex)
            {
                // 纯附加功能：任何意外都不许把这条循环带走（线程池上没有未处理异常的兜底，抛出去就是整个程序没了）。
                Log.WriteDeduped("[Discord]", $"意外：{ex.GetType().Name}，3 秒后重来");
                _link?.MarkBroken("意外：" + ex.GetType().Name);
                try
                {
                    await Task.Delay(3000, stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        if (_link is not null) await CloseLinkAsync(clear: false, "退出").ConfigureAwait(false);
    }

    private async Task WaitAsync(long delayMs, CancellationToken stop)
    {
        var timeout = delayMs < 0 ? Timeout.Infinite : (int)Math.Min(delayMs, int.MaxValue);
        await _wake.WaitAsync(timeout, stop).ConfigureAwait(false);
    }

    private async Task<DiscordLink?> ConnectAsync(string clientId, CancellationToken stop)
    {
        SetState(DiscordLinkState.Connecting);
        var started = _clock();
        int? notReadyCode = null;
        var notReady = false;

        foreach (var name in CandidatePipes(_pipePrefix))
        {
            var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync((int)ConnectTimeout.TotalMilliseconds, stop).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                continue;
            }

            var generation = ++_linkGeneration;
            var link = new DiscordLink(pipe, clientId, generation, OnLinkBroken, OnRemoteError);
            var outcome = await link.HandshakeAsync(ReadyTimeout, stop).ConfigureAwait(false);

            if (outcome.Ready)
            {
                link.StartReader();
                Log.Write($"[Discord] 已连上（管道 {name[_pipePrefix.Length..]}，用时 {_clock() - started}ms）");
                SetState(DiscordLinkState.Connected);
                return link;
            }

            await link.DisposeAsync().ConfigureAwait(false);

            if (outcome.Rejected && outcome.Code == InvalidClientIdCode)
            {
                // 应用 ID 不对，换个管道也一样（同一个账号、同一套规矩）。
                Log.Write($"[Discord] 握手被拒（code={InvalidClientIdCode}），应用 ID 不对，{RetryRejectedMs / 1000} 秒后再试");
                Backoff(DiscordLinkState.Rejected, RetryRejectedMs);
                return null;
            }

            // 管道连上了、握手没成：超时没等到 READY，或者因为别的原因（限流、版本……）被关。试下一个管道，都不成就报「没准备好」。
            notReady = true;
            notReadyCode ??= outcome.Code;
        }

        if (notReady)
        {
            Log.WriteDeduped("[Discord]",
                $"Discord 开着，但握手没成（code={notReadyCode?.ToString(CultureInfo.InvariantCulture) ?? "超时"}），{RetryNoDiscordMs / 1000} 秒后再试");
            Backoff(DiscordLinkState.NotReady, RetryNoDiscordMs);
            return null;
        }

        Log.WriteDeduped("[Discord]", $"没找到正在运行的 Discord，每 {RetryNoDiscordMs / 1000} 秒再找一次");
        Backoff(DiscordLinkState.NoDiscord, RetryNoDiscordMs);
        return null;
    }

    private void Backoff(DiscordLinkState state, long delayMs)
    {
        _backoffState = state;
        SetState(state);
        _retryAtMs = _clock() + delayMs;
    }

    private async Task CloseLinkAsync(bool clear, string reason)
    {
        var link = _link;
        _link = null;
        _sent = null;
        if (link is null) return;

        if (clear && !link.Broken)
        {
            // 尽力而为：关掉功能 / 换 ID 时先撤掉状态。发不出去也没关系，管道一关 Discord 自己会撤。
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                var nonce = (++_nonce).ToString(CultureInfo.InvariantCulture);
                await link.SendAsync(DiscordOpcode.Frame, DiscordActivity.BuildSetActivity(null, _pid, nonce), cts.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException
                                           or InvalidOperationException)
            {
            }
        }

        await link.DisposeAsync().ConfigureAwait(false);
        Log.Write($"[Discord] 断开：{reason}");
    }

    private void OnLinkBroken(long generation)
    {
        // 读线程看见 Discord 关了连接：叫醒循环去收拾、重连。
        Wake();
    }

    private void OnRemoteError(int? code)
    {
        // 只记错误码：错误信息里可能带着字段的值（歌名、歌词）。
        Log.WriteDeduped("[Discord]", $"状态被 Discord 拒了（code={code?.ToString(CultureInfo.InvariantCulture) ?? "?"}）");
    }

    private void SetState(DiscordLinkState state)
    {
        var previous = (DiscordLinkState)Interlocked.Exchange(ref _state, (int)state);
        if (previous == state) return;

        try
        {
            StateChanged?.Invoke(state);
        }
        catch (Exception ex)
        {
            Log.WriteDeduped("[Discord]", $"状态通知出错：{ex.GetType().Name}");
        }
    }

    /// <summary>
    /// 本机此刻有哪几个 <c>discord-ipc-N</c> 管道（按号从小到大）。列不出来（极少见）时退回十个都试。
    /// 只是列名字，不打开任何管道 —— 对管道调 CreateFile / WaitNamedPipe 会占掉对方一个实例。
    /// </summary>
    internal static IReadOnlyList<string> CandidatePipes(string prefix)
    {
        var all = new List<string>(PipeCount);
        for (var i = 0; i < PipeCount; i++) all.Add(prefix + i.ToString(CultureInfo.InvariantCulture));

        try
        {
            var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFiles(@"\\.\pipe\", prefix + "*"))
            {
                present.Add(Path.GetFileName(path));
            }

            return all.Where(present.Contains).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return all;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _stop.Cancel();
        bool finished;
        try
        {
            // 循环收尾只是关管道，很快；不在 UI 线程上久等。
            finished = _loop.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
            finished = true;
        }

        // 没收完尾的话不释放它还在用的东西（令牌、信号量），留给 GC —— 释放了它下一步就抛。
        if (!finished) return;
        _stop.Dispose();
        _wake.Dispose();
    }
}

/// <summary>一条已经连上的管道：写（带锁，循环与读线程的 PONG 共用）、读线程、握手。</summary>
internal sealed class DiscordLink : IAsyncDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private readonly string _clientId;
    private readonly long _generation;
    private readonly Action<long> _onBroken;
    private readonly Action<int?> _onRemoteError;
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly CancellationTokenSource _readerStop = new();
    private Task? _reader;
    private volatile bool _broken;
    private volatile string _brokenReason = string.Empty;

    public DiscordLink(NamedPipeClientStream pipe, string clientId, long generation,
        Action<long> onBroken, Action<int?> onRemoteError)
    {
        _pipe = pipe;
        _clientId = clientId;
        _generation = generation;
        _onBroken = onBroken;
        _onRemoteError = onRemoteError;
    }

    public bool Broken => _broken;
    public string BrokenReason => _brokenReason;

    public readonly record struct HandshakeOutcome(bool Ready, bool Rejected, int? Code);

    /// <summary>
    /// 发握手、等 READY。被 Close 帧（或 ERROR）回绝时 <c>Rejected</c> 为真、带着关闭码；是不是「应用 ID 不对」由调用方按码判（只有 4000 是）。
    /// 超时、对方直接断开：两样都为假。
    /// </summary>
    public async Task<HandshakeOutcome> HandshakeAsync(TimeSpan timeout, CancellationToken stop)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        cts.CancelAfter(timeout);
        try
        {
            await SendAsync(DiscordOpcode.Handshake, DiscordFrame.Handshake(_clientId), cts.Token).ConfigureAwait(false);

            while (true)
            {
                var frame = await DiscordFrame.ReadAsync(_pipe, cts.Token).ConfigureAwait(false);
                if (frame is null) return new HandshakeOutcome(false, false, null);

                var (opcode, json) = frame.Value;
                switch (opcode)
                {
                    case DiscordOpcode.Close:
                        return new HandshakeOutcome(false, true, DiscordFrame.Inspect(json).Code);
                    case DiscordOpcode.Ping:
                        await SendAsync(DiscordOpcode.Pong, json, cts.Token).ConfigureAwait(false);
                        break;
                    case DiscordOpcode.Frame:
                        var (evt, code) = DiscordFrame.Inspect(json);
                        if (string.Equals(evt, "READY", StringComparison.Ordinal)) return new HandshakeOutcome(true, false, null);
                        if (string.Equals(evt, "ERROR", StringComparison.Ordinal)) return new HandshakeOutcome(false, true, code);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            return new HandshakeOutcome(false, false, null);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException
                                       or InvalidOperationException)
        {
            return new HandshakeOutcome(false, false, null);
        }
    }

    public void StartReader() => _reader = Task.Run(() => ReadLoopAsync(_readerStop.Token));

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await DiscordFrame.ReadAsync(_pipe, ct).ConfigureAwait(false);
                if (frame is null)
                {
                    MarkBroken("Discord 关了连接");
                    return;
                }

                var (opcode, json) = frame.Value;
                switch (opcode)
                {
                    case DiscordOpcode.Ping:
                        await SendAsync(DiscordOpcode.Pong, json, ct).ConfigureAwait(false);
                        break;
                    case DiscordOpcode.Close:
                        var code = DiscordFrame.Inspect(json).Code;
                        MarkBroken($"Discord 关了连接（code={code?.ToString(CultureInfo.InvariantCulture) ?? "?"}）");
                        return;
                    case DiscordOpcode.Frame:
                        var (evt, errorCode) = DiscordFrame.Inspect(json);
                        if (string.Equals(evt, "ERROR", StringComparison.Ordinal)) _onRemoteError(errorCode);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            MarkBroken("读取失败：" + ex.GetType().Name);
        }
    }

    public void MarkBroken(string reason)
    {
        if (_broken) return;
        _brokenReason = reason;
        _broken = true;
        _onBroken(_generation);
    }

    public async Task SendAsync(DiscordOpcode opcode, string json, CancellationToken ct)
    {
        var frame = DiscordFrame.Encode(opcode, json);
        await _write.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _pipe.WriteAsync(frame, ct).ConfigureAwait(false);
            await _pipe.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _broken = true;
        _readerStop.Cancel();
        try
        {
            await _pipe.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }

        if (_reader is not null)
        {
            try
            {
                await _reader.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
            }
        }

        _readerStop.Dispose();
        _write.Dispose();
    }
}
