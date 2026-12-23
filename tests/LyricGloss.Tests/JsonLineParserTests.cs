using LyricGloss.Core.Translation;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>模型返回文本的清洗与解析。真实模型的输出远比理想情况脏。</summary>
public class JsonLineParserTests
{
    [Fact]
    public void 解析标准JSON对象()
    {
        var result = JsonLineParser.Parse("""{"0":"零","1":"一"}""");
        Assert.Equal(2, result.Count);
        Assert.Equal("零", result[0]);
    }

    [Fact]
    public void 剥离代码围栏()
    {
        var result = JsonLineParser.Parse("```json\n{\"0\":\"零\"}\n```");
        Assert.Equal("零", result[0]);
    }

    [Fact]
    public void 剥离推理模型的思考块()
    {
        var raw = "<think>让我先分析一下这首歌的情绪……</think>\n{\"0\":\"零\"}";
        var result = JsonLineParser.Parse(raw);
        Assert.Single(result);
        Assert.Equal("零", result[0]);
    }

    [Fact]
    public void 剥离前言与后记()
    {
        var raw = "好的，这是翻译结果：\n{\"0\":\"零\"}\n希望对你有帮助！";
        var result = JsonLineParser.Parse(raw);
        Assert.Equal("零", result[0]);
    }

    [Fact]
    public void 数组包装的译文取第一个字符串()
    {
        var result = JsonLineParser.Parse("""{"0":["零"]}""");
        Assert.Equal("零", result[0]);
    }

    [Fact]
    public void null值视为空译文()
    {
        var result = JsonLineParser.Parse("""{"0":null}""");
        Assert.Equal(string.Empty, result[0]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("这根本不是 JSON")]
    [InlineData("{ 残缺的")]
    [InlineData("""["数组","不是对象"]""")]
    public void 无法解析时返回空字典(string raw)
    {
        Assert.Empty(JsonLineParser.Parse(raw));
    }

    [Fact]
    public void 非数字键被忽略()
    {
        var result = JsonLineParser.Parse("""{"0":"零","note":"我加了点说明"}""");
        Assert.Single(result);
        Assert.True(result.ContainsKey(0));
    }
}
