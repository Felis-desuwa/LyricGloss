using LyricGloss.Core.Audio;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 环回捕获的起停：频谱与「边听边记住歌曲结构」共用一路捕获，两边的条件不一样。
///
/// 错了不报错的两种方向：该开的没开 —— 叠加层模式、或者频谱关着时，结构学习一首都记不下来，
/// 而日志里只有一句「没听完」；不该开的开了 —— 两样都关着、或者暂停时程序还在读系统音频，
/// 用户关了开关却还在被「监听」。
/// </summary>
public class LoopbackTests
{
    [Fact]
    public void 学习开着且正在播放时即使频谱关着也要捕获()
    {
        // 叠加层模式（不是歌词条）+ 频谱关 + 学习开 + 在放 → 结构学习要样本、频谱不要。
        var overlay = LoopbackDemand.Decide(enabled: true, playing: true, barMode: false, barSpectrum: false, learnStructure: true);
        Assert.True(overlay.Any);
        Assert.True(overlay.Structure);
        Assert.False(overlay.Spectrum);

        // 歌词条模式、频谱关着也一样。
        var bar = LoopbackDemand.Decide(enabled: true, playing: true, barMode: true, barSpectrum: false, learnStructure: true);
        Assert.True(bar.Structure);
        Assert.False(bar.Spectrum);
    }

    [Fact]
    public void 学习关着频谱也关着时停掉()
    {
        Assert.False(LoopbackDemand.Decide(true, true, barMode: true, barSpectrum: false, learnStructure: false).Any);
        Assert.False(LoopbackDemand.Decide(true, true, barMode: false, barSpectrum: true, learnStructure: false).Any);   // 叠加层不画频谱
    }

    [Fact]
    public void 暂停或关了总开关时谁都不要()
    {
        // 「没在放歌就没有理由读系统音频」对两方同样成立；总开关关了（显示译文关）也一样。
        Assert.False(LoopbackDemand.Decide(enabled: true, playing: false, barMode: true, barSpectrum: true, learnStructure: true).Any);
        Assert.False(LoopbackDemand.Decide(enabled: false, playing: true, barMode: true, barSpectrum: true, learnStructure: true).Any);
    }

    [Fact]
    public void 频谱只在歌词条模式下要()
    {
        var both = LoopbackDemand.Decide(true, true, barMode: true, barSpectrum: true, learnStructure: true);
        Assert.True(both.Spectrum);
        Assert.True(both.Structure);

        var spectrumOnly = LoopbackDemand.Decide(true, true, barMode: true, barSpectrum: true, learnStructure: false);
        Assert.True(spectrumOnly.Spectrum);
        Assert.False(spectrumOnly.Structure);
    }

    [Fact]
    public void 一路样本分给两个消费方摘掉的那一方不再收到()
    {
        // 两个消费方各开一路捕获的话，停一个开一个就是两处状态要对齐；这里只有一路，摘掉就是置空引用。
        using var hub = new LoopbackHub();
        using var spectrum = new SpectrumMonitor();
        var structureSamples = 0;
        hub.Spectrum = spectrum;
        hub.Structure = (mono, _, _) => structureSamples += mono.Length;

        var batch = new float[4800];
        for (var i = 0; i < batch.Length; i++) batch[i] = (float)Math.Sin(2 * Math.PI * 440 * i / 48_000);

        hub.OnSamples(batch, 48_000);
        Assert.Equal(4800, structureSamples);
        Assert.True(spectrum.FrameCount > 0);

        var frames = spectrum.FrameCount;
        hub.Spectrum = null;
        hub.OnSamples(batch, 48_000);
        Assert.Equal(frames, spectrum.FrameCount);
        Assert.Equal(9600, structureSamples);

        hub.Structure = null;
        hub.OnSamples(batch, 48_000);
        Assert.Equal(9600, structureSamples);
    }

    /// <summary>
    /// 认底鼓只在「歌词条 + 总开关 + 动效开着（系统没关动画）+ 在放歌」时要；
    /// 频谱关着时它照样要 —— 封面跟底鼓不靠频谱。叠加层模式下没有封面可踩，不要。
    /// </summary>
    [Fact]
    public void 认底鼓只在歌词条上动效开着且在放歌时要()
    {
        var kicksOnly = LoopbackDemand.Decide(true, true, barMode: true, barSpectrum: false, learnStructure: false, barMotion: true);
        Assert.True(kicksOnly.Kicks);
        Assert.True(kicksOnly.Any);
        Assert.False(kicksOnly.Spectrum);

        Assert.False(LoopbackDemand.Decide(true, true, barMode: false, barSpectrum: false, learnStructure: false, barMotion: true).Any);
        Assert.False(LoopbackDemand.Decide(true, playing: false, barMode: true, barSpectrum: false, learnStructure: false, barMotion: true).Any);
        Assert.False(LoopbackDemand.Decide(enabled: false, playing: true, barMode: true, barSpectrum: false, learnStructure: false, barMotion: true).Any);
        Assert.False(LoopbackDemand.Decide(true, true, barMode: true, barSpectrum: false, learnStructure: false, barMotion: false).Any);
    }

    /// <summary>hub 把同一批样本也交给认底鼓那一路；摘掉之后不再交。</summary>
    [Fact]
    public void 一路样本也分给认底鼓那一路()
    {
        using var hub = new LoopbackHub();
        var feed = new KickFeed();
        hub.Kicks = feed;
        var (samples, kicks) = KickSynth.FourOnTheFloor(48_000, 3, first: 0.6);
        for (var start = 0; start < samples.Length; start += 480)
        {
            hub.OnSamples(samples.AsSpan(start, Math.Min(480, samples.Length - start)), 48_000);
        }

        var events = new List<KickEvent>();
        feed.Drain(events);
        Assert.Equal(kicks.Count, events.Count);

        hub.Kicks = null;
        hub.OnSamples(samples, 48_000);
        events.Clear();
        feed.Drain(events);
        Assert.Empty(events);
    }

    [Fact]
    public void 两样都不要时不起捕获线程()
    {
        // Ensure(false) 从来不碰设备：两样都关着的用户，这个程序从头到尾不读系统音频。
        using var hub = new LoopbackHub();
        Assert.False(hub.Ensure(false));
        Assert.False(hub.IsRunning);
        Assert.False(hub.Failed);
    }
}
