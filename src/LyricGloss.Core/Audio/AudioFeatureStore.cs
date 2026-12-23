using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Translation;

namespace LyricGloss.Core.Audio;

/// <summary><see cref="AudioFeatureStore.Save"/> 的结论（只有数字，给日志用）。</summary>
/// <param name="Skipped">非空 = 没写（原因）。</param>
public sealed record AudioFeatureSave(
    string Skipped, ListenMergeDecision Decision, int Listens, double Coverage, ListenConsistency Consistency);

/// <summary>
/// 听完的一遍怎么落库：取库里那份（同曲目键、时长差 2 秒以内）→ 先量两遍对不对得上、再合并或换掉
/// （<see cref="ChromaListenMerge"/>）→ 把这次的一致性记进那一行 → 整行写回。
///
/// 单独成类是为了能测：合并规则、一致性记录、键里的时长不漂、「更新的格式原样留着」，
/// 错了都不报错，只会让特征越来越糊或者白白丢掉用户听过的一遍。
/// 调用方负责串行（同一首歌的两次落库不能交叉读写）与「清空之后不写回」的代号判断。
/// </summary>
public static class AudioFeatureStore
{
    public static AudioFeatureSave Save(
        TranslationCache cache, string trackKey, long durationMs, ChromaFeatures listen,
        int headTrimMs, int tailTrimMs, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(listen);

        if (string.IsNullOrEmpty(trackKey) || durationMs <= 0)
        {
            return new AudioFeatureSave("没有曲目或时长", ListenMergeDecision.First, 0, 0, ListenConsistency.Unknown);
        }

        var stored = cache.GetAudioFeatures(trackKey, durationMs);
        if (stored is { Status: ChromaBlobStatus.UnsupportedVersion })
        {
            // 新版本程序写的格式：原样留着，不许当坏档覆盖（见 ChromaFeatures.FormatVersion）。
            return new AudioFeatureSave("库里那份是更新的格式", ListenMergeDecision.First, stored.Listens, stored.Coverage,
                ListenConsistency.Unknown);
        }

        // 坏了的（截断、校验不对）当没有：stored.Features 为 null，这一遍就是第一份。
        var merged = ChromaListenMerge.Merge(stored?.Features, listen);

        var checks = stored?.Checks ?? [];
        if (merged.Decision != ListenMergeDecision.First)
        {
            checks = ListenCheck.Append(checks, ListenCheck.From(merged.Consistency, merged.Decision, now));
        }

        // 键里的时长用库里那一行原来的（合并时），不让它随每一遍的毫秒差漂走 ——
        // 漂几次之后，离第一次存的时长就可能超出容差，同一首歌在库里变成两行。
        var keyDuration = stored?.DurationMs ?? durationMs;
        var coverage = merged.Features.CoveredFraction(
            ChromaFeatures.FrameAt(headTrimMs), ChromaFeatures.FrameAt(keyDuration - tailTrimMs));
        cache.PutAudioFeatures(trackKey, keyDuration, merged.Features, coverage, checks);

        return new AudioFeatureSave(string.Empty, merged.Decision, merged.Features.Listens, coverage, merged.Consistency);
    }
}
