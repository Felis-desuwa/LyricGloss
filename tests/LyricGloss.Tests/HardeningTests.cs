using LyricGloss.Core.Translation;
using LyricGloss.Interop;
using LyricGloss.Settings;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 这一批锁的都是"错了不会当场炸、但会悄悄毁掉体验"的地方：
/// 补译合并把行错开、预热的歌词和实际歌词其实对不上却被采用、
/// 手改坏的配置一路走到渲染层。
/// </summary>
public class HardeningTests
{
    // ==================== 补译合并 ====================

    private static TranslationResult Base() => new(
        "FP", ["译一", string.Empty, "译三"], "Ollama", [1]);

    [Fact]
    public void 补译只填缺的那一行()
    {
        var patch = new TranslationResult("FP", [string.Empty, "译二", string.Empty], "Ollama");
        var merged = TranslationResult.Merge(Base(), patch);

        Assert.Equal(["译一", "译二", "译三"], merged.Lines);
        Assert.Empty(merged.MissingIndices);
    }

    [Fact]
    public void 补译不会覆盖已有的译文()
    {
        // 补丁里混进了别的行的内容 —— 已经有译文的行必须原样保留，
        // 否则一次补译就能把整首歌的对应关系搅乱。
        var patch = new TranslationResult("FP", ["串了", "译二", "也串了"], "Ollama");
        var merged = TranslationResult.Merge(Base(), patch);

        Assert.Equal("译一", merged.Lines[0]);
        Assert.Equal("译三", merged.Lines[2]);
    }

    [Fact]
    public void 指纹不符的补丁一律丢弃()
    {
        // 切歌之后回来的补译属于上一首。宁可这几行永远空着，也绝不能贴到这一首上。
        var patch = new TranslationResult("别的指纹", [string.Empty, "译二", string.Empty], "Ollama");
        var merged = TranslationResult.Merge(Base(), patch);

        Assert.Equal(string.Empty, merged.Lines[1]);
    }

    [Fact]
    public void 行数不符的补丁一律丢弃()
    {
        var patch = new TranslationResult("FP", [string.Empty, "译二"], "Ollama");
        var merged = TranslationResult.Merge(Base(), patch);

        Assert.Equal(3, merged.Lines.Count);
        Assert.Equal(string.Empty, merged.Lines[1]);
    }

    // ==================== 预热的严格比对 ====================

    private static LrcLyrics Lrc(params string[] lines) => new(lines, [], Synced: false);

    [Fact]
    public void 逐行完全一致才认预热()
    {
        Assert.True(Lrc("Hello", "World").MatchesExactly(["Hello", "World"]));
    }

    [Fact]
    public void 首尾空白不算差异()
    {
        // Apple Music 的行常带首尾空白，这不构成内容差异。
        Assert.True(Lrc("Hello", "World").MatchesExactly(["  Hello ", "World  "]));
    }

    [Fact]
    public void 差一个字符就整份作废()
    {
        // 差一点就模糊匹配是最危险的诱惑 —— 那正是译文错行的来源。
        Assert.False(Lrc("Hello", "World").MatchesExactly(["Hello", "Worlds"]));
    }

    [Fact]
    public void 行数不同就整份作废()
    {
        Assert.False(Lrc("Hello", "World").MatchesExactly(["Hello"]));
        Assert.False(Lrc("Hello").MatchesExactly(["Hello", "World"]));
    }

    // ==================== 快捷键解析 ====================

    [Theory]
    [InlineData("Ctrl+Alt+L")]
    [InlineData("Ctrl+Shift+F2")]
    [InlineData("Alt+Space")]
    public void 快捷键能来回转换(string text)
    {
        Assert.True(HotkeyManager.TryParse(text, out var mods, out var key));
        Assert.True(HotkeyManager.TryParse(HotkeyManager.Format(mods, key), out var mods2, out var key2));
        Assert.Equal(mods, mods2);
        Assert.Equal(key, key2);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Ctrl+")]
    [InlineData("Ctrl+Alt")]          // 只有修饰键，没有主键
    [InlineData("Nonsense+Zzz")]
    public void 认不出的快捷键必须明确失败(string text)
    {
        // 猜成别的键比直接失败糟得多：用户按下去会触发一个他没想要的动作。
        Assert.False(HotkeyManager.TryParse(text, out _, out _));
    }

    // ==================== 配置校验 ====================

    [Fact]
    public void 手改坏的配置会被夹回合法区间()
    {
        var settings = new AppSettings
        {
            FontSize = -5,
            BackgroundOpacity = 5,
            CornerRadius = -1,
            Gap = 9999,
            MaxLines = 0,
        };

        settings.Normalize();

        Assert.InRange(settings.FontSize, AppSettings.MinFontSize, AppSettings.MaxFontSize);
        Assert.InRange(settings.BackgroundOpacity, 0, 1);
        Assert.InRange(settings.CornerRadius, 0, AppSettings.MaxCornerRadius);
        Assert.InRange(settings.Gap, 0, AppSettings.MaxGap);
        Assert.InRange(settings.MaxLines, AppSettings.MinLines, AppSettings.MaxLines_);
    }

    /// <summary>
    /// 歌词条的高度有上限，而且这个上限**明显低于宽度的上限**。
    ///
    /// 纵向拉高之后字号、封面、行数都不跟着长，多出来的全是空白；真机上试到 625
    /// 的时候用户的评价是「太丑了」。所以纵向缩放整个关掉了
    /// （<c>LyricBarWindow.HitTestHook</c> 只回 HTLEFT / HTRIGHT），
    /// 而这道钳制负责把**已经存在配置文件里**的大高度收回来 ——
    /// 少了它，历史上拉大过的人会永远卡在一个自己再也改不动的高度上。
    /// </summary>
    [Fact]
    public void 歌词条的高度会被收回到能看的区间()
    {
        var settings = new AppSettings { BarWidth = 2468, BarHeight = 625 };
        settings.Normalize();

        Assert.InRange(settings.BarHeight, AppSettings.MinBarHeight, AppSettings.MaxBarHeight);
        Assert.True(AppSettings.MaxBarHeight < AppSettings.MaxBarSide);

        // 宽度不受这条影响 —— 横向是唯一还能拖的方向，不能顺手也给夹了。
        Assert.Equal(2468, settings.BarWidth);
    }

    [Fact]
    public void 非有限数不会漏过校验()
    {
        // Math.Clamp 遇到 NaN 会原样返回，夹不住。而 NaN 字号会让 WPF 在渲染路径上抛异常，
        // 那等于整个功能失灵。
        var settings = new AppSettings { FontSize = double.NaN, BackgroundOpacity = double.PositiveInfinity };
        settings.Normalize();

        Assert.True(double.IsFinite(settings.FontSize));
        Assert.True(double.IsFinite(settings.BackgroundOpacity));
    }

    [Fact]
    public void 空白的必填项会回到默认值()
    {
        var settings = new AppSettings { TargetLanguage = "  ", OllamaBaseUrl = string.Empty, FontWeight = "怪东西" };
        settings.Normalize();

        Assert.Equal("简体中文", settings.TargetLanguage);
        Assert.NotEmpty(settings.OllamaBaseUrl);
        Assert.Equal("Normal", settings.FontWeight);
    }
}
