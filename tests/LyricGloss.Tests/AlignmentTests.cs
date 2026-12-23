using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Translation;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 对齐校验测试 —— 项目最重要的一组测试。
/// 只要模型返回的内容有任何异常，结果都必须是"该行没有译文"，
/// 绝不允许出现"该行显示了别行的译文"。
/// </summary>
public class AlignmentTests
{
    private static Dictionary<int, string> Requested(params int[] indices)
    {
        var result = new Dictionary<int, string>();
        foreach (var i in indices) result[i] = $"source line {i}";
        return result;
    }

    [Fact]
    public void 正常返回全部保留()
    {
        var requested = Requested(0, 1, 2);
        var raw = new Dictionary<int, string> { [0] = "译文零", [1] = "译文一", [2] = "译文二" };

        var result = TranslationPipeline.Validate(raw, requested);

        Assert.Equal(3, result.Count);
        Assert.Equal("译文一", result[1]);
    }

    [Fact]
    public void 模型多返回的行号被丢弃()
    {
        var requested = Requested(0, 1);
        // 模型自作主张多补了第 2、3 行 —— 这是错行最常见的来源。
        var raw = new Dictionary<int, string> { [0] = "零", [1] = "一", [2] = "二", [3] = "三" };

        var result = TranslationPipeline.Validate(raw, requested);

        Assert.Equal(2, result.Count);
        Assert.False(result.ContainsKey(2));
        Assert.False(result.ContainsKey(3));
    }

    [Fact]
    public void 模型漏行时缺失的键不出现而不是顺延()
    {
        var requested = Requested(0, 1, 2);
        var raw = new Dictionary<int, string> { [0] = "零", [2] = "二" };

        var result = TranslationPipeline.Validate(raw, requested);

        Assert.False(result.ContainsKey(1));
        // 关键：第 2 行拿到的必须还是第 2 行的译文，不能因为第 1 行缺失而前移。
        Assert.Equal("二", result[2]);
    }

    [Fact]
    public void 乱序返回不影响对应关系()
    {
        var requested = Requested(0, 1, 2);
        var raw = new Dictionary<int, string> { [2] = "二", [0] = "零", [1] = "一" };

        var result = TranslationPipeline.Validate(raw, requested);

        Assert.Equal("零", result[0]);
        Assert.Equal("一", result[1]);
        Assert.Equal("二", result[2]);
    }

    [Fact]
    public void 空白译文视为未翻译()
    {
        var requested = Requested(0, 1);
        var raw = new Dictionary<int, string> { [0] = "   ", [1] = "" };

        var result = TranslationPipeline.Validate(raw, requested);

        Assert.Empty(result);
    }

    [Fact]
    public void 完全无法解析时返回空而不是猜测()
    {
        var result = TranslationPipeline.Validate(new Dictionary<int, string>(), Requested(0, 1, 2));
        Assert.Empty(result);
    }
}

/// <summary>
/// 译文结果的指纹保护测试。
/// 切歌瞬间旧译文仍在内存里，必须靠指纹拦住，否则会把上一首的译文贴到这一首上。
/// </summary>
public class TranslationResultTests
{
    [Fact]
    public void 指纹匹配时正常取出译文()
    {
        var result = new TranslationResult("ABC", ["零", "一", "二"], "test");
        Assert.Equal("一", result.GetFor("ABC", 1));
    }

    [Fact]
    public void 指纹不匹配时一律返回空()
    {
        var result = new TranslationResult("ABC", ["零", "一", "二"], "test");
        Assert.Null(result.GetFor("XYZ", 1));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    [InlineData(100)]
    public void 下标越界返回空(int index)
    {
        var result = new TranslationResult("ABC", ["零", "一", "二"], "test");
        Assert.Null(result.GetFor("ABC", index));
    }

    [Fact]
    public void 空译文返回空而不是空字符串()
    {
        var result = new TranslationResult("ABC", ["零", "", "二"], "test");
        Assert.Null(result.GetFor("ABC", 1));
    }
}

/// <summary>
/// 快照平移。拖动窗口时它顶替真实采集，算错了不会报错 —— 只会让译文贴歪或当场崩。
/// </summary>
public class SnapshotTranslateTests
{
    private static LyricSnapshot Make() => new(
        [
            new LyricLine(0, "first", new System.Windows.Rect(100, 200, 300, 28), false),
            // 滚出视区的行矩形就是 Rect.Empty，而 Rect.Offset 对 Empty 会抛异常。
            new LyricLine(1, "scrolled away", System.Windows.Rect.Empty, false),
            new LyricLine(2, "third", new System.Windows.Rect(100, 260, 300, 28), false),
        ],
        new System.Windows.Rect(80, 150, 334, 466),
        DateTimeOffset.UnixEpoch,
        2);

    [Fact]
    public void 平移不会碰到滚出视区的空矩形()
    {
        // Rect.Offset(Empty) 抛 InvalidOperationException —— 不挡这一下，一拖窗口就崩。
        var moved = Make().Translate(-40, 15);

        Assert.True(moved.Lines[1].Rect.IsEmpty);
        Assert.False(moved.Lines[1].IsVisible);
    }

    [Fact]
    public void 行与面板一起挪同样的量()
    {
        var moved = Make().Translate(-40, 15);

        Assert.Equal(60, moved.Lines[0].Rect.Left);
        Assert.Equal(215, moved.Lines[0].Rect.Top);
        Assert.Equal(40, moved.PanelRect.Left);
        Assert.Equal(165, moved.PanelRect.Top);
        Assert.Equal(300, moved.Lines[0].Rect.Width);
    }

    [Fact]
    public void 指纹与高亮行在平移后不变()
    {
        // 指纹变了译文表就整份失效，屏幕上会在拖动过程中突然没有译文。
        var original = Make();
        var moved = original.Translate(-40, 15);

        Assert.Equal(original.DocFingerprint, moved.DocFingerprint);
        Assert.Equal(2, moved.CurrentIndex);
    }

    [Fact]
    public void 零位移原样返回()
    {
        var original = Make();
        Assert.Same(original, original.Translate(0, 0));
    }
}
