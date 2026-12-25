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

    /// <summary>
    /// 中文歌里夹一两行带假名区字符的：人名里的「・」、拖长音的「ー」、一句「你の名字」。
    /// 原来一个字符就让整首汉字行都送出去翻译，模型照提示词全回空串，用户看到的是「翻译失败、换个模型」。
    /// </summary>
    [Theory]
    [InlineData("约翰・史密斯说", LineDisposition.AlreadyChinese)]
    [InlineData("啦ー啦ー我在唱", LineDisposition.AlreadyChinese)]
    [InlineData("啦ーーーー", LineDisposition.AlreadyChinese)]
    [InlineData("你の名字叫什么", LineDisposition.Translate)]   // 只送这一行
    public void 中文歌夹一行带假名区字符的_不当成日文歌(string odd, LineDisposition expected)
    {
        var lines = Enumerable.Range(0, 20).Select(i => i == 7 ? odd : $"今天走过第{(char)('一' + i)}条街").ToArray();
        var result = LanguageDetect.Analyze(lines);

        Assert.Equal(expected, result[7]);
        Assert.All(result.Where((_, i) => i != 7), d => Assert.Equal(LineDisposition.AlreadyChinese, d));
    }

    [Fact]
    public void 大半是英文的日文歌_纯汉字行仍算日文()
    {
        // 比的是有汉字或假名的行，不是总行数：拿总行数当分母的话这首的「永遠」会被当成中文。
        string[] lines = [.. Enumerable.Repeat("walking down the empty street", 30), "きみのこと", "永遠"];
        Assert.Equal(LineDisposition.Translate, LanguageDetect.Analyze(lines)[^1]);
    }

    [Fact]
    public void 只有长音号的一行没有要翻的()
    {
        Assert.Equal(LineDisposition.NoContent, LanguageDetect.Analyze(["ーーー", "きみ"])[0]);
        Assert.Equal(LineDisposition.Translate, LanguageDetect.Analyze(["ｱｲｼﾃﾙ"])[0]);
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
