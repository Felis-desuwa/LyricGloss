using System.Globalization;
using System.IO;
using LyricGloss.Core.Diagnostics;

namespace LyricGloss.Core.Translation;

/// <summary>
/// 把坏掉的 <c>cache.db</c> 连同它的附属文件改名留存，好让 <see cref="TranslationCache"/> 建一份新的。
///
/// **只改名，不删、不改内容**：里面可能还有几百首译文，用户或者 <c>sqlite3 .recover</c> 也许捞得回来。
/// 判断「是不是坏了」不在这里，见 <see cref="TranslationCache.IsDamage"/>。
/// </summary>
public static class DatabaseQuarantine
{
    /// <summary>改名后的样子：<c>cache.db.corrupt-20261224-153012</c>（附属文件接着跟 <c>-wal</c> 等后缀，SQLite 才认得它们是一套）。</summary>
    private const string Infix = ".corrupt-";

    /// <summary>
    /// 附属文件。<c>-journal</c> 是这个库平时用的（默认日志模式），<c>-wal</c> / <c>-shm</c> 只在有人把它切成 WAL 时才有。
    /// **一个都不能落下**：留在原地的话，SQLite 会把旧库的日志回放进刚建的新库里，新库当场也坏掉。
    /// </summary>
    private static readonly string[] SideFiles = ["-journal", "-wal", "-shm"];

    /// <summary>
    /// 改名留存。返回旧库现在的完整路径；有人还开着它、没有权限时返回 null，这时**一个文件都没动**。
    /// </summary>
    public static string? SetAside(string databasePath, DateTime now)
    {
        var target = FreeName(databasePath, now);
        List<(string From, string To)> moved = [];

        try
        {
            // 先占住它：共享方式只给 Delete（改名要用），别的连接只要还开着读写，这一句就会失败 ——
            // 设置窗口另开连接时控制器那条正开着，就是这种情形。占住之后，在我们改完名之前别人也开不进来。
            using (new FileStream(databasePath, FileMode.Open, FileAccess.Read, FileShare.Delete))
            {
                // 附属文件先走、主文件最后：主文件一走新库就能建了，那时原地绝不能还剩着旧日志。
                foreach (var suffix in SideFiles)
                {
                    if (!File.Exists(databasePath + suffix)) continue;
                    Move(databasePath + suffix, target + suffix);
                }

                Move(databasePath, target);
            }

            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 改了一半：原样放回去。放不回去的只记一条，它是坏库的附属文件，主文件还在原处。
            foreach (var (from, to) in Enumerable.Reverse(moved))
            {
                try
                {
                    File.Move(to, from);
                }
                catch (Exception undo) when (undo is IOException or UnauthorizedAccessException)
                {
                    Log.Write($"[缓存] 坏库的附属文件放不回原处：{undo.GetType().Name}");
                }
            }

            Log.Write($"[缓存] 坏掉的库改不了名（多半还有别的连接开着它）：{ex.GetType().Name}");
            return null;
        }

        void Move(string from, string to)
        {
            File.Move(from, to);
            moved.Add((from, to));
        }
    }

    /// <summary>
    /// 这个库以前留存下来的坏文件（主文件，不含附属文件）。里面还有歌词原文与译文，
    /// 所以「清空」之后要告诉用户它们还在 —— 见 <see cref="Delete"/>。
    /// </summary>
    public static IReadOnlyList<string> List(string databasePath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (directory is null || !Directory.Exists(directory)) return [];

        return
        [
            .. Directory.EnumerateFiles(directory, Path.GetFileName(databasePath) + Infix + "*")
                .Where(file => !SideFiles.Any(suffix => file.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
                .Order(StringComparer.OrdinalIgnoreCase)
        ];
    }

    /// <summary>
    /// 删掉留存下来的坏文件，返回删了几份。**只在用户明确同意之后调**：程序自己从不删它们。
    /// </summary>
    public static int Delete(string databasePath)
    {
        var deleted = 0;
        foreach (var file in List(databasePath))
        {
            foreach (var suffix in SideFiles) File.Delete(file + suffix);
            File.Delete(file);
            deleted++;
        }

        return deleted;
    }

    private static string FreeName(string databasePath, DateTime now)
    {
        var stem = databasePath + Infix + now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var name = stem;
        for (var i = 2; File.Exists(name) || SideFiles.Any(s => File.Exists(name + s)); i++) name = $"{stem}-{i}";
        return name;
    }
}
