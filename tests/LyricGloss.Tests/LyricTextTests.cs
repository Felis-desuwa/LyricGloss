using LyricGloss.Core.Lyrics;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>「是不是同一句」的判据。放宽了，副歌检测会把两句不同的话认成重复、封面会挂到别的歌上。</summary>
public class LyricTextTests
{
    [Theory]
    [InlineData("Hello, World!", "helloworld")]
    [InlineData("ＡＢＣ　１２３", "abc123")]
    [InlineData("君と、僕の  夜", "君と僕の夜")]
    [InlineData("「ずっと」ー", "ずっとー")]
    public void 规范化只去掉标点空格全半角和大小写(string input, string expected) =>
        Assert.Equal(expected, LyricText.Normalize(input));

    [Fact]
    public void 差一个字就不是同一句() =>
        Assert.NotEqual(LyricText.Normalize("夜の街を歩く"), LyricText.Normalize("夜の町を歩く"));
}
