using LyricGloss.Core.Lyrics;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 副歌评估这把尺子本身（<see cref="ChorusEvaluation"/> / <see cref="ChorusScoreCard"/>）。
///
/// 尺子错了比检测器错了更糟：检测器错了会被尺子量出来，尺子错了会让一个更差的变体「过闸」上线。
/// 全部用合成数据 —— 真实数据只在 <c>UiaProbe --chorus-eval</c> 里读，而且只打印数字。
/// </summary>
public class ChorusEvaluationTests
{
    private static SongStructure Gold(SongPart[] parts, int[] sections) =>
        new("FP", parts, sections, new long[parts.Length], new long[parts.Length], TtmlTiming.Line, SongStructure.AppleTtmlSource);

    private static readonly SongPart V = SongPart.Verse;
    private static readonly SongPart C = SongPart.Chorus;
    private static readonly SongPart O = SongPart.Outro;

    [Fact]
    public void 行级计数与检出首数()
    {
        var gold = Gold([V, V, C, C, V, C, C, O], [0, 0, 1, 1, 2, 3, 3, 4]);
        var card = new ChorusScoreCard();

        card.Add([false, true, true, true, false, false, true, true], gold);
        card.Add(new bool[8], gold);

        Assert.Equal(2, card.Songs);
        Assert.Equal(1, card.Detected);
        Assert.Equal(3, card.TruePositives);    // 2, 3, 6
        Assert.Equal(2, card.FalsePositives);   // 1, 7(Outro)
        Assert.Equal(1 + 4, card.FalseNegatives);   // 第一首漏 5；第二首四行全漏
        Assert.Equal(0.6, card.Precision, 6);
        Assert.Equal(3.0 / 8, card.Recall, 6);
        Assert.Equal(2 * 0.6 * 0.375 / (0.6 + 0.375), card.F1, 6);
    }

    /// <summary>去掉 Outro：Outro 行既不算对也不算错（结尾反复唱副歌句是常态）。对齐统计不受影响。</summary>
    [Fact]
    public void 去掉Outro时Outro行不计分()
    {
        var gold = Gold([V, C, C, O, O], [0, 1, 1, 2, 2]);
        var strict = new ChorusScoreCard();
        var noOutro = new ChorusScoreCard();
        bool[] predicted = [false, true, true, true, true];

        strict.Add(predicted, gold);
        noOutro.Add(predicted, gold, excludeOutro: true);

        Assert.Equal(2, strict.FalsePositives);
        Assert.Equal(0, noOutro.FalsePositives);
        Assert.Equal(2, noOutro.Excluded);
        Assert.Equal(1.0, noOutro.Precision);
        Assert.Equal(strict.Segments, noOutro.Segments);
        Assert.Equal(strict.BothAligned, noOutro.BothAligned);
    }

    /// <summary>与探查脚本同一个判据：第 0 行永远是段首，最后一行永远是段尾。</summary>
    [Fact]
    public void 块与段落边界的对齐()
    {
        int[] sections = [0, 0, 1, 1, 1, 2, 2, 3];
        bool[] marks = [true, true, false, true, true, true, false, true];

        var (segments, start, end, both) = ChorusEvaluation.Alignment(marks, sections);

        // 块 [0,1]：两端对齐；块 [3,5]：起点在段中间、终点在段 2 中间（第 6 行还是段 2）；块 [7]：两端对齐。
        Assert.Equal(3, segments);
        Assert.Equal(2, start);
        Assert.Equal(2, end);
        Assert.Equal(2, both);
    }

    [Fact]
    public void 没有标记时各项都是零不除零()
    {
        var card = new ChorusScoreCard();
        Assert.Equal(0, card.Precision);
        Assert.Equal(0, card.Recall);
        Assert.Equal(0, card.F1);
        Assert.Equal(0, card.BothAlignedRate);
    }

    /// <summary>
    /// 吸附的上线闸三条缺一不可。只看「对齐变好」的话，一个把块并成一大块、精确率掉了的变体也能过；
    /// 只看占比的话，把块删掉几个也能「提高」它 —— 所以还要个数不少于原来。
    /// </summary>
    [Fact]
    public void 吸附的闸三条缺一不可()
    {
        var gold = Gold([V, V, C, C, C, C, V, V, C, C, C, C], [0, 0, 1, 1, 1, 1, 2, 2, 3, 3, 3, 3]);
        ChorusScoreCard Card(params bool[][] songs)
        {
            var card = new ChorusScoreCard();
            foreach (var song in songs) card.Add(song, gold);
            return card;
        }

        bool[] B(string s) => [.. s.Select(c => c == '1')];

        // 纯文本：起点都晚一行。
        var text = Card(B("000111000111"));
        // 吸附：两个块都补到段首 —— 精确率不降、召回升、两端对齐 0/2 → 2/2。
        Assert.True(ChorusEvaluation.PassesSnapGate(text, Card(B("001111001111"))));
        // 召回升了、对齐也好了，但多标了主歌：精确率降 —— 不过。
        Assert.False(ChorusEvaluation.PassesSnapGate(text, Card(B("111111001111"))));
        // 对齐好了但召回降了 —— 不过。
        Assert.False(ChorusEvaluation.PassesSnapGate(text, Card(B("000000001111"))));
        // 精确率、召回都没变，对齐也没变好 —— 不过。
        Assert.False(ChorusEvaluation.PassesSnapGate(text, Card(B("000111000111"))));
    }
}
