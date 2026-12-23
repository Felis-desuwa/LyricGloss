using LyricGloss.Core.Translation;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 跨宿主译文迁移。
///
/// 这是**唯一**一处允许把译文用到"不是它原本那份指纹"的歌词上的地方，
/// 所以它的判据必须和渲染路径那道内容校验严格一致：原文逐字相同才认。
/// 一旦这里松一格，错行就会以最难察觉的方式发生 —— 译文看着像那么回事，但对的是别的行。
/// </summary>
public class TranslationInheritanceTests
{
    private const string OldFp = "FP-MAIN";
    private const string NewFp = "FP-MINI";

    private static readonly string[] Source =
    [
        "I walked the empty street",
        "Under a borrowed sky",
        "已经是中文的一行",
        "And nothing followed me",
        "Except the sound of rain",
    ];

    private static readonly string[] Translated =
    [
        "我走过空荡的街",
        "在借来的天空下",
        "",                 // 本来就该空：判定为已是中文
        "身后空无一人",
        "只有雨声",
    ];

    private static TranslationResult Previous(IReadOnlyList<int>? missing = null) =>
        new(OldFp, [.. Translated], "Ollama", missing);

    [Fact]
    public void 只多出一行时其余全部迁移过来()
    {
        // 主窗口 58 行、迷你播放器 57 行是实测过的真实差异，这就是这个功能存在的全部理由。
        string[] mini = [.. Source, "A line only the mini player shows"];

        var result = TranslationInheritance.Inherit(Previous(), Source, NewFp, mini);

        Assert.NotNull(result);
        Assert.Equal(NewFp, result.DocFingerprint);
        Assert.Equal("我走过空荡的街", result.Lines[0]);
        Assert.Equal("只有雨声", result.Lines[4]);
        Assert.Equal(new[] { 5 }, result.MissingIndices);
        Assert.False(result.IsComplete);
    }

    [Fact]
    public void 行序被打乱也按文本对上而不是按下标()
    {
        // 按下标迁移是这个功能最容易写错的形态，而且错得很隐蔽：
        // 两边行数一样时它看起来完全正常，直到遇上一份顺序不同的排版。
        string[] shuffled = [Source[3], Source[0], Source[4]];

        var result = TranslationInheritance.Inherit(Previous(), Source, NewFp, shuffled);

        Assert.NotNull(result);
        Assert.Equal("身后空无一人", result.Lines[0]);
        Assert.Equal("我走过空荡的街", result.Lines[1]);
        Assert.Equal("只有雨声", result.Lines[2]);
    }

    [Fact]
    public void 原文差一个字就不迁移这一行()
    {
        string[] tweaked = [.. Source];
        tweaked[1] = "Under a borrowed sky.";   // 多一个句点

        var result = TranslationInheritance.Inherit(Previous(), Source, NewFp, tweaked);

        Assert.NotNull(result);
        Assert.Equal(string.Empty, result.Lines[1]);
        Assert.Contains(1, result.MissingIndices);
    }

    [Fact]
    public void 本来就该空的行迁移过来仍然不算缺失()
    {
        // 「已是中文」的行译文为空是**正确结论**，不是失败。
        // 把它当成缺失会让每次换宿主都为它多发一次补译请求，永远补不出东西来。
        var result = TranslationInheritance.Inherit(Previous(), Source, NewFp, Source);

        Assert.NotNull(result);
        Assert.Equal(string.Empty, result.Lines[2]);
        Assert.Empty(result.MissingIndices);
        Assert.True(result.IsComplete);
    }

    [Fact]
    public void 旧译文里缺的行不会被迁移成已完成()
    {
        // 上一份因为网络抖动没译出第 3 行。迁移不能把这个缺失状态抹掉 ——
        // 抹掉之后它会以"空译文"的姿态写进缓存，从此再也没有人会去补。
        var result = TranslationInheritance.Inherit(Previous([3]), Source, NewFp, Source);

        Assert.NotNull(result);
        Assert.Equal(string.Empty, result.Lines[3]);
        Assert.Contains(3, result.MissingIndices);
    }

    [Fact]
    public void 换了一首歌不会因为共用一句语气词就迁移()
    {
        var previous = new TranslationResult(
            OldFp, ["哦哦哦", "第一句", "第二句", "第三句", "第四句"], "Ollama");
        string[] oldSource = ["Oh oh oh", "a", "b", "c", "d"];
        string[] another = ["Oh oh oh", "w", "x", "y", "z"];

        Assert.Null(TranslationInheritance.Inherit(previous, oldSource, NewFp, another));
    }

    [Fact]
    public void 译文数组与原文数组不等长时拒绝迁移()
    {
        // 长度对不上说明调用方的内部状态已经错乱，这时候按下标取原文本身就是错位的。
        var previous = new TranslationResult(OldFp, ["一", "二"], "Ollama");

        Assert.Null(TranslationInheritance.Inherit(previous, Source, NewFp, Source));
    }

    [Fact]
    public void 指纹相同时不迁移()
    {
        // 同指纹走正常路径即可；走到这里说明调用方判断有误，不该悄悄兜住。
        Assert.Null(TranslationInheritance.Inherit(Previous(), Source, OldFp, Source));
    }

    [Fact]
    public void 迁移不计入token用量()
    {
        // 一个 token 都没花。计进去会让「翻译用量」面板凭空多出费用，
        // 而用户看到的是"我什么都没做，账单在涨"。
        var previous = new TranslationResult(
            OldFp, [.. Translated], "Ollama", null, new TokenUsage(1000, 500));

        var result = TranslationInheritance.Inherit(previous, Source, NewFp, Source);

        Assert.NotNull(result);
        Assert.Equal(TokenUsage.None, result.Usage);
    }
}
