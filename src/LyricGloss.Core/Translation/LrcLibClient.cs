using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Lyrics;

namespace LyricGloss.Core.Translation;

/// <summary>
/// lrclib.net 歌词查询客户端，用于"切歌时提前把翻译做好"的预热路径，以及只借时间戳的播种
/// （<c>LrcTimelineSeeder</c>）。两条路共用一个实例，也就共用 429 之后的冷却。
///
/// 存在的理由：歌词行只在 Apple Music 歌词面板打开时才出现在 UIA 树里，
/// 所以正常路径必须等用户点开歌词页才能开始翻译。SMTC 在切歌瞬间就能拿到
/// 曲名/艺人/专辑/时长，用它去 lrclib 取一份歌词先翻着，用户点开时直接命中缓存。
///
/// 但这条路径是**纯投机**的：lrclib 的文本来自社区上传，和 Apple Music 的渲染文本
/// 很可能对不上（标点、和声括号、Feat 段落、空行）。因此本类只负责"取回来 + 严格判等"，
/// 判等不过就整份作废（见 <see cref="LrcLyrics.MatchesExactly"/>）。
/// 这里刻意**不提供**任何模糊匹配 / 相似度对齐 / 时间轴映射 ——
/// 预热失败只是白费一次翻译，译文错行则是不可接受的。
/// </summary>
public sealed class LrcLibClient : IDisposable
{
    private const string Endpoint = "https://lrclib.net/api/get";

    /// <summary>
    /// 多候选搜索。<c>/api/get</c> 只返回它认为最好的**一份**，而我们的判据是
    /// "与 Apple Music 逐行完全相等" —— 同一首歌在 lrclib 上常有好几份转写
    /// （罗马字 / 假名 / 不同版本），只试一份等于把命中率交给运气。
    /// </summary>
    private const string SearchEndpoint = "https://lrclib.net/api/search";

    /// <summary>搜索最多试几份。再多就是拿别人的服务器换一个越来越不可能的匹配。</summary>
    private const int MaxSearchCandidates = 8;

    /// <summary>
    /// lrclib 的礼仪要求 UA 能标识出调用方。刻意全 ASCII：
    /// HTTP 头对非 ASCII 字符的处理各家不一，中文写进去可能被拒或被乱码化。
    /// </summary>
    private const string UserAgentString =
        "LyricGloss/1.0 (Chinese lyrics overlay for Apple Music on Windows)";

    /// <summary>
    /// 预热是后台投机行为，卡住不值得等。超时不走 HttpClient.Timeout 而是走链接令牌，
    /// 因为外部注入的 HttpClient 归调用方所有，不该被我们改属性。
    /// </summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);

    /// <summary>429 没带 Retry-After 时冷却多久。拍的：lrclib 的限流窗口没有公开文档。</summary>
    internal static readonly TimeSpan DefaultCooldown = TimeSpan.FromSeconds(60);

    /// <summary>Retry-After 给 0、或者给了一个已经过去的日期时，至少也歇这么久。</summary>
    internal static readonly TimeSpan MinCooldown = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Retry-After 的上限。一个离谱的值（或者对方配错了）不该让这个功能整个会话都用不了；
    /// 每首歌自己还有 1、5、15 分钟的退避（<c>LrcSeedSchedule</c>），一小时之后最多也就是再问几次。
    /// </summary>
    internal static readonly TimeSpan MaxCooldown = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>冷却到什么时候（UTC ticks）。播种与预热可能同时在线程池上收到 429，用 Interlocked 读写。</summary>
    private long _cooldownUntilTicks;

    private readonly HttpClient _http;

    /// <summary>只有自己 new 出来的 HttpClient 才由自己释放；注入的归调用方管。</summary>
    private readonly bool _ownsHttp;

    public LrcLibClient(HttpClient? http = null)
    {
        _ownsHttp = http is null;
        _http = http ?? new HttpClient();

        // 注入的客户端可能已经带了 UA（测试桩、共享实例），不要覆盖它的。
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgentString);
        }
    }

    /// <summary>
    /// 按曲名/艺人/专辑/时长查询。结果分三种（<see cref="LrcLibStatus"/>）：
    ///
    /// - 「没有」是**常态**而非错误：lrclib 是社区库，冷门曲、区域版本、现场版大量缺失，404 每天都会遇到。
    /// - 「这一次没问成」（429、5xx、超时、网络错、脏 JSON、冷却中）**不等于没有**。原来两者都返回 null，
    ///   被播种那边判成「lrclib 没有这首」、本会话再也不问 —— 实测 2026-10-15 / 10-17 的 13 次播种里 12 次是 429 / 503，
    ///   歌词条上一律写着「lrclib 上没有这首」。
    ///
    /// 唯一会抛出的是调用方主动取消（切歌太快、程序退出），那属于调用方语义，必须如实传播。
    /// </summary>
    /// <param name="logTag">日志前缀，由调用方给（播种是 <c>[时间轴]</c>、预热是 <c>[预取]</c>）——
    /// 原来一律写「[预取] … 放弃预热」，而用户的预热是关着的，读日志的人会被带到错的功能上去。</param>
    public async Task<LrcLibFetch> FetchAsync(
        string title, string artist, string album, TimeSpan duration, string logTag, CancellationToken ct)
    {
        // lrclib 的 /api/get 以 track_name + artist_name 为主键，缺一个查不出东西，直接省掉这次往返。
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist))
        {
            return new LrcLibFetch(LrcLibStatus.NotFound, null, "缺曲名或艺人");
        }

        if (CoolingDown(out var cooling)) return new LrcLibFetch(LrcLibStatus.Unavailable, null, cooling);

        var url = BuildUrl(title, artist, album, duration);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);

        var startedAt = DateTimeOffset.UtcNow;

        try
        {
            using var response = await _http
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var (status, detail) = Classify(response, logTag, "get");
                return new LrcLibFetch(status, null, detail);
            }

            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var payload = await JsonSerializer
                .DeserializeAsync<GetResponse>(stream, JsonOptions, timeout.Token)
                .ConfigureAwait(false);

            var lyrics = Parse(payload);
            var elapsed = (DateTimeOffset.UtcNow - startedAt).TotalMilliseconds;

            // 只记条数与耗时。歌词文本一律不进日志。
            Log.Write(lyrics is null
                ? $"{logTag} lrclib 命中但无可用歌词，{elapsed:0}ms"
                : $"{logTag} lrclib 取到 {lyrics.Lines.Count} 行，同步={lyrics.Synced}，{elapsed:0}ms");

            return lyrics is null
                ? new LrcLibFetch(LrcLibStatus.NotFound, null, "无可用歌词")
                : new LrcLibFetch(LrcLibStatus.Found, lyrics, "200");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 调用方取消（切歌 / 退出）与"我们自己超时"必须区分开，前者要如实抛回去。
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            // IOException：正文是边读边收的（ResponseHeadersRead），读到一半连接断了抛的是它，不会包成 HttpRequestException。
            var detail = Describe(ex);
            Log.Write($"{logTag} lrclib 请求失败：{detail}");
            return new LrcLibFetch(LrcLibStatus.Unavailable, null, detail);
        }
    }

    /// <summary>
    /// 按曲名 + 艺人搜出全部候选，**按同步优先**排序。
    ///
    /// 三种结局与 <see cref="FetchAsync"/> 相同：一份带时间戳的都没有是「没有」；
    /// 非 2xx、网络错、脏 JSON 是「这一次没问成」—— 原来这些一律静默返回空表、一行日志都没有，
    /// 和「搜了，真没有」分不出来。取消照常抛回去。
    /// </summary>
    public async Task<LrcLibSearch> SearchAsync(
        string title, string artist, string logTag, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist))
        {
            return new LrcLibSearch(LrcLibStatus.NotFound, [], "缺曲名或艺人");
        }

        if (CoolingDown(out var cooling)) return new LrcLibSearch(LrcLibStatus.Unavailable, [], cooling);

        var url = new StringBuilder(SearchEndpoint)
            .Append("?track_name=").Append(Uri.EscapeDataString(title.Trim()))
            .Append("&artist_name=").Append(Uri.EscapeDataString(artist.Trim()))
            .ToString();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);

        var startedAt = DateTimeOffset.UtcNow;

        try
        {
            using var response = await _http
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var (status, detail) = Classify(response, logTag, "search");
                return new LrcLibSearch(status, [], detail);
            }

            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var payload = await JsonSerializer
                .DeserializeAsync<GetResponse[]>(stream, JsonOptions, timeout.Token)
                .ConfigureAwait(false);

            if (payload is null) return new LrcLibSearch(LrcLibStatus.NotFound, [], "空");

            var results = new List<LrcLyrics>(Math.Min(payload.Length, MaxSearchCandidates));
            foreach (var item in payload)
            {
                var parsed = Parse(item);

                // 没有时间戳的那些对"补时间轴"毫无用处，先筛掉，别占候选名额。
                if (parsed is not { Synced: true }) continue;

                results.Add(parsed);
                if (results.Count >= MaxSearchCandidates) break;
            }

            var elapsed = (DateTimeOffset.UtcNow - startedAt).TotalMilliseconds;
            Log.Write($"{logTag} lrclib 搜到 {payload.Length} 份，带时间戳 {results.Count} 份，{elapsed:0}ms");

            return new LrcLibSearch(
                results.Count > 0 ? LrcLibStatus.Found : LrcLibStatus.NotFound,
                results,
                $"{payload.Length} 份 / 带时间戳 {results.Count} 份");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            var detail = Describe(ex);
            Log.Write($"{logTag} lrclib 搜索失败：{detail}");
            return new LrcLibSearch(LrcLibStatus.Unavailable, [], detail);
        }
    }

    /// <summary>
    /// 冷却还剩多久（lrclib 回过 429 之后）。冷却期间 <see cref="FetchAsync"/> / <see cref="SearchAsync"/>
    /// 一个请求都不发、直接答「这一次没问成」—— 不管是播种还是预热，共用这一个客户端，也就共用这一个冷却。
    /// 不设的话一次 429 之后每首歌各打一次（get 加 search 是两次），正是在被限流时继续加压。
    /// </summary>
    public TimeSpan CooldownRemaining
    {
        get
        {
            var left = Interlocked.Read(ref _cooldownUntilTicks) - Clock().UtcTicks;
            return left > 0 ? TimeSpan.FromTicks(left) : TimeSpan.Zero;
        }
    }

    /// <summary>测试里换成假钟。</summary>
    internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    private bool CoolingDown(out string detail)
    {
        var left = CooldownRemaining;
        detail = left > TimeSpan.Zero ? $"冷却中，还剩 {Math.Ceiling(left.TotalSeconds):0} 秒" : string.Empty;
        return left > TimeSpan.Zero;
    }

    /// <summary>
    /// 非 2xx 算哪一种。429 / 408 / 5xx 是「这一次没问成」（429 另外开冷却）；
    /// 404 与别的 4xx 是「没有」—— 后者是请求本身不对，再问一遍也一样。
    /// </summary>
    private (LrcLibStatus Status, string Detail) Classify(HttpResponseMessage response, string logTag, string endpoint)
    {
        var code = (int)response.StatusCode;
        var detail = code.ToString(CultureInfo.InvariantCulture);

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var wait = StartCooldown(response.Headers.RetryAfter);
            Log.Write($"{logTag} lrclib {endpoint} 返回 429，暂时不可用，{wait.TotalSeconds:0} 秒内不再问它");
            return (LrcLibStatus.Unavailable, detail);
        }

        if (response.StatusCode == HttpStatusCode.RequestTimeout || code >= 500)
        {
            Log.Write($"{logTag} lrclib {endpoint} 返回 {code}，暂时不可用");
            return (LrcLibStatus.Unavailable, detail);
        }

        Log.Write(response.StatusCode == HttpStatusCode.NotFound
            ? $"{logTag} lrclib 无此曲目（{endpoint} 404）"
            : $"{logTag} lrclib {endpoint} 返回 {code}，当作没有");
        return (LrcLibStatus.NotFound, detail);
    }

    /// <summary>按 Retry-After 开冷却，返回冷却多久。只往后推、不往前拉：两路并发各收到一个 429 时取晚的那个。</summary>
    private TimeSpan StartCooldown(RetryConditionHeaderValue? retryAfter)
    {
        var now = Clock();
        var wait = retryAfter switch
        {
            { Delta: { } delta } => delta,
            { Date: { } date } => date - now,
            _ => DefaultCooldown,
        };

        if (wait < MinCooldown) wait = MinCooldown;
        if (wait > MaxCooldown) wait = MaxCooldown;

        var until = (now + wait).UtcTicks;
        long seen;
        do
        {
            seen = Interlocked.Read(ref _cooldownUntilTicks);
            if (seen >= until) break;
        }
        while (Interlocked.CompareExchange(ref _cooldownUntilTicks, until, seen) != seen);

        return wait;
    }

    /// <summary>只有异常类型（与「超时」）进日志，不带消息 —— 消息里可能拼着请求地址，也就是曲名。</summary>
    private static string Describe(Exception ex) => ex is OperationCanceledException ? "超时" : ex.GetType().Name;

    private static string BuildUrl(string title, string artist, string album, TimeSpan duration)
    {
        var sb = new StringBuilder(Endpoint)
            .Append("?track_name=").Append(Uri.EscapeDataString(title.Trim()))
            .Append("&artist_name=").Append(Uri.EscapeDataString(artist.Trim()));

        // 专辑名在不同区域曲库里差异很大（"(Deluxe)"、"- EP"），空着比填错更容易查到。
        if (!string.IsNullOrWhiteSpace(album))
        {
            sb.Append("&album_name=").Append(Uri.EscapeDataString(album.Trim()));
        }

        // 时长参数会让 lrclib 做 ±2 秒的匹配；SMTC 还没拿到时长时传 0 只会把命中率打没，不如不传。
        var seconds = (int)Math.Round(duration.TotalSeconds);
        if (seconds > 0)
        {
            sb.Append("&duration=").Append(seconds.ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    /// <summary>
    /// 优先用带时间戳的版本：预热之外，时间轴对将来做"点击歌词跳转"之类的功能也有用。
    /// syncedLyrics 解析后一行都不剩时才退回 plainLyrics。
    /// </summary>
    private static LrcLyrics? Parse(GetResponse? payload)
    {
        if (payload is null) return null;

        var lyrics = ParseText(payload);
        return lyrics is null ? null : lyrics with { Duration = payload.Length };
    }

    private static LrcLyrics? ParseText(GetResponse payload)
    {
        // 纯器乐曲两个歌词字段都是空的，提前退出只是让日志读起来不像出错。
        if (payload.Instrumental) return null;

        if (!string.IsNullOrWhiteSpace(payload.SyncedLyrics))
        {
            var synced = ParseSynced(payload.SyncedLyrics);
            if (synced is not null) return synced;
        }

        if (!string.IsNullOrWhiteSpace(payload.PlainLyrics))
        {
            return ParsePlain(payload.PlainLyrics);
        }

        return null;
    }

    /// <summary>
    /// 解析 <c>[mm:ss.xx]文本</c> 格式。
    ///
    /// 三个刻意的取舍：
    /// 1. 一行可以带多个时间标签（副歌复用），按标签展开成多条，再按时间稳定排序 ——
    ///    这才是播放器实际显示的行序，也才可能和 Apple Music 的行序对上。
    /// 2. <c>[ar:]</c>/<c>[ti:]</c>/<c>[offset:]</c> 这类元数据行整行丢弃：它们不是歌词，
    ///    留下来必然让行数对不上。
    /// 3. **纯时间戳无文本的行（间奏）一律丢弃**。这一条直接决定预热能不能对上：
    ///    LRC 里的空行多数只是给上一句标个结束时间，属于文件格式的产物；
    ///    而 Apple Music 的间奏是一个跳动的圆点动画，UIA 树里拿不到对应的文本行。
    ///    既然判等是全有或全无，多留一行空行就等于整份作废，丢弃是期望值更高的一侧。
    ///    （若实测发现 Apple Music 确实会给间奏一个空文本行，改这里是唯一的开关。）
    /// </summary>
    private static LrcLyrics? ParseSynced(string raw)
    {
        List<(TimeSpan At, string Text)> entries = [];

        foreach (var rawLine in SplitLines(raw))
        {
            var (tags, text) = SplitTags(rawLine);
            if (tags.Count == 0) continue;          // 元数据行，或 synced 段落里混进来的裸文本
            if (text.Length == 0) continue;         // 间奏，见上面第 3 点

            foreach (var at in tags) entries.Add((at, text));
        }

        if (entries.Count == 0) return null;

        // OrderBy 是稳定排序：同一时间戳的多行会保持文件里的先后顺序。
        var ordered = entries.OrderBy(e => e.At).ToList();

        string[] lines = new string[ordered.Count];
        TimeSpan[] offsets = new TimeSpan[ordered.Count];
        for (var i = 0; i < ordered.Count; i++)
        {
            lines[i] = ordered[i].Text;
            offsets[i] = ordered[i].At;
        }

        return new LrcLyrics(lines, offsets, Synced: true);
    }

    /// <summary>纯文本歌词：没有时间轴可用，空行同样丢弃，理由与 <see cref="ParseSynced"/> 一致。</summary>
    private static LrcLyrics? ParsePlain(string raw)
    {
        List<string> lines = [];

        foreach (var rawLine in SplitLines(raw))
        {
            var text = rawLine.Trim();
            if (text.Length == 0) continue;

            // plainLyrics 里常残留 [ti:] 这类元数据、以及 [Verse 1]/[Chorus] 段落标记。
            // 两者 Apple Music 都不渲染，用同一套逻辑筛掉（SplitTags 对无法解析成时间的行首标签返回空）。
            var (tags, stripped) = SplitTags(rawLine);
            if (tags.Count == 0 && stripped.Length == 0) continue;

            lines.Add(tags.Count > 0 ? stripped : text);
        }

        if (lines.Count == 0) return null;

        return new LrcLyrics(lines, [], Synced: false);
    }

    private static string[] SplitLines(string raw) =>
        raw.Replace("\r\n", "\n", StringComparison.Ordinal)
           .Replace('\r', '\n')
           .Split('\n');

    /// <summary>
    /// 剥掉行首连续的方括号标签。返回解析成功的时间戳列表与剩余文本（已 trim）。
    ///
    /// 手写扫描而不是正则：这里要区分"时间标签"和"元数据标签"，还要支持一行多个标签，
    /// 正则写出来要么漏掉 <c>[00:12]</c> 这种无小数的写法，要么把 <c>[offset:+500]</c>
    /// 误当成时间。逐字符扫一遍反而更短也更好读。
    /// </summary>
    private static (List<TimeSpan> Tags, string Text) SplitTags(string line)
    {
        List<TimeSpan> tags = [];
        var pos = 0;

        while (pos < line.Length && line[pos] == '[')
        {
            var close = line.IndexOf(']', pos + 1);
            if (close < 0) break;

            if (!TryParseTimeTag(line.AsSpan(pos + 1, close - pos - 1), out var at))
            {
                // 行首就是元数据标签（[ar:]、[offset:]…）：整行不是歌词，交给调用方按 Tags 为空丢弃。
                // 若前面已经吃到过时间标签，说明这个方括号属于歌词正文（例如 "[Chorus]"），停止剥离。
                if (tags.Count == 0) return (tags, string.Empty);

                break;
            }

            tags.Add(at);
            pos = close + 1;
        }

        return (tags, line[pos..].Trim());
    }

    /// <summary>解析 <c>mm:ss</c> / <c>mm:ss.xx</c> / <c>mm:ss.xxx</c>（也容忍 <c>mm:ss:xx</c> 这种老写法）。</summary>
    private static bool TryParseTimeTag(ReadOnlySpan<char> inner, out TimeSpan at)
    {
        at = default;

        var colon = inner.IndexOf(':');
        if (colon <= 0) return false;

        var minutesSpan = inner[..colon];
        if (minutesSpan.Length > 3 || !IsAllDigits(minutesSpan)) return false;

        var rest = inner[(colon + 1)..];
        var dot = rest.IndexOfAny('.', ':');
        var secondsSpan = dot < 0 ? rest : rest[..dot];
        if (secondsSpan.Length is 0 or > 2 || !IsAllDigits(secondsSpan)) return false;

        var milliseconds = 0;
        if (dot >= 0)
        {
            var fraction = rest[(dot + 1)..];
            if (fraction.Length is 0 or > 3 || !IsAllDigits(fraction)) return false;

            if (!int.TryParse(fraction, NumberStyles.None, CultureInfo.InvariantCulture, out var value)) return false;

            // 一位是十分之一秒、两位是百分之一秒、三位才是毫秒，不能一律当毫秒。
            milliseconds = fraction.Length switch
            {
                1 => value * 100,
                2 => value * 10,
                _ => value,
            };
        }

        if (!int.TryParse(minutesSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)) return false;
        if (!int.TryParse(secondsSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)) return false;

        at = new TimeSpan(0, 0, minutes, seconds, milliseconds);
        return true;
    }

    private static bool IsAllDigits(ReadOnlySpan<char> span)
    {
        foreach (var c in span)
        {
            if (c is < '0' or > '9') return false;
        }

        return true;
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }

    private sealed class GetResponse
    {
        [JsonPropertyName("syncedLyrics")] public string? SyncedLyrics { get; set; }
        [JsonPropertyName("plainLyrics")] public string? PlainLyrics { get; set; }
        [JsonPropertyName("instrumental")] public bool Instrumental { get; set; }

        /// <summary>
        /// 秒，可能带小数。收成 JsonElement 再自己判类型：声明成 double 的话，库里哪一条写成了字符串，
        /// 整个响应都会变成「脏 JSON」，一次搜索的二十份跟着一起作废。
        /// </summary>
        [JsonPropertyName("duration")] public JsonElement Duration { get; set; }

        /// <summary>这份歌词对应的录音有多长；没写、写坏了都是 Zero（不知道）。</summary>
        public TimeSpan Length =>
            Duration.ValueKind == JsonValueKind.Number
            && Duration.TryGetDouble(out var seconds)
            && seconds is > 0 and < 24 * 60 * 60
                ? TimeSpan.FromSeconds(seconds)
                : TimeSpan.Zero;
    }
}

/// <summary>
/// 从 lrclib 解析出来的一份歌词。<see cref="Lines"/> 已逐行 trim；
/// <see cref="Offsets"/> 要么与 <see cref="Lines"/> 等长，要么为空（<see cref="Synced"/> 为 false 时）。
/// </summary>
public sealed record LrcLyrics(IReadOnlyList<string> Lines, IReadOnlyList<TimeSpan> Offsets, bool Synced)
{
    /// <summary>
    /// lrclib 记着的录音时长，Zero = 它没写。借时间戳之前要拿它跟正在放的这首比，见 <c>LrcTimelineSeed.Evaluate</c>。
    /// </summary>
    public TimeSpan Duration { get; init; }

    /// <summary>
    /// 与真实 UIA 快照的行做**严格**比对：行数必须相同，且逐行 trim 后按序完全相等。
    /// 差一行、差一个字符，一律返回 false，整份预热作废。
    ///
    /// 这里绝不能放宽成模糊匹配或按相似度对齐 —— 那样做能提高"命中率"，
    /// 代价是译文可能挂到错误的行上，而错行比没有译文严重得多。
    /// 只允许 trim 首尾空白：UIA 取到的文本偶尔带一个尾随空格，那不是内容差异。
    /// </summary>
    public bool MatchesExactly(IReadOnlyList<string> snapshotLines)
    {
        // 空快照没有可对齐的对象，判不匹配而不是"平凡成立"，免得调用方拿空结果去写缓存。
        if (Lines.Count == 0 || snapshotLines.Count != Lines.Count) return false;

        for (var i = 0; i < Lines.Count; i++)
        {
            // Ordinal：歌词里大小写、全半角、变音符号都是内容的一部分，不做任何文化敏感折叠。
            if (!string.Equals(Lines[i], snapshotLines[i].Trim(), StringComparison.Ordinal)) return false;
        }

        return true;
    }

    /// <summary>
    /// 按 <see cref="LyricSnapshot.ComputeFingerprint"/> 的同一套算法算出这份歌词的文档指纹，
    /// 供预热阶段（此时还没有真实快照）拿来当译文缓存键。
    ///
    /// 注意：本类的行已经 trim 过，而真实快照的指纹用的是 UIA 原文。
    /// 若 Apple Music 的行带首尾空白，两个指纹会不同 —— 后果只是预热白做（缓存查不到），
    /// 不会造成错行。要彻底消除这种浪费，可在真实快照到手且
    /// <see cref="MatchesExactly"/> 通过后，用快照自己的指纹再写一条缓存。
    /// </summary>
    public string ComputeFingerprint() =>
        LyricSnapshot.ComputeFingerprint([.. Lines.Select((text, i) => new LyricLine(i, text, System.Windows.Rect.Empty, false))]);
}

/// <summary>问一次 lrclib 的三种结局。</summary>
public enum LrcLibStatus
{
    /// <summary>拿到了能用的歌词：get 是那一份，search 是至少一份带时间戳的。</summary>
    Found,

    /// <summary>
    /// lrclib 明确答了「没有」：404、器乐曲 / 歌词字段都空、搜出来一份带时间戳的都没有、别的 4xx（请求本身不对，再问也一样）。
    /// </summary>
    NotFound,

    /// <summary>
    /// 这一次没问成，**不说明它有没有**：429、408、5xx、超时、网络错、读到一半断、回来的不是 JSON、冷却中没发。过一阵可以再问。
    /// </summary>
    Unavailable,
}

/// <summary><see cref="LrcLibClient.FetchAsync"/> 的结果。<see cref="Detail"/> 只给日志（状态码、异常类型），不含歌词。</summary>
public sealed record LrcLibFetch(LrcLibStatus Status, LrcLyrics? Lyrics, string Detail);

/// <summary><see cref="LrcLibClient.SearchAsync"/> 的结果。<see cref="Candidates"/> 只有带时间戳的那些。</summary>
public sealed record LrcLibSearch(LrcLibStatus Status, IReadOnlyList<LrcLyrics> Candidates, string Detail);
