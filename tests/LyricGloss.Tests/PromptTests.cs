using LyricGloss.Core.Translation;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 自定义系统提示词。
///
/// 这两件事错了都不会当场报错：送出一个空的 system 消息，模型会自由发挥、输出的多半不是 JSON，
/// 表现为"翻译永远失败"；缓存键漏算提示词，则用户改完提示词看到译文一个字没变。
/// 两种情况用户都只会觉得"程序坏了"。
/// </summary>
public class PromptTests
{
    [Fact]
    public void 占位符会被替换成当前译文语言()
    {
        var prompt = Prompts.SystemPrompt("繁體中文");

        Assert.DoesNotContain(Prompts.LanguagePlaceholder, prompt);
        Assert.Contains("繁體中文", prompt);
    }

    [Fact]
    public void 自定义模板整份顶替内置的()
    {
        var prompt = Prompts.SystemPrompt("简体中文", $"只说{Prompts.LanguagePlaceholder}。");

        Assert.Equal("只说简体中文。", prompt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \r\n\t ")]
    public void 空白的自定义模板退回内置(string? blank)
    {
        // 空的 system 消息 = 模型自由发挥 = 输出不是 JSON = 整首歌永远译不出来。
        var prompt = Prompts.SystemPrompt("简体中文", blank);

        Assert.Equal(Prompts.SystemPrompt("简体中文"), prompt);
        Assert.Contains("铁律", prompt);
    }

    [Fact]
    public void 没有占位符的模板照样能用()
    {
        // 用户自己把语言写死是他的选择，不该因此拒绝工作。
        var prompt = Prompts.SystemPrompt("简体中文", "Translate to Klingon. Return JSON.");

        Assert.Equal("Translate to Klingon. Return JSON.", prompt);
    }

    [Fact]
    public void 内置模板保留了逐行对齐的铁律()
    {
        // 这三条不是文风建议，是协议基础。哪天有人"精简"提示词把它们删了，这条会拦住。
        var template = Prompts.DefaultTemplate;

        Assert.Contains("不得增加、删除、合并、拆分、重排任何一行", template);
        Assert.Contains("一行原文只对应一行译文", template);
        Assert.Contains("输入有几个键，输出就必须有几个键", template);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void 用内置模板时缓存键不变(string? blank)
    {
        Assert.Equal(string.Empty, Prompts.TemplateTag(blank));
    }

    [Fact]
    public void 手动填成和内置一模一样也不算自定义()
    {
        // 用户打开开关看了一眼没改，不该平白让整个缓存失效重翻一遍。
        Assert.Equal(string.Empty, Prompts.TemplateTag(Prompts.DefaultTemplate));
    }

    [Fact]
    public void 改了提示词就换一个缓存键()
    {
        var tag = Prompts.TemplateTag(Prompts.DefaultTemplate + "\n- 多加一条要求。");

        Assert.NotEqual(string.Empty, tag);
        Assert.StartsWith("+p", tag);
    }

    [Fact]
    public void 同一份提示词每次算出同一个键()
    {
        // 不稳定的话每次启动都会全量重翻，账单会很难看。
        const string custom = "自定义的提示词。";

        Assert.Equal(Prompts.TemplateTag(custom), Prompts.TemplateTag(custom));
        Assert.NotEqual(Prompts.TemplateTag(custom), Prompts.TemplateTag(custom + "。"));
    }
}
