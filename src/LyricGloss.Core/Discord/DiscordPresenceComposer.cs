using LyricGloss.Core.Interop;

namespace LyricGloss.Core.Discord;

/// <summary>Apple 公开目录里认出来的这一首：封面图与「在 Apple Music 打开」的链接。</summary>
public sealed record AppleCatalogMatch(string ArtworkUrl, string TrackUrl);

/// <summary>
/// 把「此刻在放什么、放到哪、唱到哪一句」拼成一份 <see cref="DiscordActivity"/>。纯函数，时刻由调用方给。
///
/// 版式：
/// <list type="bullet">
///   <item>details = 歌名、state = 艺人；成员列表那一小行是「正在听 艺人」。</item>
///   <item>封面悬停文字 = 当前这句歌词（只放原文）；没有在唱的那一句（前奏、间奏、没开歌词、没有歌词）时放专辑名。</item>
///   <item>在放：进度条（起点 = 现在 − 位置，终点 = 起点 + 时长；时长不知道就只给起点）。
///   暂停：不给进度（Discord 上停住），右下角一个暂停的小图标。</item>
///   <item>封面：Apple 公开目录里认出来的那张；没认出来（或者关了这一项）用应用自带的图标。
///   认出来了还带一颗「在 Apple Music 打开」的按钮。</item>
/// </list>
///
/// 图标的两个键（<see cref="DefaultImageKey"/> / <see cref="PauseImageKey"/>）是使用者在自己那个 Discord 应用里上传的素材名；
/// 没上传时 Discord 上那两处就是空的，其余照常。
/// </summary>
public static class DiscordPresenceComposer
{
    public const string DefaultImageKey = "icon";
    public const string PauseImageKey = "paused";
    public const string OpenInAppleMusic = "在 Apple Music 打开";
    public const string PausedText = "已暂停";

    /// <param name="lyric">当前这句原文（已经按「只滞后」挑好的）；null / 空 = 没有，悬停文字放专辑名。关了「显示当前这句歌词」时传 null。</param>
    /// <param name="catalog">Apple 目录里认出来的这一首；没认出来、还没查完、关了这一项时传 null。</param>
    public static DiscordActivity? Compose(
        TrackInfo track,
        bool isPlaying,
        TimeSpan position,
        TimeSpan duration,
        long nowUnixMs,
        string? lyric,
        AppleCatalogMatch? catalog)
    {
        if (track.IsEmpty) return null;

        var title = DiscordText.Fit(track.Title);
        var artist = DiscordText.Fit(track.Artist);
        var details = title ?? artist;
        if (details is null) return null;
        var state = title is null ? null : artist;

        var largeText = DiscordText.Fit(lyric) ?? DiscordText.Fit(track.Album);

        // 图片链接比按钮链接短得多（256 vs 512）：封面链接太长时用应用自带的图标，按钮照给。
        var cover = catalog is not null && DiscordText.IsUsableImageUrl(catalog.ArtworkUrl) ? catalog.ArtworkUrl : DefaultImageKey;
        var button = catalog is not null && DiscordText.IsUsableUrl(catalog.TrackUrl)
            ? new DiscordButton(OpenInAppleMusic, catalog.TrackUrl)
            : null;

        long? start = null;
        long? end = null;
        if (isPlaying)
        {
            var at = position < TimeSpan.Zero ? TimeSpan.Zero : position;
            if (duration > TimeSpan.Zero && at > duration) at = duration;

            start = nowUnixMs - (long)at.TotalMilliseconds;
            if (duration > TimeSpan.Zero) end = start + (long)duration.TotalMilliseconds;
        }

        return new DiscordActivity(
            Details: details,
            State: state,
            LargeImage: cover,
            LargeText: largeText,
            SmallImage: isPlaying ? null : PauseImageKey,
            SmallText: isPlaying ? null : PausedText,
            StartMs: start,
            EndMs: end,
            Button: button);
    }
}
