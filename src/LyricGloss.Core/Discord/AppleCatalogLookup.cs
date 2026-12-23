using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;

namespace LyricGloss.Core.Discord;

public enum AppleCatalogStatus
{
    Found,

    /// <summary>问到了，但没有一份对得上（冷门、区域版、写法不同）。本次运行里不再问这一首。</summary>
    NotFound,

    /// <summary>这一次没问成（网络、超时、限流、脏 JSON）。不等于没有：过一阵再问。</summary>
    Unavailable,
}

public sealed record AppleCatalogResult(AppleCatalogStatus Status, AppleCatalogMatch? Match);

/// <summary>
/// 去 Apple 的公开搜索接口（iTunes Search API，不用登录、不用密钥）找这一首的封面与 Apple Music 链接，给 Discord 状态卡用。
///
/// **会把曲名与艺人发给 Apple**（<c>itunes.apple.com</c>）—— 设置里写明、可以单独关。
/// 别的什么都不发：不带 Apple ID、不带本机信息，歌词一个字都不发。结果只在内存里（本次运行），不落库。
///
/// 认哪一份：曲名（规整之后）相等、艺人相等或互相包含，才算候选；再按专辑相同、时长相近打分，取最高的，平分取搜索排得靠前的。
/// 对不上就不给 —— 封面是给别人看的，挂一张别的歌的封面比挂 Apple Music 的图标糟。
/// </summary>
public sealed class AppleCatalogLookup : IDisposable
{
    private const string Endpoint = "https://itunes.apple.com/search";

    /// <summary>刻意全 ASCII（HTTP 头里的非 ASCII 各家处理不一）。</summary>
    private const string UserAgentString = "LyricGloss/1.0 (Discord presence for Apple Music on Windows)";

    internal const int Limit = 25;
    internal const string FallbackCountry = "us";

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);

    /// <summary>本次运行里记住多少首的结论。一首一条，切歌来回切不用重问。</summary>
    internal const int CacheCapacity = 128;

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly object _gate = new();
    private readonly Dictionary<string, AppleCatalogResult> _cache = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    public AppleCatalogLookup(HttpClient? http = null)
    {
        _ownsHttp = http is null;
        _http = http ?? new HttpClient();
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgentString);
        }
    }

    /// <summary>
    /// 这台机器的商店区（两个小写字母）。读不出来时用 us。
    /// 区只影响搜得到哪些歌、链接指向哪个区的商店；本区没搜到时会再按 us 区搜一次。
    /// </summary>
    public static string LocalCountry()
    {
        try
        {
            var code = RegionInfo.CurrentRegion.TwoLetterISORegionName;
            return IsCountryCode(code) ? code.ToLowerInvariant() : FallbackCountry;
        }
        catch (ArgumentException)
        {
            return FallbackCountry;
        }
    }

    private static bool IsCountryCode(string? code) =>
        code is { Length: 2 } && char.IsAsciiLetter(code[0]) && char.IsAsciiLetter(code[1]);

    /// <summary>
    /// 找这一首。永不抛（调用方取消除外）。「没有」会记住（本次运行不再问），「没问成」不记。
    /// </summary>
    public async Task<AppleCatalogResult> FindAsync(TrackInfo track, TimeSpan duration, string country, CancellationToken ct)
    {
        if (track.IsEmpty || LyricText.Normalize(track.Title).Length == 0)
        {
            return new AppleCatalogResult(AppleCatalogStatus.NotFound, null);
        }

        var key = $"{track.Title}\n{track.Artist}\n{track.Album}";
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var known)) return known;
        }

        var region = IsCountryCode(country) ? country.ToLowerInvariant() : FallbackCountry;
        var started = Environment.TickCount64;

        var (result, candidates) = await SearchAsync(track, duration, region, ct).ConfigureAwait(false);
        var fellBack = false;
        if (result.Status == AppleCatalogStatus.NotFound && region != FallbackCountry)
        {
            var (again, moreCandidates) = await SearchAsync(track, duration, FallbackCountry, ct).ConfigureAwait(false);
            candidates += moreCandidates;

            // us 区没问成的话整件事算没问成（不记成「没有」，过一阵两个区都再问）。
            if (again.Status != AppleCatalogStatus.NotFound)
            {
                result = again;
                fellBack = again.Status == AppleCatalogStatus.Found;
            }
        }

        var verdict = result.Status switch
        {
            AppleCatalogStatus.Found => fellBack ? "认出来了（本区没有，按 us 区）" : "认出来了",
            AppleCatalogStatus.NotFound => "没有对得上的",
            _ => "这一次没问成",
        };
        Log.Write($"[Discord] 封面查询 {verdict} 候选={candidates} 用时={Environment.TickCount64 - started}ms");

        if (result.Status != AppleCatalogStatus.Unavailable) Remember(key, result);
        return result;
    }

    private void Remember(string key, AppleCatalogResult result)
    {
        lock (_gate)
        {
            if (_cache.ContainsKey(key)) return;
            _cache[key] = result;
            _order.Enqueue(key);
            while (_order.Count > CacheCapacity) _cache.Remove(_order.Dequeue());
        }
    }

    private async Task<(AppleCatalogResult Result, int Candidates)> SearchAsync(
        TrackInfo track, TimeSpan duration, string country, CancellationToken ct)
    {
        var term = Uri.EscapeDataString($"{track.Title} {track.Artist}".Trim());
        var url = $"{Endpoint}?term={term}&media=music&entity=song&limit={Limit}&country={country}";

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);

        try
        {
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return (new AppleCatalogResult(ClassifyFailure((int)response.StatusCode), null), 0);
            }

            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            var items = Parse(body);
            if (items is null) return (new AppleCatalogResult(AppleCatalogStatus.Unavailable, null), 0);

            var match = Pick(track, duration, items, out var candidates);
            return (new AppleCatalogResult(match is null ? AppleCatalogStatus.NotFound : AppleCatalogStatus.Found, match), candidates);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (new AppleCatalogResult(AppleCatalogStatus.Unavailable, null), 0);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
        {
            return (new AppleCatalogResult(AppleCatalogStatus.Unavailable, null), 0);
        }
    }

    /// <summary>
    /// 搜索回了一个失败的状态码算什么。限流（403 / 429）、超时（408）、5xx 是这一次没问成，过一阵再问；
    /// 别的 4xx（400 参数不对、404）算「这一区没有」：本机区不是 Apple 的商店区（区域格式设成没有 Apple Music 的国家）时
    /// 接口回 400，算没问成的话永远不退回 us 区、每分钟把曲名艺人再发一遍（代码审查查出来的；400 这个回法是推断，没实测）。
    /// </summary>
    internal static AppleCatalogStatus ClassifyFailure(int statusCode) =>
        statusCode is 403 or 408 or 429 or >= 500 ? AppleCatalogStatus.Unavailable : AppleCatalogStatus.NotFound;

    /// <summary>搜索结果里的一首（只取要用的几样）。</summary>
    internal sealed record CatalogItem(
        string TrackName, string ArtistName, string CollectionName, long TrackTimeMillis, string ArtworkUrl100, string TrackViewUrl);

    /// <summary>解析搜索结果。不是那个形状（脏 JSON、没有 results）返回 null。</summary>
    internal static IReadOnlyList<CatalogItem>? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("results", out var results)
                || results.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var items = new List<CatalogItem>();
            foreach (var item in results.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (Text(item, "kind") is { Length: > 0 } kind && kind != "song") continue;

                items.Add(new CatalogItem(
                    Text(item, "trackName"),
                    Text(item, "artistName"),
                    Text(item, "collectionName"),
                    item.TryGetProperty("trackTimeMillis", out var ms) && ms.ValueKind == JsonValueKind.Number
                        && ms.TryGetInt64(out var millis) ? millis : 0,
                    Text(item, "artworkUrl100"),
                    Text(item, "trackViewUrl")));
            }

            return items;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    /// <summary>采信的下限：曲名与艺人都只是「差不多」（宽松曲名 2 + 艺人按名字对上其中一位 1）时，得有专辑或时长作证。</summary>
    internal const int MinScore = 5;

    /// <summary>
    /// 从搜索结果里挑这一首。曲名与艺人是门槛，专辑与时长只打分，总分不到 <see cref="MinScore"/> 不认。
    ///
    /// 艺人：整串规整后相等 +3；否则按「,」「&amp;」「feat.」这类分隔拆成一位一位的名字，有一位逐字相同 +1；都不是就不认。
    /// **不按子串认**：第一版按规整后的子串包含，Eve 认成了 Steve Aoki、AI 认成了 Kaito Ishikawa（代码审查查出来的），
    /// 挂出去的是别的歌的封面和链接。
    /// </summary>
    internal static AppleCatalogMatch? Pick(TrackInfo track, TimeSpan duration, IReadOnlyList<CatalogItem> items, out int candidates)
    {
        candidates = 0;
        var title = LyricText.Normalize(track.Title);
        var looseTitle = LyricText.Normalize(StripDecorations(track.Title));
        var artist = LyricText.Normalize(track.Artist);
        var album = LyricText.Normalize(track.Album);
        var looseAlbum = LyricText.Normalize(StripReleaseSuffix(track.Album));
        if (title.Length == 0 || artist.Length == 0) return null;

        CatalogItem? best = null;
        var bestScore = int.MinValue;

        foreach (var item in items)
        {
            var itemTitle = LyricText.Normalize(item.TrackName);
            int score;
            if (itemTitle.Length > 0 && itemTitle == title) score = 4;
            else if (looseTitle.Length > 0 && LyricText.Normalize(StripDecorations(item.TrackName)) == looseTitle) score = 2;
            else continue;

            var itemArtist = LyricText.Normalize(item.ArtistName);
            if (itemArtist.Length == 0) continue;
            if (itemArtist == artist) score += 3;
            else if (SharesArtist(track.Artist, item.ArtistName)) score += 1;
            else continue;

            if (!DiscordText.IsUsableUrl(item.TrackViewUrl) && !DiscordText.IsUsableUrl(item.ArtworkUrl100)) continue;

            candidates++;

            var itemAlbum = LyricText.Normalize(item.CollectionName);
            if (album.Length > 0 && itemAlbum == album) score += 3;
            else if (looseAlbum.Length > 0 && LyricText.Normalize(StripReleaseSuffix(item.CollectionName)) == looseAlbum) score += 2;

            if (duration > TimeSpan.Zero && item.TrackTimeMillis > 0)
            {
                var off = Math.Abs(item.TrackTimeMillis - (long)duration.TotalMilliseconds);
                if (off <= 3000) score += 2;
                else if (off <= 10_000) score += 1;
                else if (off > 15_000) score -= 2;
            }

            if (score < MinScore) continue;

            if (score > bestScore)
            {
                best = item;
                bestScore = score;
            }
        }

        if (best is null) return null;

        var artwork = DiscordText.IsUsableUrl(best.ArtworkUrl100) ? Enlarge(best.ArtworkUrl100) : string.Empty;
        var link = DiscordText.IsUsableUrl(best.TrackViewUrl) ? StripTracking(best.TrackViewUrl) : string.Empty;
        return new AppleCatalogMatch(artwork, link);
    }

    private static readonly Regex ArtistSeparator = new(
        @"\s*(?:,|，|、|&|＆|\+|/|;|；|\bfeat(?:\.|\b)|\bft(?:\.|\b)|\bwith\b|\band\b|\s[x×]\s)\s*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    /// <summary>两边的艺人拆成一位一位的名字之后，有没有一位逐字相同（规整之后，至少 2 个字）。</summary>
    internal static bool SharesArtist(string a, string b)
    {
        var left = ArtistNames(a);
        if (left.Count == 0) return false;
        foreach (var name in ArtistNames(b))
        {
            if (left.Contains(name)) return true;
        }

        return false;
    }

    private static HashSet<string> ArtistNames(string artist)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        string[] parts;
        try
        {
            parts = ArtistSeparator.Split(artist);
        }
        catch (RegexMatchTimeoutException)
        {
            parts = [artist];
        }

        foreach (var part in parts)
        {
            var name = LyricText.Normalize(part);
            if (name.Length >= 2) names.Add(name);
        }

        return names;
    }

    /// <summary>100×100 的缩略图换成 512×512 的（Apple 的图床按路径里的尺寸出图）。没有那一段就原样用。</summary>
    internal static string Enlarge(string artworkUrl)
    {
        var at = artworkUrl.LastIndexOf("100x100", StringComparison.Ordinal);
        return at < 0 ? artworkUrl : artworkUrl[..at] + "512x512" + artworkUrl[(at + "100x100".Length)..];
    }

    /// <summary>去掉链接里的来源标记 <c>uo=4</c>（给别人点的链接，不带这个）。</summary>
    internal static string StripTracking(string url)
    {
        var cleaned = url.Replace("&uo=4", string.Empty, StringComparison.Ordinal);
        cleaned = cleaned.Replace("?uo=4&", "?", StringComparison.Ordinal);
        if (cleaned.EndsWith("?uo=4", StringComparison.Ordinal)) cleaned = cleaned[..^"?uo=4".Length];
        return cleaned;
    }

    private static readonly Regex Decorations = new(
        @"\s*(\([^)]*\)|\[[^\]]*\]|（[^）]*）|【[^】]*】)|\s+-\s+.*$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    private static readonly Regex ReleaseSuffix = new(
        @"\s+-\s+(Single|EP)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50));

    /// <summary>去掉括号里的（feat. …、Remastered、Live…）与「 - 」后面的版本说明，曲名的宽松比较用。</summary>
    internal static string StripDecorations(string text)
    {
        try
        {
            return Decorations.Replace(text, string.Empty).Trim();
        }
        catch (RegexMatchTimeoutException)
        {
            return text;
        }
    }

    private static string StripReleaseSuffix(string text)
    {
        try
        {
            return ReleaseSuffix.Replace(text, string.Empty).Trim();
        }
        catch (RegexMatchTimeoutException)
        {
            return text;
        }
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
