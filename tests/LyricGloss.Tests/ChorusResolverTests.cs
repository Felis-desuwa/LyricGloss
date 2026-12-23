using LyricGloss.Core.Lyrics;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 副歌按谁的算（<see cref="ChorusResolver"/>）：Apple 标注 → 文本（+段落吸附）→ 补强。
///
/// 这里的错全是「亮错了、没人报错」那一类：PreChorus 跟着亮、整首只标 Verse 的被当成「有标注但没有副歌」
/// 于是一句都不亮、吸附把块挪出了它该在的段落、补强的口子接上之后把 Apple 的标注也盖掉了。
/// </summary>
public class ChorusResolverTests
{
    private static SongStructure Structure(SongPart[] parts, int[] sections) =>
        new("FP", parts, sections, Fill(parts.Length, -1), Fill(parts.Length, -1), TtmlTiming.None, SongStructure.AppleTtmlSource);

    private static long[] Fill(int n, long value)
    {
        var a = new long[n];
        Array.Fill(a, value);
        return a;
    }

    private static string[] Tokens(int n, string prefix = "tok") =>
        [.. Enumerable.Range(0, n).Select(i => $"{prefix} {i}")];

    /// <summary>12 行、三段各 4 行。</summary>
    private static readonly int[] Sections12 = [0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2];

    private static ChorusMap Marks(params int[] indices)
    {
        var marks = new bool[12];
        foreach (var i in indices) marks[i] = true;
        return ChorusMap.FromMarks(marks, ChorusReason.NoRepeat, 12, blockLength: 4, fixedCount: 4, occurrences: 2);
    }

    [Fact]
    public void 有Chorus标注时按标注而且不算PreChorus()
    {
        var parts = new[]
        {
            SongPart.Verse, SongPart.Verse, SongPart.PreChorus, SongPart.Chorus, SongPart.Chorus,
            SongPart.Verse, SongPart.Verse, SongPart.PreChorus, SongPart.Chorus, SongPart.Chorus,
        };
        var structure = Structure(parts, [0, 0, 1, 2, 2, 3, 3, 4, 5, 5]);
        var detections = 0;

        var result = ChorusResolver.Resolve("FP", Tokens(10), structure, lines =>
        {
            detections++;
            return ChorusDetector.Detect(lines);
        });

        Assert.Equal(ChorusBasis.AppleLabels, result.Basis);
        Assert.Equal([3, 4, 8, 9], result.Map.MarkedIndices());
        Assert.Equal(ChorusReason.Found, result.Map.Reason);
        Assert.Equal(2, result.Map.Occurrences);   // 诊断里「出现」= Chorus 段数
        Assert.Equal(0, detections);               // 有标注时连文本检测器都不跑
    }

    /// <summary>
    /// 整首只标 Verse 的（本机 30 份）等于没标：交给文本检测器。要是当成「有标注、没有副歌」，这些歌就一句都不亮了。
    /// </summary>
    [Fact]
    public void 只标Verse的等于没标()
    {
        var parts = Enumerable.Repeat(SongPart.Verse, 12).ToArray();
        var detections = 0;

        var result = ChorusResolver.Resolve("FP", Tokens(12), Structure(parts, Sections12), lines =>
        {
            detections++;
            return Marks(4, 5, 6, 7);
        }, snap: false);

        Assert.Equal(ChorusBasis.Text, result.Basis);
        Assert.Equal(1, detections);
        Assert.Equal([4, 5, 6, 7], result.Map.MarkedIndices());
    }

    /// <summary>结构的行数与歌词对不上：当没有结构（宁可退回文本，也不按一张对不齐的表亮）。</summary>
    [Fact]
    public void 结构行数对不上就当没有()
    {
        var parts = Enumerable.Repeat(SongPart.Chorus, 11).ToArray();
        var result = ChorusResolver.Resolve(
            "FP", Tokens(12), Structure(parts, new int[11]), _ => Marks(4, 5, 6, 7));

        Assert.Equal(ChorusBasis.Text, result.Basis);
        Assert.Equal([4, 5, 6, 7], result.Map.MarkedIndices());
    }

    /// <summary>文本检测器的块起点晚了一行（截前缀截多了）：吸附往前补到这一段的开头。</summary>
    [Fact]
    public void 吸附补上被截掉的段首()
    {
        var snapped = ChorusResolver.SnapToSections(Marks(5, 6, 7), Sections12, 2);

        Assert.Equal([4, 5, 6, 7], snapped.MarkedIndices());
        Assert.Equal(4, snapped.BlockLength);   // 诊断数字照抄原表
    }

    /// <summary>块的尾巴溢进了下一段一行：吸附收回到这一段的末尾。</summary>
    [Fact]
    public void 吸附去掉溢到下一段的尾巴()
    {
        var snapped = ChorusResolver.SnapToSections(Marks(4, 5, 6, 7, 8), Sections12, 2);

        Assert.Equal([4, 5, 6, 7], snapped.MarkedIndices());
    }

    /// <summary>离边界超过容差就不挪：那不是「边没对齐」，是块本身认错了，吸附只会把错放大。</summary>
    [Fact]
    public void 离边界太远不挪()
    {
        int[] sections = [0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1];
        var snapped = ChorusResolver.SnapToSections(Marks(3, 4, 5, 6, 7), sections, 2);

        Assert.Equal([3, 4, 5, 6, 7], snapped.MarkedIndices());
    }

    /// <summary>块只挪边、不消失：整块落在一段末尾、没有跨段时，不因为「离下一段开头近」就被收没了。</summary>
    [Fact]
    public void 吸附不会把块整个吸没()
    {
        var snapped = ChorusResolver.SnapToSections(Marks(7), Sections12, 2);

        Assert.Equal([7], snapped.MarkedIndices());
    }

    [Fact]
    public void 吸附不标空行()
    {
        var lines = Tokens(12);
        lines[4] = "  ";
        var snapped = ChorusResolver.SnapToSections(Marks(5, 6, 7), Sections12, 2, lines);

        Assert.Equal([5, 6, 7], snapped.MarkedIndices());
    }

    /// <summary>
    /// 有结构、没有 Chorus 标注时，<see cref="ChorusResolver.SnapUnlabeled"/> 决定走不走吸附；日志里的依据跟着变。
    /// 没有结构时永远是纯文本。
    /// </summary>
    [Fact]
    public void 没有标注但有段落时依据是文本加吸附()
    {
        var parts = new SongPart[12];
        var withStructure = ChorusResolver.Resolve("FP", Tokens(12), Structure(parts, Sections12), _ => Marks(5, 6, 7), snap: true);
        var without = ChorusResolver.Resolve("FP", Tokens(12), null, _ => Marks(5, 6, 7), snap: true);

        Assert.Equal(ChorusBasis.TextSnapped, withStructure.Basis);
        Assert.Equal([4, 5, 6, 7], withStructure.Map.MarkedIndices());
        Assert.Equal(ChorusBasis.Text, without.Basis);
        Assert.Equal([5, 6, 7], without.Map.MarkedIndices());
        Assert.Equal("文本+段落吸附", ChorusResolver.Describe(withStructure.Basis));
        Assert.Equal("苹果标注", ChorusResolver.Describe(ChorusBasis.AppleLabels));
        Assert.Equal("文本", ChorusResolver.Describe(ChorusBasis.Text));
    }

    private sealed class FakeAugmenter(Func<ChorusAugmentInput, bool[]?> augment) : IChorusAugmenter
    {
        public int Calls;

        public long StampFor(string fingerprint) => 7;

        public bool[]? Augment(in ChorusAugmentInput input)
        {
            Calls++;
            return augment(input);
        }
    }

    /// <summary>
    /// 补强（留给音频那条路）只作用在文本的结果上：有 Apple 标注时标注说了算，补强根本不被调用。
    /// 返回的标记生效（空行照样清掉），长度不对的当作没补强。
    /// </summary>
    [Fact]
    public void 补强只接在文本那条路上()
    {
        var augmenter = new FakeAugmenter(input =>
        {
            var flags = ChorusEvaluation.Marks(input.Current);
            flags[0] = true;
            flags[1] = true;
            return flags;
        });

        var labels = new SongPart[12];
        labels[8] = SongPart.Chorus;
        var labeled = ChorusResolver.Resolve("FP", Tokens(12), Structure(labels, Sections12), _ => Marks(4), augmenter);
        Assert.Equal(0, augmenter.Calls);
        Assert.False(labeled.Augmented);

        var lines = Tokens(12);
        lines[1] = string.Empty;
        var text = ChorusResolver.Resolve("FP", lines, null, _ => Marks(4, 5, 6, 7), augmenter);
        Assert.Equal(1, augmenter.Calls);
        Assert.True(text.Augmented);
        Assert.Equal([0, 4, 5, 6, 7], text.Map.MarkedIndices());   // 第 1 行是空行，补强也标不上

        var wrongLength = new FakeAugmenter(_ => new bool[3]);
        var ignored = ChorusResolver.Resolve("FP", Tokens(12), null, _ => Marks(4, 5, 6, 7), wrongLength);
        Assert.False(ignored.Augmented);
        Assert.Equal([4, 5, 6, 7], ignored.Map.MarkedIndices());
    }

    [Fact]
    public void 默认不补强()
    {
        Assert.Equal(0, NoChorusAugmentation.Instance.StampFor("FP"));
        var result = ChorusResolver.Resolve("FP", Tokens(12), null, _ => Marks(4, 5, 6, 7), NoChorusAugmentation.Instance);
        Assert.False(result.Augmented);
    }
}
