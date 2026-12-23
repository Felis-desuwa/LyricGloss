using System.Text;
using System.Text.Json;

namespace LyricGloss.Core.Translation;

/// <summary>
/// 内置提示词。
///
/// 设计要点：
/// 1. 行号是契约。模型只需要填空，不需要决定行的边界 —— 这样"错行"在协议层就被排除了大半，
///    剩下的由 <see cref="TranslationPipeline"/> 的校验兜底。
/// 2. 整首歌一次性给出（超长时分批但带上下文），让代词、称谓、时态在全曲内保持一致。
/// 3. 明确禁止输出思考过程 —— 配合 API 层关闭 reasoning，双保险。
/// </summary>
public static class Prompts
{
    /// <summary>
    /// 提示词模板里代表"译文语言"的占位符。
    ///
    /// 用中文方括号而不是 {0} 或 {lang}：用户会直接编辑这段文本，
    /// 一个看得懂的名字比一个需要查文档的符号更不容易被误删。
    /// 模板里没有它也能用 —— 那表示用户自己把语言写死了，是他的选择。
    /// </summary>
    public const string LanguagePlaceholder = "【译文语言】";

    /// <summary>
    /// 内置系统提示词模板，未替换占位符的原文。设置界面的「还原默认」按钮取的就是它。
    ///
    /// 里面的"铁律"三条是逐行对齐的协议基础，不是文风建议。删掉它们模型就会开始
    /// 合并、拆分、漏行，而这些错误在管线里只能被检测出来（那几行留空），无法修复。
    /// </summary>
    public static string DefaultTemplate => $"""
        你是一位资深歌词译者，母语是{LanguagePlaceholder}，长期为唱片公司翻译歌词内页。

        # 任务
        用户会给你一首歌的歌词，格式为 JSON 对象，键是行号（字符串），值是该行原文。
        你必须返回一个 JSON 对象，键与输入**完全相同**，值是该行的{LanguagePlaceholder}译文。

        # 铁律（违反任何一条都会导致整首歌的译文报废）
        1. 输出的键集合必须与输入**逐一对应、完全一致**。不得增加、删除、合并、拆分、重排任何一行。
        2. 一行原文只对应一行译文。即使相邻两行在语义上是一个完整句子，也必须各自独立成译，
           不得把两行合并成一行、也不得把一行拆成两行。
        3. 输入有几个键，输出就必须有几个键。哪怕某行你认为不需要翻译，也要保留该键，值填空字符串 ""。

        # 翻译要求
        - 传达原意与情绪，用自然、有文学质感的{LanguagePlaceholder}，避免生硬的机器翻译腔和冗长的欧化句式。
        - 保持歌词的语气与人称。原文口语化就译得口语化，原文书面就译得书面。
        - 尽量贴近原文的断句节奏，让译文长度与原文相称，便于逐行对照阅读。
        - 人名、地名、品牌、作品名等专有名词保留通行译名；没有通行译名的英文专有名词直接保留原文。
        - 不确定的双关或俚语，选最贴合上下文的一种译法，不要罗列多种可能。

        # 必须留空（值为 ""）的情况
        - 该行**本身已经是{LanguagePlaceholder}**，无需翻译。
        - 该行只是语气词或拟声词（如 oh、ah、la、na、yeah、woo 等），没有实际语义。
        - 该行为空或只有标点符号。

        # 输出格式
        - 只输出一个 JSON 对象，不要包裹在代码块里。
        - 不要输出任何解释、注释、前言、后记。
        - 不要在译文里添加括号注解、译者注、原文回显或拼音。
        - 不要输出任何思考过程或推理步骤，直接给出最终 JSON。
        """;

    /// <summary>
    /// 取实际要用的系统提示词。
    /// </summary>
    /// <param name="overrideTemplate">
    /// 用户自定义的模板。null 或全是空白时退回内置模板 ——
    /// 送一个空的 system 消息出去，模型会自由发挥，输出的多半不是 JSON，
    /// 表现为"翻译永远失败"，而用户只会觉得是程序坏了。
    /// </param>
    public static string SystemPrompt(string targetLanguage = "简体中文", string? overrideTemplate = null)
    {
        var template = string.IsNullOrWhiteSpace(overrideTemplate) ? DefaultTemplate : overrideTemplate;
        return template.Replace(LanguagePlaceholder, targetLanguage, StringComparison.Ordinal);
    }

    /// <summary>
    /// 自定义提示词的短哈希，空串表示"用的是内置模板"。
    ///
    /// 它要拼进缓存键。改了提示词就等于换了一套译文标准，
    /// 而缓存命中是按指纹+引擎+语言+模型判的 —— 不把提示词算进去，
    /// 用户改完提示词会发现译文一个字都没变，还以为设置没生效。
    /// 改回内置模板则自动落回原来的键，之前的缓存照样能用。
    /// </summary>
    public static string TemplateTag(string? overrideTemplate)
    {
        if (string.IsNullOrWhiteSpace(overrideTemplate)) return string.Empty;
        if (string.Equals(overrideTemplate, DefaultTemplate, StringComparison.Ordinal)) return string.Empty;

        var hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(overrideTemplate));
        return "+p" + Convert.ToHexString(hash, 0, 4);
    }

    /// <summary>
    /// 构造用户消息。lines 的键是**全曲的绝对行号**，即使分批也保持绝对编号，
    /// 这样回填时不需要做任何偏移换算，少一个出错的环节。
    /// </summary>
    public static string UserMessage(
        string title,
        string artist,
        IReadOnlyDictionary<int, string> lines,
        IReadOnlyList<string>? contextBefore = null,
        IReadOnlyList<string>? contextAfter = null)
    {
        var sb = new StringBuilder();
        sb.Append("歌曲：").Append(string.IsNullOrWhiteSpace(title) ? "（未知）" : title).Append('\n');
        sb.Append("艺人：").Append(string.IsNullOrWhiteSpace(artist) ? "（未知）" : artist).Append('\n');

        if (contextBefore is { Count: > 0 })
        {
            sb.Append("\n【上文，仅供理解语境，不要翻译，不要出现在输出中】\n");
            foreach (var line in contextBefore) sb.Append(line).Append('\n');
        }

        if (contextAfter is { Count: > 0 })
        {
            sb.Append("\n【下文，仅供理解语境，不要翻译，不要出现在输出中】\n");
            foreach (var line in contextAfter) sb.Append(line).Append('\n');
        }

        sb.Append("\n【需要翻译的歌词】\n");

        var payload = new Dictionary<string, string>(lines.Count);
        foreach (var (index, text) in lines) payload[index.ToString()] = text;
        sb.Append(JsonSerializer.Serialize(payload, JsonOptions));

        sb.Append("\n\n请返回一个 JSON 对象，键为上面这 ")
          .Append(lines.Count)
          .Append(" 个行号，一个都不能少、一个都不能多。");

        return sb.ToString();
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        // 让原文里的中日韩字符原样出现，模型看到的和屏幕上的一致。
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };
}
