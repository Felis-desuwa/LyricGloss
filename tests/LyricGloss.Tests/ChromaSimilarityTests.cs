using LyricGloss.Core.Audio;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 转调不变的段相似度。它是副歌补标的音频门：选错移调、容不下一点速度差、把没听到的地方当成"不像"，
/// 都会让该补的补不上 —— 而"少补"从外面看不出任何异常。
/// </summary>
public class ChromaSimilarityTests
{
    private static readonly int[][] Progression = [ChromaSynth.CMajor, ChromaSynth.AMinor, ChromaSynth.FMajor, ChromaSynth.GMajor];

    /// <summary>把若干段和弦进行（每个和弦 <paramref name="framesPerChord"/> 帧）依次写进一份特征。</summary>
    private static ChromaFeatures Build(params (int[][] Chords, int FramesPerChord, int Transpose)[] parts)
    {
        var random = new Random(42);
        var total = parts.Sum(p => p.Chords.Length * p.FramesPerChord);
        var f = new ChromaFeatures(total);
        Span<byte> chroma = stackalloc byte[12];
        var k = 0;
        foreach (var (chords, per, transpose) in parts)
        {
            foreach (var chord in chords)
            {
                for (var i = 0; i < per; i++)
                {
                    ChromaSynth.SyntheticFrame(chord, transpose, 0.2, random, chroma);
                    f.SetFrame(k++, chroma, 150);
                }
            }
        }

        return f;
    }

    [Fact]
    public void 同一段和弦进行几乎完全相似()
    {
        var f = Build((Progression, 10, 0), (Progression, 10, 0));
        var seq = ChromaSequence.From(f);
        var m = ChromaSimilarity.Compare(seq, 0, 40, 40, 40);
        Assert.True(m.Known);
        Assert.Equal(0, m.Shift);
        Assert.True(m.Similarity > 0.95, $"{m.Similarity:F3}");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(11)]
    public void 转调之后挑出对的移调(int transpose)
    {
        // 日系歌最后一遍副歌升调很常见（周榜前 20 单曲 10.3%）。第二段比第一段高 transpose 个半音。
        var f = Build((Progression, 10, 0), (Progression, 10, transpose));
        var seq = ChromaSequence.From(f);
        var perShift = new double[12];
        var m = ChromaSimilarity.Compare(seq, 0, 40, 40, 40, perShift);

        Assert.True(m.Known);
        Assert.Equal(transpose, m.Shift);
        Assert.True(m.Similarity > 0.95, $"{m.Similarity:F3}");

        // 不移调时远没这么像 —— 否则上面那条对移调就不敏感了。
        Assert.True(perShift[0] < m.Similarity - 0.15, $"不移调 {perShift[0]:F3}，移调 {m.Similarity:F3}");
    }

    [Fact]
    public void 不同的和弦进行明显不像()
    {
        int[][] other = [[62, 65, 69], [64, 67, 71], [61, 64, 68], [66, 70, 73]];   // Dm Em C#m F#
        var f = Build((Progression, 10, 0), (other, 10, 0));
        var seq = ChromaSequence.From(f);
        var same = ChromaSimilarity.Compare(seq, 0, 20, 0, 20);   // 自己跟自己（下面拿来当标尺）
        var diff = ChromaSimilarity.Compare(seq, 0, 40, 40, 40);
        Assert.True(diff.Known);
        Assert.True(diff.Similarity < same.Similarity - 0.2, $"不同 {diff.Similarity:F3}");
    }

    [Fact]
    public void 百分之八的速度差仍然很像()
    {
        // 同一副歌两次出现的行时长逐行相对误差中位 0.06；DTW 带宽 ±10% 要容得下。
        var f = Build((Progression, 12, 0), (Progression, 11, 0));
        var seq = ChromaSequence.From(f);
        var m = ChromaSimilarity.Compare(seq, 0, 48, 48, 44);
        Assert.True(m.Known);
        Assert.True(m.Similarity > 0.93, $"{m.Similarity:F3}");
    }

    [Fact]
    public void 没听到的段说不知道而不是不像()
    {
        var f = Build((Progression, 10, 0), (Progression, 10, 0));
        for (var k = 45; k < 60; k++) f.ClearFrame(k);    // 第二段少了 15/40 帧
        var seq = ChromaSequence.From(f);

        var perShift = new double[12];
        Array.Fill(perShift, 0.7);
        var m = ChromaSimilarity.Compare(seq, 0, 40, 40, 40, perShift);
        Assert.False(m.Known);
        Assert.All(perShift, v => Assert.Equal(0, v));

        // 洞在 10% 以内时照常比，而且洞本身不把相似度拉到"不像"。
        var g = Build((Progression, 10, 0), (Progression, 10, 0));
        for (var k = 50; k < 53; k++) g.ClearFrame(k);
        var m2 = ChromaSimilarity.Compare(ChromaSequence.From(g), 0, 40, 40, 40);
        Assert.True(m2.Known);
        Assert.True(m2.Similarity > 0.9, $"{m2.Similarity:F3}");
    }

    [Fact]
    public void 几乎全是静音的段说不知道()
    {
        var f = new ChromaFeatures(80);
        var random = new Random(1);
        Span<byte> chroma = stackalloc byte[12];
        for (var k = 0; k < 40; k++)
        {
            ChromaSynth.SyntheticFrame(ChromaSynth.CMajor, 0, 0.2, random, chroma);
            f.SetFrame(k, chroma, 150);
        }

        for (var k = 40; k < 80; k++) f.SetFrame(k, new byte[12], 5);   // 听到了，但是静音
        var m = ChromaSimilarity.Compare(ChromaSequence.From(f), 0, 40, 40, 40);
        Assert.False(m.Known);
    }

    [Fact]
    public void 太短的段说不知道()
    {
        var f = Build((Progression, 10, 0));
        var seq = ChromaSequence.From(f);
        Assert.False(ChromaSimilarity.Compare(seq, 0, 2, 10, 2).Known);
        Assert.False(ChromaSimilarity.Compare(seq, 30, 20, 0, 20).Known);   // 越界
    }

    [Fact]
    public void 相似度落在零到一之间且对自己是一()
    {
        var f = Build((Progression, 10, 0));
        var seq = ChromaSequence.From(f);
        var self = ChromaSimilarity.Compare(seq, 0, 40, 0, 40);
        Assert.Equal(1.0, self.Similarity, 6);
        Assert.Equal(0, self.Shift);
    }
}
