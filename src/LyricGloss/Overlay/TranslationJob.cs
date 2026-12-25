using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Translation;

namespace LyricGloss.Overlay;

/// <summary>
/// 后台翻译一首（或补译一首）的那一趟：跑管线、并进底稿、判结局。原样从
/// <c>LyricsOverlayController.StartTranslation</c> 里拆出来，好在测试里不起控制器就钉住「什么算失败、失败了从哪个口子出去」。
///
/// 出口只有三个，控制器各接一个：<c>onPartial</c>（整首翻译时分批回填）、<c>onCompleted</c>（缓存、记用量、采纳）、
/// <c>onFailed</c>（一行都没译出来 —— 不管是后端报错，还是回了 200 却读不出译文 —— **或者冒出来任何别的异常**）。
///
/// 为什么非得这样：原来控制器里有两条失败的路。后端失败、一行没译出来那一支（2026-10-01 修的）不清
/// <c>_translatingFingerprint</c>、弹托盘气泡；而兜底的 <c>catch (Exception)</c> 清了指纹、只改托盘悬停文字。
/// 流式读到一半断线（<c>IOException</c>）原来就落在兜底那一支 —— 下一拍（≤ 200ms）整首重发，一直到网络恢复，
/// 用户什么都看不见。现在两种失败都从 <c>onFailed</c> 出去，这里根本碰不到那个指纹，
/// 「失败了清不清、提不提示」只在控制器的一处决定。
/// </summary>
internal static class TranslationJob
{
    /// <param name="baseResult">非空表示补译：只翻它记录的缺失行，回来后并进它。</param>
    /// <param name="onPartial">某一批译好时调（在线程池上）；null 表示不要分批回填（补译时半份补丁单独回填会把已有的译文覆盖成空）。</param>
    /// <param name="onCompleted">(并好的结果, 这一趟实际产出的那份) —— 后者带着这一趟的用量。在线程池上调，它抛的异常也走 onFailed。</param>
    /// <param name="onFailed">给人看的原因。在线程池上调。调用方自己取消（切歌、重译）时不调。</param>
    internal static async Task RunAsync(
        ITranslator translator,
        string[] source,
        string fingerprint,
        TrackInfo track,
        TranslationResult? baseResult,
        Action<TranslationResult>? onPartial,
        Action<TranslationResult, TranslationResult> onCompleted,
        Action<string> onFailed,
        CancellationToken token)
    {
        var patching = baseResult is not null;

        try
        {
            var pipeline = new TranslationPipeline(translator);
            if (onPartial is not null) pipeline.PartialResultReady += onPartial;

            var produced = patching
                ? await pipeline
                    .TranslateAsync(source, fingerprint, track, baseResult!.MissingIndices, token)
                    .ConfigureAwait(false)
                : await pipeline.TranslateAsync(source, fingerprint, track, token).ConfigureAwait(false);

            if (token.IsCancellationRequested) return;

            var result = patching ? TranslationResult.Merge(baseResult!, produced) : produced;

            if (pipeline.BackendFailure is { } failure)
            {
                Log.Write($"[翻译] 失败：{translator.Name} {failure.GetType().Name} {failure.Message}；"
                          + $"已译 {result.TranslatedCount}/{source.Length} 行，消耗 {produced.Usage.TotalTokens} token");

                // 一行都没译出来：不缓存、不记用量（那不是「翻译了一首」），交给 onFailed。
                // 译出了一部分（前几批成了、后面坏了）就照常往下走：缓存那一部分，缺的行留在 MissingIndices 里下次补。
                if (produced.TranslatedCount == 0)
                {
                    onFailed(failure.Message);
                    return;
                }
            }
            else if (IsUnusable(result, produced))
            {
                // 服务没报错，但一行译文都没有：格式不对、只回了一句客套话、把真歌词全填成空串。
                // 原来记「完成，0/53 行」、写进缓存、算翻译了一首，用户只看到没有译文，不知道为什么。
                Log.Write($"[翻译] 失败：{translator.Name} 有回应，但没有能用的译文；"
                          + $"0/{source.Length} 行，仍缺 {result.MissingIndices.Count} 行，消耗 {produced.Usage.TotalTokens} token");
                onFailed("模型有回应，但里面没有能用的译文（它可能不适合做翻译，或者没按要求的格式回答）");
                return;
            }

            Log.Write($"[翻译] {(patching ? "补译" : "完成")}，{result.TranslatedCount}/{source.Length} 行，"
                      + $"仍缺 {result.MissingIndices.Count} 行，消耗 {produced.Usage.TotalTokens} token");

            onCompleted(result, produced);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 切歌、重译导致的取消，正常路径。只认自己的 token：别处冒出来的取消（HttpClient 的超时
            // 就是一种 TaskCanceledException）原来也落在这里，于是超时一行日志都不留。
        }
        catch (Exception ex)
        {
            // 管线没认出来的异常、写缓存出的错……都和「一行都没译出来」同一个出口：
            // 原来这里由控制器清掉指纹，下一拍就整首重发 —— 后端时好时坏时是一个白花钱、用户还看不见的循环。
            Log.Write($"[翻译] 失败：{ex.GetType().Name} {ex.Message}");
            onFailed(ex.Message);
        }
    }

    /// <summary>
    /// 服务没报错，结果却等于什么都没拿到：一行译文都没有，而且多半的行连「不用译」的结论都没有。
    ///
    /// 后半句挡的是整首拟声词的歌：模型全部留空、又都采信了，那是正确结果，不能报失败。
    /// 补译按并好的结果看：底稿里已经有译文的歌，补不出最后几行只是照旧缺着。
    /// </summary>
    private static bool IsUnusable(TranslationResult result, TranslationResult produced) =>
        result.TranslatedCount == 0 && result.MissingIndices.Count > produced.ResolvedBlanks.Count;
}
