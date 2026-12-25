namespace LyricGloss.Core.Translation;

/// <summary>一次翻译请求。行号是全曲绝对行号，分批时也不做偏移。</summary>
public sealed record TranslationRequest(
    string Title,
    string Artist,
    IReadOnlyDictionary<int, string> Lines,
    IReadOnlyList<string> ContextBefore,
    IReadOnlyList<string> ContextAfter);

/// <summary>
/// 一次后端调用消耗的 token。
///
/// 只记数量，**不在这一层折算成钱**：单价随时会改，且 Ollama 是本地跑的没有费用，
/// 把汇率写进内核层迟早会过期。换算留给界面层。
/// </summary>
public readonly record struct TokenUsage(long PromptTokens, long CompletionTokens)
{
    public static readonly TokenUsage None = default;

    public long TotalTokens => PromptTokens + CompletionTokens;

    /// <summary>分批翻译时逐批累加。</summary>
    public static TokenUsage operator +(TokenUsage left, TokenUsage right) =>
        new(left.PromptTokens + right.PromptTokens, left.CompletionTokens + right.CompletionTokens);
}

/// <summary>
/// 后端一次调用的产物：译出来的行，以及这次调用的 token 用量。
///
/// 单独包一层而不是让 <see cref="ITranslator.TranslateAsync"/> 返回元组，
/// 是因为以后还可能要带回 finish_reason、限流信息之类的东西，
/// 加字段不至于再改一遍所有实现的签名。
/// </summary>
public sealed record TranslationBatchResult(
    IReadOnlyDictionary<int, string> Lines,
    TokenUsage Usage);

/// <summary>
/// 翻译后端。实现者只负责"把这批行译出来"，
/// 分批、校验、重试、回填一律由 <see cref="TranslationPipeline"/> 统一处理，
/// 免得每个后端各写一遍还各有各的漏洞。
/// </summary>
public interface ITranslator : IDisposable
{
    string Name { get; }

    /// <summary>
    /// 后端实际使用的模型名。缓存键要用它区分"同一引擎换了模型"，
    /// 因此必须是稳定的标识串，不能带版本号以外的可变内容。
    /// </summary>
    string Model { get; }

    /// <summary>后端是否可用（Ollama 是否在跑、API Key 是否有效）。</summary>
    Task<bool> IsAvailableAsync(CancellationToken cancellationToken);

    /// <summary>
    /// 翻译一批行。返回的字典键应与请求一致；
    /// 缺键、多键、乱序都由上层校验处理，实现者不必自行补齐 —— **也不许补成空串**：
    /// 空串的意思是「模型说这行不用译」，会被当成结论，漏掉的行就再也没人补了。
    /// 用量取不到时填 <see cref="TokenUsage.None"/> —— 宁可显示 0 也不要估算。
    /// </summary>
    Task<TranslationBatchResult> TranslateAsync(
        TranslationRequest request, CancellationToken cancellationToken);
}

/// <summary>翻译产物。与某个 <see cref="DocFingerprint"/> 绑定，指纹不符时一律不得使用。</summary>
public sealed class TranslationResult
{
    public static readonly TranslationResult Empty =
        new(string.Empty, Array.Empty<string>(), string.Empty);

    /// <summary>
    /// 后几个参数放在最后并给默认值，是为了不破坏既有的三参数调用点
    /// （测试与旧缓存读取路径都在用）。
    /// </summary>
    public TranslationResult(
        string docFingerprint,
        string[] lines,
        string engine,
        IReadOnlyList<int>? missingIndices = null,
        TokenUsage usage = default,
        IReadOnlyCollection<int>? resolvedBlanks = null)
    {
        DocFingerprint = docFingerprint;
        Lines = lines;
        Engine = engine;
        MissingIndices = missingIndices ?? [];
        Usage = usage;
        ResolvedBlanks = resolvedBlanks ?? [];
    }

    /// <summary>来源快照的文档指纹。</summary>
    public string DocFingerprint { get; }

    /// <summary>与原文严格等长、按下标对齐的译文数组。无译文的行是空字符串。</summary>
    public IReadOnlyList<string> Lines { get; }

    public string Engine { get; }

    /// <summary>
    /// **需要翻译但最终没拿到译文**的行下标（升序）。
    ///
    /// 关键区分：<see cref="Lines"/> 里的空字符串有两种来源 ——
    /// 一种是 <see cref="LanguageDetect"/> 判定为已是中文/纯语气词/空行，本来就该空，那是正确结果；
    /// 另一种是判定为需译却因为网络抖动、模型漏行而没译出来，那是失败。
    /// 光看 Lines 分不出这两者，于是把后者单独记下来，
    /// 免得残缺译文被当成完整结果永久写进缓存、之后每次播放都直接命中、永远不会重译。
    /// </summary>
    public IReadOnlyList<int> MissingIndices { get; }

    /// <summary>
    /// 这一趟问过、结论是「本来就不该有译文」的行：模型明确留空并且采信了的，补译时点了名而本地判定不用译的。
    ///
    /// 只有补译要用它（见 <see cref="Merge"/>），所以只在内存里、不落库：落库的 <see cref="MissingIndices"/>
    /// 里没有这些行，就已经说明了结论。
    /// </summary>
    public IReadOnlyCollection<int> ResolvedBlanks { get; }

    /// <summary>这份译文是否完整。只有完整的结果才适合无条件长期缓存。</summary>
    public bool IsComplete => MissingIndices.Count == 0;

    /// <summary>产出这份译文累计消耗的 token。来自缓存的结果一律为 0。</summary>
    public TokenUsage Usage { get; }

    public int TranslatedCount
    {
        get
        {
            var count = 0;
            foreach (var line in Lines)
            {
                if (line.Length > 0) count++;
            }

            return count;
        }
    }

    /// <summary>
    /// 复制一份并替换缺失行清单。缓存读回时用得上：
    /// 行内容来自一列、缺失清单来自另一列，分两步组装比堆构造函数重载清楚。
    /// </summary>
    public TranslationResult WithMissing(IReadOnlyList<int> missingIndices) =>
        new(DocFingerprint, [.. Lines], Engine, missingIndices, Usage, ResolvedBlanks);

    /// <summary>
    /// 把补译结果并回旧译文。
    ///
    /// 采纳的判据是"底稿缺哪几行"，**不是**"补丁给了哪几行"：
    /// 只有出现在 <paramref name="baseResult"/>.MissingIndices 里的下标才会被填。
    /// 补译请求只点名了缺失行，模型本不该给别的行出内容 —— 但"本不该"不是保证。
    /// 一旦它多吐了几行，按"非空就覆盖"的旧规则就会把已经译好的行盖掉，
    /// 而盖上去的内容大概率是错位的，这正是这个项目最不能出的那类错。
    ///
    /// 指纹或行数对不上一律原样返回 <paramref name="baseResult"/> ——
    /// 补译是异步的，回来时用户可能已经切歌，把一首歌的补丁打到另一首上就是最典型的错行事故。
    /// </summary>
    public static TranslationResult Merge(TranslationResult baseResult, TranslationResult patch)
    {
        if (!string.Equals(baseResult.DocFingerprint, patch.DocFingerprint, StringComparison.Ordinal)
            || baseResult.Lines.Count != patch.Lines.Count)
        {
            return baseResult;
        }

        var fillable = new HashSet<int>(baseResult.MissingIndices);

        var merged = new string[baseResult.Lines.Count];
        for (var i = 0; i < merged.Length; i++)
        {
            merged[i] = fillable.Contains(i) && patch.Lines[i].Length > 0
                ? patch.Lines[i]
                : baseResult.Lines[i];
        }

        // 补上了、或者这一趟得出「不用译」的结论，就从缺失清单里去掉；补译时没碰过的缺失行仍然算缺失，留给下一次。
        // 后一种漏掉的话，夹着语气词的歌每次播放都会再补译一遍。
        var missing = new List<int>();
        foreach (var index in baseResult.MissingIndices)
        {
            if (index >= 0 && index < merged.Length && merged[index].Length == 0
                && !patch.ResolvedBlanks.Contains(index))
            {
                missing.Add(index);
            }
        }

        return new TranslationResult(
            baseResult.DocFingerprint, merged, patch.Engine, missing,
            baseResult.Usage + patch.Usage, patch.ResolvedBlanks);
    }

    /// <summary>
    /// 取第 index 行的译文。
    /// 指纹不匹配或下标越界一律返回 null —— 宁可不显示，也绝不显示可能对不上的内容。
    /// </summary>
    public string? GetFor(string docFingerprint, int index)
    {
        if (!string.Equals(DocFingerprint, docFingerprint, StringComparison.Ordinal)) return null;
        if (index < 0 || index >= Lines.Count) return null;
        var text = Lines[index];
        return text.Length == 0 ? null : text;
    }
}
