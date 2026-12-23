using System.Diagnostics;
using System.IO;
using LyricGloss.Core.Lyrics;

namespace LyricGloss.Core.Interop;

/// <summary>一次扫描的计数。只有数字。</summary>
/// <param name="Roots">找到的 INetCache 目录个数。</param>
/// <param name="Files">名字在白名单里（<c>ttmlLyrics</c> / <c>syllable-lyrics</c> 开头）的文件总数。</param>
/// <param name="Documents">其中解析出歌词的份数（按文件计，同一份歌词缓存了两次算两份）。</param>
/// <param name="Parsed">这一次真的打开并解析了几个文件（其余是按「路径 + 修改时间 + 大小」判为没变）。</param>
/// <param name="Failed">这一次读或解析失败的文件数（写到一半、被占着、超大、格式不认识）。</param>
/// <param name="Removed">上次还在、这次没了的文件数（被 WinINet 清掉了）。</param>
/// <param name="OldestWriteUtc">这些文件里最早的修改时间；一个都没有时为 null。</param>
/// <param name="WithRomaji">解析出歌词的文件里带 Apple 罗马音（<c>ja-Latn</c>）的份数。</param>
/// <param name="WithWords">解析出歌词的文件里逐字计时（带逐字时刻，见 <see cref="AppleWordTiming"/>）的份数。</param>
public readonly record struct AppleCacheScan(
    int Roots, int Files, int Documents, int Parsed, int Failed, int Removed, double ElapsedMs, DateTime? OldestWriteUtc,
    int WithRomaji = 0, int WithWords = 0);

/// <summary>
/// Apple Music for Windows 本机歌词缓存的增量索引：指纹 → 段落结构。**纯文件 IO，不碰 Apple Music 的进程与窗口。**
///
/// 位置：<c>%LOCALAPPDATA%\Packages\AppleInc.AppleMusicWin_*\AC\INetCache\&lt;8 位随机名&gt;\</c>
/// 下面的 <c>ttmlLyrics*.json</c> 与 <c>syllable-lyrics*.json</c>（发布者哈希不写死，按前缀找）。
/// 实测 2026-09-22：137 个 ttmlLyrics，89 份带歌词。Apple Music 1.1792（2026-11-08 自动更新）起不再写 ttmlLyrics，
/// 改写 syllable-lyrics（JSON 外壳不同、TTML 照旧，见 <see cref="AppleTtml"/>）：2026-11-24 本机 45 个，最早 11-05；
/// ttmlLyrics 只剩 06-28 的 4 个。只认旧的那个前缀的话，这个功能从那天起就一份新歌都读不到了，而且一声不吭。
///
/// 三条硬规矩，每一条都是为了不去碰用户的其它数据或者挡住 Apple Music：
/// <list type="bullet">
///   <item>**只打开文件名以白名单（<see cref="FilePrefixes"/>）里某个前缀开头的文件。** 同一批目录里还有 search / suggestions /
///         recommendations / profile 这些响应（按文件名数：71 / 16 / 5 / 3），是个人数据，一个字节都不读。
///         白名单只加歌词这一种响应，加之前先看清楚那种文件里装的是什么；
///         目录枚举的通配符之外再逐个核一遍名字 —— 枚举 API 的匹配规则不是这里能保证的；</item>
///   <item>**用 <c>FileShare.ReadWrite | FileShare.Delete</c> 只读打开**，不锁文件，不挡 WinINet 自己写入与清理；</item>
///   <item>**按 (路径, 修改时间, 大小) 增量**：每个文件只解析一次。实测全量扫描 + 解析 + 算指纹 89 份，
///         Python 46 ms；这里见 <see cref="AppleCacheScan.ElapsedMs"/>。</item>
/// </list>
///
/// 索引里只留派生结构（<see cref="SongStructure"/>，没有一个字的歌词），外加 Apple 给的逐行罗马音（<see cref="AppleRomaji"/>）——
/// 后者是歌词派生的文字，**只在内存里**：不落库，缓存被 WinINet 清掉了就没了（歌词条退回 Windows 词典的读音）。
/// 逐词计时的歌还留每一行的逐字时刻（<see cref="AppleWordTiming"/>，副歌灯管跟着逐字走），同样只在内存里。
///
/// **不是线程安全的**：调用方（<c>AppleStructureSource</c>）只从一个后台工作者上用它。
/// </summary>
public sealed class AppleLyricsCache
{
    /// <summary>
    /// 白名单：只认这几个前缀（不分大小写）。<c>ttmlLyrics</c> 是 1.1792 之前的，<c>syllable-lyrics</c> 是之后的（逐词计时的那个端点）。
    /// </summary>
    public static readonly IReadOnlyList<string> FilePrefixes = ["ttmlLyrics", "syllable-lyrics"];

    /// <summary>名字在不在白名单里。枚举、读文件、目录监视都按它判。</summary>
    public static bool IsLyricFileName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        foreach (var prefix in FilePrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>包目录名的前缀。后面那段发布者哈希（本机是 <c>nzyj5cx40ttqa</c>）不写死。</summary>
    public const string PackagePrefix = "AppleInc.AppleMusicWin_";

    /// <summary>
    /// INetCache 下面往下看几层目录。本机是一层（<c>INetCache\X\文件</c>）；多给一层是给 WinINet
    /// 换布局留的余地，再深就不找了 —— 那是 434 MB、五千多个文件的目录，没有理由整棵走。
    /// </summary>
    private const int MaxDepth = 2;

    private readonly IReadOnlyList<string> _roots;
    private readonly Func<string, Stream> _open;

    private readonly Dictionary<string, FileEntry> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SongStructure> _byFingerprint = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AppleRomaji> _romajiByFingerprint = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AppleWordTiming> _wordsByFingerprint = new(StringComparer.Ordinal);

    private sealed record FileEntry(
        long WriteTicks, long Size, SongStructure? Structure, AppleRomaji? Romaji, AppleWordTiming? Words = null);

    /// <param name="roots">要找的 INetCache 目录。生产路径用 <see cref="FindCacheRoots"/>。</param>
    /// <param name="open">测试用：数一数到底打开了哪些文件。默认只读、共享读写删地打开。</param>
    public AppleLyricsCache(IReadOnlyList<string> roots, Func<string, Stream>? open = null)
    {
        _roots = roots;
        _open = open ?? OpenShared;
    }

    /// <summary>现在认得多少份不同的歌词（按指纹）。</summary>
    public int DocumentCount => _byFingerprint.Count;

    /// <summary>全部已知的结构（按指纹去重）。评估用。</summary>
    public IReadOnlyCollection<SongStructure> Documents => _byFingerprint.Values;

    /// <summary>
    /// 找本机所有 Apple Music 包的 INetCache 目录。没装、装的不是商店版、目录不让进，都只是返回空。
    /// </summary>
    /// <param name="localAppData">测试用。默认是 <c>%LOCALAPPDATA%</c>。</param>
    public static IReadOnlyList<string> FindCacheRoots(string? localAppData = null)
    {
        var result = new List<string>();
        try
        {
            var packages = Path.Combine(
                localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Packages");
            if (!Directory.Exists(packages)) return result;

            foreach (var package in Directory.EnumerateDirectories(packages, PackagePrefix + "*", DirectoryOptions()))
            {
                if (!Path.GetFileName(package).StartsWith(PackagePrefix, StringComparison.OrdinalIgnoreCase)) continue;

                var inet = Path.Combine(package, "AC", "INetCache");
                if (Directory.Exists(inet)) result.Add(inet);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // 找不到就是没有，这个功能本来就是「有则用之」。
        }

        return result;
    }

    /// <summary>按指纹找结构。行数的比对留给调用方（它手上才有那份歌词的行数）。</summary>
    public SongStructure? Find(string fingerprint) =>
        _byFingerprint.TryGetValue(fingerprint, out var structure) ? structure : null;

    /// <summary>
    /// 按指纹找 Apple 给的逐行罗马音。行数的比对同样留给调用方。**返回的是歌词派生的文字：只许拿去显示，不许落库、进日志。**
    /// </summary>
    public AppleRomaji? FindRomaji(string fingerprint) =>
        _romajiByFingerprint.TryGetValue(fingerprint, out var romaji) ? romaji : null;

    /// <summary>
    /// 按指纹找逐字时刻（逐词计时的歌才有）。行数的比对同样留给调用方。只许拿去让副歌灯管跟着走，不许落库、进日志。
    /// </summary>
    public AppleWordTiming? FindWordTiming(string fingerprint) =>
        _wordsByFingerprint.TryGetValue(fingerprint, out var words) ? words : null;

    /// <summary>增量扫一遍：新文件与变过的文件才打开解析，没了的从索引里摘掉。</summary>
    public AppleCacheScan Rescan()
    {
        var clock = Stopwatch.StartNew();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parsed = 0;
        var failed = 0;
        var changed = false;
        DateTime? oldest = null;

        foreach (var file in EnumerateLyricFiles(_roots))
        {
            seen.Add(file.FullName);

            DateTime written;
            long size;
            try
            {
                written = file.LastWriteTimeUtc;
                size = file.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (oldest is null || written < oldest) oldest = written;

            if (_files.TryGetValue(file.FullName, out var known)
                && known.WriteTicks == written.Ticks && known.Size == size)
            {
                continue;
            }

            parsed++;
            var structure = Read(file.FullName, size, out var status, out var romaji, out var words);
            if (status is null)
            {
                // 读不了（被占着、刚被删）：不记，下一次扫描再试。
                failed++;
                continue;
            }

            // 「没有歌词」的空响应（本机 48 份，20 字节左右）是正常结论，不算失败。
            if (status is AppleTtmlStatus.Malformed or AppleTtmlStatus.TooLarge) failed++;

            _files[file.FullName] = structure is null
                ? new FileEntry(written.Ticks, size, null, null)
                : new FileEntry(written.Ticks, size, structure, romaji, words);
            changed = true;
        }

        var removed = 0;
        if (_files.Count != seen.Count || changed)
        {
            foreach (var path in _files.Keys.Where(p => !seen.Contains(p)).ToList())
            {
                _files.Remove(path);
                removed++;
            }

            if (removed > 0 || changed) Reindex();
        }

        var documents = _files.Values.Count(f => f.Structure is not null);
        var withRomaji = _files.Values.Count(f => f.Romaji is not null);
        var withWords = _files.Values.Count(f => f.Words is not null);
        clock.Stop();

        return new AppleCacheScan(
            _roots.Count, _files.Count, documents, parsed, failed, removed, clock.Elapsed.TotalMilliseconds, oldest, withRomaji,
            withWords);
    }

    /// <summary>
    /// 列出所有名字在白名单（<see cref="FilePrefixes"/>）里的缓存文件。**只枚举目录项，不打开任何文件。**
    /// 评估脚本也走这里，保证它与运行时读的是同一批文件。
    /// </summary>
    public static IEnumerable<FileInfo> EnumerateLyricFiles(IReadOnlyList<string> roots)
    {
        foreach (var root in roots)
        {
            foreach (var file in Walk(new DirectoryInfo(root), 0))
            {
                yield return file;
            }
        }
    }

    private static IEnumerable<FileInfo> Walk(DirectoryInfo directory, int depth)
    {
        List<FileInfo> files = [];
        List<DirectoryInfo> children;
        try
        {
            // 每个前缀各枚举一次，让系统按通配符筛：这个目录底下是五千多个封面，别把它们的目录项全拿回来再自己挑。
            foreach (var prefix in FilePrefixes)
            {
                files.AddRange(directory.EnumerateFiles(prefix + "*", FileOptionsFor()));
            }

            children = depth < MaxDepth ? [.. directory.EnumerateDirectories("*", DirectoryOptions())] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            yield break;
        }

        foreach (var file in files)
        {
            // 通配符之外再核一遍：只有白名单里的前缀才许被打开。
            if (IsLyricFileName(file.Name)) yield return file;
        }

        foreach (var child in children)
        {
            foreach (var file in Walk(child, depth + 1))
            {
                yield return file;
            }
        }
    }

    /// <summary>
    /// 读一个文件并解析。<paramref name="status"/> 为 null 表示 IO 失败（被占着、刚被删 —— 下次再试）；
    /// 否则是解析结论，返回 null 表示读到了、但不是能用的歌词（空响应、坏了、超大）。
    /// </summary>
    private SongStructure? Read(
        string path, long size, out AppleTtmlStatus? status, out AppleRomaji? romaji, out AppleWordTiming? words)
    {
        status = AppleTtmlStatus.Malformed;
        romaji = null;
        words = null;
        if (!IsLyricFileName(Path.GetFileName(path)))
        {
            // 走不到这里（枚举已经滤过），留着是为了让「只开这一种文件」在读的这一层也成立。
            return null;
        }

        status = AppleTtmlStatus.TooLarge;
        if (size > AppleTtml.MaxBytes) return null;

        byte[] bytes;
        try
        {
            using var stream = _open(path);
            if (stream.CanSeek && stream.Length > AppleTtml.MaxBytes) return null;

            using var buffer = new MemoryStream(capacity: (int)Math.Min(Math.Max(size, 0), AppleTtml.MaxBytes));
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (buffer.Length + read > AppleTtml.MaxBytes) return null;
                buffer.Write(chunk, 0, read);
            }

            bytes = buffer.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            status = null;
            return null;
        }

        var document = AppleTtml.Parse(bytes, out var parsed);
        status = parsed;

        // 原文（document.Lines）到这里为止：索引只留结构、罗马音与逐字时刻，原文随 document 一起扔掉。
        romaji = document?.Romaji;
        words = document?.Words;
        return document?.Structure;
    }

    /// <summary>生产路径的打开方式：只读、共享读写删（不挡 WinINet 改写或清掉这个文件）。internal 是为了让测试用同一个方法去验。</summary>
    internal static Stream OpenShared(string path) =>
        new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1, FileOptions.SequentialScan);

    /// <summary>
    /// 同一份歌词缓存了好几次（同一个 lyricsId 的新旧两份，或者同一首既有旧的 ttmlLyrics、又有新的 syllable-lyrics）时，
    /// 结构取修改时间最新的那份；罗马音取带罗马音的里面最新的那份（旧格式里多半没有）。
    /// </summary>
    private void Reindex()
    {
        _byFingerprint.Clear();
        _romajiByFingerprint.Clear();
        _wordsByFingerprint.Clear();
        var newest = new Dictionary<string, long>(StringComparer.Ordinal);
        var newestRomaji = new Dictionary<string, long>(StringComparer.Ordinal);
        var newestWords = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var entry in _files.Values)
        {
            var structure = entry.Structure;
            if (structure is null || structure.Fingerprint.Length == 0) continue;

            if (entry.Romaji is { } romaji
                && romaji.Count == structure.LineCount
                && !(newestRomaji.TryGetValue(structure.Fingerprint, out var romajiTicks) && romajiTicks >= entry.WriteTicks))
            {
                newestRomaji[structure.Fingerprint] = entry.WriteTicks;
                _romajiByFingerprint[structure.Fingerprint] = romaji;
            }

            // 逐字时刻同理：带它的里面最新的那份（同一首的旧 ttmlLyrics 多半是逐行计时的）。
            if (entry.Words is { } words
                && words.Count == structure.LineCount
                && !(newestWords.TryGetValue(structure.Fingerprint, out var wordTicks) && wordTicks >= entry.WriteTicks))
            {
                newestWords[structure.Fingerprint] = entry.WriteTicks;
                _wordsByFingerprint[structure.Fingerprint] = words;
            }

            if (newest.TryGetValue(structure.Fingerprint, out var ticks) && ticks >= entry.WriteTicks) continue;

            newest[structure.Fingerprint] = entry.WriteTicks;
            _byFingerprint[structure.Fingerprint] = structure;
        }
    }

    /// <summary>
    /// 缓存目录与文件可能带隐藏 / 系统属性（WinINet 的习惯），默认的枚举选项会把它们跳过，
    /// 于是一个文件都找不到、而且不报错 —— 所以显式清掉 <c>AttributesToSkip</c>。
    /// </summary>
    private static EnumerationOptions FileOptionsFor() => new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = 0,
        MatchType = MatchType.Simple,
        MatchCasing = MatchCasing.CaseInsensitive,
    };

    /// <summary>目录同上，但跳过重解析点（联接 / 符号链接），免得绕进别处或绕成环。</summary>
    private static EnumerationOptions DirectoryOptions() => new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        MatchType = MatchType.Simple,
        MatchCasing = MatchCasing.CaseInsensitive,
    };
}
