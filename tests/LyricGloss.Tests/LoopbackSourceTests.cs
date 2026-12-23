using System.Runtime.InteropServices;
using LyricGloss.Core.Audio;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 环回捕获只听 Apple Music（按进程捕获），读不到时退回系统混音。
///
/// 错了不报错的几种方向：选错了进程 —— 对准 AppleMusic.exe（窗口所属的进程）只会录到一片 0，柱子不动、底鼓不踩、
/// 和声轮廓录一首存一首静音，日志里只有一句「已启动」；选中了包外的进程 —— Discord 的声音被当成音乐；
/// 丢了样本不报 —— 和声轮廓的每一帧悄悄错位；对准的进程退出后不换 —— 之后一直是 0。
/// 实测数据见 <see cref="AppleMusicAudio"/> 与 <see cref="LoopbackDropTracker"/> 的注释（2026-11-21）。
/// </summary>
public class LoopbackSourceTests
{
    private const string AgentPath =
        @"C:\Program Files\WindowsApps\AppleInc.AppleMusicWin_1.1792.39942.0_x64__nzyj5cx40ttqa\AMPLibraryAgent.exe";

    private static AudioSessionProcess Apple(int pid, string name, bool active, float peak) => new(pid, name, true, active, peak);

    private static AudioSessionProcess Other(int pid, string name, bool active, float peak) => new(pid, name, false, active, peak);

    // ==================== 挑谁 ====================

    [Fact]
    public void 包外的进程再响也不选_选包里正在出声的那个()
    {
        // 2026-11-21 那一刻的真实样子：Discord 比音乐还响，AppleMusic.exe 有会话但没出声。
        var sessions = new[]
        {
            Other(22908, "Discord", active: true, peak: 0.638f),
            Apple(9584, "AppleMusic", active: false, peak: 0f),
            Apple(48416, "AMPLibraryAgent", active: true, peak: 0.19f),
        };

        var target = AppleMusicAudio.Choose(sessions, agentPid: 48416);

        Assert.Equal(48416, target.Pid);
        Assert.Equal("正在出声", target.Basis);
    }

    [Fact]
    public void 包里换了别的进程出声时跟着换_不写死成AMPLibraryAgent()
    {
        // 哪天 Apple 把播放挪回主进程：按「谁在出声」认，照样认得出。
        var sessions = new[]
        {
            Apple(9584, "AppleMusic", active: true, peak: 0.2f),
            Apple(48416, "AMPLibraryAgent", active: false, peak: 0f),
        };

        Assert.Equal(9584, AppleMusicAudio.Choose(sessions, agentPid: 48416).Pid);
    }

    [Fact]
    public void 峰值一样时先选AMPLibraryAgent()
    {
        var sessions = new[]
        {
            Apple(9584, "AppleMusic", active: true, peak: 0f),
            Apple(48416, "AMPLibraryAgent", active: true, peak: 0f),
        };

        Assert.Equal(48416, AppleMusicAudio.Choose(sessions, agentPid: 48416).Pid);
    }

    [Fact]
    public void 包里谁都没在出声时按进程名找AMPLibraryAgent()
    {
        // 刚按下播放、会话还没变 Active 的那一下：捕获只在「正在播放」时开，正好撞上这个时刻。
        var sessions = new[]
        {
            Other(22908, "Discord", active: true, peak: 0.3f),
            Apple(9584, "AppleMusic", active: false, peak: 0f),
        };

        var target = AppleMusicAudio.Choose(sessions, agentPid: 48416);

        Assert.Equal(48416, target.Pid);
        Assert.Equal(AppleMusicAudio.AgentName, target.Name);
    }

    [Fact]
    public void 找不到Apple_Music出声的进程时退回系统混音()
    {
        var target = AppleMusicAudio.Choose([Other(22908, "Discord", active: true, peak: 0.3f)], agentPid: 0);

        Assert.False(target.IsProcess);
        Assert.Equal(0, target.Pid);
    }

    [Fact]
    public void 只认Apple_Music包目录里的进程()
    {
        Assert.True(AppleMusicAudio.IsInPackage(AgentPath));
        Assert.True(AppleMusicAudio.IsInPackage(@"D:\WindowsApps\AppleInc.AppleMusicWin_1.2.0.0_x64__nzyj5cx40ttqa\AppleMusic.exe"));
        Assert.False(AppleMusicAudio.IsInPackage(@"C:\Users\someone\AppData\Local\Discord\app-1.0.9269\Discord.exe"));
        Assert.False(AppleMusicAudio.IsInPackage(@"C:\Tools\AppleMusicWin\AMPLibraryAgent.exe"));
        Assert.False(AppleMusicAudio.IsInPackage(null));
        Assert.False(AppleMusicAudio.IsInPackage(string.Empty));
    }

    // ==================== 丢样本 ====================

    private const long PacketQpc = 100_000;    // 480 帧 @ 48 kHz = 10ms = 100000 个 100ns

    [Fact]
    public void 连续的包不报断流()
    {
        var drops = new LoopbackDropTracker();
        for (var i = 0; i < 300; i++)
        {
            Assert.False(drops.OnPacket(1_000_000 + i * PacketQpc, 480, 48_000));
        }

        Assert.Equal(0, drops.Gaps);
        Assert.Equal(0.0, drops.LostMs);
    }

    [Fact]
    public void 零星丢一点不报_攒够50毫秒才报一次()
    {
        // 丢 10ms 只让和声轮廓后面的帧错开 0.1 帧；每丢一次就断开一段的话，一首歌被切得太碎、每段对时都不准。
        var drops = new LoopbackDropTracker();
        long qpc = 1_000_000;
        var flags = new List<int>();
        drops.OnPacket(qpc, 480, 48_000);

        for (var gap = 1; gap <= 6; gap++)
        {
            qpc += 2 * PacketQpc;   // 中间少了一包
            if (drops.OnPacket(qpc, 480, 48_000)) flags.Add(gap);
        }

        Assert.Equal(new[] { 5 }, flags);
        Assert.Equal(6, drops.Gaps);
        Assert.Equal(60, drops.LostMs, precision: 3);
    }

    [Fact]
    public void 一次丢80毫秒当场报()
    {
        var drops = new LoopbackDropTracker();
        drops.OnPacket(1_000_000, 480, 48_000);

        Assert.True(drops.OnPacket(1_000_000 + PacketQpc + 800_000, 480, 48_000));
        Assert.Equal(80, drops.LostMs, precision: 3);
    }

    [Fact]
    public void 没有QPC时刻的包不当成丢了()
    {
        var drops = new LoopbackDropTracker();
        for (var i = 0; i < 10; i++) Assert.False(drops.OnPacket(0, 480, 48_000));
        Assert.Equal(0, drops.Gaps);
    }

    // ==================== 什么时候换对象 ====================

    private static readonly LoopbackTarget Agent = new(48416, "AMPLibraryAgent", "正在出声");

    [Fact]
    public void 对准的进程退出了就换_但一秒只问一次()
    {
        var watch = new LoopbackTargetWatch(Agent, canRetarget: true, nowMs: 0);

        Assert.Null(watch.Check(500, () => true, () => Agent));
        Assert.NotNull(watch.Check(1000, () => true, () => Agent));
    }

    [Fact]
    public void 全是0但包里没别人在出声时不换_也绝不退回系统混音()
    {
        // 曲间、静音段：找回来的还是它自己；包里谁都没在出声、只剩 Discord 时 Find 给的是系统混音 ——
        // 换过去就是把别的程序的声音重新混进来。
        var watch = new LoopbackTargetWatch(Agent, canRetarget: true, nowMs: 0);

        Assert.Null(watch.Check(4000, () => false, () => Agent));
        Assert.Null(watch.Check(8000, () => false, () => LoopbackTarget.SystemMix("没找到")));
    }

    [Fact]
    public void 全是0而包里另一个进程在出声时换过去_有声音时不去枚举会话()
    {
        var finds = 0;
        LoopbackTarget Find()
        {
            finds++;
            return new LoopbackTarget(9584, "AppleMusic", "正在出声");
        }

        var watch = new LoopbackTargetWatch(Agent, canRetarget: true, nowMs: 0);

        // 一直有声音：每秒都检查，但不枚举会话（按进程捕获只留四五十毫秒，枚举的那几毫秒不该花在有声音的时候）。
        for (long t = 1000; t <= 10_000; t += 1000)
        {
            watch.Heard(t);
            Assert.Null(watch.Check(t, () => false, Find));
        }

        Assert.Equal(0, finds);

        // 之后 3 秒全是 0：才去找，找到的是包里另一个在出声的进程。
        Assert.Null(watch.Check(12_000, () => false, Find));
        Assert.NotNull(watch.Check(13_000, () => false, Find));
        Assert.Equal(1, finds);
    }

    [Fact]
    public void 读系统混音时每5秒找一次_找到了就换过去()
    {
        var finds = 0;
        var watch = new LoopbackTargetWatch(LoopbackTarget.SystemMix("没找到"), canRetarget: true, nowMs: 0);

        Assert.Null(watch.Check(1000, () => false, () => { finds++; return Agent; }));
        Assert.Equal(0, finds);
        Assert.NotNull(watch.Check(5000, () => false, () => { finds++; return Agent; }));
        Assert.Equal(1, finds);
    }

    [Fact]
    public void 因为按进程捕获起不来才退回系统混音的不再回去试()
    {
        // 否则每 5 秒重开一次、再失败一次、再记一行日志。
        var watch = new LoopbackTargetWatch(LoopbackTarget.SystemMix("按进程捕获起不来"), canRetarget: false, nowMs: 0);

        for (long t = 1000; t <= 30_000; t += 1000)
        {
            Assert.Null(watch.Check(t, () => false, () => throw new InvalidOperationException("不该去找")));
        }
    }

    [Fact]
    public void 真正的0才算没声音_很轻的段落也算有声音()
    {
        Assert.False(LoopbackCapture.HasSound(new float[480]));

        var quiet = new float[480];
        quiet[123] = 1e-7f;
        Assert.True(LoopbackCapture.HasSound(quiet));
    }

    /// <summary>
    /// 「从哪一刻起连续全是 0」：歌词条的副歌逐字拿它在「从 Apple Music 外面暂停、SMTC 晚 10 秒才报」时停表，并往回扣到这一刻。
    /// 起点是第一批全 0 的时刻（不是过了日志门槛那一刻）；一出声就回到 -1；还没有过一批是 -1（不知道 ≠ 静着）。
    /// hub 报「静了多久」，-1 原样往外给（读系统混音、捕获没在跑时就是它）。
    /// </summary>
    [Fact]
    public void 静音起点是第一批全0的时刻_一出声就清掉()
    {
        var log = new LoopbackSilenceLog();
        Assert.Equal(-1, log.SilentSince);

        log.OnBatch(sound: true, 1000);
        Assert.Equal(-1, log.SilentSince);
        log.OnBatch(sound: false, 1010);
        log.OnBatch(sound: false, 1020);
        log.OnBatch(sound: false, 1010 + LoopbackSilenceLog.ReportAfterMs + 5);
        Assert.Equal(1010, log.SilentSince);
        log.OnBatch(sound: true, 5000);
        Assert.Equal(-1, log.SilentSince);

        Assert.Equal(-1, LoopbackHub.SilentFor(-1, 5000));
        Assert.Equal(250, LoopbackHub.SilentFor(4750, 5000));
        Assert.Equal(0, LoopbackHub.SilentFor(5100, 5000));   // 跨线程读到的起点比此刻还新：当刚开始静
    }

    // ==================== 真的开一次 ====================

    [Fact]
    public void 激活参数的内存布局与Windows头文件一致()
    {
        // 错一个字节，ActivateAudioInterfaceAsync 读到的就是别的 PID 或别的模式 —— 多半回 E_INVALIDARG，
        // 运气差的话对准了一个不相干的进程。audioclientactivationparams.h / propidlbase.h（x64）。
        Assert.Equal(12, Marshal.SizeOf<LoopbackCapture.ActivationParams>());
        Assert.Equal(4, Marshal.OffsetOf<LoopbackCapture.ActivationParams>(nameof(LoopbackCapture.ActivationParams.TargetProcessId)).ToInt32());
        Assert.Equal(8, Marshal.OffsetOf<LoopbackCapture.ActivationParams>(nameof(LoopbackCapture.ActivationParams.ProcessLoopbackMode)).ToInt32());

        Assert.Equal(24, Marshal.SizeOf<LoopbackCapture.PropVariantBlob>());
        Assert.Equal(8, Marshal.OffsetOf<LoopbackCapture.PropVariantBlob>(nameof(LoopbackCapture.PropVariantBlob.BlobSize)).ToInt32());
        Assert.Equal(16, Marshal.OffsetOf<LoopbackCapture.PropVariantBlob>(nameof(LoopbackCapture.PropVariantBlob.BlobData)).ToInt32());
    }

    [Fact]
    public void 按进程捕获对准本进程能开起来_拿到48k的样本而且全是0()
    {
        // 按进程捕获要 build 20348 及以上；更老的系统上程序退回系统混音，这条没有可测的东西。
        if (Environment.OSVersion.Version.Build < 20348) return;

        // 对准测试进程自己：它从不出声，所以拿到的必须全是 0 —— 这同时证明读的不是系统混音
        // （跑测试时开着音乐，系统混音里是有声音的）。COM 互操作（PROPVARIANT、异步激活的回调、事件驱动）
        // 错了的话，这里要么起不来退回系统混音（Target 不是进程），要么卡住等不到样本。
        var rates = new List<int>();
        var heard = false;
        var batches = 0;
        using var arrived = new ManualResetEventSlim(false);

        using var capture = new LoopbackCapture(
            (mono, rate) =>
            {
                lock (rates)
                {
                    rates.Add(rate);
                    heard |= LoopbackCapture.HasSound(mono);
                    if (++batches >= 20) arrived.Set();
                }
            },
            () => new LoopbackTarget(Environment.ProcessId, "testhost", "测试"));

        Assert.True(capture.Start());
        Assert.True(arrived.Wait(5000), "5 秒内没拿到 20 批样本");
        capture.Stop();

        Assert.True(capture.Target.IsProcess);
        Assert.Equal(Environment.ProcessId, capture.Target.Pid);
        lock (rates)
        {
            Assert.All(rates, rate => Assert.Equal(LoopbackCapture.ProcessSampleRate, rate));
            Assert.False(heard);
        }
    }
}
