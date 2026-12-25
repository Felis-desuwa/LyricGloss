using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;

namespace LyricGloss.Core.Translation;

/// <summary>
/// 一份译文是按什么翻的：引擎、模型（连提示词的短哈希）、目标语言 —— 也就是缓存键里除了指纹之外的那三样。
///
/// **起翻译那一刻定下来，之后存、迁移、采纳都用它，不许回头再看设置。** 翻一首要几秒到几十秒，用户这期间可能换了
/// 语言或模型。原来入库时现读设置：已有简体译文时切到繁體，再在主窗口与迷你播放器之间切一次，
/// 简体译文就存到了繁體的键下，以后每次放都命中它，只能手动重译。
/// </summary>
public sealed record TranslationStamp(string Engine, string Model, string Language)
{
    /// <summary>还没有译文时的占位。</summary>
    public static readonly TranslationStamp None = new(string.Empty, string.Empty, string.Empty);

    /// <summary>用量按引擎族名分组，不带模型名 —— 否则换一次模型界面上就多一行。</summary>
    public string EngineFamily => Engine.Split('/', 2)[0];

    public TranslationResult? Load(TranslationCache cache, string fingerprint, IReadOnlyList<string>? source = null) =>
        cache.Get(fingerprint, Engine, Language, Model, source);

    /// <summary>
    /// 存一份。引擎名用译文自己带着的那个（<see cref="TranslationResult.Engine"/>）：迁移过来的译文要留在它原来的键下。
    /// </summary>
    public void Save(TranslationCache cache, TranslationResult result, TrackInfo track) =>
        cache.Put(result, Language, track.Title, track.Artist, Model);

    /// <summary>
    /// 手上这份译文能不能迁移给按 <paramref name="wanted"/> 要的那一份：**语言必须相同**。
    /// 模型不同可以：同一首歌、同一种语言，迁移过去仍按它原来的模型存；想要新模型的译文有「重译当前曲」。
    /// </summary>
    public bool CanCarryOverTo(TranslationStamp wanted) =>
        string.Equals(Language, wanted.Language, StringComparison.Ordinal);
}

/// <summary>
/// 歌词页还没打开时按 lrclib 的歌词先翻好的一份，连同它是按什么翻的。
/// </summary>
public sealed record PrewarmedTranslation(LrcLyrics Lyrics, TranslationResult Translation, TranslationStamp Stamp)
{
    /// <summary>
    /// 歌词页打开、真实快照到手之后，能不能直接拿来用：原文逐行一致，**而且**引擎、模型、提示词、语言都还是当时那一套。
    /// 预热之后用户换了其中任何一样，这份就不是他要的，作废重翻。
    /// </summary>
    /// <returns>按真实指纹重新装好的一份；不能用时是 null。</returns>
    public TranslationResult? AdoptFor(string fingerprint, IReadOnlyList<string> source, TranslationStamp wanted)
    {
        if (Stamp != wanted || !Lyrics.MatchesExactly(source)) return null;

        return new TranslationResult(
            fingerprint, [.. Translation.Lines], Translation.Engine, Translation.MissingIndices, Translation.Usage);
    }

    /// <summary>
    /// 预热那一趟里从「歌词到手」到「存好」的部分：先查缓存，没有就翻，翻成了存。
    /// </summary>
    /// <returns>可以留着等快照的一份；后端失败、一行都没翻出来时是 null，而且什么都不存。</returns>
    public static async Task<PrewarmedTranslation?> RunAsync(
        LrcLyrics lyrics, TrackInfo track, ITranslator translator, TranslationStamp stamp,
        CacheGuard cache, CancellationToken token)
    {
        var fingerprint = lyrics.ComputeFingerprint();

        var cached = cache.Read("读预热译文", c => stamp.Load(c, fingerprint), null, wait: true);
        if (cached is { IsComplete: true }) return new PrewarmedTranslation(lyrics, cached, stamp);

        var pipeline = new TranslationPipeline(translator);
        var result = await pipeline.TranslateAsync(lyrics.Lines, fingerprint, track, token).ConfigureAwait(false);

        // 有要翻的行、却一行都没翻出来（后端坏了，或者回来的东西解析不出来）：那不是「翻了一首」，不存、不记用量。
        // 原来照存照记，打开歌词页时还会采纳这份空的 —— 整首没有译文，而且当成已经翻过。
        // 整首都不用翻的歌（已经是中文）也是零行，但没有缺失行，照常存。
        if (result.TranslatedCount == 0 && !result.IsComplete) return null;

        cache.Write("存预热译文", c => stamp.Save(c, result, track), wait: true);
        cache.Write(
            "记用量",
            c => c.AddUsage(stamp.EngineFamily, stamp.Model, result.Usage.PromptTokens, result.Usage.CompletionTokens, 1),
            wait: true);

        return new PrewarmedTranslation(lyrics, result, stamp);
    }
}
