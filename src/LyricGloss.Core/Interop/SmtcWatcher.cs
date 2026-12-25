using LyricGloss.Core.Diagnostics;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace LyricGloss.Core.Interop;

/// <summary>当前播放曲目的元数据。用于翻译缓存键与提示词语境。</summary>
public sealed record TrackInfo(string Title, string Artist, string Album)
{
    /// <summary>
    /// Apple Music for Windows 往 SMTC 的 <c>Artist</c> 字段里塞的是「艺人 — 专辑」，
    /// <c>AlbumTitle</c> 一直是空的。实测 2026-08-30（Apple Music 1.1540）：
    ///
    ///   Title       = "Some Song"
    ///   Artist      = "ExampleBand — Some Song - Single"
    ///   AlbumTitle  = ""
    ///   AlbumArtist = "ExampleBand — Some Song - Single"
    ///
    /// 分隔符是**空格 + U+2014 EM DASH + 空格**。注意专辑名自己用的是普通连字符
    /// （"- Single"），所以这个组合在真实曲目名里几乎不会出现，拆分是安全的。
    ///
    /// 这不只是"歌词条要显示专辑名"的需要 —— 它还是一个既有 bug 的根因：
    /// <c>LrcLibClient.FetchAsync</c> 拿这个字段当 <c>artist_name</c> 去查 lrclib，
    /// 而 lrclib 的 /api/get 是按曲名 + 艺人精确匹配的，带着专辑后缀永远查不中。
    /// 预热功能因此从来就没真正命中过。
    /// </summary>
    private const string SmtcArtistAlbumSeparator = " — ";

    public static readonly TrackInfo Unknown = new(string.Empty, string.Empty, string.Empty);

    public bool IsEmpty => Title.Length == 0 && Artist.Length == 0;

    /// <summary>
    /// 是不是同一首。
    ///
    /// **专辑必须参与比较。** 拆分之前，专辑名是混在 Artist 里的，换专辑天然就换了 Artist；
    /// 拆干净之后如果只比 Title + Artist，同一位艺人在单曲版与专辑版里的同名曲就会被判成同一首，
    /// <c>TrackChanged</c> 不再触发，预热与曲目卡都会停在上一版上。
    /// 把 Album 加进来，判据与拆分之前**完全等价**。
    /// </summary>
    public bool SameTrackAs(TrackInfo other) =>
        string.Equals(Title, other.Title, StringComparison.Ordinal)
        && string.Equals(Artist, other.Artist, StringComparison.Ordinal)
        && string.Equals(Album, other.Album, StringComparison.Ordinal);

    /// <summary>
    /// 从 SMTC 的三个原始字段还原出干净的 (曲名, 艺人, 专辑)。
    ///
    /// 拆分只在 <paramref name="albumTitle"/> 为空时进行 —— 哪天 Apple Music 把
    /// <c>AlbumTitle</c> 填上了，就以它为准，不再猜。
    /// 拆不出来（没有分隔符、或任一侧为空）时原样返回，专辑留空，
    /// 行为与拆分之前一模一样。
    /// </summary>
    public static TrackInfo FromSmtc(string? title, string? artist, string? albumTitle)
    {
        var cleanTitle = title ?? string.Empty;
        var cleanArtist = artist ?? string.Empty;
        var cleanAlbum = albumTitle ?? string.Empty;

        if (cleanAlbum.Length > 0 || cleanArtist.Length == 0)
        {
            return new TrackInfo(cleanTitle, cleanArtist, cleanAlbum);
        }

        // 取**第一个**分隔符：艺人是更要紧的那一半（lrclib 查询、提示词语境、导出文件名都用它），
        // 万一整串里有不止一个分隔符，从前面切能保证艺人是完整的，多出来的部分留在专辑里。
        var at = cleanArtist.IndexOf(SmtcArtistAlbumSeparator, StringComparison.Ordinal);
        if (at <= 0) return new TrackInfo(cleanTitle, cleanArtist, cleanAlbum);

        var head = cleanArtist[..at];
        var tail = cleanArtist[(at + SmtcArtistAlbumSeparator.Length)..];
        if (tail.Length == 0) return new TrackInfo(cleanTitle, cleanArtist, cleanAlbum);

        return new TrackInfo(cleanTitle, head, tail);
    }

    public override string ToString() => Artist.Length == 0 ? Title : $"{Title} — {Artist}";
}

/// <summary>
/// SMTC 播放时钟的一份**不可变快照**：此刻是哪首、第几次换歌、第几次跳转、在不在放、
/// 上一次采样的位置与采样时刻、速率、时长。给**别的线程**用 —— 环回捕获线程要把每一帧和声轮廓
/// 落到「曲目第几毫秒」上（见 <c>TrackFeatureRecorder</c>），而 <see cref="SmtcWatcher"/> 的那几个字段
/// 是在 WinRT 回调线程上各写各的，另一条线程逐个去读会读到「新曲目 + 旧位置」这种拼出来的状态。
///
/// 整份一次性换掉（引用赋值是原子的），读的一方拿到的永远是某一刻完整的一份。
/// </summary>
/// <param name="TrackEpoch">第几次换歌（含「Apple Music 关掉 → 曲目变空」）。变了就说明上一首的位置全都不作数了。</param>
/// <param name="JumpEpoch">第几次检测到位置跳变（拖进度条、上一首 / 下一首、快捷键）。</param>
public sealed record PlaybackClock(
    TrackInfo Track,
    long TrackEpoch,
    long JumpEpoch,
    bool IsPlaying,
    TimeSpan Position,
    DateTimeOffset SampledAt,
    double Rate,
    TimeSpan Duration)
{
    public static readonly PlaybackClock Idle = new(
        TrackInfo.Unknown, 0, 0, false, TimeSpan.Zero, default, 1.0, TimeSpan.Zero);

    /// <summary>采样过至少一次（没采样过时 <see cref="Position"/> 没有意义）。</summary>
    public bool HasAnchor => SampledAt != default;

    /// <summary>
    /// 按这一份锚点线性推到 <paramref name="at"/> 时刻的位置。**前后两个方向都推**：
    /// 帧是先录下、晚一两百毫秒才落位的，那时候锚点可能已经被新的一次采样换掉了，
    /// 要往回推到帧的时刻。暂停时不推（位置本来就不动）。
    /// </summary>
    public TimeSpan PositionAt(DateTimeOffset at)
    {
        if (!HasAnchor || !IsPlaying) return Position;
        var rate = Rate > 0 ? Rate : 1.0;
        return Position + ((at - SampledAt) * rate);
    }
}

/// <summary>
/// 通过系统媒体传输控件（SMTC）监听 Apple Music 的曲目与播放位置。
///
/// 这里承担两件事：
/// 1. 曲目变化 → 触发翻译管线预取；
/// 2. 播放位置跳变 → 触发急速采集。跳变覆盖拖进度条、上一首/下一首、键盘快捷键，
///    是"点击歌词跳转立即跟上"的三重触发之一。
///
/// 注意：SMTC 的位置绝不用于推断当前是第几句歌词 —— 那属于预测，会造成提前显示。
/// 高亮行永远只由 UIA 观测决定。
/// </summary>
public sealed class SmtcWatcher : IDisposable
{
    private const string AppleMusicAumidPrefix = "AppleInc.AppleMusicWin";

    /// <summary>封面大小上限。实测 300KB 上下，8MB 已经不是封面的量级了。</summary>
    private const uint MaxArtworkBytes = 8 * 1024 * 1024;

    /// <summary>封面晚到时补读几次。三次覆盖到两秒多，够 Apple Music 把图准备好。</summary>
    private const int MaxArtworkRetries = 3;

    private static readonly TimeSpan ArtworkRetryDelay = TimeSpan.FromMilliseconds(700);

    private GlobalSystemMediaTransportControlsSessionManager? _manager;

    /// <summary>
    /// 挂着的那个会话。会话列表一变就可能被别的线程换掉、清空，**用之前先抄到局部变量里**，
    /// 判完空再读一次字段，读到的可能已经是 null。
    /// </summary>
    private GlobalSystemMediaTransportControlsSession? _session;

    /// <summary>
    /// 换会话（挂上、摘掉、订阅）的锁。里面不发任何事件、不读会话 —— 订阅方会转到界面线程，
    /// 而界面线程可能正在 <see cref="Dispose"/> 里等这把锁。
    /// </summary>
    private readonly object _attachLock = new();

    /// <summary>第几次去看会话列表；已经按第几次的结果换过。两条回调线程同时走到时，后看的那次说了算。</summary>
    private long _attachIssued;
    private long _attachApplied;

    /// <summary>上一次挂会话半路出错了：没有下一次列表变化的话没人会再试，由每秒的轮询补。</summary>
    private volatile bool _attachFailed;

    /// <summary>曲目与封面的读取回来得乱时，哪些还算数。</summary>
    private readonly MediaReadOrder _reads = new();

    /// <summary>发布曲目要成对：判「这次读取还算不算数」与换掉 <see cref="CurrentTrack"/> 之间不能插进另一次。</summary>
    private readonly object _trackLock = new();

    private readonly Func<Task<GlobalSystemMediaTransportControlsSessionManager>> _requestManager;
    private readonly StartupRetry _startup;

    /// <summary>还没回来的那次请求。一次等不到就接着等它，不再另发一个 —— 系统服务卡住时会越压越多。</summary>
    private Task<GlobalSystemMediaTransportControlsSessionManager>? _pendingManager;

    /// <summary>一次最多等多久。比调用方给启动留的 5 秒短：由这里说清楚没连上影响什么、之后会再试。</summary>
    internal static readonly TimeSpan DefaultAttemptTimeout = TimeSpan.FromSeconds(4);

    /// <summary>测试里换掉，不用真的等 4 秒。</summary>
    internal TimeSpan AttemptTimeout { get; set; } = DefaultAttemptTimeout;

    public SmtcWatcher() : this(
        () => GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(), Task.Delay)
    {
    }

    /// <summary>测试用：换掉「向系统要会话管理器」与「等一会儿」。</summary>
    internal SmtcWatcher(
        Func<Task<GlobalSystemMediaTransportControlsSessionManager>> requestManager, Func<TimeSpan, CancellationToken, Task> delay)
    {
        _requestManager = requestManager;
        _startup = new StartupRetry(
            TryStartAsync, (wait, stop) => WaitForRetryAsync(delay, wait, stop), OnStartFailed, OnStartRecovered);
    }

    /// <summary>
    /// 位置、时长、跳转判定、换歌那一瞬的「还是上一首的时间轴」—— 全在这一份里，见 <see cref="SmtcTimelineState"/>。
    /// 读数从会话上读好了传进去；拆出去是为了能测。
    /// </summary>
    private readonly SmtcTimelineState _timeline = new();

    private double _lastPlaybackRate = 1.0;
    private long _artworkHash;
    private int _artworkRetries;
    private volatile bool _disposed;

    /// <summary>切换到不同曲目时触发。</summary>
    public event Action<TrackInfo>? TrackChanged;

    /// <summary>检测到播放位置跳变时触发（拖动进度条、切歌、快捷键跳转）。</summary>
    public event Action? PositionJumped;

    /// <summary>
    /// 专辑封面的原始字节变了（切歌，或者同一首歌的封面**晚到**）。拿不到封面时传 null。
    ///
    /// 刻意不塞进 <see cref="TrackInfo"/>：<see cref="TrackInfo.SameTrackAs"/> 会让
    /// <see cref="UpdateTrack"/> 对同一首歌早退，而封面晚到恰好就发生在"曲目没变"的时候 ——
    /// 塞进去就会被那道去重直接吞掉，表现为某些歌永远没有封面。
    ///
    /// **跑在 WinRT 回调线程上**，订阅方必须自己 marshal 回 UI 线程再碰 BitmapImage。
    /// </summary>
    public event Action<byte[]?>? ArtworkChanged;

    /// <summary>
    /// 位置被重新采样了。**跑在 WinRT 回调线程上。**
    ///
    /// 暂停期间用户拖进度条只会触发它，不会触发任何别的东西 ——
    /// 没有它，歌词条在"暂停时拖进度条"之后会停在拖动前那一行。
    /// </summary>
    public event Action? PositionSampled;

    public TrackInfo CurrentTrack { get; private set; } = TrackInfo.Unknown;

    public bool IsPlaying { get; private set; }

    /// <summary>
    /// <see cref="IsPlaying"/> 上一次变的时刻（<see cref="Environment.TickCount64"/>）。
    /// 歌词条拿它量「状态变了之后多久播放键才跟上」—— 慢的是哪一段，日志里要看得出来。
    /// </summary>
    public long PlayingChangedAtMs { get; private set; }

    /// <summary>
    /// 当前曲目时长（<c>EndTime - StartTime</c>）。拿不到时为 <see cref="TimeSpan.Zero"/>。
    ///
    /// 两处要用：给 lrclib 查询做 ±2 秒的时长匹配（现在传的是 Zero，等于没用上），
    /// 以及离线时鉴别档案版本 —— 同名同艺人的现场版与录音室版，歌词完全不同，
    /// 但时长几乎必然差出几十秒。
    ///
    /// 换歌之后要等属于新曲目的时间轴才定下来，之前恒为 Zero —— 「曲目」与「时长」是两个独立事件，
    /// 换歌那一刻读回来的常常还是上一首的 EndTime。见 <see cref="SmtcTimelineState.DurationSuspect"/>。
    /// </summary>
    public TimeSpan Duration => _timeline.Duration;

    /// <summary>
    /// 换歌后补一次采样的时机（时长与位置两样都以它为限）。见 <see cref="SmtcTimelineState.SettleDelay"/>。
    /// </summary>
    private static readonly TimeSpan DurationSettleDelay = SmtcTimelineState.SettleDelay;

    /// <summary>第几次换歌。延迟采样回来时用它确认自己没被更晚的一次换歌作废。</summary>
    private int _trackEpoch;

    /// <summary>
    /// 给 <see cref="Clock"/> 用的两个计数。与 <see cref="_trackEpoch"/> 分开：那一个是在
    /// <see cref="ScheduleDurationSettle"/> 里、采样**之后**才加的，而快照要在换歌那次采样里就带上新号。
    /// </summary>
    private long _clockTrackEpoch;
    private long _clockJumpEpoch;

    private PlaybackClock _clock = PlaybackClock.Idle;

    /// <summary>
    /// 此刻的播放时钟快照，**任何线程都能读**（见 <see cref="PlaybackClock"/>）。
    /// 每次采样位置、换歌、会话消失之后整份换掉。
    /// </summary>
    public PlaybackClock Clock => Volatile.Read(ref _clock);

    /// <summary>
    /// 把当前状态拼成一份快照发出去。这几个字段仍是 WinRT 回调线程各写各的（原来就是这样，
    /// UI 线程上的 <see cref="EstimatePosition"/> 也照这么读）；这里做的只是让**跨线程的读者**
    /// 拿到的是一次性拼好的整份，而不是逐字段去读。
    ///
    /// 换歌后位置存疑期间（<see cref="SmtcTimelineState.PositionSuspect"/>）发出去的是一份**没有锚点**的快照：
    /// 记录器不会拿上一首的曲末位置去给新歌开一段录音。
    /// </summary>
    private void PublishClock()
    {
        var (position, sampledAt, duration) = _timeline.Snapshot();
        Volatile.Write(ref _clock, new PlaybackClock(
            CurrentTrack, _clockTrackEpoch, _clockJumpEpoch, IsPlaying, position, sampledAt,
            _lastPlaybackRate > 0 ? _lastPlaybackRate : 1.0, duration));
    }

    /// <summary>
    /// 开始监听。第一次有结果（连上了，或者没连上）就返回，**不抛**：没连上的话在后台按退避接着试，
    /// 直到连上或 <see cref="Dispose"/>。
    ///
    /// 原来只试一次：登录后马上自启时系统的媒体服务可能还没起来，那一次失败之后，这次运行里就一直没有
    /// 歌名、封面、播放状态 —— 歌词条、频谱、Discord 全都不动，重开程序才好。
    /// </summary>
    public Task StartAsync() => _startup.StartAsync();

    private async Task TryStartAsync(CancellationToken stop)
    {
        var request = _pendingManager ??= _requestManager();
        GlobalSystemMediaTransportControlsSessionManager manager;
        try
        {
            manager = await request.WaitAsync(AttemptTimeout, stop);
        }
        finally
        {
            // 只有还没回来的才留着下次接着等；失败了的、拿到了的都用完了。
            if (request.IsCompleted) _pendingManager = null;
        }

        try
        {
            lock (_attachLock)
            {
                if (_disposed) return;
                _manager = manager;
                manager.SessionsChanged += OnSessionsChanged;
            }

            AttachAppleMusicSession();
        }
        catch
        {
            // 做了一半的全撤掉，下一次从头来：留着的话会重复订阅。
            lock (_attachLock)
            {
                Quietly(() => manager.SessionsChanged -= OnSessionsChanged);
                DetachSession();
                _manager = null;
            }

            throw;
        }

        lock (_attachLock)
        {
            if (_disposed) return;
            _playbackPoll ??= new System.Threading.Timer(_ => Poll(), null, PlaybackPollInterval, PlaybackPollInterval);
        }
    }

    /// <summary>
    /// 两次尝试之间的等待。上一次的请求还挂着的话，它一有结果就不等了 —— 只按固定时长睡的话，
    /// 系统早就应答了，歌名、封面、播放状态还要空着，最多再等一分钟。
    /// </summary>
    private async Task WaitForRetryAsync(
        Func<TimeSpan, CancellationToken, Task> delay, TimeSpan wait, CancellationToken stop)
    {
        using var enough = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var waiting = delay(wait, enough.Token);
        await (_pendingManager is { } pending ? Task.WhenAny(waiting, pending) : waiting);

        enough.Cancel();
        stop.ThrowIfCancellationRequested();
    }

    private static void OnStartFailed(Exception ex, int failures, TimeSpan wait)
    {
        if (failures == 1)
        {
            Log.Write($"[SMTC] 没连上系统的播放信息（{ExceptionDigest.Describe(ex)}），接着试。连上之前没有歌名、封面和播放状态，"
                      + "歌词条关着歌词页时推算不了进度，频谱、歌曲结构、Discord 状态都不动；歌词页开着时译文照常。");
        }

        Log.WriteDeduped("[SMTC]", $"还没连上系统的播放信息（{ex.GetType().Name}），{wait.TotalSeconds:F0} 秒后再试");
    }

    private static void OnStartRecovered(int failures) => Log.Write($"[SMTC] 第 {failures + 1} 次连上了系统的播放信息，之后与正常启动一样");

    /// <summary>
    /// 每秒一次：读播放状态，再看曲目变没变。
    ///
    /// **异常一律在这里兜住。** 这是线程池定时器的回调，别的线程上没人接的异常谁也拦不住 ——
    /// 抛出去就是整个程序没了，而 Apple Music 被关掉、会话正在切换时 WinRT 什么异常都可能冒出来。
    /// </summary>
    private void Poll()
    {
        // 上一次还没回来就跳过：Apple Music 卡死时读播放信息可能一直不返回，
        // 线程池定时器不等上一次回调结束，放任的话每秒压一条线程进去，直到线程池被占满。
        if (Interlocked.Exchange(ref _pollBusy, 1) == 1) return;

        try
        {
            if (_attachFailed) AttachAppleMusicSession();
            PollPlayback("轮询");
            _ = PollTrackAsync();
        }
        catch (Exception ex)
        {
            Log.WriteDeduped("[SMTC]", $"轮询出错：{ex.GetType().Name}");
        }
        finally
        {
            Volatile.Write(ref _pollBusy, 0);
        }
    }

    private int _pollBusy;

    /// <summary>上一次曲目轮询还没回来。</summary>
    private int _trackPolling;

    /// <summary>
    /// 曲目也要轮询。实测 2026-09-23：在歌词条上点下一首，Apple Music 当场换到了下一首，另起一个进程读 SMTC
    /// 也已经是新曲目，本进程却一直没收到 MediaPropertiesChanged —— 歌词条停在上一首的曲名和
    /// 「这首还没听过」上（用户反馈「这个歌词刷新要等很久」）。和 PlaybackInfoChanged 不来是同一类毛病。
    ///
    /// 只读三个文字字段比较，**变了才走完整的 <see cref="RefreshTrackAsync"/>**（那里面每次都要读封面，
    /// 一张三百来 KB，不能每秒白读一遍）。
    /// </summary>
    private async Task PollTrackAsync()
    {
        var session = _session;
        if (session is null || _disposed) return;
        if (Interlocked.Exchange(ref _trackPolling, 1) == 1) return;

        try
        {
            var properties = await session.TryGetMediaPropertiesAsync();
            var track = TrackInfo.FromSmtc(properties.Title, properties.Artist, properties.AlbumTitle);
            if (track.IsEmpty || track.SameTrackAs(CurrentTrack)) return;

            Log.Write("[SMTC] 换歌靠轮询发现（曲目事件没来）");
            await RefreshTrackAsync();
        }
        catch (Exception ex)
        {
            // 同 Poll：这条异步链没人等，异常不能漏出去。
            if (!IsTransientSmtcFailure(ex)) Log.WriteDeduped("[SMTC]", $"曲目轮询出错：{ex.GetType().Name}");
        }
        finally
        {
            Volatile.Write(ref _trackPolling, 0);
        }
    }

    /// <summary>
    /// 每隔多久主动读一次播放状态。
    ///
    /// **不能只靠 PlaybackInfoChanged。** 实测 2026-09-23（Apple Music 1.6.x）：点歌词条上的播放键暂停 / 继续，
    /// 另起一个进程读 SMTC，状态确实从 Playing 变成了 Paused 又变回来，而本进程订阅的
    /// PlaybackInfoChanged **一次都没来**（接连切了 6 次），只在恢复播放之后收到一条 TimelinePropertiesChanged。
    /// 暂停时时间轴事件也不来，于是程序会一直以为还在放（或者一直以为还停着）——
    /// 歌词条的播放键、频谱、纯音乐动效、环回捕获全都跟着错，用户看到的就是「按了没反应、半天才动」。
    ///
    /// 在线程池上读，不上 UI 线程；读的是会话上的一份播放信息，调用本身在几毫秒内返回。
    /// 一秒一次：切换之后最多晚一秒跟上，平时几乎不花什么。
    /// </summary>
    private static readonly TimeSpan PlaybackPollInterval = TimeSpan.FromSeconds(1);

    private System.Threading.Timer? _playbackPoll;

    /// <summary>按了播放键之后在等 Apple Music 报的那个状态。见 <see cref="PlaybackExpectation"/>。</summary>
    private readonly PlaybackExpectation _expectation = new();

    /// <summary>播放状态的读写来自三处（WinRT 回调线程、轮询线程、按键之后的续体），判与写要成对。</summary>
    private readonly object _playbackLock = new();

    /// <summary>
    /// 现在就读一次播放状态。歌词条点了播放 / 暂停之后调一次，不必等下一次轮询。
    /// 任何线程都能调。
    /// </summary>
    public void PollPlayback(string source)
    {
        var session = _session;
        if (session is null || _disposed) return;

        if (RefreshPlaybackInfo(session, source))
        {
            // 与 PlaybackInfoChanged 同一个处理：暂停 / 恢复让线性外推失效，重置基线。
            SamplePosition(resetBaseline: true);
        }
    }

    private void OnSessionsChanged(
        GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
    {
        try
        {
            AttachAppleMusicSession();
        }
        catch (Exception ex) when (!UnhandledErrorPolicy.IsFatal(ex))
        {
            // 回调线程上没人接。挂到一半出错的由下一次轮询再挂（_attachFailed）。
            Log.WriteDeduped("[SMTC]", $"换会话时出错：{ExceptionDigest.Describe(ex)}");
        }
    }

    /// <summary>在所有媒体会话里挑出 Apple Music 的那个；找不到就保持空闲。</summary>
    private void AttachAppleMusicSession()
    {
        var manager = _manager;
        if (manager is null || _disposed) return;

        var ticket = Interlocked.Increment(ref _attachIssued);
        _attachFailed = true;

        GlobalSystemMediaTransportControlsSession? target = null;
        var matches = 0;
        var total = 0;
        foreach (var session in manager.GetSessions())
        {
            total++;
            if (!session.SourceAppUserModelId.StartsWith(AppleMusicAumidPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            matches++;
            target ??= session;
        }

        lock (_attachLock)
        {
            // 列表连着变两次时两条回调线程会同时走到这里：先看的那次晚到了就不算。
            if (_disposed || _manager is null || ticket < _attachApplied) return;
            _attachApplied = ticket;

            // 诊断：会话列表变了（任何一个程序的媒体会话起落都会触发），我们挂在哪一个上。
            Log.WriteDeduped("[SMTC]", $"会话列表变了：共 {total} 个，Apple Music {matches} 个，" +
                                       $"{(ReferenceEquals(target, _session) ? "沿用原来那个" : target is null ? "没有" : "换挂新的")}");

            _attachFailed = false;
            if (ReferenceEquals(target, _session)) return;

            DetachSession();
            _session = target;
            if (target is not null)
            {
                try
                {
                    target.MediaPropertiesChanged += OnMediaPropertiesChanged;
                    target.PlaybackInfoChanged += OnPlaybackInfoChanged;
                    target.TimelinePropertiesChanged += OnTimelinePropertiesChanged;
                }
                catch
                {
                    // 订到一半：摘干净。不摘的话下次看到的还是同一个会话，会当成「沿用原来那个」，永远订不全。
                    DetachSession();
                    _attachFailed = true;
                    throw;
                }
            }
        }

        if (target is null)
        {
            // Apple Music 被关掉了。位置会永久冻结在最后一次采样上，
            // 歌词条如果不知道这件事就会一直显示最后一行。
            UpdateTrack(TrackInfo.Unknown, _reads.Begin());
            _timeline.Detach();
            IsPlaying = false;
            PublishClock();
            if (_artworkHash != 0)
            {
                _artworkHash = 0;
                ArtworkChanged?.Invoke(null);
            }

            return;
        }

        // **挂上会话时必须主动读一次播放状态。** PlaybackInfoChanged 只在状态**变化**时才发，
        // 本程序在 Apple Music 已经在放歌时启动的话，这个事件要等用户暂停/继续一次才来，
        // 在那之前 IsPlaying 一直是默认的 false —— 实测 2026-09-12：频谱柱子整首歌不出来
        // （它的门控是「正在播放」），歌词条的播放键一直显示 ▶，而日志里一条
        // 「环回捕获已启动」都没有。有没有歌词都一样，只是发布之后重启恰好每次都踩中。
        //
        // 排在 SamplePosition 之前：外推播放位置要用到 IsPlaying。
        RefreshPlaybackInfo(target, "挂上会话");

        _ = RefreshTrackAsync();
        SamplePosition(resetBaseline: true);
    }

    /// <summary>在 <see cref="_attachLock"/> 里调。</summary>
    private void DetachSession()
    {
        lock (_playbackLock) _expectation.Clear();

        var session = _session;
        _session = null;
        if (session is null) return;

        // 会话那一头可能已经没了，退订会抛。各退各的，一个失败不耽误另外两个。
        Quietly(() => session.MediaPropertiesChanged -= OnMediaPropertiesChanged);
        Quietly(() => session.PlaybackInfoChanged -= OnPlaybackInfoChanged);
        Quietly(() => session.TimelinePropertiesChanged -= OnTimelinePropertiesChanged);
    }

    private static void Quietly(Action detach)
    {
        try
        {
            detach();
        }
        catch (Exception ex) when (IsTransientSmtcFailure(ex))
        {
        }
    }

    private void OnMediaPropertiesChanged(
        GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
    {
        // 换歌时顺带再读一次播放状态，见 OnTimelinePropertiesChanged 上的说明。
        if (RefreshPlaybackInfo(sender, "曲目事件")) SamplePosition(resetBaseline: true);
        _ = RefreshTrackAsync();
    }

    private void OnPlaybackInfoChanged(
        GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
    {
        RefreshPlaybackInfo(sender, "播放状态事件", out var ok);
        if (!ok) return;

        // 暂停/恢复会让线性外推失效，重置基线避免误报跳转。
        SamplePosition(resetBaseline: true);
    }

    /// <summary>
    /// 读播放状态与速率，返回「在不在放」这回变没变。会话正在切换时读不到，保持原值。
    /// 变了就记一行（只有「从哪条路读到的」与新状态，没有任何曲目信息）——
    /// 播放状态晚到的毛病只能靠这一行看出是哪一段慢了。
    /// </summary>
    private bool RefreshPlaybackInfo(GlobalSystemMediaTransportControlsSession session, string source) =>
        RefreshPlaybackInfo(session, source, out _);

    private bool RefreshPlaybackInfo(GlobalSystemMediaTransportControlsSession session, string source, out bool ok)
    {
        try
        {
            var info = session.GetPlaybackInfo();
            var playing = info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            _lastPlaybackRate = info.PlaybackRate ?? 1.0;
            ok = true;

            bool changed;
            var note = string.Empty;
            lock (_playbackLock)
            {
                var now = Environment.TickCount64;
                switch (_expectation.Judge(playing, now))
                {
                    case PlaybackVerdict.Stale:
                        // 按了播放键之后 Apple Music 还在报旧状态（实测会晚 10 秒）：不采信，保持翻过去的那个。
                        return false;
                    case PlaybackVerdict.Confirmed:
                        note = $"，Apple Music 过了 {_expectation.LastWaitMs}ms 才报";
                        break;
                    case PlaybackVerdict.Expired:
                        note = $"，等了 {_expectation.LastWaitMs}ms 它还报旧状态，当命令没生效";
                        break;
                }

                changed = playing != IsPlaying;
                IsPlaying = playing;
                if (changed) PlayingChangedAtMs = now;
            }

            if (changed || note.Length > 0)
            {
                Log.Write($"[SMTC] 播放状态 {(changed ? "→" : "确认")} {(playing ? "在放" : "暂停")}（{source}{note}）");
            }

            return changed;
        }
        catch (Exception ex) when (IsTransientSmtcFailure(ex))
        {
            // 会话正在切换，忽略。
            ok = false;
            return false;
        }
    }

    /// <summary>
    /// 时间轴变了（进度推进、跳转、换歌）。**顺带再读一次播放状态**：
    /// 只靠 PlaybackInfoChanged 的话，这个事件哪次没来，IsPlaying 就一直停在旧值上 ——
    /// 歌词条的播放键、频谱、纯音乐动效、环回捕获全都认为还在暂停，直到用户下一次暂停 / 继续。
    /// 读一次只是取会话上现成的一份数据，不跨进程等 Apple Music。
    /// </summary>
    private void OnTimelinePropertiesChanged(
        GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
    {
        var corrected = RefreshPlaybackInfo(sender, "时间轴事件");
        SamplePosition(resetBaseline: corrected);
    }

    /// <summary>
    /// 采样播放位置并与线性外推值比对（判定在 <see cref="SmtcTimelineState.Apply"/> 里）。
    /// 正常播放时两者差值只有几十毫秒；用户跳转时会出现秒级跳变。
    /// </summary>
    /// <param name="fromTrackChange">
    /// 这次采样是换歌**当场**触发的。此时时间轴大概率还没跟着切过来，
    /// 读到的时长不可采信 —— 交给随后的 <c>TimelinePropertiesChanged</c> 去定；
    /// 读到的位置若与上一首接得上，同样不采信（见 <see cref="SmtcTimelineState.PositionSuspect"/>）。
    /// </param>
    /// <param name="settle">
    /// 这是换歌之后那次**补采**。此时直接采信读到的时长与位置，不再要求连读两次相同 ——
    /// 暂停时根本等不到第二次。
    /// </param>
    private void SamplePosition(bool resetBaseline, bool fromTrackChange = false, bool settle = false)
    {
        var session = _session;
        if (session is null) return;

        try
        {
            var timeline = session.GetTimelineProperties();

            var jumped = _timeline.Apply(
                timeline.Position, timeline.EndTime - timeline.StartTime, DateTimeOffset.UtcNow,
                IsPlaying, _lastPlaybackRate, resetBaseline, fromTrackChange, settle);

            if (jumped)
            {
                // 先把号加上：订阅方（和声轮廓记录器）靠它判「这一段录音到此为止」。
                _clockJumpEpoch++;
                PositionJumped?.Invoke();
            }

            PublishClock();
            PositionSampled?.Invoke();
        }
        catch (Exception ex) when (IsTransientSmtcFailure(ex))
        {
            // 忽略：下一个事件会重新采样。但播放状态可能刚变（暂停 → 重新采样失败），
            // 快照照样要发：带着旧锚点的「已暂停」只会让记录器少记几帧，是安全的一侧。
            PublishClock();
        }
    }

    /// <summary>
    /// 按上一次采样 + 墙钟流逝**本地外推**出此刻的位置。**零跨进程调用。**
    ///
    /// 歌词条离线时要 4Hz 地问"现在唱到哪"，而 <see cref="GetPosition"/> 是一次
    /// 对 Apple Music 的跨进程 COM 调用 —— 在 UI 线程上每秒来四次，
    /// Apple Music 的 SMTC 提供方一卡，这边的 UI 线程就跟着卡，
    /// 那正是 <c>[渲染] UI 线程排队 Nms</c> 那条日志在防的东西。
    ///
    /// 而且不外推是不行的：SMTC 的 Position 只在播放器上报时才更新，
    /// 直接读会拿到阶梯状的位置，换行就变成好几秒才跳一次。
    ///
    /// 暂停时不外推 —— 位置本来就不动，外推只会让歌词条在暂停十分钟后"唱"到曲末。
    ///
    /// 换歌之后读到的还是上一首的时间轴时返回 Zero（「不知道」里最晚的那个），直到新歌的时间轴到了 ——
    /// 原来拿上一首的曲末位置去新歌的档案里定位，闪出一帧新歌靠后的一句。见 <see cref="SmtcTimelineState.PositionSuspect"/>。
    /// </summary>
    public TimeSpan EstimatePosition(DateTimeOffset now) => _timeline.Estimate(now, IsPlaying, _lastPlaybackRate);

    // ==================== 传输控制 ====================
    //
    // SMTC 是双向的：除了读状态，也能反过来控制播放器。歌词条上那三个按钮走的就是这里。
    //
    // 这三个都是**跨进程调用**（最终会打到 Apple Music 的 SMTC 提供方），
    // 所以一律 await、一律不在 UI 线程上同步等。失败返回 false 而不是抛：
    // 播放器不支持某个动作（比如播放列表第一首没有"上一曲"）是常态，不是错误。

    /// <summary>上一曲。</summary>
    public Task<bool> PreviousAsync() => InvokeAsync(session => session.TrySkipPreviousAsync());

    /// <summary>播放 / 暂停切换。</summary>
    /// <summary>
    /// 播放 / 暂停。Apple Music 接受了就先把 <see cref="IsPlaying"/> 翻过去，等它的 SMTC 追上来 ——
    /// 它当场就执行，但报状态要晚 10 秒（见 <see cref="PlaybackExpectation"/>）。
    /// </summary>
    public async Task<bool> TogglePlayPauseAsync()
    {
        var target = !IsPlaying;
        var accepted = await InvokeAsync(session => session.TryTogglePlayPauseAsync()).ConfigureAwait(false);
        if (accepted) ExpectPlaying(target);
        return accepted;
    }

    private void ExpectPlaying(bool playing)
    {
        bool changed;
        lock (_playbackLock)
        {
            var now = Environment.TickCount64;
            _expectation.Expect(playing, now);
            changed = IsPlaying != playing;
            IsPlaying = playing;
            if (changed) PlayingChangedAtMs = now;
        }

        if (!changed) return;

        Log.Write($"[SMTC] 播放状态 → {(playing ? "在放" : "暂停")}（按了播放键，先按命令翻过来，等 Apple Music 报）");

        // 与 PlaybackInfoChanged 同一个处理：重置外推基线（暂停之后推算的歌词位置不再往前走），
        // 并经 PositionSampled 让歌词条当场重出一帧。
        SamplePosition(resetBaseline: true);
    }

    /// <summary>下一曲。</summary>
    public Task<bool> NextAsync() => InvokeAsync(session => session.TrySkipNextAsync());

    private async Task<bool> InvokeAsync(
        Func<GlobalSystemMediaTransportControlsSession, Windows.Foundation.IAsyncOperation<bool>> action)
    {
        var session = _session;
        if (session is null || _disposed) return false;

        try
        {
            return await action(session);
        }
        catch (Exception ex) when (IsTransientSmtcFailure(ex))
        {
            // 会话在调用途中消失（Apple Music 被关掉）。按不动比崩掉好。
            return false;
        }
    }

    /// <summary>当前播放位置，仅用于时间轴学习与 LRC 导出。</summary>
    public TimeSpan GetPosition()
    {
        var session = _session;
        if (session is null) return TimeSpan.Zero;
        try
        {
            return session.GetTimelineProperties().Position;
        }
        catch (Exception ex) when (IsTransientSmtcFailure(ex))
        {
            return _timeline.Position;
        }
    }

    private async Task RefreshTrackAsync()
    {
        var session = _session;
        if (session is null) return;

        try
        {
            // 领号要在发起之前：连着换歌时两次读取同时在路上，先发起的可能后回来，
            // 不挡的话上一首的歌名与封面会盖回来，停到下一次换歌。
            var read = _reads.Begin();
            var properties = await session.TryGetMediaPropertiesAsync();
            var track = TrackInfo.FromSmtc(
                properties.Title, properties.Artist, properties.AlbumTitle);

            if (!UpdateTrack(track, read)) return;

            // **放在 UpdateTrack 的去重之外。** 同一首歌的封面常常比元数据晚到几百毫秒，
            // MediaPropertiesChanged 会为此再触发一次，而那一次 UpdateTrack 会早退。
            // 封面读取要能跟着那一次跑完，否则表现为"某些歌永远没有封面"。
            await RefreshArtworkAsync(properties, track, read);
        }
        catch (Exception ex) when (IsTransientSmtcFailure(ex))
        {
            // 会话在读取过程中消失，忽略。
        }
    }

    /// <summary>
    /// 读专辑封面。实测 Apple Music 1.1540 给的是 1200x1200 的 JPEG，约 300KB
    /// （<c>UiaProbe --smtc</c>，2026-08-30）。
    /// </summary>
    /// <param name="track">这份属性是哪首的。</param>
    /// <param name="read">这次读取的号，见 <see cref="MediaReadOrder"/>。</param>
    private async Task RefreshArtworkAsync(
        GlobalSystemMediaTransportControlsSessionMediaProperties properties, TrackInfo track, long read)
    {
        byte[]? bytes = null;

        try
        {
            var reference = properties.Thumbnail;
            if (reference is not null)
            {
                using var stream = await reference.OpenReadAsync();
                if (stream.Size > 0 && stream.Size <= MaxArtworkBytes)
                {
                    // DataReader 而不是 AsStreamForRead()：后者依赖的扩展方法在不同 WinRT 投影下
                    // 时有时无，DataReader 是 WinRT 自带的，不会因为引用方式变化而编译不过。
                    using var reader = new DataReader(stream);
                    await reader.LoadAsync((uint)stream.Size);
                    bytes = new byte[stream.Size];
                    reader.ReadBytes(bytes);
                }
            }
        }
        catch (Exception ex) when (IsTransientSmtcFailure(ex))
        {
            bytes = null;
        }

        OnArtworkRead(bytes, track, read);
    }

    /// <summary>一张图读回来了（<paramref name="bytes"/> 为 null = 没读到）。</summary>
    internal void OnArtworkRead(byte[]? bytes, TrackInfo track, long read)
    {
        // 读一张图要几十到几百毫秒，期间可能又换了歌：上一首的封面不许盖到这一首上，也不替它补读。
        if (!track.SameTrackAs(CurrentTrack)) return;

        // **封面常常比元数据晚就绪。**
        //
        // 播放中启动程序时，第一次读到的 Thumbnail 往往是 null；而 null 的哈希是 0、
        // 与初始值相同，于是下面那个去重会让事件根本发不出去 —— 表现为
        // "刚打开没有封面，要切一次歌才有"。曲目又没变，也就不会有第二次机会。
        // 所以这里主动补几次。
        if (bytes is null && !CurrentTrack.IsEmpty && _artworkRetries < MaxArtworkRetries)
        {
            _artworkRetries++;
            _ = RetryArtworkAsync();
            return;
        }

        if (!_reads.AcceptArtwork(read, track, CurrentTrack)) return;

        var hash = HashArtwork(bytes);
        if (hash == _artworkHash) return;

        _artworkHash = hash;
        ArtworkChanged?.Invoke(bytes);
    }

    private async Task RetryArtworkAsync()
    {
        await Task.Delay(ArtworkRetryDelay).ConfigureAwait(false);

        var session = _session;
        if (session is null || _disposed) return;

        try
        {
            // 必须重新取一次 MediaProperties：旧那份是快照，里面的 Thumbnail 不会自己变得可用。
            var read = _reads.Begin();
            var properties = await session.TryGetMediaPropertiesAsync();
            var track = TrackInfo.FromSmtc(properties.Title, properties.Artist, properties.AlbumTitle);
            await RefreshArtworkAsync(properties, track, read);
        }
        catch (Exception ex) when (IsTransientSmtcFailure(ex))
        {
            // 会话没了，不再补。
        }
    }

    /// <summary>
    /// FNV-1a。只用来回答"还是刚才那张图吗"，不需要抗碰撞，
    /// 但需要足够便宜 —— 每次 MediaPropertiesChanged 都会算一遍 300KB。
    /// </summary>
    private static long HashArtwork(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0) return 0;

        unchecked
        {
            var hash = (long)-3750763034362895579L;
            foreach (var b in bytes)
            {
                hash ^= b;
                hash *= 1099511628211L;
            }

            return hash == 0 ? 1 : hash;
        }
    }

    /// <returns>这次读取算数（曲目没变也算）。false = 比它晚发起的已经先回来了，这一份整个不要。</returns>
    internal bool UpdateTrack(TrackInfo track, long read)
    {
        bool previousKnown;
        lock (_trackLock)
        {
            if (!_reads.AcceptTrack(read)) return false;
            if (track.SameTrackAs(CurrentTrack)) return true;

            previousKnown = !CurrentTrack.IsEmpty;
            CurrentTrack = track;
            _clockTrackEpoch++;

            // 换歌了就把封面的重试次数还回去。
            _artworkRetries = 0;
        }

        // 时长先作废：这次采样很可能读回上一首的 EndTime（两个事件不同步）。
        // 位置同理：手上有上一首的锚点就记下来，之后读到与它接得上的不采信（SmtcTimelineState.PositionSuspect）。
        _timeline.BeginTrackChange(previousKnown, IsPlaying, _lastPlaybackRate, DateTimeOffset.UtcNow);

        // 切歌必然伴随位置重置，重置基线避免额外报一次跳转。
        SamplePosition(resetBaseline: true, fromTrackChange: true);

        // 会话为空时 SamplePosition 直接返回、不发快照 —— 换歌这件事本身必须让读者看见。
        if (_session is null) PublishClock();
        ScheduleDurationSettle();
        TrackChanged?.Invoke(track);
        return true;
    }

    /// <summary>
    /// 换歌 1.5 秒后补一次采样，专门为了把时长定下来（以及换歌时被判成「还是上一首」的位置）。
    ///
    /// 一次跨进程调用，不是轮询 —— 暂停时若改成轮询，就是每 200ms 白问一次
    /// Apple Music 的 UI 线程，而它一卡这边就跟着卡（这个项目最贵的两笔教训都在这上面）。
    /// </summary>
    private void ScheduleDurationSettle()
    {
        var epoch = ++_trackEpoch;

        _ = Task.Delay(DurationSettleDelay).ContinueWith(
            _ =>
            {
                // 期间又换了一首，或者时长与位置早就定下来了 —— 这次补采没有意义。
                // 位置存疑时时长必然也在疑（存疑期间的读数不拿去凑时长），所以只看时长也一样；
                // 写成两样都看是为了不依赖这条不变量 —— 漏补这一次，暂停着换的歌会一直停在「不知道唱到哪」上。
                if (_disposed || _trackEpoch != epoch || !_timeline.NeedsSettle) return;
                SamplePosition(resetBaseline: false, settle: true);
            },
            TaskScheduler.Default);
    }

    private static bool IsTransientSmtcFailure(Exception ex) =>
        ex is System.Runtime.InteropServices.COMException
            or ObjectDisposedException
            or InvalidOperationException
            or UnauthorizedAccessException;

    public void Dispose()
    {
        if (_disposed) return;

        // 先立标志、停掉重试：还在路上的那次启动回来时看到它就不再订阅。
        _disposed = true;
        _startup.Dispose();

        // 限时：别的线程可能正卡在系统的媒体服务里、攥着这把锁。界面线程退出时不能跟着卡，退订漏了进程一没也就没了。
        if (!Monitor.TryEnter(_attachLock, TimeSpan.FromMilliseconds(500))) return;
        try
        {
            _playbackPoll?.Dispose();
            _playbackPoll = null;
            DetachSession();
            if (_manager is { } manager) Quietly(() => manager.SessionsChanged -= OnSessionsChanged);
            _manager = null;
        }
        finally
        {
            Monitor.Exit(_attachLock);
        }
    }
}
