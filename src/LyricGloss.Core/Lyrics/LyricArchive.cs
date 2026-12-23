using System.Text;
using LyricGloss.Core.Interop;

namespace LyricGloss.Core.Lyrics;

/// <summary>这份归档的原文是从哪来的。</summary>
public enum LyricOrigin
{
    /// <summary>本机从 Apple Music 的 UIA 树上实际读到的。唯一允许落盘的来源。</summary>
    Observed,

    /// <summary>lrclib 下载的。只在内存里活一个会话，永不落盘 —— 理由见 <see cref="LyricArchive"/>。</summary>
    LrcLib,
}

/// <summary>
/// 一首歌的离线档案：原文行 + 它的时间轴 + 曲目身份。
///
/// 存在的理由只有一个：Apple Music 的歌词页一关，UIA 树里就再没有任何歌词行，
/// 而歌词条模式要求那时候仍然能随歌推进。除了"把听过的记下来"没有别的办法。
///
/// **只归档 <see cref="LyricOrigin.Observed"/>。** lrclib 的歌词允许在内存里用一个会话，
/// 但绝不写盘，因为离线路径上没有任何东西能证伪它：实时链路里
/// <c>LrcLyrics.MatchesExactly</c> 拿真实快照逐行比对，对不上就整份作废；
/// 离线时根本没有比对对象，同名不同版本（现场版、重录版、翻唱）会静默地显示另一首歌的词，
/// 还带着看起来很权威的时间戳。落盘之后这个错误会永久留在库里，且无法被后续的实时观测纠正。
/// </summary>
public sealed record LyricArchive(
    string TrackKey,
    string DocFingerprint,
    string Title,
    string Artist,
    string Album,
    IReadOnlyList<string> Lines,
    IReadOnlyList<long> Offsets,
    long DurationMs,
    LyricOrigin Origin,
    DateTimeOffset LastLiveAt)
{
    /// <summary>时长比对的容差。同一首歌在不同版本里差几秒是常事，差几十秒就是另一个版本了。</summary>
    public static readonly TimeSpan DurationTolerance = TimeSpan.FromSeconds(3);

    /// <summary>有时间轴，且它的长度与原文行数相符。</summary>
    public bool IsUsable => Lines.Count > 0 && Offsets.Count == Lines.Count && AnchorCount >= 2;

    /// <summary>实际观测到起点的行数。整张表越稀，离线推进时"卡在某一行"的概率越大。</summary>
    public int AnchorCount
    {
        get
        {
            var count = 0;
            foreach (var offset in Offsets)
            {
                if (offset >= 0) count++;
            }

            return count;
        }
    }

    /// <summary>
    /// 时长是否对得上。这是最便宜也最强的版本鉴别手段 ——
    /// 同名同艺人的现场版与录音室版，歌词完全不同，但时长几乎必然差出几十秒。
    /// 任一侧为 0（拿不到时长）时不做判断，宁可放过也不误杀。
    /// </summary>
    public bool DurationMatches(long otherMs)
    {
        if (DurationMs <= 0 || otherMs <= 0) return true;
        return Math.Abs(DurationMs - otherMs) <= DurationTolerance.TotalMilliseconds;
    }

    /// <summary>从一份实时快照造一条归档。</summary>
    public static LyricArchive FromSnapshot(
        LyricSnapshot snapshot, TrackInfo track, long durationMs, IReadOnlyList<long>? offsets = null) =>
        new(
            TrackIdentity.KeyFor(track.Title, track.Artist),
            snapshot.DocFingerprint,
            track.Title,
            track.Artist,
            track.Album,
            snapshot.ToTextArray(),
            offsets ?? [],
            durationMs,
            LyricOrigin.Observed,
            DateTimeOffset.UtcNow);
}

/// <summary>
/// 离线查档案时唯一能用的入口键。
///
/// 歌词页关着的时候手上只有 SMTC 给的曲名与艺人 —— 没有指纹（指纹是从歌词文本算的），
/// 所以档案表必须按曲目可查，指纹只能是列不能是入口。
/// </summary>
public static class TrackIdentity
{
    /// <summary>
    /// 归一化：去首尾空白、把内部连续空白折成一个空格、转大写。
    ///
    /// **刻意不剥 "(Remastered)" / "- Single" 这类后缀。** 那是模糊匹配，
    /// 而它会把现场版和录音室版折叠成同一个键 —— 那两者的歌词是不一样的，
    /// 折叠之后就会拿一首的词配另一首的时间轴，且完全无法察觉。
    /// 宁可同一首歌在库里存两条，也不要两首歌共用一条。
    /// </summary>
    public static string KeyFor(string? title, string? artist)
    {
        var sb = new StringBuilder();
        Append(sb, title);
        sb.Append('\u0001');   // 分隔符用控制字符：曲名与艺人里都不可能出现，不会撞键
        Append(sb, artist);
        return sb.ToString();
    }

    private static void Append(StringBuilder sb, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;

        var lastWasSpace = false;
        var started = false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (started) lastWasSpace = true;
                continue;
            }

            if (lastWasSpace) sb.Append(' ');
            sb.Append(char.ToUpperInvariant(ch));
            lastWasSpace = false;
            started = true;
        }
    }
}
