using System.Net.Http;
using System.Text.Json;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Interop;

namespace LyricGloss.Core.Translation;

/// <summary>
/// 把一首歌的歌词整体交给模型翻译，并保证结果与原文**严格逐行对齐**。
///
/// 对齐是这个类唯一的职责重点。三道防线：
/// 1. 协议层 —— 用行号做键，模型只填空不划分边界；
/// 2. 校验层 —— 返回的键集合必须是请求的子集，多出来的键直接丢弃，缺失的键单独重试一次；
/// 3. 兜底   —— 仍然拿不到的行留空。宁可这一句没有译文，也绝不让它显示成别句的译文。
/// </summary>
public sealed class TranslationPipeline
{
    /// <summary>单批行数上限。太大容易让模型漏行，太小则丢失上下文。</summary>
    private const int MaxLinesPerBatch = 80;

    /// <summary>切批时允许在目标位置前后这个范围内寻找段落边界。</summary>
    private const int BoundarySearchWindow = 12;

    /// <summary>每批附带的上下文行数，只读不译。</summary>
    private const int ContextLines = 3;

    private readonly ITranslator _translator;

    public TranslationPipeline(ITranslator translator) => _translator = translator;

    /// <summary>某一批完成时回调，便于译好一部分就先显示一部分。</summary>
    public event Action<TranslationResult>? PartialResultReady;

    /// <summary>
    /// 后端整个不能用（网络、HTTP 错误、接受了却不生成）时是哪一下；null 表示没出过这种事。
    ///
    /// 原来这类错误在 <see cref="TranslateBatchAsync"/> 里静默当成「这一批留空」，接着照样发剩下的批次、
    /// 再把缺的行分两半各重试一遍 —— 2026-10-01 DeepSeek 不生成的那段时间，一首 53 行等于连着三次干等，
    /// 最后记一句「完成，0/53 行」，跟「模型漏了几行」分不出来。现在第一次失败就停，上层据此记失败、给提示。
    /// 「模型回了、只是漏了行」不算这一类，照旧重试。
    /// </summary>
    public Exception? BackendFailure { get; private set; }

    public Task<TranslationResult> TranslateAsync(
        IReadOnlyList<string> lines,
        string docFingerprint,
        TrackInfo track,
        CancellationToken cancellationToken) =>
        TranslateCoreAsync(lines, docFingerprint, track, null, cancellationToken);

    /// <summary>
    /// 只翻 <paramref name="onlyIndices"/> 里的行，其余行在返回的 Lines 里留空。
    /// 用于给"上次没译全"的缓存补译：整首重译既浪费 token 又会把已经对的行推倒重来。
    ///
    /// 走的是同一条 <see cref="TranslateCoreAsync"/>，分批、校验、重试、上下文逻辑完全一致，
    /// 不另开一套简化路径 —— 对齐规则一旦分叉就迟早会有一边写错。
    /// </summary>
    public Task<TranslationResult> TranslateAsync(
        IReadOnlyList<string> lines,
        string docFingerprint,
        TrackInfo track,
        IReadOnlyCollection<int> onlyIndices,
        CancellationToken cancellationToken) =>
        TranslateCoreAsync(lines, docFingerprint, track, onlyIndices, cancellationToken);

    /// <param name="onlyIndices">null 表示整首翻译；非 null 表示只补译这些行。</param>
    private async Task<TranslationResult> TranslateCoreAsync(
        IReadOnlyList<string> lines,
        string docFingerprint,
        TrackInfo track,
        IReadOnlyCollection<int>? onlyIndices,
        CancellationToken cancellationToken)
    {
        var output = new string[lines.Count];
        Array.Fill(output, string.Empty);
        var usage = TokenUsage.None;

        if (lines.Count == 0) return new TranslationResult(docFingerprint, output, _translator.Name, [], usage);

        // 先本地判定，把已是中文、纯语气词、空行剔除掉 —— 这些行根本不该消耗 token。
        var dispositions = LanguageDetect.Analyze(lines);

        // 补译时仍然要过同一套判定：被判为"本来就不该有译文"的行即使出现在 onlyIndices 里也不译，
        // 否则补译反而会给这些行凭空造出译文，和整首翻译的结果对不上。
        var wanted = onlyIndices is null ? null : new HashSet<int>(onlyIndices);

        var pending = new List<int>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (dispositions[i] != LineDisposition.Translate) continue;
            if (wanted is not null && !wanted.Contains(i)) continue;
            pending.Add(i);
        }

        if (pending.Count == 0) return new TranslationResult(docFingerprint, output, _translator.Name, [], usage);

        var batches = SplitIntoBatches(pending, dispositions);
        var missing = new List<int>();

        foreach (var batch in batches)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (translated, batchUsage) = await TranslateBatchAsync(lines, batch, track, cancellationToken)
                .ConfigureAwait(false);
            usage += batchUsage;

            foreach (var index in batch)
            {
                if (translated.TryGetValue(index, out var text) && text.Length > 0) output[index] = text;
                else missing.Add(index);
            }

            // 中途产物一律带上"还没译到的行"，这样即使它被谁顺手缓存了，
            // 也会被认定为不完整而不是被当成最终结果固化下来。
            PartialResultReady?.Invoke(new TranslationResult(
                docFingerprint, (string[])output.Clone(), _translator.Name,
                CollectMissing(pending, output), usage));

            // 后端坏了：剩下的批次发过去也是同样的结局，每批还要白等一次超时。
            if (BackendFailure is not null) break;
        }

        // 漏掉的行单独再试一次。模型漏行通常是批次太长导致的，单独重试往往就成功了。
        // 后端坏了的那种「漏」不重试，理由同上。
        if (missing.Count > 0 && BackendFailure is null)
        {
            foreach (var retryBatch in ChunkEvenly(missing, MaxLinesPerBatch / 2))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (BackendFailure is not null) break;

                var (translated, batchUsage) = await TranslateBatchAsync(lines, retryBatch, track, cancellationToken)
                    .ConfigureAwait(false);
                usage += batchUsage;

                foreach (var index in retryBatch)
                {
                    if (translated.TryGetValue(index, out var text) && text.Length > 0) output[index] = text;
                    // 仍然失败 —— 保持空字符串，该行不显示译文，并计入 MissingIndices 等待下次补译。
                }
            }
        }

        return new TranslationResult(
            docFingerprint, output, _translator.Name, CollectMissing(pending, output), usage);
    }

    /// <summary>
    /// 从"该译的行"里挑出译文仍为空的那些。
    /// 直接按最终 output 重算而不是维护一个增量列表，是因为重试会把行从缺失变回成功，
    /// 增量维护漏删一次就会把好行标成缺失、下次白白重译。
    /// </summary>
    private static List<int> CollectMissing(IReadOnlyList<int> pending, string[] output)
    {
        var missing = new List<int>();
        foreach (var index in pending)
        {
            if (output[index].Length == 0) missing.Add(index);
        }

        return missing;
    }

    private async Task<TranslationBatchResult> TranslateBatchAsync(
        IReadOnlyList<string> lines,
        IReadOnlyList<int> batch,
        TrackInfo track,
        CancellationToken cancellationToken)
    {
        var payload = new Dictionary<int, string>(batch.Count);
        foreach (var index in batch) payload[index] = lines[index];

        var request = new TranslationRequest(
            track.Title,
            track.Artist,
            payload,
            CollectContext(lines, batch[0] - ContextLines, batch[0]),
            CollectContext(lines, batch[^1] + 1, batch[^1] + 1 + ContextLines));

        try
        {
            var raw = await _translator.TranslateAsync(request, cancellationToken).ConfigureAwait(false);
            return new TranslationBatchResult(Validate(raw.Lines, payload), raw.Usage);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 只有调用方自己取消（切歌、重译）才原样往上抛。HttpClient 自己的超时也是
            // TaskCanceledException（OperationCanceledException 的子类）—— 原来那句不带 when 的 catch
            // 把它一并当成「切歌了」抛上去，上层静默放过，超时于是在日志里一行都没有。
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
                                       or TimeoutException or InvalidOperationException or JsonException)
        {
            // 网络失败 / HTTP 错误 / 接受了却不生成：这一批留空，记下是哪一下，后面的批次与重试都不再发。
            // 流式读到一半断线（IOException）由 DeepSeekTranslator 自己转成 DeepSeekDisconnectedException（一种
            // HttpRequestException）再抛上来 —— 原来它不在这几种里，一路冒到控制器的兜底 catch，见那个类型的注释。
            // 这些行会留在 MissingIndices 里，下次播放会补译。消息里只有异常类型、状态码、我们自己写的说明，没有歌词。
            BackendFailure ??= ex;
            Log.Write($"[翻译] 后端失败（这一批 {batch.Count} 行）：{ex.GetType().Name} {ex.Message}");
            return TranslationBatchResult.Empty;
        }
    }

    /// <summary>
    /// 校验模型返回。只接受请求过的行号，且译文必须非空白；
    /// 多出来的键（模型自作主张补的行）一律丢弃 —— 它们是错行的主要来源。
    /// </summary>
    internal static Dictionary<int, string> Validate(
        IReadOnlyDictionary<int, string> raw,
        IReadOnlyDictionary<int, string> requested)
    {
        var result = new Dictionary<int, string>(requested.Count);
        foreach (var (index, text) in raw)
        {
            if (!requested.ContainsKey(index)) continue;
            var trimmed = text.Trim();
            if (trimmed.Length == 0) continue;
            result[index] = trimmed;
        }

        return result;
    }

    private static List<string> CollectContext(IReadOnlyList<string> lines, int from, int toExclusive)
    {
        var result = new List<string>();
        for (var i = Math.Max(0, from); i < Math.Min(lines.Count, toExclusive); i++)
        {
            if (lines[i].Trim().Length == 0) continue;
            result.Add(lines[i]);
        }

        return result;
    }

    /// <summary>
    /// 把待翻译行切成批次，尽量在段落边界（空行/无内容行）处断开，
    /// 避免把一段完整的意群拦腰截断导致译文前后不连贯。
    /// </summary>
    internal static List<List<int>> SplitIntoBatches(
        IReadOnlyList<int> pending, IReadOnlyList<LineDisposition> dispositions)
    {
        var batches = new List<List<int>>();
        var start = 0;

        while (start < pending.Count)
        {
            var remaining = pending.Count - start;
            if (remaining <= MaxLinesPerBatch)
            {
                batches.Add([.. pending.Skip(start)]);
                break;
            }

            var cut = start + MaxLinesPerBatch;
            var best = cut;

            // 从理想切点往回找最近的段落边界。
            for (var i = cut; i > cut - BoundarySearchWindow && i > start + 1; i--)
            {
                if (!IsParagraphBreakBefore(pending, dispositions, i)) continue;
                best = i;
                break;
            }

            batches.Add([.. pending.Skip(start).Take(best - start)]);
            start = best;
        }

        return batches;
    }

    /// <summary>
    /// pending[i] 与 pending[i-1] 之间是否隔着无内容行（空行/间奏标记），
    /// 那通常就是段落分界。
    /// </summary>
    private static bool IsParagraphBreakBefore(
        IReadOnlyList<int> pending, IReadOnlyList<LineDisposition> dispositions, int i)
    {
        if (i <= 0 || i >= pending.Count) return false;

        for (var line = pending[i - 1] + 1; line < pending[i]; line++)
        {
            if (dispositions[line] == LineDisposition.NoContent) return true;
        }

        return false;
    }

    private static IEnumerable<List<int>> ChunkEvenly(IReadOnlyList<int> items, int size)
    {
        for (var i = 0; i < items.Count; i += size)
        {
            yield return [.. items.Skip(i).Take(size)];
        }
    }
}
