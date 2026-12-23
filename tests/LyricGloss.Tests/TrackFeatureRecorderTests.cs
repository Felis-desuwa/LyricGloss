using LyricGloss.Core.Audio;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Overlay;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 「边听边记住歌曲结构」的记录器：环回样本 → 和声轮廓 → 按**曲目位置**落帧 → 听完一遍交出去。
///
/// 这里每一条守的都是「错了不报错」的情形：帧落到了错开几秒的位置上（之后拿它比对，两遍副歌永远对不上，
/// 或者更糟 —— 把主歌对成副歌）；暂停后的静音、跳转后的音乐被记到跳转之前的位置上；没听完的一遍被存下来；
/// 用户关了学习、清了档案，手上那一遍照样被写进库。
///
/// 全部用合成音频：一首「歌」是每 2 秒换一个和弦（C → G → Am → F 循环），四个和弦的音级集合两两不同，
/// 于是看每一帧最强的三个音级就知道它落在了哪一段。没有任何录音或歌词；曲目名是抽象记号。
/// </summary>
public class TrackFeatureRecorderTests
{
    private const int Rate = 16_000;
    private const int Batch = Rate / 100;          // 10 ms 一批，和真实捕获包的大小同一个量级
    private const int SegmentMs = 2000;
    private const int LatencyMs = 5;

    private static readonly long T0 = new DateTimeOffset(2026, 9, 22, 12, 0, 0, TimeSpan.Zero).UtcTicks;
    private static readonly TrackInfo SongA = new("T-A", "AR-A", "AL-A");
    private static readonly TrackInfo SongB = new("T-B", "AR-B", "AL-B");
    private static readonly int[][] Cycle = [ChromaSynth.CMajor, ChromaSynth.GMajor, ChromaSynth.AMinor, ChromaSynth.FMajor];

    private static readonly Lazy<float[]> Pcm16 = new(() => SongPcm(Rate, 62));

    private static float[] SongPcm(int rate, double seconds)
    {
        var buffer = new float[(int)(rate * seconds)];
        var segment = rate * SegmentMs / 1000;
        for (var start = 0; start < buffer.Length; start += segment)
        {
            ChromaSynth.AddChord(buffer, rate, Cycle[start / segment % Cycle.Length], 0.15, start,
                Math.Min(segment, buffer.Length - start));
        }

        return buffer;
    }

    private static long Ms(double ms) => (long)(ms * TimeSpan.TicksPerMillisecond);

    private static DateTimeOffset Wall(long ticks) => new(ticks, TimeSpan.Zero);

    private sealed class Rig
    {
        public long Now = T0;
        public PlaybackClock Clock;
        public readonly List<FinishedListen> Finished = [];
        public readonly List<string> Logs = [];
        public readonly TrackFeatureRecorder Recorder;

        public Rig(TrackInfo track, double durationSec)
        {
            Clock = new PlaybackClock(track, 1, 0, true, TimeSpan.Zero, Wall(T0), 1.0, TimeSpan.FromSeconds(durationSec));
            Recorder = new TrackFeatureRecorder(() => Clock, Finished.Add, () => Now, Logs.Add) { Enabled = true };
        }

        /// <summary>
        /// 放 [fromSec, toSec) 这一段：曲目时间 0 对应墙钟 <paramref name="songZero"/>，每批在它最后一个样本放完之后
        /// 5 ms 到达。<paramref name="at"/> 在每批到达前按那一刻的曲目时间被调一次（在这里改时钟模拟 SMTC 事件）。
        /// </summary>
        public void Play(float[] pcm, int rate, double fromSec, double toSec, long songZero, Action<double>? at = null, bool silence = false)
        {
            var batch = rate / 100;
            var from = (int)(fromSec * rate);
            var to = Math.Min(pcm.Length, (int)(toSec * rate));
            var zeros = new float[batch];
            for (var a = from; a < to; a += batch)
            {
                var n = Math.Min(batch, to - a);
                Now = songZero + (long)((a + n) * (TimeSpan.TicksPerSecond / (double)rate)) + Ms(LatencyMs);
                at?.Invoke((a + n) / (double)rate);
                Recorder.OnSamples(silence ? zeros.AsSpan(0, n) : pcm.AsSpan(a, n), rate, false);
            }
        }

        public void Play(double fromSec, double toSec, long songZero, Action<double>? at = null) =>
            Play(Pcm16.Value, Rate, fromSec, toSec, songZero, at);

        /// <summary>换到下一首（SMTC 报的曲目变了），并让记录器看见。</summary>
        public void ChangeTrack(TrackInfo next, double durationSec = 40)
        {
            Now += Ms(1);
            Clock = Clock with
            {
                Track = next, TrackEpoch = Clock.TrackEpoch + 1, Position = TimeSpan.Zero, SampledAt = Wall(Now),
                Duration = TimeSpan.FromSeconds(durationSec),
            };
            Recorder.Poll();
        }

        public void Pause(double positionSec)
        {
            Clock = Clock with { IsPlaying = false, Position = TimeSpan.FromSeconds(positionSec), SampledAt = Wall(Now) };
            Recorder.Poll();
        }
    }

    private static int[] Top3(ReadOnlySpan<byte> chroma)
    {
        var values = chroma.ToArray();
        return Enumerable.Range(0, 12).OrderByDescending(i => values[i]).ThenBy(i => i).Take(3).Order().ToArray();
    }

    private static int[] ExpectedClasses(double songMs) => ChromaSynth.Classes(Cycle[(int)(songMs / SegmentMs) % Cycle.Length]);

    /// <summary>
    /// 每一个被覆盖、有音级的帧，最强的三个音级都是它所在那一段的和弦（段边界 ±300 ms 不查，窗长 256 ms）。
    /// 返回查了多少帧 —— 调用方要断言它不是 0，否则这条断言是空的。
    /// </summary>
    private static int AssertLandsOnSongPosition(ChromaFeatures features, double fromMs, double toMs)
    {
        var checkedFrames = 0;
        for (var k = ChromaFeatures.FrameAt(fromMs); k < Math.Min(features.FrameCount, ChromaFeatures.FrameAt(toMs)); k++)
        {
            if (!features.IsCovered(k) || features.IsSilent(k)) continue;
            var ms = (double)ChromaFeatures.PositionMsOf(k);
            var into = ms % SegmentMs;
            if (into < 300 || into > SegmentMs - 300) continue;

            Assert.True(ExpectedClasses(ms).SequenceEqual(Top3(features.GetChroma(k))),
                $"第 {k} 帧（{ms}ms）落错了位置：{string.Join(",", Top3(features.GetChroma(k)))}");
            checkedFrames++;
        }

        return checkedFrames;
    }

    [Fact]
    public void 听完一整首换歌时交出去而且每一帧落在曲目位置上()
    {
        // 最基本的一条：只在开头报过一次锚点，后面全靠样本数推。位置推错了的话后面每一帧都错开，
        // 而且不会报任何错 —— 只会让两遍副歌永远比不上。
        var rig = new Rig(SongA, 40);
        rig.Play(0, 40, T0);
        rig.ChangeTrack(SongB);

        var listen = Assert.Single(rig.Finished);
        Assert.Equal(TrackIdentity.KeyFor("T-A", "AR-A"), listen.TrackKey);
        Assert.Equal(40_000, listen.DurationMs);
        Assert.True(listen.Coverage >= TrackFeatureRecorder.PersistCoverage, $"覆盖 {listen.Coverage:P1}");
        Assert.True(AssertLandsOnSongPosition(listen.Features, 0, 40_000) > 250);

        // 首尾各掐 2 秒（交叉淡化）。
        Assert.False(listen.Features.IsCovered(ChromaFeatures.FrameAt(1_900)));
        Assert.False(listen.Features.IsCovered(ChromaFeatures.FrameAt(38_100)));
        Assert.True(listen.Features.IsCovered(ChromaFeatures.FrameAt(2_500)));
        Assert.Equal(ChromaFeatures.FrameAt(40_000) + 1, listen.Features.FrameCount);
    }

    [Fact]
    public void 暂停之后的静音不落到暂停位置后面()
    {
        // SMTC 报暂停比真暂停晚：那段时间里捕获收到的是静音包，而记录器还以为在放 ——
        // 不截掉的话，暂停位置后面那半秒会被记成「这里是静音」，恢复播放后同一处的真音乐反而补不进来（同一遍里后写的赢，
        // 但下一段是从暂停处接着放的）。截断看的是暂停时刻的位置，不是墙钟。
        var rig = new Rig(SongA, 40);
        rig.Play(0, 12, T0);

        var pausedAt = rig.Now;
        rig.Play(Pcm16.Value, Rate, 12, 12.5, T0, silence: true);   // 真暂停了，SMTC 还没报
        rig.Pause(12);

        // 过 5 秒恢复，从 12 秒接着放。
        var resume = rig.Now + Ms(5_000);
        rig.Now = resume;
        rig.Clock = rig.Clock with { IsPlaying = true, Position = TimeSpan.FromSeconds(12), SampledAt = Wall(resume) };
        rig.Play(12, 40, resume - Ms(12_000));
        rig.ChangeTrack(SongB);

        var listen = Assert.Single(rig.Finished);
        var silentInside = Enumerable.Range(ChromaFeatures.FrameAt(2_000), ChromaFeatures.FrameAt(38_000) - ChromaFeatures.FrameAt(2_000))
            .Count(k => listen.Features.IsSilent(k));
        Assert.Equal(0, silentInside);
        Assert.True(listen.Features.IsCovered(ChromaFeatures.FrameAt(12_400)));
        Assert.True(AssertLandsOnSongPosition(listen.Features, 0, 40_000) > 250);
        Assert.True(pausedAt > T0);
    }

    [Fact]
    public void 跳转被发现之前的两秒丢掉跳转之后按新位置落()
    {
        // 放到 20 秒时拖到 40 秒，SMTC 过了 0.8 秒才报跳转。那 0.8 秒里收到的是 40 秒处的音乐，
        // 记录器却按 20 秒往后算 —— 必须丢掉，否则 20.0–20.8 秒会被记成 40 秒处的和弦。
        var rig = new Rig(SongA, 60);
        rig.Play(0, 20, T0);

        var afterSeek = T0 - Ms(20_000);                       // 曲目 40 秒 = 墙钟 T0 + 20 秒
        rig.Play(40, 40.8, afterSeek);
        rig.Clock = rig.Clock with { JumpEpoch = 1, Position = TimeSpan.FromSeconds(40.8), SampledAt = Wall(rig.Now) };
        rig.Recorder.Poll();
        rig.Play(40.8, 58, afterSeek);
        rig.Pause(58);                                         // 断开最后一段，好看它落在哪

        var features = rig.Recorder.PeekRecording();
        Assert.NotNull(features);

        // 跳转前 2 秒（18.8–20.8）一帧都没有：那一截里混着跳转之后的音乐。
        for (var ms = 19_000; ms <= 20_800; ms += 100) Assert.False(features.IsCovered(ChromaFeatures.FrameAt(ms)), $"{ms}ms");

        // 跳过去的 20.8–40.8 本来就没听。
        Assert.False(features.IsCovered(ChromaFeatures.FrameAt(30_000)));

        // 跳转之后按新位置落，前后两段都落在对的地方。
        Assert.True(AssertLandsOnSongPosition(features, 0, 18_700) > 100);
        Assert.True(AssertLandsOnSongPosition(features, 41_000, 58_000) > 100);
    }

    [Fact]
    public void 没听完不存()
    {
        // 听了 10 秒就切歌：覆盖不够，不交出去 —— 零碎的几段拼起来，每段都带着自己的时间基准误差。
        var rig = new Rig(SongA, 60);
        rig.Play(0, 10, T0);
        rig.ChangeTrack(SongB);

        Assert.Empty(rig.Finished);
        Assert.Contains(rig.Logs, l => l.Contains("没听完"));
    }

    [Fact]
    public void 从末尾跳回开头算单曲循环这一遍收尾()
    {
        // 单曲循环时 SMTC 的曲目不变，不会有「换歌」。不认循环的话，第二遍会一帧一帧盖掉第一遍，
        // 而这一遍永远等不到收尾 —— 循环听了一晚上，库里一首都没有。
        var rig = new Rig(SongA, 30);
        rig.Play(0, 30, T0);

        var second = T0 + Ms(30_000);
        rig.Play(0, 0.3, second);
        rig.Clock = rig.Clock with { JumpEpoch = 1, Position = TimeSpan.FromSeconds(0.3), SampledAt = Wall(rig.Now) };
        rig.Recorder.Poll();

        var first = Assert.Single(rig.Finished);
        Assert.Equal("单曲循环", first.Reason);

        rig.Play(0.3, 30, second);
        rig.ChangeTrack(SongB);
        Assert.Equal(2, rig.Finished.Count);
        Assert.True(AssertLandsOnSongPosition(rig.Finished[1].Features, 0, 30_000) > 150);
    }

    [Fact]
    public void 关掉学习时丢掉还没存的那一遍()
    {
        // 用户关掉「边听边记住歌曲结构」就是不要记：手上听了大半首的那一遍不能在换歌时照样落库。
        var rig = new Rig(SongA, 40);
        rig.Play(0, 39, T0);
        rig.Recorder.Enabled = false;
        rig.ChangeTrack(SongB);

        Assert.Empty(rig.Finished);
        Assert.Contains(rig.Logs, l => l.Contains("学习已关"));
    }

    [Fact]
    public void 清空之后手上那一遍不再交出去()
    {
        // 「清空歌词档案」之后，内存里没存的那一遍要一起忘掉 —— 否则清完几分钟又被写回库里。
        var rig = new Rig(SongA, 40);
        rig.Play(0, 40, T0);
        rig.Recorder.Forget();
        rig.ChangeTrack(SongB);

        Assert.Empty(rig.Finished);
    }

    [Fact]
    public void 中途丢了样本之后的帧仍按曲目位置落()
    {
        // 捕获线程被拖住超过缓冲时长时样本会丢：样本数比曲目时间少了半秒，按样本数推的位置从此全部早半秒。
        // 到达时刻会一直比样本数推出来的晚 → 认出来、断开重来，之后的帧重新对准。
        var rig = new Rig(SongA, 40);
        rig.Play(0, 15, T0);
        rig.Play(15.5, 40, T0);                               // 15.0–15.5 秒的样本丢了，墙钟照走
        rig.ChangeTrack(SongB);

        var listen = Assert.Single(rig.Finished);
        Assert.True(AssertLandsOnSongPosition(listen.Features, 0, 40_000) > 250);
        Assert.True(AssertLandsOnSongPosition(listen.Features, 16_000, 38_000) > 100);
    }

    [Fact]
    public void 换采样率之后接着按曲目位置落()
    {
        // 换输出设备（蓝牙耳机 44.1 kHz ↔ 板载 48 kHz）时捕获重起、采样率变：抽取器要按新采样率重建，
        // 位置照样接得上。
        var pcm32 = SongPcm(32_000, 40);
        var rig = new Rig(SongA, 40);
        rig.Play(0, 15, T0);
        rig.Play(pcm32, 32_000, 15, 40, T0);
        rig.ChangeTrack(SongB);

        var listen = Assert.Single(rig.Finished);
        Assert.True(AssertLandsOnSongPosition(listen.Features, 0, 15_000) > 80);
        Assert.True(AssertLandsOnSongPosition(listen.Features, 15_500, 38_000) > 80);
    }

    /// <summary>
    /// 会话消失时 SmtcWatcher 发的那一份时钟：曲目为空、换歌号 +1、不在放、没有锚点
    /// （与 <c>AttachAppleMusicSession</c> 在会话为 null 时发的逐字段相同）。
    /// </summary>
    private static void SessionGone(Rig rig, long epoch) =>
        rig.Clock = rig.Clock with
        {
            Track = TrackInfo.Unknown, TrackEpoch = epoch, IsPlaying = false, Position = TimeSpan.Zero,
            SampledAt = default, Duration = TimeSpan.Zero,
        };

    [Fact]
    public void 会话重挂报了同一首不算换歌()
    {
        // Apple Music 的 SMTC 会话重挂时，曲目会**先变空**、再报一次同一首（换歌号变了两次）——
        // UpdateTrack 对同一首不加换歌号，所以「换歌号变了、曲目还是这一首」只能经过这一段空。
        // 原来的实现在变空那一下就收尾：这一遍没听完被丢掉，报回来之后从 20 秒重开的那一遍同样不够，整遍什么都没留下。
        // （原来那条测试直接把换歌号从 1 改到 2、曲目还是这一首，跳过了真实会发生的那一段空，所以是一条空测试。）
        var rig = new Rig(SongA, 40);
        rig.Play(0, 20, T0);

        SessionGone(rig, epoch: 2);
        rig.Recorder.Poll();

        // 空着的这一小段里捕获线程照样在投递（声音没停），先看见空状态的往往是它。
        rig.Play(20, 20.3, T0);
        Assert.NotNull(rig.Recorder.PeekRecording());         // 这一遍挂着，没收尾
        Assert.Equal(0, rig.Recorder.PendingFrames);           // 曲目为空时不开新的一段
        Assert.Empty(rig.Finished);

        rig.Clock = rig.Clock with
        {
            Track = SongA, TrackEpoch = 3, IsPlaying = true, Position = TimeSpan.FromSeconds(20.3),
            SampledAt = Wall(rig.Now), Duration = TimeSpan.FromSeconds(40),
        };
        rig.Play(20.3, 40, T0);
        rig.ChangeTrack(SongB);

        var listen = Assert.Single(rig.Finished);
        Assert.True(listen.Coverage >= TrackFeatureRecorder.PersistCoverage, $"覆盖 {listen.Coverage:P1}");
        Assert.True(AssertLandsOnSongPosition(listen.Features, 20_500, 38_000) > 100);
    }

    [Fact]
    public void 曲目空了太久就收尾不和后面那一遍拼在一起()
    {
        // 空着超过 ReattachGraceMs（Apple Music 真关了、过一会儿又打开放同一首）：那已经不是「会话重挂」，
        // 前半遍到点就收尾（覆盖不够、不存），不能等回来之后和后半遍拼成一遍 —— 两段中间隔着多久、放没放别的都不知道。
        var rig = new Rig(SongA, 40);
        rig.Play(0, 20, T0);

        SessionGone(rig, epoch: 2);
        rig.Recorder.Poll();
        Assert.NotNull(rig.Recorder.PeekRecording());

        rig.Now += Ms(TrackFeatureRecorder.ReattachGraceMs + 500);
        rig.Recorder.Poll();                                   // 看门狗那一跳：到点收尾
        Assert.Null(rig.Recorder.PeekRecording());
        Assert.Contains(rig.Logs, l => l.Contains("没听完") && l.Contains("曲目消失"));

        var back = rig.Now - Ms(20_000);
        rig.Clock = rig.Clock with
        {
            Track = SongA, TrackEpoch = 3, IsPlaying = true, Position = TimeSpan.FromSeconds(20),
            SampledAt = Wall(rig.Now), Duration = TimeSpan.FromSeconds(40),
        };
        rig.Play(20, 40, back);
        rig.ChangeTrack(SongB);

        Assert.Empty(rig.Finished);
    }

    [Fact]
    public void 换歌号直接变到同名不同专辑的那一版算换歌()
    {
        // 单曲版与专辑版曲名艺人相同（曲目键相同）：不经过空、换歌号直接变了，就是真换了一首（UpdateTrack 连专辑一起比）。
        // 原来按曲目键判「同一首」，两个版本各听一半会被拼成一遍 —— 两版的编曲与时长都可能不同。
        var single = new TrackInfo("T-A", "AR-A", "AL-SINGLE");
        var rig = new Rig(SongA, 40);
        rig.Play(0, 20, T0);
        rig.Clock = rig.Clock with { Track = single, TrackEpoch = 2, Position = TimeSpan.FromSeconds(20), SampledAt = Wall(rig.Now) };
        rig.Recorder.Poll();
        rig.Play(20, 40, T0);
        rig.ChangeTrack(SongB);

        Assert.Empty(rig.Finished);
        Assert.Equal(2, rig.Logs.Count(l => l.Contains("没听完")));
    }

    [Fact]
    public void 空过之后报回来的是同名不同专辑的那一版也算换歌()
    {
        // 会话重挂之后报回来的那一首，判据是连专辑一起比（SameTrackAs），不是曲目键（只有曲名 + 艺人）：
        // 空的这段时间里用户完全可能点了另一版，接着记就是把两版的声音拼进同一遍。
        var single = new TrackInfo("T-A", "AR-A", "AL-SINGLE");
        var rig = new Rig(SongA, 40);
        rig.Play(0, 20, T0);

        SessionGone(rig, epoch: 2);
        rig.Recorder.Poll();

        rig.Clock = rig.Clock with
        {
            Track = single, TrackEpoch = 3, IsPlaying = true, Position = TimeSpan.FromSeconds(20),
            SampledAt = Wall(rig.Now), Duration = TimeSpan.FromSeconds(40),
        };
        rig.Play(20, 40, T0);
        rig.ChangeTrack(SongB);

        Assert.Empty(rig.Finished);
        Assert.Equal(2, rig.Logs.Count(l => l.Contains("没听完")));
    }

    [Fact]
    public void 超过两小时的曲目收尾时不抛也不存()
    {
        // 特征格式最多两小时（ChromaFeatures.MaxFrames），收尾时 EnsureFrameCount 超过上限会抛 ——
        // 而收尾可能在看门狗的 Poll 里（UI 线程，没有兜底：整个程序直接没了）或退出路径上。
        // 时长在换歌后 1–2 秒里是 0，这一截已经记下了几帧，所以开头那道「太长不记」拦不住，收尾必须再挡一次。
        Rig Recorded()
        {
            var rig = new Rig(SongA, 0);                       // 时长还没到手
            rig.Play(0, 3, T0);
            rig.Clock = rig.Clock with { Duration = TimeSpan.FromHours(2.5) };
            rig.Play(3, 6, T0);                                // 时长到手：这之后一帧都不记
            rig.Pause(6);
            return rig;
        }

        // 暂停之后换歌：捕获已经停了，是 UI 线程上的 Poll 先看见。
        var viaPoll = Recorded();
        Assert.Equal(0, viaPoll.Recorder.PendingFrames);
        Assert.True(viaPoll.Recorder.RecordedFrames > 0);      // 开头那 3 秒确实记下了，下面才真的走到收尾
        viaPoll.ChangeTrack(SongB);
        Assert.Empty(viaPoll.Finished);
        Assert.Contains(viaPoll.Logs, l => l.Contains("曲目超过 120 分钟") && l.Contains("换歌"));

        // 退出。
        var viaExit = Recorded();
        viaExit.Recorder.FinishNow("退出");
        Assert.Empty(viaExit.Finished);

        // 边放边换歌：捕获线程先看见。
        var viaCapture = Recorded();
        viaCapture.Clock = viaCapture.Clock with
        {
            Track = SongB, TrackEpoch = 2, IsPlaying = true, Position = TimeSpan.Zero, SampledAt = Wall(viaCapture.Now),
            Duration = TimeSpan.FromSeconds(40),
        };
        viaCapture.Play(0, 1, viaCapture.Now);
        Assert.Empty(viaCapture.Finished);
    }

    [Fact]
    public void 时长一开始就超过两小时时一帧都不记()
    {
        var rig = new Rig(SongA, 3 * 60 * 60);
        rig.Play(0, 10, T0);

        Assert.Equal(0, rig.Recorder.PendingFrames);
        Assert.Equal(0, rig.Recorder.RecordedFrames);
    }

    [Fact]
    public void 锚点带误差时取中位数()
    {
        // Apple Music 上报位置的时刻与我们读到它的时刻之间的差不固定，单个锚点会偏。
        // 一段里攒下好几个锚点，取中位数：一个偏了 1.5 秒的锚点不该把整段挪 1.5 秒。
        var rig = new Rig(SongA, 40);
        rig.Play(0, 40, T0, at: t =>
        {
            // 每 5 秒报一次锚点；第 20 秒那一次偏晚 1.5 秒（没超过 SMTC 判跳转的 1 秒门槛之外的情形也照样取中位）。
            var whole = Math.Round(t, 2);
            if (whole % 5 != 0 || whole == 0) return;
            var error = whole == 20 ? 1.5 : 0;
            rig.Clock = rig.Clock with { Position = TimeSpan.FromSeconds(whole - error), SampledAt = Wall(rig.Now) };
        });
        rig.ChangeTrack(SongB);

        var listen = Assert.Single(rig.Finished);
        Assert.True(AssertLandsOnSongPosition(listen.Features, 0, 40_000) > 250);
    }

    [Fact]
    public void 播放时钟前后两个方向都按锚点线性推()
    {
        // 帧是先录下、晚一两百毫秒才落位的，那时锚点可能已经换成了新的一次采样 —— 要能往回推。
        var at = Wall(T0);
        var clock = new PlaybackClock(SongA, 1, 0, true, TimeSpan.FromSeconds(10), at, 1.0, TimeSpan.FromSeconds(100));
        Assert.Equal(TimeSpan.FromSeconds(12), clock.PositionAt(at.AddSeconds(2)));
        Assert.Equal(TimeSpan.FromSeconds(9.5), clock.PositionAt(at.AddSeconds(-0.5)));

        // 暂停时不推：位置本来就不动。
        var paused = clock with { IsPlaying = false };
        Assert.Equal(TimeSpan.FromSeconds(10), paused.PositionAt(at.AddSeconds(30)));

        // 没采样过的时钟不推。
        Assert.False(PlaybackClock.Idle.HasAnchor);
        Assert.Equal(TimeSpan.Zero, PlaybackClock.Idle.PositionAt(at));
    }
}
