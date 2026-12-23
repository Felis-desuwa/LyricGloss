using LyricGloss.Core.Audio;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;

namespace LyricGloss.Overlay;

/// <summary>听完的一遍，交给落库（合并进 <c>audio_features</c>）。只有派生特征与计数。</summary>
/// <param name="Coverage">去掉首尾之后被覆盖的帧占多少。</param>
/// <param name="Runs">这一遍由几段连续录音拼成（跳转、暂停都会断开一段）。</param>
internal sealed record FinishedListen(
    string TrackKey, long DurationMs, ChromaFeatures Features, double Coverage, int Runs, int KeptFrames, int DroppedFrames,
    string Reason);

/// <summary>
/// 把环回捕获交过来的样本算成和声轮廓（<see cref="ChromaExtractor"/>），再按**曲目位置**落到帧上：
/// 第 k 帧就是这首歌第 k×100 ms。听完一首（换歌时覆盖 ≥ <see cref="PersistCoverage"/>）交出去落库。
///
/// <para>
/// **时间基准。** 一段连续录音（一个 run）里，曲目位置 = 这一段的常量偏移 + 第几个样本 / 采样率。
/// 样本数本身就是最准的钟 —— 音频是按采样率一个不差地放出来的；墙钟与 SMTC 只用来定那个常量：
/// 每一个落在这段里的 SMTC 锚点（位置 P、采样时刻 W）给出一个候选「P − 样本 0 之后过了多久」，取中位数。
/// 「样本 0 在墙钟上的时刻」取所有批次里 (到达时刻 − 样本数 / 采样率) 的最小值：到达只会晚、不会早，
/// 最小的那一次就是最贴近真实的。这样定出来的位置和歌词条离线推算用的 <c>SmtcWatcher.EstimatePosition</c>
/// 是同一个基准（都以 SMTC 锚点为准），和学到的时间轴差一个常量（见 <see cref="ChorusFusionBridge.TimelineShiftMs"/>）。
/// </para>
///
/// <para>
/// **什么时候断开一段**（断开 = 按上面的偏移把这段落位，然后重新起一段、抽取器清零）：
/// <list type="bullet">
///   <item>跳转（<see cref="PlaybackClock.JumpEpoch"/> 变了）：发现跳转比跳转本身晚，最后 <see cref="JumpGuardMs"/>
///         的帧可能已经是跳转之后的音乐、却按跳转之前的位置算了 —— 丢掉。从末尾跳回开头算「单曲循环」，这一遍到此为止；</item>
///   <item>换歌：同上丢掉最后一截，然后这一遍收尾（<see cref="Finish"/>）。曲目变空不算换歌：这一遍先挂着，
///         <see cref="ReattachGraceMs"/> 内报回同一首就接着记（会话重挂）；</item>
///   <item>暂停：暂停时刻的位置之后的帧丢掉（那是暂停之后的静音）；</item>
///   <item>样本流断了（WASAPI 报丢包、捕获线程重起、到达时刻持续比样本数晚 <see cref="GapLateMs"/> 超过 <see cref="GapHoldMs"/>、
///         或者超过 <see cref="StallMs"/> 一批都没来）、换了采样率。</item>
/// </list>
/// </para>
///
/// <para>
/// **线程。** <see cref="OnSamples"/> 在捕获线程上，<see cref="Poll"/> 在 UI 线程上（暂停时 WASAPI 不投递数据包，
/// 靠它看见状态变化）。两边共用一把锁，锁里只有抽取一批样本（10 ms 一批约 0.01–0.1 ms）或者给一段录音落位
/// （3000 帧约 0.1 ms）—— 捕获线程不会被拖住。落库在锁外、由 <see cref="_finished"/> 交给后台任务。
/// </para>
///
/// 日志只有数字（帧数、覆盖率、段数），不含任何声音或歌词。
/// </summary>
internal sealed class TrackFeatureRecorder
{
    /// <summary>
    /// 换歌时覆盖率（去掉首尾之后）至少这么高才存。调研给的建议值（loopback-hybrid §4「跳转 / 部分收听」），没量过。
    /// 没听完的一遍不存：几次零碎收听拼起来的特征，每一段的时间基准都各自带着误差。
    /// </summary>
    public const double PersistCoverage = 0.9;

    /// <summary>
    /// 开头与结尾各丢掉多少（毫秒）。Apple Music 可以设歌曲之间交叉淡入淡出，那几秒混着上一首 / 下一首；
    /// 本程序读不到那个设置，按「交叉淡化 ≤ 1 秒 + 1 秒余量」取 2 秒。设了更长的交叉淡化时首尾会混进别的歌
    /// （副歌很少落在头尾两秒里，影响有限；没量过）。
    /// </summary>
    public const int HeadTrimMs = 2000;

    /// <inheritdoc cref="HeadTrimMs"/>
    public const int TailTrimMs = 2000;

    /// <summary>
    /// 跳转 / 换歌被发现之前的这么多毫秒丢掉。**假设 SMTC 报跳转、报换歌的延迟不超过 2 秒** ——
    /// 没量过；两遍一致性（<see cref="ChromaListenMerge"/> 每次合并都会量）里偏移抖动大的话先怀疑这里。
    /// </summary>
    public const int JumpGuardMs = 2000;

    /// <summary>到达时刻比样本数推出来的晚这么多（毫秒）就开始怀疑丢了样本。正常是 0–30 ms（10 ms 轮询 + 设备周期）。</summary>
    public const int GapLateMs = 80;

    /// <summary>
    /// 晚了这么久还没回来才算真丢了样本。捕获线程被调度拖住时（≤ 200 ms 缓冲），积压的包会一口气补上来、
    /// 迟到量一包一包降回 0；真丢了样本则一直晚着。300 ms 分得开这两种。
    /// </summary>
    public const int GapHoldMs = 300;

    /// <summary>正在播放却这么久没来一批样本：捕获停了（关了总开关、设备没了），这一段到此为止。</summary>
    public const int StallMs = 1500;

    /// <summary>从末尾这么近跳回开头这么近，算单曲循环（这一遍到此为止、下一遍从头记）。</summary>
    public const int LoopWindowMs = 10_000;

    /// <summary>
    /// 曲目变空之后等多久（毫秒）还算「会话重挂」。SMTC 会话消失、或属性暂时读成空时，曲目先变空、
    /// 过一会儿再报回同一首（<c>SmtcWatcher.UpdateTrack</c> 只在曲目真的变了时才让换歌号 +1，
    /// 所以「换歌号变了、曲目还是这一首」只能经过这一段空）。空着的这段时间这一遍先挂着：
    /// 报回来的是同一首就接着记，是别的歌、或者空了超过这么久（Apple Music 真关了）才收尾。
    /// **5 秒没量过** —— 会话重挂在真机上多久、多频繁都没有数据。
    /// </summary>
    public const int ReattachGraceMs = 5000;

    /// <summary>抽取器清零后的头两帧窗里垫着零（窗长 256 ms，帧距 100 ms），不要。</summary>
    private const int PaddedFrames = 2;

    private readonly Func<PlaybackClock> _clock;
    private readonly Func<long> _utcTicks;
    private readonly Action<FinishedListen> _finished;
    private readonly Action<string> _log;
    private readonly Lock _gate = new();
    private readonly ChromaFrameHandler _onFrame;

    private ChromaExtractor? _extractor;
    private int _sampleRate;
    private Run? _run;
    private Recording? _recording;
    private long _lastAudioTicks;
    private volatile bool _enabled;

    /// <param name="clock">SMTC 播放时钟（<see cref="SmtcWatcher.Clock"/>）。任何线程都能读。</param>
    /// <param name="finished">听完一遍、覆盖够了时调（锁外、在调用 <see cref="OnSamples"/> / <see cref="Poll"/> 的那条线程上）。不许阻塞。</param>
    /// <param name="utcTicks">测试用：UTC 时刻（ticks），与 <see cref="PlaybackClock.SampledAt"/> 同一个钟。</param>
    /// <param name="log">测试用。默认写诊断日志（只有数字）。</param>
    public TrackFeatureRecorder(
        Func<PlaybackClock> clock, Action<FinishedListen> finished, Func<long>? utcTicks = null, Action<string>? log = null)
    {
        _clock = clock;
        _finished = finished;
        _utcTicks = utcTicks ?? (static () => DateTimeOffset.UtcNow.UtcTicks);
        _log = log ?? Log.Write;
        _onFrame = OnFrame;
    }

    /// <summary>
    /// 设置「边听边记住歌曲结构」。关掉时手上没存的那一遍**直接丢掉、不落库** —— 用户说了不要记。
    /// </summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            if (value) return;

            lock (_gate)
            {
                // 还没断开的那一段也算：一首歌从头放到这里多半就是一整段。
                var pending = (_recording?.KeptFrames ?? 0) + (_run?.Frames.Count ?? 0);
                _run = null;
                _recording = null;
                if (pending > 0) _log($"[副歌] 和声轮廓 学习已关，丢掉还没存的 {pending} 帧");
            }
        }
    }

    /// <summary>正在记的这一遍已经落位了多少帧（不含还没断开的那一段）。测试用。</summary>
    internal int RecordedFrames
    {
        get
        {
            lock (_gate) return _recording?.Features.CoveredFrames ?? 0;
        }
    }

    /// <summary>正在记的这一遍的特征本身（不含还没断开的那一段）。测试用：看每一帧落在了哪。</summary>
    internal ChromaFeatures? PeekRecording()
    {
        lock (_gate) return _recording?.Features;
    }

    /// <summary>当前这一段里攒着多少帧（还没落位）。测试用。</summary>
    internal int PendingFrames
    {
        get
        {
            lock (_gate) return _run?.Frames.Count ?? 0;
        }
    }

    /// <summary>
    /// **跑在捕获线程上。** 不阻塞：只在锁里抽取这一批。
    /// </summary>
    public void OnSamples(ReadOnlySpan<float> mono, int sampleRate, bool discontinuity)
    {
        if (!_enabled || mono.IsEmpty || sampleRate <= 0) return;

        List<FinishedListen>? done = null;
        lock (_gate)
        {
            var now = _utcTicks();
            var clock = _clock();
            Advance(clock, now, ref done);

            if (CanRecord(clock))
            {
                Record(mono, sampleRate, discontinuity, clock, now);
            }
            else if (_run is not null)
            {
                EndRun("不能记");
            }

            _lastAudioTicks = now;
        }

        Deliver(done);
    }

    /// <summary>UI 线程上每拍调一次：暂停、换歌时捕获线程可能一批样本都收不到，状态变化要靠这里看见。</summary>
    public void Poll()
    {
        if (!_enabled) return;

        List<FinishedListen>? done = null;
        lock (_gate) Advance(_clock(), _utcTicks(), ref done);
        Deliver(done);
    }

    /// <summary>退出时调：手上这一遍覆盖够了就交出去（调用方同步落库）。</summary>
    public void FinishNow(string reason)
    {
        List<FinishedListen>? done = null;
        lock (_gate)
        {
            EndRun(reason);
            Finish(reason, ref done);
        }

        Deliver(done);
    }

    /// <summary>「清空歌词档案」「清除译文缓存」时调：内存里没存的那一遍一起忘掉，不许清完之后又写回去。</summary>
    public void Forget()
    {
        lock (_gate)
        {
            _run = null;
            _recording = null;
        }
    }

    private static bool CanRecord(PlaybackClock clock) =>
        clock.IsPlaying && clock.HasAnchor && !clock.Track.IsEmpty
        && Math.Abs((clock.Rate > 0 ? clock.Rate : 1.0) - 1.0) <= 0.01
        && !TooLong(clock.Duration.TotalMilliseconds);

    /// <summary>
    /// 超过特征格式的上限（<see cref="ChromaFeatures.MaxFrames"/>，两小时）：按曲目位置排不下，一帧都不记、也不存。
    /// 两小时以上的混音 / 环境音 / 有声书里认副歌本来就没有意义。时长还不知道（0）时不算。
    /// </summary>
    private static bool TooLong(double durationMs) =>
        durationMs > 0 && ChromaFeatures.FrameAt(durationMs) >= ChromaFeatures.MaxFrames;

    private void Record(ReadOnlySpan<float> mono, int sampleRate, bool discontinuity, PlaybackClock clock, long now)
    {
        if (_extractor is null || _sampleRate != sampleRate)
        {
            EndRun("换采样率");
            _extractor = new ChromaExtractor(sampleRate);
            _sampleRate = sampleRate;
        }
        else if (discontinuity && _run is not null)
        {
            EndRun("样本流断开", cutSample: _extractor.InputSamples);
        }

        _run ??= StartRun(clock, sampleRate);
        var run = _run;

        // 样本 0 在墙钟上的时刻：取 (到达 − 样本数 / 采样率) 的最小值。见类注释。
        var endSample = _extractor.InputSamples + mono.Length;
        var candidate = now - (long)(endSample * (TimeSpan.TicksPerSecond / (double)sampleRate));
        if (candidate < run.BaseTicks) run.BaseTicks = candidate;

        var lateMs = (candidate - run.BaseTicks) / (double)TimeSpan.TicksPerMillisecond;
        if (lateMs > GapLateMs)
        {
            if (run.LateSinceTicks == 0)
            {
                run.LateSinceTicks = now;
                run.LateFromSample = _extractor.InputSamples;
            }
            else if (now - run.LateSinceTicks > GapHoldMs * TimeSpan.TicksPerMillisecond)
            {
                // 一直晚着：中间丢了样本。从开始晚的那一批起，后面的帧全都错位了。
                EndRun("丢了样本", cutSample: run.LateFromSample);
                run = _run = StartRun(clock, sampleRate);
                run.BaseTicks = now - (long)(mono.Length * (TimeSpan.TicksPerSecond / (double)sampleRate));
            }
        }
        else if (lateMs < GapLateMs / 2.0)
        {
            run.LateSinceTicks = 0;
        }

        _extractor.Process(mono, _onFrame);
    }

    /// <summary>抽取器每出一帧回调一次（在锁里、捕获线程上）。</summary>
    private void OnFrame(in ChromaFrame frame)
    {
        var run = _run;
        if (run is null || frame.Index < PaddedFrames) return;
        if (run.Frames.Count >= ChromaFeatures.MaxFrames) return;

        run.Frames.Add(new RunFrame(frame.CenterSample, frame.IsSilent ? default : frame.Chroma, frame.Loudness));
    }

    private Run StartRun(PlaybackClock clock, int sampleRate)
    {
        _extractor!.Reset();

        var key = TrackIdentity.KeyFor(clock.Track.Title, clock.Track.Artist);
        _recording ??= new Recording(key, clock.Track, clock.TrackEpoch);

        var run = new Run(clock.TrackEpoch, clock.JumpEpoch, sampleRate);
        run.AddAnchor(clock);
        return run;
    }

    /// <summary>看时钟变了什么：换歌、跳转、暂停、新锚点、时长到手、断流。</summary>
    private void Advance(PlaybackClock clock, long now, ref List<FinishedListen>? done)
    {
        var guardCut = now - (JumpGuardMs * TimeSpan.TicksPerMillisecond);

        var grace = ReattachGraceMs * TimeSpan.TicksPerMillisecond;
        if (_recording is not null && clock.TrackEpoch != _recording.TrackEpoch)
        {
            // 这一段到此为止（已经断开过的话是空操作）。
            EndRun("换歌", cutTicks: guardCut);

            if (clock.Track.IsEmpty)
            {
                // Apple Music 的会话重挂（会话消失又回来、属性暂时读成空）：曲目先变空、再报回同一首。
                // **变空这一下不能当换歌收尾** —— 捕获线程 10 ms 一批、看门狗 500 ms 一跳，这个空状态几乎一定会被看见，
                // 一收尾这一遍就因为没听完被丢掉，报回来之后从半路重开的那一遍同样不够覆盖 —— 整遍听完、什么都没留下，而且不报错。
                // 先挂着，等下一个非空曲目再定。挂着的时候曲目是空的，CanRecord 不成立，不会开新的一段。
                _recording.TrackEpoch = clock.TrackEpoch;
                if (_recording.BlankSinceTicks == 0) _recording.BlankSinceTicks = now;
            }
            else if (_recording.BlankSinceTicks != 0 && now - _recording.BlankSinceTicks <= grace
                     && clock.Track.SameTrackAs(_recording.Track))
            {
                // 报回来的是同一首（连专辑一起比）：接着记这一遍。
                _recording.TrackEpoch = clock.TrackEpoch;
                _recording.BlankSinceTicks = 0;
            }
            else
            {
                // 真换歌。换歌号不经过空直接变了的，一定是另一首（UpdateTrack 对同一首不加换歌号）——
                // 包括曲名艺人都相同、只是专辑不同的单曲版 / 专辑版，那是两遍不同的播放。
                Finish("换歌", ref done);
            }
        }

        // 空了太久（Apple Music 真关了）：照常收尾。暂停时捕获线程收不到样本，靠 Poll 走到这里。
        if (_recording is not null && _recording.BlankSinceTicks != 0 && now - _recording.BlankSinceTicks > grace)
        {
            Finish("曲目消失", ref done);
        }

        if (_run is not null && clock.JumpEpoch != _run.JumpEpoch)
        {
            var loop = IsLoop(clock);
            EndRun(loop ? "单曲循环" : "跳转", cutTicks: guardCut);
            if (loop) Finish("单曲循环", ref done);
        }

        if (_run is not null && !clock.IsPlaying)
        {
            EndRun("暂停", cutPositionMs: clock.Position.TotalMilliseconds);
        }

        if (_run is not null && clock.HasAnchor && clock.SampledAt.UtcTicks != _run.LastAnchorTicks)
        {
            _run.AddAnchor(clock);
        }

        if (_recording is not null && clock.TrackEpoch == _recording.TrackEpoch && clock.Duration > TimeSpan.Zero)
        {
            _recording.DurationMs = (long)clock.Duration.TotalMilliseconds;
        }

        if (_run is not null && _lastAudioTicks != 0 && now - _lastAudioTicks > StallMs * TimeSpan.TicksPerMillisecond)
        {
            EndRun("断流");
        }
    }

    /// <summary>这次跳转是不是从末尾跳回了开头（单曲循环）。</summary>
    private bool IsLoop(PlaybackClock clock)
    {
        var run = _run;
        var duration = _recording?.DurationMs ?? 0;
        if (run is null || duration <= 0 || run.Frames.Count == 0) return false;
        if (clock.Position.TotalMilliseconds > LoopWindowMs) return false;

        var last = run.PositionOf(run.Frames[^1].CenterSample, run.Offset());
        return last >= duration - LoopWindowMs;
    }

    /// <summary>
    /// 结束当前这一段：按这段的偏移把帧落到曲目位置上，写进这一遍的特征。三种截断取交集：
    /// 墙钟晚于 <paramref name="cutTicks"/>、样本号不小于 <paramref name="cutSample"/>、位置晚于 <paramref name="cutPositionMs"/> 的帧丢掉。
    /// </summary>
    private void EndRun(
        string reason, long cutTicks = long.MaxValue, long cutSample = long.MaxValue, double cutPositionMs = double.PositiveInfinity)
    {
        var run = _run;
        _run = null;
        var recording = _recording;
        if (run is null || recording is null || run.Frames.Count == 0) return;
        if (run.BaseTicks == long.MaxValue || run.Anchors.Count == 0) return;

        var ticksPerSample = TimeSpan.TicksPerSecond / (double)run.SampleRate;
        var offset = run.Offset();
        var duration = recording.DurationMs;
        int kept = 0, dropped = 0;
        foreach (var frame in run.Frames)
        {
            var wall = run.BaseTicks + (frame.CenterSample * ticksPerSample);
            var position = run.PositionOf(frame.CenterSample, offset);
            if (frame.CenterSample >= cutSample || wall > cutTicks || position > cutPositionMs
                || position < 0 || (duration > 0 && position > duration))
            {
                dropped++;
                continue;
            }

            var index = ChromaFeatures.FrameAt(position);
            if (index >= ChromaFeatures.MaxFrames)
            {
                dropped++;
                continue;
            }

            recording.Features.SetFrame(index, frame.Chroma, frame.Loudness);
            kept++;
        }

        recording.Runs++;
        recording.KeptFrames += kept;
        recording.DroppedFrames += dropped;
        recording.LastBreak = reason;
    }

    /// <summary>这一遍收尾：掐掉首尾，覆盖够了就交出去。</summary>
    private void Finish(string reason, ref List<FinishedListen>? done)
    {
        var recording = _recording;
        _recording = null;
        if (recording is null || recording.KeptFrames == 0) return;

        var duration = recording.DurationMs;
        if (duration <= HeadTrimMs + TailTrimMs)
        {
            _log($"[副歌] 和声轮廓 时长未知，这一遍不存（{reason}，已记 {recording.KeptFrames} 帧）");
            return;
        }

        // 特征按曲目位置排，最多两小时（MaxFrames）。下面的 EnsureFrameCount 超过上限会抛 ——
        // 而收尾可能在看门狗的 Poll 里（UI 线程，没有兜底，抛出去整个程序就没了）或退出路径上。
        // 时长在开头 1–2 秒里还是 0（CanRecord 那道闸拦不住这一截），所以这里必须再挡一次。
        if (TooLong(duration))
        {
            _log($"[副歌] 和声轮廓 曲目超过 {ChromaFeatures.MaxFrames / ChromaFeatures.FrameRateHz / 60} 分钟，这一遍不存" +
                 $"（{reason}，已记 {recording.KeptFrames} 帧）");
            return;
        }

        var features = recording.Features;
        var end = ChromaFeatures.FrameAt(duration) + 1;
        features.EnsureFrameCount(end);
        var head = ChromaFeatures.FrameAt(HeadTrimMs);
        var tail = ChromaFeatures.FrameAt(duration - TailTrimMs);
        for (var k = 0; k < features.FrameCount; k++)
        {
            if (k < head || k >= tail) features.ClearFrame(k);
        }

        var coverage = features.CoveredFraction(head, tail);
        if (coverage < PersistCoverage)
        {
            _log($"[副歌] 和声轮廓 没听完，覆盖 {coverage:P0}，这一遍不存（{reason}，{recording.Runs} 段）");
            return;
        }

        features.Listens = 1;
        (done ??= []).Add(new FinishedListen(
            recording.TrackKey, duration, features, coverage, recording.Runs, recording.KeptFrames,
            recording.DroppedFrames, reason));
    }

    private void Deliver(List<FinishedListen>? done)
    {
        if (done is null) return;
        foreach (var listen in done) _finished(listen);
    }

    /// <summary>一段里攒着的一帧：样本号（相对这段开头）、音级（静音时全零）、电平。</summary>
    private readonly record struct RunFrame(long CenterSample, ChromaBytes Chroma, byte Loudness);

    private readonly record struct Anchor(double PositionMs, long SampledAtTicks);

    /// <summary>一段连续录音：同一首、没跳转、没暂停、样本流没断。</summary>
    private sealed class Run(long trackEpoch, long jumpEpoch, int sampleRate)
    {
        public long TrackEpoch { get; } = trackEpoch;

        public long JumpEpoch { get; } = jumpEpoch;

        public int SampleRate { get; } = sampleRate;

        public List<RunFrame> Frames { get; } = new(4096);

        public List<Anchor> Anchors { get; } = [];

        /// <summary>样本 0 在墙钟上的时刻（UTC ticks）。见类注释。</summary>
        public long BaseTicks { get; set; } = long.MaxValue;

        public long LastAnchorTicks { get; private set; }

        public long LateSinceTicks { get; set; }

        public long LateFromSample { get; set; }

        public void AddAnchor(PlaybackClock clock)
        {
            if (!clock.HasAnchor) return;
            Anchors.Add(new Anchor(clock.Position.TotalMilliseconds, clock.SampledAt.UtcTicks));
            LastAnchorTicks = clock.SampledAt.UtcTicks;
        }

        /// <summary>
        /// 这一段的常量偏移（毫秒）：各锚点给出的候选取中位数，候选 = 锚点位置 − (锚点采样时刻 − 样本 0 的时刻)。
        /// 不取最后一个锚点：Apple Music 上报位置的时刻与我们读到它的时刻之间差多少并不固定，单个锚点会带着那份误差。
        /// </summary>
        public double Offset()
        {
            if (BaseTicks == long.MaxValue || Anchors.Count == 0) return double.NaN;

            var offsets = new double[Anchors.Count];
            for (var i = 0; i < offsets.Length; i++)
            {
                offsets[i] = Anchors[i].PositionMs - ((Anchors[i].SampledAtTicks - BaseTicks) / (double)TimeSpan.TicksPerMillisecond);
            }

            return StructureEval.Percentile(offsets, 50);
        }

        /// <summary>第几个样本（相对这段开头）→ 曲目位置（毫秒）。</summary>
        public double PositionOf(long sample, double offset) => offset + (sample * 1000.0 / SampleRate);
    }

    /// <summary>正在记的这一遍（一首歌从开始放到换歌）。</summary>
    private sealed class Recording(string trackKey, TrackInfo track, long trackEpoch)
    {
        public string TrackKey { get; } = trackKey;

        /// <summary>开始记时的曲目（会话重挂之后报回来的是不是同一首，按它连专辑一起比）。</summary>
        public TrackInfo Track { get; } = track;

        public long TrackEpoch { get; set; } = trackEpoch;

        /// <summary>曲目变空的时刻（UTC ticks）；0 = 没有挂着。见 <see cref="ReattachGraceMs"/>。</summary>
        public long BlankSinceTicks { get; set; }

        public long DurationMs { get; set; }

        public ChromaFeatures Features { get; } = new();

        public int Runs { get; set; }

        public int KeptFrames { get; set; }

        public int DroppedFrames { get; set; }

        /// <summary>最后一段是因为什么断开的（给测试与调试看）。</summary>
        public string LastBreak { get; set; } = string.Empty;
    }
}
