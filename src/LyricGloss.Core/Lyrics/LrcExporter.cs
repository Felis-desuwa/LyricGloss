using System.Globalization;
using System.Text;

// 解决方案同时开了 UseWPF 与 UseWindowsForms，隐式 using 会把 System.Windows.Shapes.Path 一并引入，
// 裸写 Path 是二义的。这里显式锁定到文件系统的那个 Path。
using Path = System.IO.Path;

namespace LyricGloss.Core.Lyrics;

/// <summary>
/// 导出请求。**这里只收译文，没有原文的位置** —— 原文歌词是权利人的版权文本，在播放器旁边显示译文，
/// 与把原文固化成一份可分发的文件性质不同。不给它留参数，导出的文件里就不可能带上一个原文字。
/// </summary>
/// <param name="TranslatedLines">按行的译文，其中的空串表示该行没有译文（已经是中文、纯语气词、或引擎没给出结果）。</param>
/// <param name="OffsetsMs">
/// 按行的起唱时刻（毫秒）。可以为 null；即使非 null 也允许含 -1，表示该行在播放过程中没被观测到。
/// </param>
public sealed record LrcExportRequest(
    string Title,
    string Artist,
    string Album,
    IReadOnlyList<string> TranslatedLines,
    IReadOnlyList<long>? OffsetsMs,
    string EngineName);

/// <summary>
/// 导出结果。<paramref name="Synced"/> 为 false 时 <paramref name="Content"/> 是不带时间标签的
/// 纯文本稿 —— 能读能贴，但播放器无法用它同步。调用方应据此换掉文件扩展名与提示文案。
/// </summary>
/// <param name="TimedLines">
/// **实际写进 <paramref name="Content"/> 的、带时间戳的行数**，不是原始行数：
/// 没有译文的行不计入。没有时间轴时恒为 0。
/// </param>
public sealed record LrcExportResult(string Content, bool Synced, int TimedLines, int TranslatedLines);

/// <summary>
/// 把译文与学到的时间轴拼成 LRC 文本。纯函数：不落盘、不联网、不记日志。
///
/// 这是**时间轴唯一被允许的消费方**。播放中的译文切换只跟随实际观测到的高亮行移动，
/// 时间轴仅用于导出与"预判下次切换以临时提频"，绝不参与显示判定 ——
/// 一旦按时间推算去切行，就会出现译文比歌词早跳一行。
/// </summary>
public static class LrcExporter
{
    /// <summary>
    /// 统一用 LF。CRLF 在按 '\n' 切行的朴素解析器里会给每行文本尾部留一个 '\r'，
    /// 表现为看不见的多余字符；而现代 Windows 编辑器早已能正常显示 LF。
    /// </summary>
    private const string Newline = "\n";

    private const string FallbackFileName = "LyricGloss 译文";

    /// <summary>文件名基名的字符上限。留足空间给扩展名与目标目录，避免逼近 MAX_PATH。</summary>
    private const int MaxFileNameLength = 100;

    /// <summary>Win32 保留设备名。以这些名字（或它们加扩展名）命名的文件无法创建。</summary>
    private static readonly string[] ReservedDeviceNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];

    /// <summary>拼出译文 LRC（或时间轴完全缺失时的纯文本稿）。</summary>
    public static LrcExportResult Build(LrcExportRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var translations = request.TranslatedLines;
        var lineCount = translations.Count;

        var times = ResolveTimeline(request.OffsetsMs, lineCount);
        var synced = times is not null;

        var sb = new StringBuilder(lineCount * 32);
        AppendMetadata(sb, request);

        var translated = 0;
        var timed = 0;
        for (var i = 0; i < lineCount; i++)
        {
            var translation = SanitizeLine(translations[i]);

            // 没有译文的行**整行消失**：既不留空行也不留占位。
            // 一个只有时间戳的空行会被播放器当成"这里有一句空歌词"，
            // 表现为唱到这儿字幕突然清空，比干脆没有这一行更糟。
            if (translation.Length == 0) continue;

            var stamp = times is not null ? FormatStamp(times[i]) : string.Empty;
            sb.Append(stamp).Append(translation).Append(Newline);
            translated++;
            if (stamp.Length > 0) timed++;
        }

        return new LrcExportResult(sb.ToString(), synced, timed, translated);
    }

    /// <summary>
    /// 由稀疏的观测点还原出逐行时间。返回 null 表示一个有效锚点都没有，只能退化成无时间戳文本。
    ///
    /// 锚点之间的行是**线性插值推算**出来的，不是观测值：真实歌曲的行间距并不均匀，
    /// 所以这些时间可能有几百毫秒的偏差。但对导出场景来说，"大致对得上"远好过"整行没有时间"。
    /// </summary>
    private static long[]? ResolveTimeline(IReadOnlyList<long>? offsets, int lineCount)
    {
        if (offsets is null || lineCount == 0) return null;

        var anchorIndices = new List<int>();
        var anchorTimes = new List<long>();

        // 数组长度不一致时按短的算：多出来的一段无从对应到具体行，硬用会直接错行。
        var limit = Math.Min(lineCount, offsets.Count);
        var lastAccepted = long.MinValue;
        for (var i = 0; i < limit; i++)
        {
            var ms = offsets[i];
            if (ms < 0) continue;

            // 调用方声称已剔除倒挂点，这里仍然防一手：一个比前一行还早的锚点会让插值段整段反向，
            // 播放器里的表现是歌词大面积错乱，代价远高于丢掉这一个点。
            if (ms < lastAccepted) continue;

            anchorIndices.Add(i);
            anchorTimes.Add(ms);
            lastAccepted = ms;
        }

        if (anchorIndices.Count == 0) return null;

        var times = new long[lineCount];

        // 首锚点之前的行全部并到首锚点：它们确实唱在那之前，但早多少无从得知；
        // 编一个更早的假时间会让播放器提前整段跳过去，不如让它们挤在一起。
        for (var i = 0; i < anchorIndices[0]; i++) times[i] = anchorTimes[0];
        for (var i = anchorIndices[^1] + 1; i < lineCount; i++) times[i] = anchorTimes[^1];

        for (var a = 0; a < anchorIndices.Count; a++)
        {
            times[anchorIndices[a]] = anchorTimes[a];
            if (a + 1 >= anchorIndices.Count) break;

            var from = anchorIndices[a];
            var to = anchorIndices[a + 1];
            var span = to - from;
            var delta = anchorTimes[a + 1] - anchorTimes[a];
            for (var i = from + 1; i < to; i++) times[i] = anchorTimes[a] + (delta * (i - from) / span);
        }

        return times;
    }

    private static void AppendMetadata(StringBuilder sb, LrcExportRequest request)
    {
        AppendTag(sb, "ti", request.Title);
        AppendTag(sb, "ar", request.Artist);
        AppendTag(sb, "al", request.Album);
        AppendTag(sb, "by", "LyricGloss");

        // [re:] 按惯例记录产出工具，这里借来标注翻译引擎，方便日后判断某份导出是哪家引擎的口径。
        AppendTag(sb, "re", request.EngineName);

        // 在文件里留个记号：事后光看内容分不清是"只导了译文"还是"原文丢了"。
        // 播放器不认识的标签一律忽略，加这一行不会影响任何解析。
        AppendTag(sb, "note", "仅译文稿（不含原文歌词）");

        sb.Append(Newline);
    }

    private static void AppendTag(StringBuilder sb, string key, string? value)
    {
        var text = SanitizeTagValue(value);
        if (text.Length == 0) return;

        sb.Append('[').Append(key).Append(':').Append(text).Append(']').Append(Newline);
    }

    /// <summary>
    /// 格式化成 [mm:ss.xx]。分钟位不回绕：超过 60 分钟的曲目（现场、混音带）继续写成三位分钟，
    /// 回绕会让后半段时间戳看起来比前面早。
    /// </summary>
    private static string FormatStamp(long ms)
    {
        if (ms < 0) ms = 0;

        // 向下取整而不是四舍五入：宁可标早一厘秒，也不要标到该行真正起唱之后。
        var totalCentis = ms / 10;
        var minutes = totalCentis / 6000;
        var seconds = totalCentis / 100 % 60;
        var centis = totalCentis % 100;

        // 用不变文化：某些区域设置下 "00" 会输出本地数字形状，那样的时间戳没有播放器认得。
        return string.Create(
            CultureInfo.InvariantCulture,
            $"[{minutes:00}:{seconds:00}.{centis:00}]");
    }

    /// <summary>把任何换行、制表、控制字符压成空格并 trim —— LRC 的一行必须真的只占一行。</summary>
    private static string SanitizeLine(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            // U+2028/U+2029 不是 Unicode 意义上的控制字符，但很多编辑器会当换行渲染，必须一起处理。
            sb.Append(char.IsControl(ch) || ch is '\u2028' or '\u2029' ? ' ' : ch);
        }

        return sb.ToString().Trim();
    }

    /// <summary>标签值额外去掉方括号：值里出现 ']' 会把标签提前截断，整行标签随之失效。</summary>
    private static string SanitizeTagValue(string? text)
    {
        var line = SanitizeLine(text);
        if (line.Length == 0) return string.Empty;

        return line.IndexOfAny(['[', ']']) < 0
            ? line
            : line.Replace("[", string.Empty, StringComparison.Ordinal)
                  .Replace("]", string.Empty, StringComparison.Ordinal)
                  .Trim();
    }

    /// <summary>
    /// 给保存对话框用的安全文件名，**不含扩展名** ——
    /// 导出是否带时间戳要到 <see cref="Build"/> 之后才知道，
    /// 由调用方按 <see cref="LrcExportResult.Synced"/> 决定接 .lrc 还是 .txt。
    /// </summary>
    public static string SuggestFileName(string title, string artist)
    {
        var cleanTitle = CleanFileNamePart(title);
        var cleanArtist = CleanFileNamePart(artist);

        var name = (cleanArtist.Length, cleanTitle.Length) switch
        {
            (0, 0) => FallbackFileName,
            (0, _) => cleanTitle,
            (_, 0) => cleanArtist,
            _ => $"{cleanArtist} - {cleanTitle}",
        };

        name = Truncate(name, MaxFileNameLength);

        // Windows 会悄悄吃掉结尾的点和空格，随后打开的文件名与显示的不一致，干脆先去掉。
        name = name.TrimEnd(' ', '.');
        if (name.Length == 0) return FallbackFileName;

        return IsReservedDeviceName(name) ? "_" + name : name;
    }

    private static string CleanFileNamePart(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(value.Length);
        var pendingSpace = false;
        foreach (var ch in value)
        {
            // 非法字符换成空格而不是删掉："AC/DC" 变 "AC DC" 还认得出，变 "ACDC" 就串味了。
            var normalized = Array.IndexOf(invalid, ch) >= 0 || char.IsControl(ch) ? ' ' : ch;
            if (char.IsWhiteSpace(normalized))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }

            sb.Append(normalized);
        }

        return sb.ToString();
    }

    private static string Truncate(string value, int max)
    {
        if (value.Length <= max) return value;

        // 别把代理对劈成两半：半个 emoji 或半个生僻字会变成乱码方块。
        var cut = char.IsHighSurrogate(value[max - 1]) ? max - 1 : max;
        return value[..cut].TrimEnd();
    }

    private static bool IsReservedDeviceName(string name)
    {
        // "CON.lrc" 同样不可创建，判定要看第一个点之前的基名。
        var dot = name.IndexOf('.');
        var stem = dot < 0 ? name : name[..dot];
        return ReservedDeviceNames.Contains(stem, StringComparer.OrdinalIgnoreCase);
    }
}
