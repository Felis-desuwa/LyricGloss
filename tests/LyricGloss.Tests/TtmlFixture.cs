using System.IO;
using System.Security;
using System.Text;
using System.Text.Json;
using LyricGloss.Core.Lyrics;

namespace LyricGloss.Tests;

/// <summary>
/// 合成的 Apple Music 歌词缓存文件。**行是抽象记号（"tok a1"），不是真歌词** —— 仓库里不许出现任何真实歌词。
/// 结构照本机探查到的形状：<c>tt → head → body → div(songPart, begin, end) → p(begin, end, itunes:key, ttm:agent)</c>。
/// </summary>
internal static class TtmlFixture
{
    public const string TtNamespace = "http://www.w3.org/ns/ttml";

    public sealed record Div(string? Part, params string[] Lines);

    /// <summary>一首有 Chorus 标注的歌：主歌 / 预副歌 / 副歌 / 主歌 / 副歌，共 14 行。</summary>
    public static Div[] LabeledSong(string tag = "") =>
    [
        new("Verse", $"tok a1{tag}", $"tok a2{tag}", $"tok a3{tag}"),
        new("PreChorus", $"tok p1{tag}", $"tok p2{tag}"),
        new("Chorus", $"tok c1{tag}", $"tok c2{tag}", $"tok c3{tag}"),
        new("Verse", $"tok b1{tag}", $"tok b2{tag}", $"tok b3{tag}"),
        new("Chorus", $"tok c4{tag}", $"tok c5{tag}", $"tok c6{tag}"),
    ];

    public static string[] LinesOf(IEnumerable<Div> divs) => [.. divs.SelectMany(d => d.Lines)];

    /// <summary>
    /// 拼一份 TTML。每行 3 秒：第 i 行 begin = i·3s + 0.5s，end = begin + 2.5s。
    /// </summary>
    /// <param name="romaji">
    /// 给了就在 head 里加一份 Apple 的罗马音（照本机 syllable-lyrics 的形状：
    /// <c>metadata/iTunesMetadata/transliterations/transliteration[xml:lang]/text[@for=Lk]</c>）；某一行是 null 就不给那一行的 text。
    /// </param>
    /// <param name="words">
    /// 逐词计时（<c>itunes:timing="Word"</c>，照本机 syllable-lyrics 的形状）：每行按空格拆成词，每个词一个
    /// <c>span(begin, end)</c>（绝对时刻），把这一行的 2.5 秒平分；词与词之间的空格是 p 底下不计时的文本节点。
    /// </param>
    public static string Ttml(
        IEnumerable<Div> divs, string? timing = "Line", string ns = AppleTtml.InternalNamespace,
        string partAttribute = "songPart", bool timed = true,
        IReadOnlyList<string?>? romaji = null, string romajiLang = "ja-Latn", bool words = false)
    {
        if (words && timing == "Line") timing = "Word";
        var sb = new StringBuilder();
        sb.Append($"<tt xmlns=\"{TtNamespace}\" xmlns:itunes=\"{ns}\" xmlns:ttm=\"http://www.w3.org/ns/ttml#metadata\"");
        if (timing is not null) sb.Append($" itunes:timing=\"{timing}\"");
        sb.Append(" xml:lang=\"ja\">");
        sb.Append("<head><metadata><ttm:agent type=\"person\" xml:id=\"v1\"/>");
        if (romaji is not null)
        {
            sb.Append($"<iTunesMetadata xmlns=\"{ns}\" leadingSilence=\"0.500\"><transliterations>");
            sb.Append($"<transliteration xml:lang=\"{romajiLang}\">");
            for (var i = 0; i < romaji.Count; i++)
            {
                if (romaji[i] is { } text) sb.Append($"<text for=\"L{i + 1}\">{SecurityElement.Escape(text)}</text>");
            }

            sb.Append("</transliteration></transliterations></iTunesMetadata>");
        }

        sb.Append("</metadata></head>");
        sb.Append("<body dur=\"1:00.000\">");

        var line = 0;
        foreach (var div in divs)
        {
            sb.Append("<div");
            if (div.Part is not null) sb.Append($" itunes:{partAttribute}=\"{div.Part}\"");
            sb.Append('>');
            foreach (var text in div.Lines)
            {
                sb.Append("<p");
                if (timed)
                {
                    var begin = line * 3000 + 500;
                    sb.Append($" begin=\"{Clock(begin)}\" end=\"{Clock(begin + 2500)}\"");
                }

                sb.Append($" itunes:key=\"L{line + 1}\" ttm:agent=\"v1\">");
                if (words)
                {
                    var tokens = text.Split(' ');
                    var begin = line * 3000 + 500;
                    for (var k = 0; k < tokens.Length; k++)
                    {
                        if (k > 0) sb.Append(' ');
                        var b = begin + (2500 * k / tokens.Length);
                        var e = begin + (2500 * (k + 1) / tokens.Length);
                        sb.Append($"<span begin=\"{Clock(b)}\" end=\"{Clock(e)}\">{SecurityElement.Escape(tokens[k])}</span>");
                    }
                }
                else
                {
                    sb.Append(SecurityElement.Escape(text));
                }

                sb.Append("</p>");
                line++;
            }

            sb.Append("</div>");
        }

        sb.Append("</body></tt>");
        return sb.ToString();
    }

    /// <summary>包成缓存文件的 JSON：<c>{"lyricsId", "status", "ttml"}</c>。</summary>
    public static byte[] Json(string ttml, string lyricsId = "AP_test_1") =>
        JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string>
        {
            ["lyricsId"] = lyricsId,
            ["status"] = "success",
            ["ttml"] = ttml,
        });

    public static byte[] Json(IEnumerable<Div> divs, string lyricsId = "AP_test_1") => Json(Ttml(divs), lyricsId);

    /// <summary>
    /// 包成 Apple Music 1.1792 起写的 <c>syllable-lyrics*.json</c>：
    /// <c>{"data":[{"id","type","attributes":{"playParams":{…},"ttmlLocalizations"}}]}</c>（照本机 45 份的形状，值是编的）。
    /// </summary>
    public static byte[] SyllableJson(string ttml, string id = "1234567890") =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            data = new[]
            {
                new
                {
                    id,
                    type = "syllable-lyrics",
                    attributes = new
                    {
                        playParams = new { catalogId = id, displayType = 2, id = "i.placeholder", kind = "song" },
                        ttmlLocalizations = ttml,
                    },
                },
            },
        });

    /// <summary>「没有歌词」的空响应（本机 48 份就是这个样子，20 字节）。</summary>
    public static byte[] Empty() => Encoding.UTF8.GetBytes("""{"status":"success"}""");

    public static long Begin(int line) => line * 3000L + 500;

    private static string Clock(long ms) => $"{ms / 60000:00}:{ms / 1000 % 60:00}.{ms % 1000:000}";

    /// <summary>
    /// 在临时目录里搭一个假的 <c>%LOCALAPPDATA%</c>：<c>Packages\AppleInc.AppleMusicWin_&lt;hash&gt;\AC\INetCache\&lt;sub&gt;\</c>。
    /// </summary>
    public sealed class CacheDirectory : IDisposable
    {
        public CacheDirectory(string publisherHash = "t3stpublisher")
        {
            LocalAppData = Path.Combine(Path.GetTempPath(), $"lyricgloss-ttml-{Guid.NewGuid():N}");
            Root = Path.Combine(LocalAppData, "Packages", "AppleInc.AppleMusicWin_" + publisherHash, "AC", "INetCache");
            Sub = Path.Combine(Root, "ABCD1234");
            Directory.CreateDirectory(Sub);
        }

        public string LocalAppData { get; }

        public string Root { get; }

        public string Sub { get; }

        public string Write(string name, byte[] bytes, DateTime? writeUtc = null)
        {
            var path = Path.Combine(Sub, name);
            File.WriteAllBytes(path, bytes);
            if (writeUtc is not null) File.SetLastWriteTimeUtc(path, writeUtc.Value);
            return path;
        }

        public void Dispose()
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(LocalAppData, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(LocalAppData, recursive: true);
            }
            catch (IOException)
            {
                // 临时目录删不掉不该让测试失败。
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
