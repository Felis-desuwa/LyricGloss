using LyricGloss.Core.Audio;
using LyricGloss.Core.Lyrics;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// G0 / G1 的门槛（AUC ≥ 0.85、精确率 ≥ 90%、两次收听余弦中位 ≥ 0.9、偏移抖动 ≤ 0.2 s）
/// 靠这几个函数算。算错了不会报错，只会让一个本该"停手"的实验被判成"通过"。
/// </summary>
public class StructureEvalTests
{
    [Fact]
    public void AUC完全分开是一完全颠倒是零()
    {
        Assert.Equal(1.0, StructureEval.Auc([0.9, 0.8, 0.95], [0.1, 0.2, 0.3, 0.4]));
        Assert.Equal(0.0, StructureEval.Auc([0.1, 0.2], [0.8, 0.9]));
    }

    [Fact]
    public void AUC的平局算半个()
    {
        // 相似度量化之后大量相等。平局不按半个算，AUC 会随排序的稳定性偏高或偏低。
        Assert.Equal(0.5, StructureEval.Auc([0.5, 0.5], [0.5, 0.5, 0.5]));

        // 手算：正例 {0.3, 0.6, 0.6}，负例 {0.2, 0.6}。
        // 0.3 胜 0.2、负 0.6 → 1；两个 0.6 各胜 0.2、平 0.6 → 1.5 + 1.5；共 4 / 6。
        Assert.Equal(4.0 / 6, StructureEval.Auc([0.3, 0.6, 0.6], [0.2, 0.6]), 12);
    }

    [Fact]
    public void AUC任一组为空是NaN()
    {
        Assert.True(double.IsNaN(StructureEval.Auc([], [0.1])));
        Assert.True(double.IsNaN(StructureEval.Auc([0.1], [])));
    }

    [Fact]
    public void 行级精确率召回率与F值()
    {
        bool[] predicted = [true, true, false, false, true, false];
        bool[] truth = [true, false, true, false, true, false];
        var s = StructureEval.ScoreLines(predicted, truth);
        Assert.Equal(new LineScore(2, 1, 1, 2), s);
        Assert.Equal(2.0 / 3, s.Precision, 12);
        Assert.Equal(2.0 / 3, s.Recall, 12);
        Assert.Equal(2.0 / 3, s.F1, 12);
    }

    [Fact]
    public void 一行都没标时精确率是NaN而不是一或零()
    {
        // 按歌平均时，把"没标"记成精确率 1 会把平均抬高，记成 0 会压低 —— 都是悄悄的偏差。
        var s = StructureEval.ScoreLines([false, false], [true, false]);
        Assert.True(double.IsNaN(s.Precision));
        Assert.Equal(0.0, s.Recall);
        Assert.True(double.IsNaN(s.F1));
    }

    [Fact]
    public void 多首歌的计数可以相加做微平均()
    {
        var a = StructureEval.ScoreLines([true, false], [true, true]);
        var b = StructureEval.ScoreLines([true, true], [false, true]);
        var total = a + b;
        Assert.Equal(new LineScore(2, 1, 1, 0), total);
        Assert.Equal(2.0 / 3, total.Precision, 12);
    }

    [Fact]
    public void 分位数按线性插值()
    {
        double[] values = [5, 1, 3, 2, 4];
        Assert.Equal(1, StructureEval.Percentile(values, 0));
        Assert.Equal(3, StructureEval.Percentile(values, 50));
        Assert.Equal(5, StructureEval.Percentile(values, 100));
        Assert.Equal(1.4, StructureEval.Percentile(values, 10), 12);    // 位置 0.4
        Assert.Equal(4.8, StructureEval.Percentile(values, 95), 12);    // 位置 3.8
        Assert.True(double.IsNaN(StructureEval.Percentile([], 50)));
        Assert.Equal([5, 1, 3, 2, 4], values);   // 不改动输入
    }

    private static ChromaFeatures Listen(int frames, int shift, int seed, double noise)
    {
        // 一串随机和弦（每个 8 帧）；shift > 0 表示这次收听的曲目位置晚了 shift 帧。
        var chords = new Random(1234);
        var progression = Enumerable.Range(0, (frames / 8) + 2)
            .Select(_ => new[] { chords.Next(48, 72), 0, 0 }).Select(c => new[] { c[0], c[0] + 4, c[0] + 7 }).ToArray();
        var random = new Random(seed);
        var f = new ChromaFeatures(frames);
        Span<byte> chroma = stackalloc byte[12];
        for (var k = 0; k < frames; k++)
        {
            var source = k - shift;
            if (source < 0) continue;
            ChromaSynth.SyntheticFrame(progression[source / 8], 0, noise, random, chroma);
            f.SetFrame(k, chroma, 150);
        }

        return f;
    }

    [Fact]
    public void 两次收听的偏移与对齐后的余弦()
    {
        var a = Listen(1200, 0, seed: 1, noise: 0.2);
        var b = Listen(1200, 3, seed: 2, noise: 0.2);     // 晚了 3 帧 = 300 ms
        var c = StructureEval.Consistency(a, b);

        Assert.True(c.Known);
        Assert.Equal(3, c.OffsetFrames);
        Assert.Equal(300, c.OffsetMs);
        Assert.True(c.MedianCosine > 0.9, $"{c.MedianCosine:F3}");
        Assert.Equal(0, c.OffsetSpreadFrames);
        Assert.Equal(6, c.WindowCount);

        // 按这个偏移合并，两次收听就对上了。
        var merged = ChromaFeatures.Merge(a, b, -c.OffsetFrames);
        Assert.Equal(0, StructureEval.Consistency(a, merged).OffsetFrames);
    }

    [Fact]
    public void 中途漂移会出现在偏移极差里()
    {
        // 前半首准、后半首晚了 4 帧：整体偏移只报一个数，分窗的极差把漂移暴露出来。
        var a = Listen(1200, 0, seed: 1, noise: 0.2);
        var early = Listen(1200, 0, seed: 3, noise: 0.2);
        var late = Listen(1200, 4, seed: 3, noise: 0.2);
        var b = new ChromaFeatures(1200);
        for (var k = 0; k < 1200; k++)
        {
            var src = k < 600 ? early : late;
            if (src.IsCovered(k)) b.SetFrame(k, src.GetChroma(k), src.GetLoudness(k));
        }

        var c = StructureEval.Consistency(a, b);
        Assert.Equal(4, c.OffsetSpreadFrames);
    }

    [Fact]
    public void 重叠太少时说不知道()
    {
        var a = Listen(60, 0, seed: 1, noise: 0.2);
        var b = Listen(60, 0, seed: 2, noise: 0.2);
        Assert.False(StructureEval.Consistency(a, b).Known);    // 默认至少 100 帧重叠
    }
}
