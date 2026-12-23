using System.Diagnostics;
using LyricGloss.Core.Audio;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 合成的鼓与贝斯。与 <c>UiaProbe --kick-sim</c> 同一套音色（那边量整张表，这里只钉几条边界），固定种子、可重复。
/// </summary>
internal static class KickSynth
{
    /// <summary>底鼓：148Hz 往 48Hz 掉（25ms），160ms 衰减，开头 4ms 一下宽带的「嗒」。</summary>
    public static void Kick(double[] buffer, int rate, double at, double level, Random rng)
    {
        var start = (int)(at * rate);
        for (var i = 0; i < (int)(0.5 * rate) && start + i < buffer.Length; i++)
        {
            var t = i / (double)rate;
            var phase = 2 * Math.PI * ((48 * t) + (100 * 0.025 * (1 - Math.Exp(-t / 0.025))));
            var env = Math.Exp(-t / 0.16) * Math.Min(1, t / 0.0015);
            var click = 0.25 * (rng.NextDouble() - 0.5) * Math.Exp(-t / 0.004);
            buffer[start + i] += level * ((env * Math.Sin(phase)) + click);
        }
    }

    /// <summary>拨弦贝斯：六个谐波，8ms 起音、0.8s 衰减，到下一个音之前 10ms 收掉。</summary>
    public static void Pluck(double[] buffer, int rate, double at, double duration, double f0, double level)
    {
        var start = (int)(at * rate);
        for (var i = 0; i < (int)(duration * rate) && start + i < buffer.Length; i++)
        {
            var t = i / (double)rate;
            var env = (1 - Math.Exp(-t / 0.008)) * Math.Exp(-t / 0.8) * Math.Min(1, (duration - t) / 0.01);
            var v = 0.0;
            for (var h = 1; h <= 6; h++) v += Math.Sin(2 * Math.PI * f0 * h * t) / Math.Pow(h, 1.2);
            buffer[start + i] += level * env * v * 0.6;
        }
    }

    /// <summary>合成贝斯：锯齿（十个谐波），1ms 起音、140ms 就断、15ms 收尾。</summary>
    public static void SynthBass(double[] buffer, int rate, double at, double f0, double level)
    {
        var start = (int)(at * rate);
        for (var i = 0; i < (int)(0.155 * rate) && start + i < buffer.Length; i++)
        {
            var t = i / (double)rate;
            var env = Math.Min(1, t / 0.001) * Math.Min(1, (0.155 - t) / 0.015);
            var v = 0.0;
            for (var h = 1; h <= 10; h++) v += Math.Sin(2 * Math.PI * f0 * h * t) / h;
            buffer[start + i] += level * env * v * 0.55;
        }
    }

    /// <summary>镲：差分过的白噪声，30ms 衰减。高频，底鼓那一段里几乎没有它。</summary>
    public static void Hat(double[] buffer, int rate, double at, Random rng)
    {
        var start = (int)(at * rate);
        var previous = 0.0;
        for (var i = 0; i < (int)(0.15 * rate) && start + i < buffer.Length; i++)
        {
            var white = rng.NextDouble() - 0.5;
            buffer[start + i] += 0.12 * (white - previous) * Math.Exp(-(i / (double)rate) / 0.03);
            previous = white;
        }
    }

    public static void Noise(double[] buffer, double level, Random rng)
    {
        for (var i = 0; i < buffer.Length; i++) buffer[i] += level * (rng.NextDouble() - 0.5);
    }

    public static float[] ToFloat(double[] buffer) => buffer.Select(x => (float)Math.Clamp(x, -1, 1)).ToArray();

    /// <summary>四拍底鼓 + 八分音符的镲 + 一点底噪。返回样本与每一下底鼓的起音时刻。</summary>
    public static (float[] Samples, List<double> Kicks) FourOnTheFloor(int rate, double seconds, double first = 0.5)
    {
        var rng = new Random(20260923);
        var buffer = new double[(int)(seconds * rate)];
        var kicks = new List<double>();
        for (var t = first; t < seconds - 0.5; t += 0.5)
        {
            Kick(buffer, rate, t, 0.8, rng);
            kicks.Add(t);
        }

        for (var t = first; t < seconds - 0.2; t += 0.25) Hat(buffer, rate, t, rng);
        Noise(buffer, 0.01, rng);
        return (ToFloat(buffer), kicks);
    }

    /// <summary>按 <paramref name="batchSeconds"/> 一批喂进去。返回 (报出时这一批末尾的时刻, 报的起音时刻, 强度)。</summary>
    public static List<(double Known, double Onset, double Strength)> Run(
        KickDetector detector, float[] samples, int rate, double batchSeconds = 0.01)
    {
        var found = new List<KickHit>();
        var result = new List<(double, double, double)>();
        var batch = Math.Max(1, (int)(rate * batchSeconds));

        // 批的边界与鼓点错开，否则起音全落在批的开头。
        var first = (int)(rate * 0.0037);
        for (var start = 0; start < samples.Length; start += start == 0 ? first : batch)
        {
            var n = Math.Min(start == 0 ? first : batch, samples.Length - start);
            found.Clear();
            detector.Process(samples.AsSpan(start, n), rate, found);
            foreach (var hit in found)
            {
                result.Add(((start + n) / (double)rate, (start + hit.Offset) / (double)rate, hit.Strength));
            }
        }

        return result;
    }
}

/// <summary>
/// 认底鼓（<see cref="KickDetector"/>）。用户反馈「只跟底鼓，要准」：
/// 「准」有两半 —— 起点要对得上（封面那一下的年龄按它算），误认要少（贝斯拨一下封面就踩一下，就不叫只跟底鼓了）。
/// 这两样错了都不报错，只会「看着不太对」。
/// </summary>
public class KickDetectorTests
{
    /// <summary>
    /// 每一下都认出来，报的起点落在真实起音之后几毫秒内 —— 画面上那一下的年龄按这个起点算，
    /// 它晚了，封面就踩在鼓点之后。
    /// </summary>
    [Fact]
    public void 四拍底鼓每一下都认出来_起点贴着起音()
    {
        const int rate = 48_000;
        var (samples, kicks) = KickSynth.FourOnTheFloor(rate, 10);

        var found = KickSynth.Run(new KickDetector(), samples, rate);

        // 报的是过门限那一刻：底鼓起音头几毫秒音高还在 130Hz 以上、正往下掉，能量要过一会儿才涨够，所以总在起音之后。
        Assert.Equal(kicks.Count, found.Count);
        for (var i = 0; i < kicks.Count; i++)
        {
            Assert.InRange((found[i].Onset - kicks[i]) * 1000, -1, 12);
        }
    }

    /// <summary>
    /// 程序知道这一下（报出它的那一批到达）不晚于起音后 30ms。原来那条路（频谱柱子 → 30ms 一拍的定时器）
    /// 在同样的信号上中位就要 35ms、最晚 57ms（<c>UiaProbe --kick-sim</c>）。
    /// </summary>
    [Fact]
    public void 起音后三十毫秒内就知道了()
    {
        const int rate = 48_000;
        var (samples, kicks) = KickSynth.FourOnTheFloor(rate, 10);

        var found = KickSynth.Run(new KickDetector(), samples, rate);

        Assert.Equal(kicks.Count, found.Count);
        for (var i = 0; i < kicks.Count; i++) Assert.InRange((found[i].Known - kicks[i]) * 1000, 0, 30);
    }

    /// <summary>
    /// 只有贝斯在拨、没有底鼓：几乎不报。贝斯和底鼓在 35–130Hz 里是同一类东西，这是这个检测器最容易认错的地方
    /// （原来那条路在同样的信号上每分钟当成 228 下）。
    /// </summary>
    [Fact]
    public void 只有贝斯在拨时几乎不报()
    {
        const int rate = 48_000;
        var buffer = new double[30 * rate];
        double[] notes = [41.2, 55.0, 61.7, 49.0, 73.4, 55.0, 46.2, 65.4];
        for (var i = 0; i * 0.25 < 29.5; i++) KickSynth.Pluck(buffer, rate, i * 0.25, 0.25, notes[(i / 2) % notes.Length], 0.35);
        KickSynth.Noise(buffer, 0.01, new Random(1));

        var found = KickSynth.Run(new KickDetector(), KickSynth.ToFloat(buffer), rate);

        Assert.InRange(found.Count, 0, 3);
    }

    [Fact]
    public void 静音与底噪不报()
    {
        const int rate = 48_000;
        var buffer = new double[10 * rate];
        var rng = new Random(2);

        // 前 5 秒一片死寂，后 5 秒 −54dBFS 上下的白噪声（曲间、淡出时的底噪）。
        for (var i = 5 * rate; i < buffer.Length; i++) buffer[i] = 0.004 * (rng.NextDouble() - 0.5);

        Assert.Empty(KickSynth.Run(new KickDetector(), KickSynth.ToFloat(buffer), rate));
    }

    /// <summary>
    /// 开播那一下（从一片死寂进到一个持续的贝斯音）不当成底鼓：平均电平要先跟上来（<see cref="KickTuning.WarmupSeconds"/>）。
    /// 否则每次继续播放，封面都先莫名其妙地踩一下。
    /// </summary>
    [Fact]
    public void 开播那一下不当成底鼓()
    {
        const int rate = 48_000;
        var buffer = new double[3 * rate];
        for (var i = 0; i < buffer.Length; i++) buffer[i] = 0.4 * Math.Sin(2 * Math.PI * 55 * i / rate);

        Assert.Empty(KickSynth.Run(new KickDetector(), KickSynth.ToFloat(buffer), rate));
    }

    /// <summary>
    /// 采样率不影响认出什么：这台机器的混音格式实测变过 88.2k → 384k（2026-09-23 日志），
    /// 抽取倍数、滤波器系数、各种时间常数都要跟着采样率换算，漏一处就只在某种声卡上认不出来。
    /// </summary>
    [Theory]
    [InlineData(44_100)]
    [InlineData(96_000)]
    [InlineData(384_000)]
    public void 各种采样率认出的一样(int rate)
    {
        var (reference, _) = KickSynth.FourOnTheFloor(48_000, 5);
        var expected = KickSynth.Run(new KickDetector(), reference, 48_000);

        var (samples, kicks) = KickSynth.FourOnTheFloor(rate, 5);
        var found = KickSynth.Run(new KickDetector(), samples, rate);

        Assert.Equal(kicks.Count, found.Count);
        Assert.Equal(expected.Count, found.Count);
        // 合成信号里的噪声（底鼓的「嗒」、镲）是按样本抽的随机数，换了采样率就是另一串 —— 容差给 3ms。
        for (var i = 0; i < found.Count; i++) Assert.InRange((found[i].Onset - expected[i].Onset) * 1000, -3, 3);
    }

    /// <summary>
    /// 1ms 一批地喂：过门限在前一批、定强度在后一批，报出的下标是负的 —— 用的一方按它倒推起点，
    /// 所以批再碎，起点也不跟着晚。
    /// </summary>
    [Fact]
    public void 起点落在上一批里时下标是负的_倒推回去仍然对得上()
    {
        const int rate = 48_000;
        var (samples, kicks) = KickSynth.FourOnTheFloor(rate, 4);
        var detector = new KickDetector();
        var found = new List<KickHit>();
        var onsets = new List<double>();
        var negative = 0;
        for (var start = 0; start < samples.Length; start += 48)
        {
            found.Clear();
            detector.Process(samples.AsSpan(start, Math.Min(48, samples.Length - start)), rate, found);
            foreach (var hit in found)
            {
                if (hit.Offset < 0) negative++;
                onsets.Add((start + hit.Offset) / (double)rate);
            }
        }

        Assert.True(negative > 0, "定强度要等几毫秒，1ms 一批时报出的那一批一定不是过门限的那一批");
        Assert.Equal(kicks.Count, onsets.Count);
        for (var i = 0; i < kicks.Count; i++) Assert.InRange((onsets[i] - kicks[i]) * 1000, -1, 12);
    }

    /// <summary>
    /// 响的那一下比轻的强：轻的比响的低 8.5dB，强度落在中间，不是一律 1 —— 否则每一下都踩到底，没有轻重。
    /// （把 <see cref="KickTuning.ConfirmSeconds"/> 缩到 4ms 时它变红过：响的一下过门限早、量到的是刚起的那一截，
    /// 轻的过门限晚、量到的已快到顶，轻的一大半量出来是 1。）
    /// </summary>
    [Fact]
    public void 响的那一下比轻的强()
    {
        const int rate = 48_000;
        var rng = new Random(3);
        var buffer = new double[8 * rate];
        for (var i = 0; i < 12; i++) KickSynth.Kick(buffer, rate, 0.5 + (i * 0.5), i % 2 == 0 ? 0.8 : 0.3, rng);

        var found = KickSynth.Run(new KickDetector(), KickSynth.ToFloat(buffer), rate);

        Assert.Equal(12, found.Count);
        for (var i = 2; i < 12; i++)
        {
            if (i % 2 == 0) Assert.InRange(found[i].Strength, 0.95, 1);
            else Assert.InRange(found[i].Strength, KickTuning.Default.MinStrength, 0.65);
        }
    }

    /// <summary>坏样本（NaN、无穷）不许把滤波器的记忆弄成 NaN —— 那样之后一下都认不出来，而且不报错。</summary>
    [Fact]
    public void 坏样本不会让之后都认不出来()
    {
        const int rate = 48_000;
        var (samples, kicks) = KickSynth.FourOnTheFloor(rate, 6);
        samples[rate / 4] = float.NaN;
        samples[(rate / 4) + 1] = float.PositiveInfinity;
        samples[(rate / 4) + 2] = float.NegativeInfinity;

        var found = KickSynth.Run(new KickDetector(), samples, rate);

        Assert.Equal(kicks.Count, found.Count);
    }

    /// <summary>断流重来（<see cref="KickDetector.Reset"/>）之后，正在响着的贝斯不会被当成一下底鼓。</summary>
    [Fact]
    public void 断流重来之后正响着的声音不当成底鼓()
    {
        const int rate = 48_000;
        var buffer = new double[4 * rate];
        for (var i = 0; i < buffer.Length; i++) buffer[i] = 0.4 * Math.Sin(2 * Math.PI * 55 * i / rate);
        var samples = KickSynth.ToFloat(buffer);
        var detector = new KickDetector();
        var found = new List<KickHit>();

        detector.Process(samples.AsSpan(0, 2 * rate), rate, found);
        detector.Reset();
        detector.Process(samples.AsSpan(2 * rate), rate, found);

        Assert.Empty(found);
    }
}

/// <summary>
/// 跟着拍子认（真机实测之后加的，见 <see cref="BeatGrid"/>）：低频被贝斯塞满、底鼓只比贝斯高一点的混音里，
/// 单靠「涨了多少」认不全；拍点附近放低门槛才认得出。但只有贝斯、没有底鼓的段落里不许因此把拍上的贝斯当成底鼓。
/// </summary>
public class KickFollowBeatTests
{
    /// <summary>130 BPM、十六分音符的拨弦贝斯（和底鼓差不多响）、轻底鼓：真机那首歌低频的样子。</summary>
    private static (float[] Samples, List<double> Kicks) Dense(int rate, double seconds, double kick)
    {
        var rng = new Random(11);
        var buffer = new double[(int)(seconds * rate)];
        var beat = 60 / 130.0;
        var kicks = new List<double>();
        double[] notes = [41.2, 55.0, 61.7, 49.0, 73.4, 55.0, 46.2, 65.4];
        for (var i = 0; i * beat / 4 < seconds - 0.5; i++)
        {
            KickSynth.Pluck(buffer, rate, i * beat / 4, beat / 4, notes[(i / 4) % notes.Length], i % 4 == 0 ? 0.4 : 0.32);
        }

        for (var t = 0.5; t < seconds - 0.5; t += beat)
        {
            if (kick <= 0) continue;
            KickSynth.Kick(buffer, rate, t, kick, rng);
            kicks.Add(t);
        }

        KickSynth.Noise(buffer, 0.01, rng);
        return (KickSynth.ToFloat(buffer), kicks);
    }

    private static int Matched(List<(double Known, double Onset, double Strength)> found, List<double> kicks) =>
        kicks.Count(k => found.Any(f => f.Onset >= k - 0.01 && f.Onset <= k + 0.12));

    [Fact]
    public void 低频塞满时跟着拍子认得出轻底鼓()
    {
        const int rate = 48_000;
        var (samples, kicks) = Dense(rate, 30, kick: 0.4);

        var follow = Matched(KickSynth.Run(new KickDetector(), samples, rate), kicks);
        var plain = Matched(KickSynth.Run(new KickDetector(KickTuning.Default with { FollowBeat = false }), samples, rate), kicks);

        Assert.True(follow >= kicks.Count * 0.7, $"跟拍子只认出 {follow}/{kicks.Count}");
        Assert.True(follow >= plain + (kicks.Count / 10), $"跟拍子 {follow}、不跟 {plain}，没好多少");
    }

    /// <summary>
    /// 同一段贝斯、没有底鼓：拍子照样锁得住（贝斯也踩拍），但最近没有一下「按严格标准也算」的底鼓，门槛不放低 ——
    /// 拍上的贝斯音不许被当成底鼓（加这一条之前合成信号上每分钟 84–96 次）。
    /// </summary>
    [Fact]
    public void 只有贝斯时拍子锁住了也不乱报()
    {
        const int rate = 48_000;
        var (samples, _) = Dense(rate, 30, kick: 0);

        var found = KickSynth.Run(new KickDetector(), samples, rate);

        Assert.InRange(found.Count, 0, 4);
    }

    /// <summary>
    /// 反拍的合成贝斯比底鼓还响（house 常见的「嘭—嗒」）：拍上的底鼓每下都涨十几 dB，峰值却不比 1.5 秒的平均高 ——
    /// 按严格标准一下都不算「最近真有底鼓」，3 秒一过就退回不看拍子的那一套，而那一套同样要高出平均，于是轻一点的底鼓一路漏。
    /// 第三次真机记录（2026-09-24）漏的拍全是这样漏的（见 <see cref="KickTuning.EvidenceRiseDb"/>）。
    /// 拍上猛涨也算证据之后，认得全，拍间的贝斯也因为一直在跟拍子的那一套里、要过拍间的高门槛，误报反而少了。
    /// </summary>
    [Fact]
    public void 底鼓不比平均响时拍上猛涨也算有底鼓()
    {
        const int rate = 48_000;
        var rng = new Random(5);
        var buffer = new double[40 * rate];
        var beat = 60 / 126.0;
        var kicks = new List<double>();
        double[] notes = [41.2, 55.0, 61.7, 49.0];
        for (var t = 0.5; t < 39.5; t += beat)
        {
            KickSynth.Kick(buffer, rate, t, 0.4 * Math.Pow(10, (rng.NextDouble() - 0.5) * 6 / 20), rng);
            kicks.Add(t);
            KickSynth.SynthBass(buffer, rate, t + (beat / 2), notes[kicks.Count % 4], 1.1);
        }

        KickSynth.Noise(buffer, 0.01, rng);
        var samples = KickSynth.ToFloat(buffer);

        var now = KickSynth.Run(new KickDetector(), samples, rate);
        var before = KickSynth.Run(new KickDetector(KickTuning.Default with { EvidenceRiseDb = double.PositiveInfinity }), samples, rate);
        var falseNow = now.Count(f => !kicks.Any(k => f.Onset >= k - 0.01 && f.Onset <= k + 0.12));
        var falseBefore = before.Count(f => !kicks.Any(k => f.Onset >= k - 0.01 && f.Onset <= k + 0.12));

        Assert.True(Matched(now, kicks) >= kicks.Count * 0.95, $"只认出 {Matched(now, kicks)}/{kicks.Count}");
        Assert.True(Matched(now, kicks) >= Matched(before, kicks) + 6, $"现在 {Matched(now, kicks)}、只认严格的证据时 {Matched(before, kicks)}");
        Assert.True(falseNow <= falseBefore, $"误报 现在 {falseNow}、之前 {falseBefore}");
    }
}

/// <summary>诊断钩子（<c>UiaProbe --kick-live</c> 用）：报出的每一下各一条，被拦下的也记下是哪一道拦的。</summary>
public class KickTraceTests
{
    [Fact]
    public void 报出的每一下各记一条_被拦下的记下原因()
    {
        const int rate = 48_000;
        var rng = new Random(5);
        var buffer = new double[3 * rate];
        KickSynth.Kick(buffer, rate, 0.6, 0.8, rng);
        KickSynth.Kick(buffer, rate, 1.6, 0.8, rng);
        KickSynth.Kick(buffer, rate, 1.66, 0.8, rng);   // 紧跟着 60ms 的第二下：同一个「底鼓」不该报两次
        var traces = new List<KickTrace>();
        var detector = new KickDetector { Trace = traces.Add };

        var found = KickSynth.Run(detector, KickSynth.ToFloat(buffer), rate);

        Assert.Equal(2, found.Count);
        Assert.Equal(2, traces.Count(t => t.Reported));
        Assert.All(traces.Where(t => t.Reported), t => Assert.Equal("报出", t.Reason));
        Assert.All(traces.Where(t => !t.Reported), t => Assert.NotEmpty(t.Reason));
    }

    /// <summary>诊断钩子关着时（上线）认出来的与开着时逐位相同 —— 诊断不许改变被诊断的东西。</summary>
    [Fact]
    public void 开不开诊断认出来的一样()
    {
        const int rate = 48_000;
        var (samples, _) = KickSynth.FourOnTheFloor(rate, 8);

        var plain = KickSynth.Run(new KickDetector(), samples, rate);
        var traced = KickSynth.Run(new KickDetector { Trace = _ => { } }, samples, rate);

        Assert.Equal(plain, traced);
    }
}

/// <summary>认底鼓交给 UI 线程的那一路（<see cref="KickFeed"/>）：时刻怎么倒推、队列怎么取。</summary>
public class KickFeedTests
{
    /// <summary>
    /// 时刻 = 这一批到达的时刻 − 起音之后又过了多少样本。画面上那一下的年龄按它算：
    /// 倒推错了，封面就总是早一点或晚一点，而且看不出是哪一步错的。
    /// </summary>
    [Fact]
    public void 起音时刻按到达时刻倒推()
    {
        const int rate = 48_000;
        var (samples, kicks) = KickSynth.FourOnTheFloor(rate, 1.2, first: 0.6);
        var feed = new KickFeed();
        var arrived = 1_000_000_000L;

        feed.OnSamples(samples, rate, discontinuity: false, arrivedAt: arrived);

        var events = new List<KickEvent>();
        feed.Drain(events);
        var kick = Assert.Single(events);
        var onset = (samples.Length / (double)rate) - ((arrived - kick.Timestamp) / (double)Stopwatch.Frequency);
        Assert.InRange((onset - kicks[0]) * 1000, -1, 8);
    }

    [Fact]
    public void 取走之后就空了_只在认出来时才触发事件()
    {
        const int rate = 48_000;
        var (samples, _) = KickSynth.FourOnTheFloor(rate, 3, first: 0.6);
        var feed = new KickFeed();
        var raised = 0;
        feed.Kicked += () => raised++;

        for (var start = 0; start < samples.Length; start += 480)
        {
            feed.OnSamples(samples.AsSpan(start, Math.Min(480, samples.Length - start)), rate, discontinuity: false);
        }

        var events = new List<KickEvent>();
        feed.Drain(events);
        Assert.Equal(4, events.Count);
        Assert.Equal(4, raised);

        events.Clear();
        feed.Drain(events);
        Assert.Empty(events);
    }

    /// <summary>
    /// 这一路被摘下又接回（捕获一直没停）：中间那段它没听，从头来 —— 接回那一刻正响着的声音不当成底鼓，
    /// 摘下之前攒着没取的也不再交出去（那是好一会儿之前的事了）。
    /// </summary>
    [Fact]
    public void 重来时清掉没取的_接回那一刻正响着的不当成底鼓()
    {
        const int rate = 48_000;
        var (kicks, _) = KickSynth.FourOnTheFloor(rate, 2, first: 0.6);
        var feed = new KickFeed();
        feed.OnSamples(kicks, rate, discontinuity: false);

        feed.Reset();
        var events = new List<KickEvent>();
        feed.Drain(events);
        Assert.Empty(events);

        var hum = new float[2 * rate];
        for (var i = 0; i < hum.Length; i++) hum[i] = (float)(0.4 * Math.Sin(2 * Math.PI * 55 * i / rate));
        feed.OnSamples(hum, rate, discontinuity: false);
        feed.Drain(events);
        Assert.Empty(events);
    }
}
