using System.Text.Json;
using System.Text.Json.Serialization;
using LyricGloss.Core.Lyrics;

namespace LyricGloss.Core.Audio;

/// <summary>
/// 一次「两遍对不对得上」的记录（G0-2 的原始数据）。只有数字，存在 <c>audio_features.consistency</c> 里，
/// 每首最多留最近 <see cref="MaxKept"/> 条。
/// </summary>
/// <param name="Offset">第二遍比库里那份晚几帧（100 ms 一帧）。</param>
/// <param name="Spread">分窗各自求出的最佳偏移，最大减最小（帧）。G0 门槛 ≤ 2 帧。</param>
/// <param name="Median">对齐后逐帧余弦的中位数。G0 门槛 ≥ 0.9。</param>
/// <param name="Peak">对齐后逐帧余弦的均值（互相关峰值）。</param>
/// <param name="Overlap">两边都有音级的帧数。</param>
/// <param name="Windows">分窗求偏移时有效的窗数。</param>
/// <param name="Decision">合并了（Merged）还是换掉了（Replaced）。</param>
/// <param name="At">记录时刻（Unix 毫秒）。</param>
public sealed record ListenCheck(
    [property: JsonPropertyName("o")] int Offset,
    [property: JsonPropertyName("s")] int Spread,
    [property: JsonPropertyName("m")] double Median,
    [property: JsonPropertyName("p")] double Peak,
    [property: JsonPropertyName("n")] int Overlap,
    [property: JsonPropertyName("w")] int Windows,
    [property: JsonPropertyName("d")] string Decision,
    [property: JsonPropertyName("t")] long At)
{
    /// <summary>每首最多留几条。够看出「每次都对得上」还是「时好时坏」，又不至于让一行越长越大。</summary>
    public const int MaxKept = 8;

    public static ListenCheck From(ListenConsistency c, ListenMergeDecision decision, DateTimeOffset at) => new(
        c.OffsetFrames, c.OffsetSpreadFrames, Math.Round(c.MedianCosine, 4), Math.Round(c.PeakMeanCosine, 4),
        c.OverlapFrames, c.WindowCount, decision.ToString(), at.ToUnixTimeMilliseconds());

    public static string Serialize(IReadOnlyList<ListenCheck> checks) =>
        checks.Count == 0 ? string.Empty : JsonSerializer.Serialize(checks);

    /// <summary>解不开当没有（库被手改过、旧版本没有这一列）。</summary>
    public static IReadOnlyList<ListenCheck> Parse(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<ListenCheck[]>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>旧的几条加上新的一条，只留最近 <see cref="MaxKept"/> 条。</summary>
    public static IReadOnlyList<ListenCheck> Append(IReadOnlyList<ListenCheck> existing, ListenCheck next)
    {
        var all = existing.Append(next).ToList();
        return all.Count <= MaxKept ? all : all.GetRange(all.Count - MaxKept, MaxKept);
    }
}

/// <summary>库里的一行和声轮廓。<see cref="Status"/> 不是 Ok 时 <see cref="Features"/> 为 null。</summary>
/// <param name="DurationMs">存的时候的时长（键的一部分）。</param>
/// <param name="UpdatedAtMs">最后一次写入（Unix 毫秒）。当「特征版本号」用：写一次变一次。</param>
public sealed record AudioFeatureRow(
    string TrackKey,
    long DurationMs,
    ChromaBlobStatus Status,
    ChromaFeatures? Features,
    int Listens,
    double Coverage,
    IReadOnlyList<ListenCheck> Checks,
    long UpdatedAtMs);
