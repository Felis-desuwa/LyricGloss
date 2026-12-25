using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using LyricGloss.Core.Diagnostics;

namespace LyricGloss.Settings;

/// <summary>启动时读 settings.json 出了什么事。</summary>
internal enum SettingsProblem
{
    None,

    /// <summary>文件在、但这会儿读不出来（被别的程序占着、没权限）。用默认值跑，不许写回去盖掉它。</summary>
    Unreadable,

    /// <summary>读得到、但整份不是能用的配置（写到一半、全是 0、被改坏）。原文件改名留底，用默认值。</summary>
    Corrupt,

    /// <summary>有几个字段的值不对，只有它们换回了默认值。原文件另存了一份。</summary>
    FieldsDropped,

    /// <summary>启动时读不出来，后来再看已经不在了（被挪走、删掉）。没有东西可盖，之后照常存盘。</summary>
    Gone,
}

/// <summary>
/// 读配置的结果，App 拿它在启动后弹一次气泡。
/// </summary>
/// <param name="KeptPath">旧文件留底在哪；没留成是 null。</param>
/// <param name="Dropped">换回默认值的字段名（JSON 里的名字，不带值）。</param>
internal sealed record SettingsReport(SettingsProblem Problem, string? KeptPath, IReadOnlyList<string> Dropped)
{
    public static readonly SettingsReport Fine = new(SettingsProblem.None, null, []);

    /// <summary>给用户看的话：发生了什么、旧文件在哪、要做什么。没事是 null。</summary>
    public string? Notice(string settingsPath) => Problem switch
    {
        SettingsProblem.Unreadable =>
            $"设置文件这会儿读不出来，多半是被别的程序占着，先用默认设置。原文件没有动，等它能读了会自动换回你原来的设置。"
            + $"一直没换回来的话，看看是谁占着 {Display(settingsPath)}。",
        SettingsProblem.Corrupt when KeptPath is not null =>
            $"设置文件坏了，已换成默认设置，翻译引擎和 API Key 要在设置里重新填。旧文件留在 {Display(KeptPath)}。",
        SettingsProblem.Corrupt =>
            $"设置文件坏了，也没能另存一份，先用默认设置，不去动它。请把 {Display(settingsPath)} 移到别处再重启，然后重新填 API Key。",
        SettingsProblem.FieldsDropped =>
            $"设置文件里有 {Dropped.Count} 项读不懂（{string.Join("、", Dropped.Take(3))}{(Dropped.Count > 3 ? "……" : string.Empty)}），"
            + "这几项换回了默认值，其余照旧。"
            + (KeptPath is null ? "没能另存旧文件，所以先不往里写。" : $"旧文件留在 {Display(KeptPath)}。"),
        SettingsProblem.Gone =>
            "原来的设置文件已经不在了，之后按现在的设置另存一份。翻译引擎和 API Key 要在设置里重新填。",
        _ => null,
    };

    /// <summary>启动时没读出来、后来读到了（<see cref="AppSettings.Recovered"/>）时说什么。</summary>
    public string RecoveredNotice(string settingsPath) =>
        Notice(settingsPath) ?? "设置文件又能读了，已经换回你原来的设置。";

    /// <summary>气泡一共 255 个字，也不必把用户名写出来。</summary>
    internal static string Display(string path)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return local.Length > 0 && path.StartsWith(local + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            ? "%LOCALAPPDATA%" + path[local.Length..]
            : path;
    }
}

internal enum SettingsReadState
{
    Missing,
    Ok,
    Unreadable,
}

/// <summary>
/// settings.json 的读与留底。写走 <see cref="AtomicFile"/>，合并与保护在 <c>AppSettings.Store.cs</c>。
/// 都在 <see cref="Gate"/> 里调。
/// </summary>
internal static class SettingsFile
{
    /// <summary>
    /// 读、拼、写配置文件的全进程一把锁。序列化也在锁里：两个线程同时存盘时，后写进去的那份必须是后拼出来的，
    /// 否则先点的会盖掉后点的。
    /// </summary>
    internal static readonly object Gate = new();

    /// <summary>启动时读不出来隔多久再试，合计 350 毫秒。这时还没有任何窗口，等得起。</summary>
    private static readonly int[] ReadRetryDelaysMs = [50, 100, 200];

    /// <summary>留底最多几份，再多就删最旧的。</summary>
    internal const int MaxKept = 5;

    private const string KeptMark = ".bad-";

    /// <summary>
    /// 读原始字节。只与别的读者共享（<see cref="FileShare.Read"/>）是有意的：别人正写着的时候宁可说「读不了」，
    /// 也不要读到半份再判成坏了。
    /// </summary>
    public static SettingsReadState TryRead(
        string path, bool retry, out byte[] bytes, out Exception? error, Action<int>? pause = null)
    {
        bytes = [];
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                bytes = buffer.ToArray();
                error = null;
                return SettingsReadState.Ok;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                error = null;
                return SettingsReadState.Missing;
            }
            catch (Exception ex) when (AtomicFile.IsFileFailure(ex))
            {
                error = ex;
                if (!retry || attempt >= ReadRetryDelaysMs.Length) return SettingsReadState.Unreadable;
                (pause ?? Thread.Sleep)(ReadRetryDelaysMs[attempt]);
            }
        }
    }

    /// <summary>
    /// 解析。整份读不懂返回 null；有字段的值不对时只丢那几个，名字放进 <paramref name="dropped"/>。
    ///
    /// 枚举另有 <see cref="TolerantEnumConverter{T}"/> 挡着（认不出落回 0 值，不算丢）。
    /// 数字写成了字、布尔写成了字符串、该是文本的地方是数字，原来都会让**整份配置**作废。
    /// </summary>
    public static AppSettings? Parse(byte[] bytes, out IReadOnlyList<string> dropped)
    {
        dropped = [];
        string text;
        using (var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8)) text = reader.ReadToEnd();

        if (TryDeserialize(text, out var whole)) return whole;

        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;

            var lost = new List<string>();
            var kept = Salvage(document.RootElement, [], lost);
            if (kept is null || !TryDeserialize(kept, out var partial)) return null;

            dropped = lost;
            return partial;
        }
        catch (Exception ex) when (IsJsonFailure(ex))
        {
            return null;
        }
    }

    private static bool TryDeserialize(string text, out AppSettings? settings)
    {
        try
        {
            settings = JsonSerializer.Deserialize<AppSettings>(text, AppSettings.JsonOptions);
            return true;
        }
        catch (Exception ex) when (IsJsonFailure(ex))
        {
            settings = null;
            return false;
        }
    }

    /// <summary>
    /// 一个值单独套回它所在的位置去试；不行、而它是个对象，就往里走一层逐个试；还不行就丢掉、记下名字。
    /// 返回留下来的 JSON 文本，整个丢掉是 null。
    ///
    /// 套回原位再试（而不是按类型自己判断）：属性上挂的转换器、字典的值类型，全按真正反序列化时的规则来。
    /// </summary>
    private static string? Salvage(JsonElement value, string[] path, List<string> lost)
    {
        if (path.Length > 0 && Fits(value.GetRawText(), path)) return value.GetRawText();

        if (value.ValueKind != JsonValueKind.Object || (path.Length > 0 && !Fits("{}", path)))
        {
            lost.Add(string.Join('.', path.Select(SafeName)));
            return null;
        }

        var kept = new List<string>();
        foreach (var property in value.EnumerateObject())
        {
            var child = Salvage(property.Value, [.. path, property.Name], lost);
            if (child is not null) kept.Add(JsonSerializer.Serialize(property.Name) + ":" + child);
        }

        return "{" + string.Join(',', kept) + "}";
    }

    private static bool Fits(string json, string[] path)
    {
        var text = json;
        for (var i = path.Length - 1; i >= 0; i--) text = "{" + JsonSerializer.Serialize(path[i]) + ":" + text + "}";
        return TryDeserialize(text, out _);
    }

    /// <summary>名字要写进日志与气泡。认识的字段名都是字母数字；别的是手改出来的，不照抄。</summary>
    private static string SafeName(string name) =>
        name.Length is > 0 and <= 40 && name.All(char.IsAsciiLetterOrDigit) ? name : "?";

    /// <summary>反序列化可能冒出来的那几种。InvalidOperationException：字符串里有不成对的代理项时读取器抛它。</summary>
    private static bool IsJsonFailure(Exception ex) =>
        ex is JsonException or InvalidOperationException or FormatException or ArgumentException or NotSupportedException;

    /// <summary>
    /// 把读不懂的那份留底，返回留在哪；没留成返回 null（调用方就不许再往原路径写）。
    /// 留底与原文件逐字节相同：里面的 API Key 本来就是 DPAPI 密文，这里不解也不加。
    /// </summary>
    /// <param name="move">整份坏了的改名（原路径上不再有它）；只丢了几个字段的另存一份。</param>
    public static string? Keep(string path, byte[] bytes, bool move)
    {
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
            var name = Path.GetFileName(path);

            // 修好的那份存不进去（文件只读）时，每次启动都会走到这里：内容一样的不再存第二份，
            // 否则几次重启就把真正要紧的那份挤掉了。
            var existing = Kept(directory, name);
            foreach (var file in existing)
            {
                if (new FileInfo(file).Length == bytes.Length && File.ReadAllBytes(file).AsSpan().SequenceEqual(bytes))
                {
                    if (move) RemoveOriginal(path);
                    return file;
                }
            }

            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var target = Path.Combine(directory, name + KeptMark + stamp);
            for (var i = 2; File.Exists(target); i++) target = Path.Combine(directory, $"{name}{KeptMark}{stamp}-{i}");

            // 符号链接改名只挪走链接，所以也按另存处理。
            var isLink = new FileInfo(path).LinkTarget is not null;
            if (!move || isLink || !TryMove(path, target))
            {
                if (!AtomicFile.TryWrite(target, bytes, out _)) return null;
            }

            foreach (var old in Kept(directory, name).SkipLast(MaxKept)) DeleteQuietly(old);
            return target;
        }
        catch (Exception ex) when (AtomicFile.IsFileFailure(ex))
        {
            return null;
        }
    }

    /// <summary>已有的留底，从旧到新。按修改时间排不行：改名留下的保留原来的修改时间。</summary>
    private static List<string> Kept(string directory, string name) =>
        [.. Directory.EnumerateFiles(directory, name + KeptMark + "*").Order(StringComparer.OrdinalIgnoreCase)];

    private static bool TryMove(string from, string to)
    {
        try
        {
            File.Move(from, to);
            return true;
        }
        catch (Exception ex) when (AtomicFile.IsFileFailure(ex))
        {
            return false;
        }
    }

    /// <summary>已经有一份一模一样的留底：原路径上那份可以拿掉了，拿不掉就等下一次存盘覆盖。</summary>
    private static void RemoveOriginal(string path)
    {
        try
        {
            if (new FileInfo(path).LinkTarget is null) File.Delete(path);
        }
        catch (Exception ex) when (AtomicFile.IsFileFailure(ex))
        {
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (AtomicFile.IsFileFailure(ex))
        {
            // 多留一份没关系；不能因为旧的删不掉就当成新的没存上。
        }
    }
}
