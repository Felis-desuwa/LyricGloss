using System.Buffers.Binary;
using LyricGloss.Core.Audio;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 特征容器（落盘格式、合并）与 CENS。
///
/// 这份数据是用户开着程序把整首歌听完才攒出来的：读坏了、读错了版本、合并时把两次收听糊在一起，
/// 都不会当场报错，只会让某首歌的副歌补标莫名其妙地时有时无 —— 而且没人会想到去查一个二进制字段。
/// </summary>
public class ChromaFeaturesTests
{
    private static ChromaFeatures RandomFeatures(int frames, int seed, double coverage = 0.8, double silence = 0.1)
    {
        var random = new Random(seed);
        var f = new ChromaFeatures(frames) { Listens = 1 + random.Next(3) };
        Span<byte> chroma = stackalloc byte[12];
        for (var k = 0; k < frames; k++)
        {
            if (random.NextDouble() >= coverage) continue;
            if (random.NextDouble() < silence)
            {
                chroma.Clear();
            }
            else
            {
                ChromaSynth.SyntheticFrame(ChromaSynth.CMajor, random.Next(12), 0.5, random, chroma);
            }

            f.SetFrame(k, chroma, (byte)random.Next(256));
        }

        return f;
    }

    private static void AssertSame(ChromaFeatures expected, ChromaFeatures actual)
    {
        Assert.Equal(expected.FrameCount, actual.FrameCount);
        Assert.Equal(expected.Listens, actual.Listens);
        for (var k = 0; k < expected.FrameCount; k++)
        {
            Assert.Equal(expected.IsCovered(k), actual.IsCovered(k));
            Assert.Equal(expected.IsSilent(k), actual.IsSilent(k));
            Assert.True(expected.GetChroma(k).SequenceEqual(actual.GetChroma(k)), $"第 {k} 帧");
            Assert.Equal(expected.GetLoudness(k), actual.GetLoudness(k));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(2371)]   // 中位 237 s 一首
    public void 序列化再读回来逐帧相同(int frames)
    {
        var original = RandomFeatures(frames, seed: frames + 1);
        var blob = original.Serialize();

        // 大小就是算出来的那么多：头 20 + 每帧 13 + 位图。237 s 一首约 31 KB。
        Assert.Equal(ChromaFeatures.HeaderSize + (frames * 13) + ((frames + 7) / 8), blob.Length);

        Assert.Equal(ChromaBlobStatus.Ok, ChromaFeatures.TryDeserialize(blob, out var restored));
        AssertSame(original, restored!);
    }

    [Fact]
    public void 版本号不认识就原样拒绝而不是当成坏档()
    {
        // 旧程序读到新格式时必须能分辨"看不懂"和"坏了"：前者要留着等升级，后者可以丢掉重听。
        var blob = RandomFeatures(50, seed: 2).Serialize();
        BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(4), ChromaFeatures.FormatVersion + 1);
        Assert.Equal(ChromaBlobStatus.UnsupportedVersion, ChromaFeatures.TryDeserialize(blob, out var f));
        Assert.Null(f);
    }

    [Fact]
    public void 截断与校验和不对都能认出来()
    {
        var blob = RandomFeatures(100, seed: 3).Serialize();

        Assert.Equal(ChromaBlobStatus.Truncated, ChromaFeatures.TryDeserialize(blob.AsSpan(0, blob.Length - 1), out _));
        Assert.Equal(ChromaBlobStatus.Truncated, ChromaFeatures.TryDeserialize(blob.AsSpan(0, 10), out _));

        // 正文里改一个字节：长度对、头对，只有校验和能发现。
        var flipped = (byte[])blob.Clone();
        flipped[ChromaFeatures.HeaderSize + 37] ^= 0x10;
        Assert.Equal(ChromaBlobStatus.Corrupt, ChromaFeatures.TryDeserialize(flipped, out _));

        // 多出来的尾巴也不是好数据。
        var longer = blob.Concat(new byte[] { 0 }).ToArray();
        Assert.Equal(ChromaBlobStatus.Corrupt, ChromaFeatures.TryDeserialize(longer, out _));

        Assert.Equal(ChromaBlobStatus.NotChroma, ChromaFeatures.TryDeserialize("RIFF"u8, out _));
        Assert.Equal(ChromaBlobStatus.NotChroma, ChromaFeatures.TryDeserialize(ReadOnlySpan<byte>.Empty, out _));
    }

    [Fact]
    public void 坏头要求天文数字的帧数时不会去分配()
    {
        var blob = RandomFeatures(10, seed: 4).Serialize();
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(8), uint.MaxValue);
        Assert.Equal(ChromaBlobStatus.Corrupt, ChromaFeatures.TryDeserialize(blob, out _));
    }

    [Fact]
    public void 合并时只有一方听到的帧照抄那一方()
    {
        var a = new ChromaFeatures(10);
        var b = new ChromaFeatures(10);
        byte[] ca = [255, 0, 0, 0, 100, 0, 0, 200, 0, 0, 0, 0];
        byte[] cb = [0, 0, 255, 0, 0, 0, 120, 0, 0, 180, 0, 0];
        for (var k = 0; k < 5; k++) a.SetFrame(k, ca, 100);
        for (var k = 3; k < 10; k++) b.SetFrame(k, cb, 140);

        var m = ChromaFeatures.Merge(a, b);
        Assert.Equal(10, m.FrameCount);
        Assert.Equal(2, m.Listens);
        for (var k = 0; k < 3; k++) Assert.True(m.GetChroma(k).SequenceEqual(ca));
        for (var k = 5; k < 10; k++) Assert.True(m.GetChroma(k).SequenceEqual(cb));
        Assert.Equal(1.0, m.CoveredFraction(0, 10));
    }

    [Fact]
    public void 合并时两方都听到的帧取加权平均()
    {
        var a = new ChromaFeatures(1) { Listens = 3 };
        var b = new ChromaFeatures(1) { Listens = 1 };
        a.SetFrame(0, [255, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], 200);
        b.SetFrame(0, [0, 0, 0, 0, 0, 0, 0, 255, 0, 0, 0, 0], 100);

        var m = ChromaFeatures.Merge(a, b);
        Assert.Equal(4, m.Listens);
        var l1 = new float[12];
        Assert.True(m.TryGetL1(0, l1));
        Assert.Equal(0.75, l1[0], 2);    // a 听过 3 遍，权重 3:1
        Assert.Equal(0.25, l1[7], 2);
        Assert.Equal(175, m.GetLoudness(0));
    }

    [Fact]
    public void 合并时一边静音一边有音级取有音级的一边()
    {
        // 同一个位置一次听到和声一次什么都没有，多半是对齐差了一两帧或暂停的边缘，
        // 不是歌在这里一会儿有声一会儿没声。拿静音去平均会把一个好帧冲淡成"半个和弦"。
        var a = new ChromaFeatures(2);
        var b = new ChromaFeatures(2);
        byte[] tone = [255, 0, 0, 0, 200, 0, 0, 220, 0, 0, 0, 0];
        a.SetFrame(0, tone, 150);
        b.SetFrame(0, new byte[12], 20);
        a.SetFrame(1, new byte[12], 20);
        b.SetFrame(1, new byte[12], 20);

        var m = ChromaFeatures.Merge(a, b);
        Assert.True(m.GetChroma(0).SequenceEqual(tone));
        Assert.True(m.IsSilent(1));
    }

    [Fact]
    public void 合并可以先把第二次收听挪几帧再对上()
    {
        // 两次收听的曲目位置都来自 SMTC 外推，偏几帧是常态；偏移由 StructureEval.Consistency 给出。
        var a = new ChromaFeatures(20);
        var b = new ChromaFeatures(20);
        byte[] c = [255, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        a.SetFrame(5, c, 100);
        b.SetFrame(8, c, 100);    // b 晚了 3 帧

        var m = ChromaFeatures.Merge(a, b, offsetB: -3);
        Assert.True(m.IsCovered(5));
        Assert.False(m.IsCovered(8));
        Assert.Equal(1, m.CoveredFrames);
    }

    [Fact]
    public void 按曲目位置换算帧号()
    {
        Assert.Equal(0, ChromaFeatures.FrameAt(0));
        Assert.Equal(0, ChromaFeatures.FrameAt(49));
        Assert.Equal(1, ChromaFeatures.FrameAt(51));
        Assert.Equal(1234, ChromaFeatures.FrameAt(123_400));
        Assert.Equal(0, ChromaFeatures.FrameAt(-500));
        Assert.Equal(123_400, ChromaFeatures.PositionMsOf(1234));
    }

    [Fact]
    public void 把一帧标回未覆盖()
    {
        var f = new ChromaFeatures(3);
        f.SetFrame(1, [255, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], 100);
        Assert.True(f.IsCovered(1));
        f.ClearFrame(1);
        Assert.False(f.IsCovered(1));
        Assert.False(f.TryGetL1(1, new float[12]));
    }

    [Fact]
    public void CENS的量化台阶()
    {
        Assert.Equal(4, ChromaCens.QuantizeLevel(0.40f));
        Assert.Equal(3, ChromaCens.QuantizeLevel(0.39f));
        Assert.Equal(3, ChromaCens.QuantizeLevel(0.20f));
        Assert.Equal(2, ChromaCens.QuantizeLevel(0.10f));
        Assert.Equal(1, ChromaCens.QuantizeLevel(0.05f));
        Assert.Equal(0, ChromaCens.QuantizeLevel(0.049f));   // 低于 5% 直接清零：抗噪就靠这一条
    }

    [Fact]
    public void CENS对增益不敏感()
    {
        // 同一段和弦进行，整体音量差 20 dB 与 40 dB：CENS 应当几乎一模一样（中途调音量、Sound Check 都不该改结构）。
        const int rate = 44_100;
        var loud = new float[rate * 12];
        int[][] progression = [ChromaSynth.CMajor, ChromaSynth.AMinor, ChromaSynth.FMajor, ChromaSynth.GMajor];
        for (var i = 0; i < 6; i++)
        {
            ChromaSynth.AddChord(loud, rate, progression[i % 4], 0.2, i * 2 * rate, 2 * rate);
        }

        ChromaSynth.AddWhiteNoise(loud, 0.003, seed: 9);

        var baseline = ChromaCens.Compute(ToFeatures(ChromaExtractor.ExtractAll(loud, rate)));
        foreach (var gain in new[] { 0.1f, 0.01f })
        {
            var quiet = loud.Select(v => v * gain).ToArray();
            var cens = ChromaCens.Compute(ToFeatures(ChromaExtractor.ExtractAll(quiet, rate)));
            Assert.Equal(baseline.Length, cens.Length);
            for (var j = 1; j < baseline.Length - 1; j++)
            {
                Assert.True(baseline.IsValid(j) && cens.IsValid(j));
                var cos = ChromaMath.Cosine(baseline[j], cens[j]);
                Assert.True(cos > 0.999, $"增益 {gain}，第 {j} 帧余弦 {cos:F4}");
            }
        }
    }

    [Fact]
    public void CENS每一帧都是单位长度()
    {
        var f = RandomFeatures(400, seed: 5, coverage: 1.0, silence: 0);
        var cens = ChromaCens.Compute(f);
        Assert.Equal(40, cens.Length);   // 10 Hz → 1 Hz
        Assert.Equal(1.0, cens.FrameRateHz);
        for (var j = 0; j < cens.Length; j++)
        {
            Assert.True(cens.IsValid(j));
            var norm = 0.0;
            foreach (var v in cens[j]) norm += v * v;
            Assert.Equal(1.0, norm, 4);
        }
    }

    [Fact]
    public void CENS在没听到的地方无效而不是零向量()
    {
        // 未覆盖的帧不参与平均；整窗都没听到的输出帧必须标无效，否则它会以一个"不像任何东西"的向量参与比对。
        var f = RandomFeatures(400, seed: 6, coverage: 1.0, silence: 0);
        for (var k = 100; k < 250; k++) f.ClearFrame(k);

        var cens = ChromaCens.Compute(f);
        Assert.True(cens.IsValid(5));
        Assert.False(cens.IsValid(17));      // 窗 [150, 190] 整个没听到
        Assert.True(cens.IsValid(30));

        // 全是静音的一段同样无效：没有方向可言。
        var silent = new ChromaFeatures(100);
        for (var k = 0; k < 100; k++) silent.SetFrame(k, new byte[12], 10);
        Assert.All(Enumerable.Range(0, ChromaCens.Compute(silent).Length), j => Assert.False(ChromaCens.Compute(silent).IsValid(j)));
    }

    internal static ChromaFeatures ToFeatures(IReadOnlyList<ChromaFrame> frames)
    {
        var f = new ChromaFeatures(frames.Count);
        for (var k = 0; k < frames.Count; k++)
        {
            var frame = frames[k];
            f.SetFrame(k, in frame);
        }

        return f;
    }
}
