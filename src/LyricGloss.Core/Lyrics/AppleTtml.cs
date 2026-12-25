using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace LyricGloss.Core.Lyrics;

/// <summary>解析一份缓存文件的结果。只用于计数，不带任何内容。</summary>
public enum AppleTtmlStatus
{
    /// <summary>解析出至少一行。</summary>
    Ok,

    /// <summary>形如 <c>{"status":"success"}</c>、不带 <c>ttml</c> 的空响应（本机 137 份里 48 份），或 TTML 里一行都没有。</summary>
    NoLyrics,

    /// <summary>超过 <see cref="AppleTtml.MaxBytes"/>。</summary>
    TooLarge,

    /// <summary>JSON 或 XML 坏了（多半是 WinINet 还没写完）、带 DTD、结构不认识。</summary>
    Malformed,
}

/// <summary>
/// 一份解析好的 TTML。<see cref="Lines"/> 是原文 —— **只活在解析与算指纹这一刻**：
/// 调用方拿走 <see cref="Structure"/> 就该把整个对象扔掉，原文不进索引、不落库、不进日志。
/// </summary>
public sealed class AppleTtmlDocument
{
    internal AppleTtmlDocument(
        string lyricsId, IReadOnlyList<string> lines, SongStructure structure, AppleRomaji? romaji, AppleWordTiming? words = null)
    {
        LyricsId = lyricsId;
        Lines = lines;
        Structure = structure;
        Romaji = romaji;
        Words = words;
    }

    /// <summary>
    /// 旧格式 JSON 里的 <c>lyricsId</c>（本机 89 份互不相同）；新格式（<c>syllable-lyrics</c>）是 <c>data[0].id</c>。可能为空串。
    /// </summary>
    public string LyricsId { get; }

    /// <summary>每个 <c>&lt;p&gt;</c> 的文本，与 UIA 读到的行逐字节相同。**不许写进任何日志或文件。**</summary>
    public IReadOnlyList<string> Lines { get; }

    /// <summary>派生结构（指纹、段落、时刻），可以落库。</summary>
    public SongStructure Structure { get; }

    /// <summary>
    /// Apple 给的逐行罗马音（<c>ja-Latn</c> 的 transliteration，按 <c>itunes:key</c> 对上行）；没有就是 null。
    /// 与 <see cref="Lines"/> 同等对待：**只在内存里用，不落库、不进日志**。不参与 <see cref="Structure"/> 的指纹。
    /// </summary>
    public AppleRomaji? Romaji { get; }

    /// <summary>
    /// 逐词计时的歌里每一行的逐字时刻（p 下面那串 span 的 begin / end）；逐行计时的歌是 null。
    /// 与 <see cref="Romaji"/> 同等对待：**只在内存里用，不落库、不进日志**。不参与指纹。见 <see cref="AppleWordTiming"/>。
    /// </summary>
    public AppleWordTiming? Words { get; }
}

/// <summary>
/// Apple Music for Windows 本机歌词缓存（<c>ttmlLyrics*.json</c> 与 <c>syllable-lyrics*.json</c>）的纯解析。不碰文件系统、不碰 Apple Music。
///
/// 文件是 WinINet 的 HTTP 缓存，两种 JSON 形状：
/// <list type="bullet">
///   <item>旧的 <c>ttmlLyrics</c>：<c>{"lyricsId": str, "status": "success", "ttml": str}</c>；</item>
///   <item>Apple Music 1.1792（2026-11-08 自动更新）起不再写 <c>ttmlLyrics</c>，改写 <c>syllable-lyrics</c>：
///         <c>{"data":[{"id","type","attributes":{"playParams":{…},"ttmlLocalizations": str}}]}</c>
///         （实测 2026-11-24：本机 45 份全是这个形状、全部解析成功，其中一份与 UIA 实时读到的歌词指纹逐字节相同、行数相同）。
///         从那天起「读取 Apple Music 的段落标注」悄悄失效了两周，日志里只有「Apple 歌词缓存 … 最早=2026-06-28」。</item>
/// </list>
/// 里面的 TTML 是同一种完整文档：<c>tt → body → div（段落，带 itunes:songPart）→ p（一行，带 begin/end/itunes:key）</c>，
/// 逐词计时（<c>itunes:timing="Word"</c>）的 p 下面是一串 span，词与词之间的空格是 span 之间的文本节点。
/// 新格式的 <c>head</c> 里还有 Apple 给的罗马音（<c>transliterations</c>），见 <see cref="AppleTtmlDocument.Romaji"/>。
/// 格式没有公开文档（命名空间里就写着 <c>lyric-ttml-internal</c>），所以当**不可信输入**处理：
/// 关掉 DTD、不解析外部实体、限大小，任何一处不认识就返回 null —— **绝不抛**。
/// 格式哪天变了，要么这里解析失败、要么指纹对不上，两种都静默退回纯文本检测器。
///
/// <para>
/// **行文本的提取方式是照着探查脚本逐位移植的**（<c>"".join(p.itertext())</c>）：
/// p 下面所有文本节点原样拼接，不 trim、不合并空白，只由 XML 解析器本身做换行规范化。
/// 这样取出来的文本与 UIA 读到的行逐字节相同，指纹就是 <see cref="LyricSnapshot.ComputeFingerprint(IReadOnlyList{string})"/>
/// —— 实测 2026-09-22：本机档案 63 个曲目键全部逐字节相等，不需要任何规范化。
/// **不要在这里加 trim**：加了之后与档案的指纹就对不上了，而那与「缓存里没有这首」分不出来。
/// </para>
/// </summary>
public static class AppleTtml
{
    /// <summary>
    /// 单个文件的上限。实测最大 12,066 字节；给 1 MB 是为了挡住「名字对、内容不对」的大文件，
    /// 不是为了卡正常歌词。
    /// </summary>
    public const int MaxBytes = 1024 * 1024;

    /// <summary>
    /// 标签最多套多少层，超了当坏文件。真实文件是 tt / body / div / p / span / span，6 层。
    ///
    /// 不限的话，1 MB 里能套二十万层 div，<see cref="CollectLines"/> 是递归的，栈溢出接不住、直接带走进程 ——
    /// 而且这个文件一直在缓存里，每次启动都会再读到。
    /// </summary>
    public const int MaxDepth = 64;

    /// <summary>
    /// 一行有这么多段计时就不算逐字时刻了（行照收，只是整句一起亮）。真实文件一行几十段；
    /// 往下算是「段数 × 字数」，一行塞十万段的话要算十几秒。
    /// </summary>
    private const int MaxTimedSpans = 1000;

    /// <summary>客户端拿到的版本用的命名空间（本机 89 份全是它），属性是驼峰的 <c>songPart</c>。</summary>
    public const string InternalNamespace = "http://music.apple.com/lyric-ttml-internal";

    /// <summary>交付规格（Apple Video and Audio Asset Guide）里的命名空间，属性是 <c>song-part</c>。两种都认。</summary>
    public const string ExtensionsNamespace = "http://itunes.apple.com/lyric-ttml-extensions";

    /// <summary>解析一份缓存文件的原始字节（UTF-8 JSON）。</summary>
    public static AppleTtmlDocument? Parse(ReadOnlySpan<byte> json, out AppleTtmlStatus status)
    {
        if (json.Length > MaxBytes)
        {
            status = AppleTtmlStatus.TooLarge;
            return null;
        }

        // WinINet 原样存响应体，一般没有 BOM；有的话 Utf8JsonReader 会当成非法字符。
        if (json.Length >= 3 && json[0] == 0xEF && json[1] == 0xBB && json[2] == 0xBF) json = json[3..];

        string? ttml;
        string lyricsId;
        try
        {
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 16 });
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                status = AppleTtmlStatus.Malformed;
                return null;
            }

            JsonElement body;
            if (root.TryGetProperty("ttml", out var legacy))
            {
                // 旧的 ttmlLyrics：{"lyricsId", "status", "ttml"}。
                lyricsId = StringOf(root, "lyricsId");
                body = legacy;
            }
            else if (root.TryGetProperty("data", out var data))
            {
                // 新的 syllable-lyrics：{"data":[{"id","type","attributes":{"playParams", "ttmlLocalizations"}}]}。
                if (data.ValueKind != JsonValueKind.Array)
                {
                    status = AppleTtmlStatus.Malformed;
                    return null;
                }

                if (!TryFirstDocument(data, out var item, out var found))
                {
                    status = item.ValueKind == JsonValueKind.Undefined ? AppleTtmlStatus.NoLyrics : AppleTtmlStatus.Malformed;
                    return null;
                }

                lyricsId = StringOf(item, "id");
                body = found;
            }
            else
            {
                // 「没有歌词」的空响应（{"status":"success"}）、或者别的什么（{"errors":[…]}）：都当没有。
                status = AppleTtmlStatus.NoLyrics;
                return null;
            }

            if (body.ValueKind == JsonValueKind.Null)
            {
                status = AppleTtmlStatus.NoLyrics;
                return null;
            }

            if (body.ValueKind != JsonValueKind.String)
            {
                status = AppleTtmlStatus.Malformed;
                return null;
            }

            ttml = body.GetString();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            // 写到一半的文件就是这个样子。下一次扫描时它的修改时间或大小会变，自然会重读。
            status = AppleTtmlStatus.Malformed;
            return null;
        }

        if (string.IsNullOrEmpty(ttml))
        {
            status = AppleTtmlStatus.NoLyrics;
            return null;
        }

        return ParseTtml(ttml, lyricsId, out status);
    }

    /// <summary>
    /// 新格式里取第一份带 TTML 的条目。<paramref name="ttml"/> 是 <c>attributes.ttmlLocalizations</c>（实测 45 份全是它），
    /// 没有就认 <c>attributes.ttml</c>（Apple Music API 的另一个歌词端点用这个名字）。
    /// 返回 false 时：<paramref name="item"/> 是 Undefined 表示数组里一份都没有（当「没有歌词」），否则是那份形状不认识的条目。
    /// </summary>
    private static bool TryFirstDocument(JsonElement data, out JsonElement item, out JsonElement ttml)
    {
        item = default;
        ttml = default;
        foreach (var candidate in data.EnumerateArray())
        {
            item = candidate;
            if (candidate.ValueKind != JsonValueKind.Object) return false;
            if (!candidate.TryGetProperty("attributes", out var attributes) || attributes.ValueKind == JsonValueKind.Null) continue;
            if (attributes.ValueKind != JsonValueKind.Object) return false;

            if (attributes.TryGetProperty("ttmlLocalizations", out ttml) || attributes.TryGetProperty("ttml", out ttml))
            {
                return true;
            }
        }

        // 有条目、但没有一份带 TTML：当「没有歌词」。
        item = default;
        return false;
    }

    private static string StringOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    /// <summary>解析 TTML 文档本身。</summary>
    public static AppleTtmlDocument? ParseTtml(string ttml, string lyricsId, out AppleTtmlStatus status)
    {
        ArgumentNullException.ThrowIfNull(ttml);

        if (ttml.Length > MaxBytes)
        {
            status = AppleTtmlStatus.TooLarge;
            return null;
        }

        XDocument document;
        try
        {
            var settings = new XmlReaderSettings
            {
                // 不可信输入：带 DOCTYPE 直接判坏（挡住实体膨胀与外部实体），不去取任何外部资源。
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxBytes,
                MaxCharactersFromEntities = 1024,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,

                // **空白必须留着**：p 里两段 span 之间的那个空格也是这一行的一部分（itertext 会拼进去）。
                IgnoreWhitespace = false,
            };

            if (!WithinDepth(ttml, settings))
            {
                status = AppleTtmlStatus.Malformed;
                return null;
            }

            using var reader = XmlReader.Create(new StringReader(ttml), settings);
            document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException or ArgumentException)
        {
            status = AppleTtmlStatus.Malformed;
            return null;
        }

        var root = document.Root;
        if (root is null || root.Name.LocalName != "tt")
        {
            status = AppleTtmlStatus.Malformed;
            return null;
        }

        var timing = ParseTiming(ItunesAttribute(root, "timing", null));

        var body = root.Elements().FirstOrDefault(e => e.Name.LocalName == "body");
        if (body is null)
        {
            status = AppleTtmlStatus.Malformed;
            return null;
        }

        var lines = new List<string>();
        var parts = new List<SongPart>();
        var sections = new List<int>();
        var begins = new List<long>();
        var ends = new List<long>();
        var keys = new List<string?>();
        var words = new List<LineWordTiming?>();

        // 分段下标只数 body 直接下面的 div，与探查脚本 enumerate(body.findall("div")) 一致。
        var sectionIndex = 0;
        foreach (var div in body.Elements())
        {
            if (div.Name.LocalName != "div") continue;

            CollectLines(div, ParsePart(ItunesAttribute(div, "songPart", "song-part")), sectionIndex,
                lines, parts, sections, begins, ends, keys, words);
            sectionIndex++;
        }

        if (lines.Count == 0)
        {
            status = AppleTtmlStatus.NoLyrics;
            return null;
        }

        var structure = new SongStructure(
            LyricSnapshot.ComputeFingerprint(lines),
            [.. parts], [.. sections], [.. begins], [.. ends],
            timing, SongStructure.AppleTtmlSource);

        // 罗马音只活在这一份文档对象里（调用方只把它留在内存），不进 structure、不参与指纹。
        var head = root.Elements().FirstOrDefault(e => e.Name.LocalName == "head");
        var romaji = head is null ? null : ParseRomaji(head, keys);

        status = AppleTtmlStatus.Ok;
        return new AppleTtmlDocument(lyricsId, lines, structure, romaji, AppleWordTiming.Create(words));
    }

    /// <summary>
    /// 建树之前先过一遍层数。之后不管谁怎么走这棵树（递归也好、按层回溯也好）都有底。
    /// 读取器自己是循环着走的，多深都不占栈；格式不对照样抛 XmlException，由调用方接。
    /// </summary>
    private static bool WithinDepth(string ttml, XmlReaderSettings settings)
    {
        using var reader = XmlReader.Create(new StringReader(ttml), settings);
        while (reader.Read())
        {
            if (reader.Depth > MaxDepth) return false;
        }

        return true;
    }

    /// <summary>
    /// Apple 给的罗马音：<c>head/metadata/iTunesMetadata/transliterations/transliteration</c>，取第一份
    /// <see cref="IsRomajiLanguage">日文罗马字</see>的；里面每个 <c>text</c> 的 <c>for</c> 是某个 p 的 <c>itunes:key</c>（L1、L2……）。
    ///
    /// 实测 2026-11-24（本机 45 份 syllable-lyrics）：带 transliteration 的 27 份里 <c>ja-Latn</c> 22 份，
    /// 另有 <c>en-Kana</c>（给英文歌标的片假名）3、<c>ja-Kana</c> 1、<c>zh-Latn-pinyin</c> 1 —— 那几种都不要；
    /// 每一份都是逐行齐全（text 的个数 = p 的个数，key 一一对上）。逐行计时的歌 text 里直接是字，
    /// 逐词计时的歌 text 里是一串 span，与 p 一样按文本节点拼起来（不 trim —— 去空白留给 <see cref="AppleRomaji.Create"/>）。
    ///
    /// key 缺了、重了（没有 key 的 p 实测出现在不计时 / 没有罗马音的那些文档里）就不知道哪句对哪句：整份不要。
    /// </summary>
    private static AppleRomaji? ParseRomaji(XElement head, IReadOnlyList<string?> keys)
    {
        var lineOf = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < keys.Count; i++)
        {
            var key = keys[i];
            if (string.IsNullOrEmpty(key) || !lineOf.TryAdd(key, i)) return null;
        }

        foreach (var transliteration in head.Descendants())
        {
            if (transliteration.Name.LocalName != "transliteration" || !IsItunes(transliteration.Name.NamespaceName)) continue;
            if (!IsRomajiLanguage((string?)transliteration.Attribute(XNamespace.Xml + "lang"))) continue;

            var romaji = new string?[keys.Count];
            foreach (var text in transliteration.Elements())
            {
                if (text.Name.LocalName != "text") continue;
                var key = (string?)text.Attribute("for");
                if (key is not null && lineOf.TryGetValue(key, out var line)) romaji[line] = text.Value;
            }

            return AppleRomaji.Create(romaji);
        }

        return null;
    }

    /// <summary>
    /// <c>xml:lang</c> 是不是「日文的拉丁字母写法」：主标签 ja、带 Latn 这个书写系统子标签（ja-Latn、ja-Latn-hepburn……）。不分大小写。
    /// </summary>
    public static bool IsRomajiLanguage(string? lang)
    {
        if (string.IsNullOrEmpty(lang)) return false;
        var parts = lang.Split('-');
        return parts.Length >= 2
               && string.Equals(parts[0], "ja", StringComparison.OrdinalIgnoreCase)
               && parts.Skip(1).Any(p => string.Equals(p, "Latn", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsItunes(string ns) => ns == InternalNamespace || ns == ExtensionsNamespace;

    /// <summary>
    /// 收一个段落里的行。本机 TTML 里 div 下面直接就是 p；嵌套的 div（规格没禁止）照样收进同一段，
    /// 段落标注取最近那层有标注的 div。p 里面不再往下找 p。
    /// 递归的层数由 <see cref="MaxDepth"/> 在建树之前就挡住了。
    /// </summary>
    private static void CollectLines(
        XElement container, SongPart part, int section,
        List<string> lines, List<SongPart> parts, List<int> sections, List<long> begins, List<long> ends,
        List<string?> keys, List<LineWordTiming?> words)
    {
        foreach (var child in container.Elements())
        {
            switch (child.Name.LocalName)
            {
                case "p":
                    // XElement.Value = 所有后代文本节点按文档顺序拼接，等价于 itertext()。
                    var text = child.Value;
                    var begin = ParseTime((string?)child.Attribute("begin"));
                    lines.Add(text);
                    parts.Add(part);
                    sections.Add(section);
                    begins.Add(begin);
                    words.Add(WordTimingOf(child, text, begin));
                    ends.Add(ParseTime((string?)child.Attribute("end")));
                    keys.Add(ItunesAttribute(child, "key", null));
                    break;

                case "div":
                    var inner = ParsePart(ItunesAttribute(child, "songPart", "song-part"));
                    CollectLines(child, inner == SongPart.None ? part : inner, section,
                        lines, parts, sections, begins, ends, keys, words);
                    break;
            }
        }
    }

    /// <summary>
    /// 一个 p 的逐字时刻：按文档顺序走它下面的文本节点（与 <see cref="XElement.Value"/> 拼行文本是同一个顺序，下标因此对得上），
    /// 直接父元素是**叶子** span（底下没有别的 span）而且 begin / end 都认得出来的，记成一段计时。
    /// 和声那种外层 span 自己的字（括号）、span 之间的空格不计时，见 <see cref="LineWordTiming"/>。
    /// </summary>
    private static LineWordTiming? WordTimingOf(XElement p, string text, long lineBegin)
    {
        List<(int Start, int Length, long BeginMs, long EndMs)>? spans = null;

        // 是不是叶子每个 span 只看一次。每段字都现看的话，一个 span 里塞十万段字就是十万乘十万。
        Dictionary<XElement, bool>? leaves = null;
        var offset = 0;
        foreach (var node in p.DescendantNodes())
        {
            if (node is not XText piece) continue;

            var length = piece.Value.Length;
            if (piece.Parent is { } span && span != p && span.Name.LocalName == "span" && IsLeaf(span))
            {
                var begin = ParseTime((string?)span.Attribute("begin"));
                var end = ParseTime((string?)span.Attribute("end"));
                if (begin >= 0 && end >= begin && length > 0) (spans ??= []).Add((offset, length, begin, end));
            }

            offset += length;
        }

        // 走出来的长度与行文本对不上（不该发生）就不信：下标错一位，亮的就是别的字。
        return spans is null || spans.Count > MaxTimedSpans || offset != text.Length
            ? null
            : LineWordTiming.Build(text, spans, lineBegin);

        bool IsLeaf(XElement span)
        {
            leaves ??= [];
            if (!leaves.TryGetValue(span, out var leaf))
            {
                leaf = !span.Elements().Any(e => e.Name.LocalName == "span");
                leaves[span] = leaf;
            }

            return leaf;
        }
    }

    /// <summary>取 itunes 命名空间（内部版或交付版）上的属性，两种拼写都认。</summary>
    private static string? ItunesAttribute(XElement element, string name, string? alternate)
    {
        foreach (var attribute in element.Attributes())
        {
            if (!IsItunes(attribute.Name.NamespaceName)) continue;

            var local = attribute.Name.LocalName;
            if (local == name || (alternate is not null && local == alternate)) return attribute.Value;
        }

        return null;
    }

    /// <summary>songPart 的取值 → 枚举。大小写、连字符、空格都不计较；不认识的一律 <see cref="SongPart.Other"/>。</summary>
    public static SongPart ParsePart(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return SongPart.None;

        Span<char> buffer = stackalloc char[32];
        var length = 0;
        foreach (var c in value)
        {
            if (c is '-' or '_' or ' ') continue;
            if (length == buffer.Length) return SongPart.Other;
            buffer[length++] = char.ToLowerInvariant(c);
        }

        return buffer[..length] switch
        {
            "verse" => SongPart.Verse,
            "chorus" => SongPart.Chorus,
            "prechorus" => SongPart.PreChorus,
            "bridge" => SongPart.Bridge,
            "intro" => SongPart.Intro,
            "outro" => SongPart.Outro,
            "" => SongPart.None,
            _ => SongPart.Other,
        };
    }

    private static TtmlTiming ParseTiming(string? value) => value switch
    {
        null => TtmlTiming.Unknown,
        "Line" => TtmlTiming.Line,
        "None" => TtmlTiming.None,
        "Word" => TtmlTiming.Word,
        _ => TtmlTiming.Other,
    };

    /// <summary>
    /// TTML 时刻 → 毫秒，认不出来返回 -1。支持 <c>ss.fff</c>、<c>mm:ss.fff</c>、<c>hh:mm:ss.fff</c>
    /// （可带尾随的 <c>s</c>）与 <c>NNNms</c>。与探查脚本一致：各段按 60 进位累加，四舍六入五成双到毫秒。
    /// </summary>
    public static long ParseTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return -1;

        var text = value.AsSpan().Trim();
        double seconds;

        if (text.EndsWith("ms", StringComparison.Ordinal))
        {
            if (!TryNumber(text[..^2], out var ms)) return -1;
            seconds = ms / 1000.0;
        }
        else
        {
            if (text.EndsWith("s", StringComparison.Ordinal)) text = text[..^1];
            if (text.IsEmpty) return -1;

            seconds = 0;
            var segments = 0;
            foreach (var range in text.Split(':'))
            {
                if (++segments > 3) return -1;
                if (!TryNumber(text[range], out var part)) return -1;
                seconds = seconds * 60 + part;
            }
        }

        var result = Math.Round(seconds * 1000, MidpointRounding.ToEven);
        return double.IsFinite(result) && result >= 0 && result < long.MaxValue / 2 ? (long)result : -1;
    }

    private static bool TryNumber(ReadOnlySpan<char> text, out double value) =>
        double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value)
        && double.IsFinite(value)
        && value >= 0;
}
