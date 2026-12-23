using LyricGloss.Core.Translation;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 语言判定测试。测试数据全部是自造的短句，不使用任何真实歌词。
/// </summary>
public class LanguageDetectTests
{
    [Fact]
    public void 纯中文行判定为无需翻译()
    {
        var lines = new[] { "今天天气很好", "我们一起走吧" };
        var result = LanguageDetect.Analyze(lines);
        Assert.All(result, d => Assert.Equal(LineDisposition.AlreadyChinese, d));
    }

    [Fact]
    public void 含假名的行需要翻译()
    {
        var lines = new[] { "きみのこと", "だいすき" };
        var result = LanguageDetect.Analyze(lines);
        Assert.All(result, d => Assert.Equal(LineDisposition.Translate, d));
    }

    /// <summary>
    /// 这是最关键的一条：日文歌里的整行汉字，字符集与中文完全相同。
    /// 判定必须按整首歌来做 —— 只要全曲出现过假名，纯汉字行也算日文。
    /// </summary>
    [Fact]
    public void 日文歌中的纯汉字行不得被误判为中文()
    {
        var lines = new[] { "きみ", "感傷", "形骸", "永遠" };
        var result = LanguageDetect.Analyze(lines);
        Assert.All(result, d => Assert.Equal(LineDisposition.Translate, d));
    }

    [Fact]
    public void 中文歌中的纯汉字行判定为中文()
    {
        var lines = new[] { "感伤", "形骸", "永远" };
        var result = LanguageDetect.Analyze(lines);
        Assert.All(result, d => Assert.Equal(LineDisposition.AlreadyChinese, d));
    }

    [Fact]
    public void 韩文行需要翻译()
    {
        var lines = new[] { "안녕하세요", "사랑해" };
        var result = LanguageDetect.Analyze(lines);
        Assert.All(result, d => Assert.Equal(LineDisposition.Translate, d));
    }

    [Fact]
    public void 英文行需要翻译()
    {
        var lines = new[] { "walking down the empty street", "counting every step" };
        var result = LanguageDetect.Analyze(lines);
        Assert.All(result, d => Assert.Equal(LineDisposition.Translate, d));
    }

    [Theory]
    [InlineData("oh oh oh")]
    [InlineData("La la la")]
    [InlineData("Ooooh, ahhh")]
    [InlineData("na na na na")]
    [InlineData("yeah yeah")]
    public void 纯语气词行不翻译(string line)
    {
        var result = LanguageDetect.Analyze([line]);
        Assert.Equal(LineDisposition.NoContent, result[0]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("...")]
    [InlineData("♪")]
    [InlineData("- - -")]
    public void 空行与纯符号行不翻译(string line)
    {
        var result = LanguageDetect.Analyze([line]);
        Assert.Equal(LineDisposition.NoContent, result[0]);
    }

    [Fact]
    public void 语气词与实词混排的行仍需翻译()
    {
        var result = LanguageDetect.Analyze(["oh I remember"]);
        Assert.Equal(LineDisposition.Translate, result[0]);
    }

    [Fact]
    public void 中英混排且以中文为主判定为中文()
    {
        var result = LanguageDetect.Analyze(["这是一个 test 测试句子"]);
        Assert.Equal(LineDisposition.AlreadyChinese, result[0]);
    }

    [Fact]
    public void 结果长度始终与输入一致()
    {
        var lines = new[] { "a", "", "中文", "きみ", "oh" };
        var result = LanguageDetect.Analyze(lines);
        Assert.Equal(lines.Length, result.Length);
    }
}
