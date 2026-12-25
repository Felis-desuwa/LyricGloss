using System.IO;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Translation;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// cache.db 坏了、被占着、打不开的时候。
///
/// 原来库里坏一页，一放歌就从界面线程上抛出去，整个程序退出；文件头坏了则是控制器起不来，
/// 用户只看到「启动失败」，而且每次启动都一样，只能自己去删文件。
/// 这里钉两件相反的事：真坏了要换得成新的、旧的一个字节都不丢；没坏的一律不许动。
/// </summary>
public sealed class CacheDamageTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"lyricgloss-damage-{Guid.NewGuid():N}");
    private readonly string _path;

    public CacheDamageTests()
    {
        Directory.CreateDirectory(_folder);
        _path = Path.Combine(_folder, "cache.db");
    }

    public void Dispose()
    {
        SqlitePools.ReleaseCache(_path);
        try
        {
            foreach (var file in Directory.GetFiles(_folder)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 临时目录删不掉不该让测试失败。
        }
    }

    // ==================== 换新库 ====================

    [Fact]
    public void 文件头坏了就换新库_旧文件原样留着()
    {
        var junk = Enumerable.Range(0, 9000).Select(i => (byte)(i * 7)).ToArray();
        File.WriteAllBytes(_path, junk);

        using var cache = new TranslationCache(_path);

        // 新库能用。
        cache.PutArchive(Archive("FP"));
        Assert.Equal(1, cache.CountArchives());

        // 旧的改了名、一个字节都没少，而且说得出叫什么 —— 界面要告诉用户。
        Assert.NotNull(cache.RebuiltFrom);
        Assert.StartsWith(_path + ".corrupt-", cache.RebuiltFrom);
        Assert.Equal(junk, File.ReadAllBytes(cache.RebuiltFrom!));
        Assert.Equal([cache.RebuiltFrom!], DatabaseQuarantine.List(_path));
    }

    [Fact]
    public void 数据页坏了_启动时的检查认得出并换新库()
    {
        // 这种坏法打开与建表都一声不吭，要读到那一页才报错 —— 所以启动时要主动查。
        DamagedDatabase();

        using var cache = new TranslationCache(_path, verify: true);

        Assert.NotNull(cache.RebuiltFrom);
        Assert.Equal(0, cache.CountArchives());
    }

    [Fact]
    public void 附属文件跟着一起改名_不会回放进新库()
    {
        File.WriteAllBytes(_path, [1, 2, 3]);
        foreach (var suffix in new[] { "-journal", "-wal", "-shm" }) File.WriteAllText(_path + suffix, "old" + suffix);

        var target = DatabaseQuarantine.SetAside(_path, new DateTime(2026, 12, 24, 15, 30, 12));

        Assert.Equal(_path + ".corrupt-20261224-153012", target);
        foreach (var suffix in new[] { "-journal", "-wal", "-shm" })
        {
            Assert.False(File.Exists(_path + suffix));
            Assert.Equal("old" + suffix, File.ReadAllText(target + suffix));
        }

        Assert.False(File.Exists(_path));
        Assert.Equal([target!], DatabaseQuarantine.List(_path));   // 附属文件不单独算一份
    }

    [Fact]
    public void 同一秒里坏两次_后一份不盖掉前一份()
    {
        var now = new DateTime(2026, 12, 24, 15, 30, 12);
        File.WriteAllText(_path, "first");
        var first = DatabaseQuarantine.SetAside(_path, now);
        File.WriteAllText(_path, "second");
        var second = DatabaseQuarantine.SetAside(_path, now);

        Assert.NotEqual(first, second);
        Assert.Equal("first", File.ReadAllText(first!));
        Assert.Equal("second", File.ReadAllText(second!));

        Assert.Equal(2, DatabaseQuarantine.Delete(_path));
        Assert.Empty(DatabaseQuarantine.List(_path));
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public void 坏了但别处还开着_一个文件都不动_留个记号下次再换()
    {
        // 设置窗口开库时控制器那条正开着，就是这种情形。
        File.WriteAllText(_path, new string('z', 9000));

        using (new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var ex = Assert.Throws<SqliteException>(() => new TranslationCache(_path));
            Assert.True(TranslationCache.IsDamage(ex));

            Assert.True(File.Exists(_path));
            Assert.Empty(DatabaseQuarantine.List(_path));
            Assert.True(File.Exists(_path + ".suspect"));
        }

        using var cache = new TranslationCache(_path, verify: true);
        Assert.NotNull(cache.RebuiltFrom);
        Assert.False(File.Exists(_path + ".suspect"));
    }

    [Fact]
    public void 别处还开着就不改名_哪怕它允许改名()
    {
        // 只靠「改名会失败」不够：对方允许改名的话，它会接着往改了名的旧文件里写，而附属文件已经被我们挪走了。
        File.WriteAllText(_path, "main");
        File.WriteAllText(_path + "-journal", "journal");

        using (new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            Assert.Null(DatabaseQuarantine.SetAside(_path, DateTime.Now));
        }

        Assert.True(File.Exists(_path));
        Assert.True(File.Exists(_path + "-journal"));
    }

    [Fact]
    public void 改名改到一半失败_已经改了的放回去()
    {
        File.WriteAllText(_path, "main");
        File.WriteAllText(_path + "-journal", "journal");
        File.WriteAllText(_path + "-wal", "wal");

        using (new FileStream(_path + "-wal", FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            Assert.Null(DatabaseQuarantine.SetAside(_path, DateTime.Now));
        }

        Assert.Equal("main", File.ReadAllText(_path));
        Assert.Equal("journal", File.ReadAllText(_path + "-journal"));
        Assert.Equal("wal", File.ReadAllText(_path + "-wal"));
        Assert.Empty(DatabaseQuarantine.List(_path));
    }

    /// <summary>
    /// 清空时碰到坏页：删不动要如实抛给界面，还要记下来让下次启动去查。大库平时启动不查，
    /// 不记的话每次点清空都是「清除失败」，重启也没用，歌词一直删不掉。
    /// </summary>
    [Fact]
    public void 清空时碰到坏页_抛出来_并记着下次启动要查()
    {
        DamagedDatabase();
        using (var cache = new TranslationCache(_path))
        {
            Assert.False(File.Exists(_path + ".suspect"));
            Assert.True(TranslationCache.IsDamage(Assert.Throws<SqliteException>(cache.ClearArchives)));
        }

        Assert.True(File.Exists(_path + ".suspect"));
    }

    // ==================== 没坏的不许动 ====================

    [Fact]
    public void 缓存文件夹建不出来_先用内存里的一份()
    {
        // 该是文件夹的地方有一个同名文件：建目录抛的是 IOException，不是 SqliteException。漏了它就是「启动失败」。
        var blocked = Path.Combine(_folder, "LyricGloss");
        File.WriteAllText(blocked, "x");

        var opened = OpenedCache.Open(Path.Combine(blocked, "cache.db"));
        using (opened.Cache)
        {
            Assert.Equal(OpenedCache.UnavailableNotice, opened.Notice);
            Assert.Equal(0, opened.Cache.CountArchives());
        }
    }

    [Theory]
    [InlineData(5, false)]    // BUSY：被占用
    [InlineData(6, false)]    // LOCKED
    [InlineData(8, false)]    // READONLY
    [InlineData(10, false)]   // IOERR
    [InlineData(13, false)]   // FULL：磁盘满
    [InlineData(14, false)]   // CANTOPEN
    [InlineData(11, true)]    // CORRUPT
    [InlineData(26, true)]    // NOTADB
    public void 只有损坏才换库(int code, bool damage) =>
        Assert.Equal(damage, TranslationCache.IsDamage(new SqliteException("x", code)));

    [Fact]
    public void 库被别的程序锁着_先用内存里的一份_原来的库不动()
    {
        using (var cache = new TranslationCache(_path)) cache.PutArchive(Archive("FP"));
        SqlitePools.ReleaseCache(_path);

        using var holder = Raw();
        Run(holder, "BEGIN EXCLUSIVE");

        // 这一步在界面线程上、启动时做：等 3 秒是定好的，驱动默认是 30 秒，那就是整个程序卡住半分钟。
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var opened = OpenedCache.Open(_path);
        Assert.InRange(clock.ElapsedMilliseconds, 0, 10_000);
        using (opened.Cache)
        {
            Assert.Equal(OpenedCache.UnavailableNotice, opened.Notice);
            Assert.Null(opened.Cache.RebuiltFrom);

            // 内存里那份照常能用，程序别的功能不受影响。
            opened.Cache.PutArchive(Archive("OTHER"));
            Assert.Equal(1, opened.Cache.CountArchives());
            opened.Cache.Clear();
        }

        Run(holder, "ROLLBACK");
        holder.Close();

        Assert.Empty(DatabaseQuarantine.List(_path));
        using var again = new TranslationCache(_path, verify: true);
        Assert.Equal(1, again.CountArchives());
        Assert.Single(again.FindArchives("Song", "Artist"));
    }

    [Fact]
    public void 好好的库照常打开_不多说一句话()
    {
        using (var cache = new TranslationCache(_path)) cache.PutArchive(Archive("FP"));

        var opened = OpenedCache.Open(_path);
        using (opened.Cache)
        {
            Assert.Equal(string.Empty, opened.Notice);
            Assert.Equal(1, opened.Cache.CountArchives());
        }
    }

    [Fact]
    public void 换了新库要告诉用户旧文件叫什么()
    {
        File.WriteAllText(_path, new string('z', 9000));

        var opened = OpenedCache.Open(_path);
        using (opened.Cache)
        {
            Assert.Contains(Path.GetFileName(opened.Cache.RebuiltFrom!), opened.Notice);
        }
    }

    [Fact]
    public void 坏了又换不掉_说的是坏了而不是磁盘满()
    {
        File.WriteAllText(_path, new string('z', 9000));
        using var holder = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        var opened = OpenedCache.Open(_path);
        using (opened.Cache) Assert.Equal(OpenedCache.DamagedButHeldNotice, opened.Notice);
    }

    [Fact]
    public void 很大的库平时不查_上次读到过坏页才查()
    {
        using (var cache = new TranslationCache(_path))
        {
            var filler = new string('x', 1024 * 1024);
            for (var i = 0; i <= TranslationCache.AlwaysCheckBytes / filler.Length; i++)
            {
                cache.PutArchive(Archive("BIG" + i) with { Lines = [filler, "b"] });
            }
        }

        SqlitePools.ReleaseCache(_path);
        Assert.True(new FileInfo(_path).Length > TranslationCache.AlwaysCheckBytes);
        SpoilTail(pages: 3);

        using (var cache = new TranslationCache(_path, verify: true))
        {
            Assert.Null(cache.RebuiltFrom);
            cache.MarkSuspect();
        }

        SqlitePools.ReleaseCache(_path);
        using var next = new TranslationCache(_path, verify: true);
        Assert.NotNull(next.RebuiltFrom);
    }

    // ==================== 运行途中 ====================

    [Fact]
    public void 运行途中读到坏页_降级并留记号_下次启动换新库()
    {
        DamagedDatabase();
        var logs = new List<string>();
        var damage = 0;

        using (var cache = new TranslationCache(_path))
        {
            var guard = new CacheGuard(cache, () => 0, (channel, text) => logs.Add(channel + " " + text));
            guard.DamageFound += () => damage++;

            Assert.Empty(guard.Read<IReadOnlyList<LyricArchive>>("读档案", c => ReadEverything(c), []));
            Assert.Empty(guard.Read<IReadOnlyList<LyricArchive>>("读档案", c => ReadEverything(c), []));
        }

        Assert.Equal(1, damage);   // 只告诉用户一次
        Assert.Contains(logs, l => l.Contains("SqliteException 11/"));
        Assert.True(File.Exists(_path + ".suspect"));

        SqlitePools.ReleaseCache(_path);
        using var next = new TranslationCache(_path, verify: true);
        Assert.NotNull(next.RebuiltFrom);
    }

    [Fact]
    public void 出错时给备用值_日志里没有异常的原话()
    {
        using var cache = TranslationCache.InMemory();
        var logs = new List<string>();
        var guard = new CacheGuard(cache, () => 0, (channel, text) => logs.Add(channel + " " + text));

        Assert.Equal(7, guard.Read("读译文", _ => throw new InvalidOperationException("某句歌词"), 7));
        Assert.False(guard.Write("存译文", _ => throw new SqliteException("某句歌词", 13, 13)));

        Assert.Equal(2, logs.Count);
        Assert.Contains("InvalidOperationException", logs[0]);
        Assert.Contains("SqliteException 13/13", logs[1]);
        Assert.DoesNotContain(logs, l => l.Contains("某句歌词"));
    }

    [Fact]
    public void 库被占用之后歇一阵_不让每一拍都去等()
    {
        // 界面线程上每 200ms 一拍，每次都等满忙等时限的话界面就卡死了。
        using var cache = TranslationCache.InMemory();
        var now = 1_000L;
        var guard = new CacheGuard(cache, () => now, (_, _) => { });
        var calls = 0;

        guard.Read("读译文", _ => { calls++; throw new SqliteException("x", 5); }, 0);
        guard.Read("读译文", _ => { calls++; return 1; }, 0);
        Assert.False(guard.Write("刷新", _ => calls++));
        Assert.Equal(1, calls);

        // 后台那几处等得起：刚花钱翻好的译文不该因为库正忙就不存。
        Assert.True(guard.Write("存译文", _ => calls++, wait: true));
        Assert.Equal(1, guard.Read("读译文", _ => 1, 0, wait: true));

        now += CacheGuard.BusyRestMs;
        Assert.Equal(1, guard.Read("读译文", _ => 1, 0));
    }

    [Fact]
    public void 库读不出来时离线来源不抛_说读不出来_过一会儿再试()
    {
        var now = 0L;
        var cache = new TranslationCache(_path);
        cache.PutArchive(Archive("FP"));
        cache.PutTimeline("FP", [0, 10_000, 20_000]);

        var reads = 0;
        var guard = new CacheGuard(cache, () => now, (_, _) => reads++);
        var source = new OfflineLyricSource(cache, clock: () => now, guard: guard);
        var track = new TrackInfo("Song", "Artist", "Album");

        cache.Dispose();   // 连接关了：每次读都抛
        Assert.False(source.Load(track, TimeSpan.FromSeconds(200)));
        Assert.Contains("读不出来", source.LastFailure);
        Assert.DoesNotContain("听一遍", source.LastFailure);

        // 不是每一拍都去读一遍坏库……
        Assert.False(source.Load(track, TimeSpan.FromSeconds(200)));
        Assert.Equal(1, reads);

        // ……但也不许永久记住。
        now += 10_000;
        Assert.False(source.Load(track, TimeSpan.FromSeconds(200)));
        Assert.Equal(2, reads);
    }

    // ==================== 接线 ====================

    [Fact]
    public void 控制器里读写库一律走兜底()
    {
        // 起不了控制器，只能按源码扫。漏一处的后果是库里坏一页就整个程序退出，而平时完全看不出来。
        // 放行的三处：清空档案的两句（失败要如实报给设置窗口）、退出时关库。
        string[] allowed = ["_cache.CountArchives()", "_cache.ClearArchives()", "_cache.Dispose()"];

        foreach (var file in new[] { "LyricsOverlayController.cs", "LyricsOverlayController.Bar.cs", "LyricsOverlayController.Discord.cs" })
        {
            var lines = File.ReadAllLines(Path.Combine(ControllerDirectory(), file));
            for (var i = 0; i < lines.Length; i++)
            {
                if (!lines[i].Contains("_cache.", StringComparison.Ordinal)) continue;
                if (lines[i].TrimStart().StartsWith("//", StringComparison.Ordinal)) continue;
                Assert.True(allowed.Any(lines[i].Contains), $"{file}:{i + 1} 直接碰了 _cache");
            }
        }
    }

    private static string ControllerDirectory([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "LyricGloss", "Overlay");

    // ==================== 造坏库 ====================

    private static LyricArchive Archive(string fingerprint) => new(
        TrackIdentity.KeyFor("Song", "Artist"), fingerprint, "Song", "Artist", "Album",
        ["line one", "line two", "line three"], [], 200_000, LyricOrigin.Observed, DateTimeOffset.UtcNow);

    /// <summary>一份头是好的、数据页被涂掉的库，用坏扇区那种方式：打开不报错，读到才报错。</summary>
    private void DamagedDatabase()
    {
        using (var cache = new TranslationCache(_path))
        {
            for (var i = 0; i < 200; i++) cache.PutArchive(Archive("FP" + i) with { Lines = [new string('a', 500), "b"] });
        }

        SqlitePools.ReleaseCache(_path);
        SpoilTail(pages: 20);

        // 前提：不查的话打得开。
        using (var cache = new TranslationCache(_path)) Assert.Null(cache.RebuiltFrom);
        SqlitePools.ReleaseCache(_path);
    }

    private void SpoilTail(int pages)
    {
        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Write, FileShare.None);
        stream.Seek(-4096L * pages, SeekOrigin.End);
        stream.Write(Enumerable.Repeat((byte)0xA5, 4096 * pages).ToArray());
    }

    private static IReadOnlyList<LyricArchive> ReadEverything(TranslationCache cache) => cache.FindArchives("Song", "Artist");

    private SqliteConnection Raw()
    {
        var connection = new SqliteConnection($"Data Source={_path};Pooling=False");
        connection.Open();
        return connection;
    }

    private static void Run(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
