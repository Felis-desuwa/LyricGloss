using LyricGloss.Core.Audio;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 音级特征提取。这一层错了不会报错，只会让后面的副歌补标"有时候灵、有时候不灵"：
/// 混叠让高频镲片冒充成某个音级；低音区分辨率不够让和弦糊成一片；帧中心算错让行段对不上曲目位置；
/// 静音被编成均匀向量后和任何和弦都"有点像"。每一条都用合成信号直接量出来。
/// </summary>
public class ChromaExtractorTests
{
    /// <summary>跳过开头几帧：第 0 帧以第 0 个样本为中心，左半窗是垫的零。</summary>
    private const int Warmup = 3;

    [Theory]
    [InlineData(44_100)]
    [InlineData(48_000)]
    [InlineData(88_200)]
    [InlineData(96_000)]
    public void 各采样率下和弦的音级峰值落在和弦音上(int sampleRate)
    {
        // 44.1 与 88.2 kHz 走的是有理数多相（160 / 80 相），48 与 96 kHz 是整数倍抽取（1 相）——
        // 两条路径的相位表完全不同，任何一条写错都会让音高整体偏掉。
        foreach (var chord in new[] { ChromaSynth.CMajor, ChromaSynth.AMinor, ChromaSynth.GMajor })
        {
            var pcm = ChromaSynth.Chord(sampleRate, 2.0, chord);
            var frames = ChromaExtractor.ExtractAll(pcm, sampleRate);
            Assert.True(frames.Count >= 19, $"{sampleRate}: 只出了 {frames.Count} 帧");

            foreach (var f in frames.Skip(Warmup).Take(frames.Count - (2 * Warmup)))
            {
                Assert.False(f.IsSilent);
                Assert.Equal(ChromaSynth.Classes(chord), ChromaSynth.Top(f, 3));
            }
        }
    }

    [Fact]
    public void 低音区的和弦也分得清()
    {
        // C3 E3 G3（130.8 / 164.8 / 196 Hz）的纯正弦：130 Hz 处一个半音只有两个 bin。
        // 按"每个 bin 归最近的音"累加时，主瓣会把三成能量摊给相邻半音；谱峰插值之后应当干干净净。
        // 用纯正弦是为了让"相邻半音"上不该有任何东西（带泛音的话 E3 的三次谐波本来就落在 B 上）。
        var pcm = ChromaSynth.Chord(48_000, 2.0, [48, 52, 55], harmonics: 1);
        var frames = ChromaExtractor.ExtractAll(pcm, 48_000);
        var f = frames[10];
        Assert.Equal(new[] { 0, 4, 7 }, ChromaSynth.Top(f, 3));

        // 相邻半音（B、C#、D#、F、F#、G#）一格也不该亮到和弦音的十分之一。
        foreach (var neighbor in new[] { 11, 1, 3, 5, 6, 8 })
        {
            Assert.True(f.Chroma[neighbor] < 26, $"音级 {neighbor} = {f.Chroma[neighbor]}");
        }
    }

    [Fact]
    public void 抽取器挡住高于八千赫的混叠()
    {
        // 12480 Hz 直接隔三取一抽到 16 kHz 会折到 16000 − 12480 = 3520 Hz，正好是 A7。
        // 先做一次对照，证明这个频率不滤就真的会冒充成 A —— 否则下面的断言可能是一条永远绿的空测试。
        const int rate = 48_000;
        var tone = new float[rate * 2];
        ChromaSynth.AddSine(tone, rate, 12_480, 0.5, 0, tone.Length);

        var naive = new float[tone.Length / 3];
        for (var i = 0; i < naive.Length; i++) naive[i] = tone[i * 3];
        var aliased = ChromaExtractor.ExtractAll(naive, 16_000)[10];
        Assert.False(aliased.IsSilent);
        Assert.Equal(255, aliased.Chroma[9]);   // 不滤：A 顶满

        // 真正的抽取器：单独一个 -6 dB 的高频音应当整帧静音（漏过来的残渣不到 -86 dB，在静音门之下）。
        var alone = ChromaExtractor.ExtractAll(tone, rate);
        Assert.All(alone.Skip(Warmup), f => Assert.True(f.IsSilent));

        // 叠在一个 C 大三和弦上（和弦比它低 20 dB）：A 不许冒出来。
        var mix = ChromaSynth.Chord(rate, 2.0, ChromaSynth.CMajor, amplitude: 0.05);
        ChromaSynth.AddSine(mix, rate, 12_480, 0.5, 0, mix.Length);
        var frames = ChromaExtractor.ExtractAll(mix, rate);
        foreach (var f in frames.Skip(Warmup).Take(frames.Count - (2 * Warmup)))
        {
            Assert.Equal(new[] { 0, 4, 7 }, ChromaSynth.Top(f, 3));
            Assert.True(f.Chroma[9] < 10, $"A = {f.Chroma[9]}");
        }
    }

    [Theory]
    [InlineData(44_100)]
    [InlineData(88_200)]
    public void 非整数倍采样率也挡住混叠(int sampleRate)
    {
        // 44.1 / 88.2 kHz 是有理数重采样：阻带必须对每一个相位都成立，不只是"整数倍那一相"。
        var tone = new float[sampleRate * 2];
        ChromaSynth.AddSine(tone, sampleRate, 12_480, 0.5, 0, tone.Length);
        var frames = ChromaExtractor.ExtractAll(tone, sampleRate);
        Assert.All(frames.Skip(Warmup), f => Assert.True(f.IsSilent));
    }

    [Fact]
    public void 静音帧标静音而不是编一个均匀向量()
    {
        // 均匀向量和任何和弦的余弦都在 0.5 上下 —— 那会让静音段在比对里"有点像"一切。
        var pcm = new float[48_000 * 2];
        var frames = ChromaExtractor.ExtractAll(pcm, 48_000);
        Assert.NotEmpty(frames);
        foreach (var f in frames)
        {
            Assert.True(f.IsSilent);
            for (var i = 0; i < 12; i++) Assert.Equal(0, f.Chroma[i]);
            Assert.False(f.TryGetL1(new float[12]));
        }

        // -90 dB 的底噪同样是静音。
        var hiss = new float[48_000 * 2];
        ChromaSynth.AddWhiteNoise(hiss, Math.Pow(10, -90 / 20.0), seed: 7);
        Assert.All(ChromaExtractor.ExtractAll(hiss, 48_000), f => Assert.True(f.IsSilent));
    }

    [Fact]
    public void 静音之后接上和弦立刻有音级()
    {
        const int rate = 44_100;
        var pcm = new float[rate * 3];
        ChromaSynth.AddChord(pcm, rate, ChromaSynth.FMajor, 0.15, rate, rate * 2);
        var frames = ChromaExtractor.ExtractAll(pcm, rate);

        // 窗长 256 ms：中心在 0.8 s 的帧（窗到 0.928 s）还全是静音，1.2 s 的帧（窗从 1.072 s 起）全是和弦。
        Assert.True(frames[8].IsSilent);
        Assert.False(frames[12].IsSilent);
        Assert.Equal(ChromaSynth.Classes(ChromaSynth.FMajor), ChromaSynth.Top(frames[12], 3));
    }

    [Fact]
    public void 帧中心就是窗中心没有群延迟()
    {
        // 第 10 帧的中心在 1.000 s；和弦恰好在 1.000 s 从 C 换成 F#（两个和弦没有共同音）。
        // 抽取滤波器按输出时刻居中取样，所以那一帧里两个和弦各占一半，峰值应当差不多高。
        // 如果某处多算或少算了几毫秒的延迟，一边会明显压过另一边。
        const int rate = 88_200;
        var pcm = new float[rate * 2];
        ChromaSynth.AddChord(pcm, rate, ChromaSynth.CMajor, 0.15, 0, rate);
        ChromaSynth.AddChord(pcm, rate, [66, 70, 73], 0.15, rate, rate);   // F# 大三和弦
        var frames = ChromaExtractor.ExtractAll(pcm, rate);

        var f = frames[10];
        Assert.Equal(rate, f.CenterSample);
        var c = f.Chroma[0];
        var fs = f.Chroma[6];
        Assert.True(Math.Abs(c - fs) <= 20, $"C = {c}, F# = {fs}");

        // 前后各一帧：一边倒。
        Assert.True(frames[9].Chroma[0] > frames[9].Chroma[6]);
        Assert.True(frames[11].Chroma[6] > frames[11].Chroma[0]);
    }

    [Theory]
    [InlineData(44_100)]
    [InlineData(48_000)]
    [InlineData(88_200)]
    public void 帧中心样本号按采样率换算到十赫兹网格(int sampleRate)
    {
        var frames = ChromaExtractor.ExtractAll(new float[sampleRate * 3], sampleRate);
        for (var k = 0; k < frames.Count; k++)
        {
            Assert.Equal(k, frames[k].Index);
            Assert.Equal((long)k * sampleRate / 10, frames[k].CenterSample);
        }
    }

    [Fact]
    public void 流式喂任意大小的块与一次喂完逐位相同()
    {
        // 捕获线程一次给多少样本由驱动决定（常见 10 ms，也可能几百毫秒）。结果不许跟着块大小变。
        const int rate = 44_100;
        var pcm = ChromaSynth.Chord(rate, 3.0, ChromaSynth.AMinor);
        ChromaSynth.AddWhiteNoise(pcm, 0.01, seed: 3);
        var once = ChromaExtractor.ExtractAll(pcm, rate);

        var random = new Random(11);
        var extractor = new ChromaExtractor(rate);
        var streamed = new List<ChromaFrame>();
        var offset = 0;
        while (offset < pcm.Length)
        {
            var size = Math.Min(pcm.Length - offset, random.Next(1, 9000));
            extractor.Process(pcm.AsSpan(offset, size), (in ChromaFrame f) => streamed.Add(f));
            offset += size;
        }

        Assert.Equal(once.Count, streamed.Count);
        for (var i = 0; i < once.Count; i++) Assert.Equal(once[i], streamed[i]);
    }

    [Fact]
    public void 每批样本不分配内存()
    {
        // 捕获线程每 10 ms 调一次；这里一旦每批分配，一首歌就是几万个短命对象，
        // 而那条线程还同时喂着频谱。缓存好的委托 + 预热之后，处理一分钟的音频一个字节都不该分配。
        const int rate = 48_000;
        var pcm = ChromaSynth.Chord(rate, 1.0, ChromaSynth.CMajor);
        var extractor = new ChromaExtractor(rate);
        var count = 0;
        ChromaFrameHandler handler = (in ChromaFrame _) => count++;

        for (var i = 0; i < pcm.Length; i += 480) extractor.Process(pcm.AsSpan(i, 480), handler);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var rep = 0; rep < 60; rep++)
        {
            for (var i = 0; i < pcm.Length; i += 480) extractor.Process(pcm.AsSpan(i, 480), handler);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.True(count > 600);
    }

    [Fact]
    public void 噪声里也认得出和弦()
    {
        // 带内信噪比约 10 dB 的白噪声（系统混音里混进别的声音、或者母带本身很"脏"）。
        const int rate = 48_000;
        var clean = ChromaSynth.Chord(rate, 2.0, ChromaSynth.GMajor);
        var noisy = (float[])clean.Clone();
        ChromaSynth.AddWhiteNoise(noisy, ChromaSynth.Rms(clean) / 3.16, seed: 5);

        var a = ChromaExtractor.ExtractAll(clean, rate);
        var b = ChromaExtractor.ExtractAll(noisy, rate);
        for (var k = Warmup; k < a.Count - Warmup; k++)
        {
            Assert.Equal(ChromaSynth.Classes(ChromaSynth.GMajor), ChromaSynth.Top(b[k], 3));
            Assert.True(ChromaSynth.Cosine(a[k], b[k]) > 0.9, $"第 {k} 帧余弦 {ChromaSynth.Cosine(a[k], b[k]):F3}");
        }
    }

    [Fact]
    public void 音量变化不改变音级分布()
    {
        // Sound Check、音量滑块都在混音之前生效。压缩前先除以最大值，所以 -30 dB 的同一段音乐
        // 应当给出几乎相同的字节（只差量化误差）。
        const int rate = 44_100;
        var loud = ChromaSynth.Chord(rate, 2.0, ChromaSynth.AMinor, amplitude: 0.2);
        var quiet = loud.Select(v => v * 0.0316f).ToArray();
        var a = ChromaExtractor.ExtractAll(loud, rate);
        var b = ChromaExtractor.ExtractAll(quiet, rate);
        for (var k = Warmup; k < a.Count - Warmup; k++)
        {
            for (var i = 0; i < 12; i++) Assert.True(Math.Abs(a[k].Chroma[i] - b[k].Chroma[i]) <= 2);
            Assert.InRange(a[k].LoudnessDb - b[k].LoudnessDb, 29.0, 31.0);
        }
    }

    [Fact]
    public void Reset之后从第零个样本重新数()
    {
        const int rate = 48_000;
        var pcm = ChromaSynth.Chord(rate, 1.0, ChromaSynth.CMajor);
        var extractor = new ChromaExtractor(rate);
        var first = new List<ChromaFrame>();
        extractor.Process(pcm, (in ChromaFrame f) => first.Add(f));

        extractor.Reset();
        Assert.Equal(0, extractor.InputSamples);
        var second = new List<ChromaFrame>();
        extractor.Process(pcm, (in ChromaFrame f) => second.Add(f));
        Assert.Equal(first, second);
    }

    [Fact]
    public void 非有限样本不会污染后面的帧()
    {
        // 驱动偶发的 NaN 一旦进了 FIR，会把接下来几百个输出全变成 NaN，于是一整段"静音"或乱码。
        const int rate = 48_000;
        var pcm = ChromaSynth.Chord(rate, 2.0, ChromaSynth.CMajor);
        pcm[1000] = float.NaN;
        pcm[2000] = float.PositiveInfinity;
        var frames = ChromaExtractor.ExtractAll(pcm, rate);
        Assert.All(frames.Skip(Warmup).Take(frames.Count - (2 * Warmup)), f =>
            Assert.Equal(new[] { 0, 4, 7 }, ChromaSynth.Top(f, 3)));
    }
}
