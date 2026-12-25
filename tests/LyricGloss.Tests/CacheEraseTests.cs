using System.IO;
using System.Text;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Translation;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 「清除」之后，歌词原文与译文真的不在盘上了 —— 按字节搜文件，不是查表。
///
/// SQLite 的 DELETE 只把那一页标成空闲，内容照样留在文件里：原来点了「清空歌词档案」，设置页写着「已清空」，
/// 用记事本打开 cache.db 还能搜到几百首歌的原文。
/// </summary>
public sealed class CacheEraseTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"lyricgloss-erase-{Guid.NewGuid():N}.db");
    private readonly string _lyric = "LYRIC" + Guid.NewGuid().ToString("N");
    private readonly string _translation = "TRANS" + Guid.NewGuid().ToString("N");

    public void Dispose()
    {
        SqlitePools.ReleaseCache(_path);
        foreach (var suffix in Files)
        {
            try
            {
                File.Delete(_path + suffix);
            }
            catch (IOException)
            {
                // 临时库删不掉不该让测试失败。
            }
        }
    }

    private static readonly string[] Files = ["", "-wal", "-shm", "-journal"];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 清除译文缓存之后原文与译文都搜不到(bool wal)
    {
        using (var cache = Filled(wal))
        {
            Assert.True(Found(_lyric) > 0);
            Assert.True(Found(_translation) > 0);

            cache.Clear();

            // 库还开着就要干净：用户点完「清除」不会先退出程序再去看。
            Assert.Equal(0, Found(_lyric));
            Assert.Equal(0, Found(_translation));
        }

        Assert.Equal(0, Found(_lyric) + Found(_translation));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 清空歌词档案之后原文搜不到_译文与时间轴还在(bool wal)
    {
        using var cache = Filled(wal);

        cache.ClearArchives();

        Assert.Equal(0, Found(_lyric));
        Assert.Equal(Songs, cache.Count());
        Assert.Contains(_translation, cache.Get("FP3", "Fake/test", "简体中文", "test")!.Lines[0]);
        Assert.Equal([0L, 10_000L, 20_000L], cache.GetTimeline("FP3"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 老版本早先删剩下的也一起清掉(bool wal)
    {
        // 老版本没开 secure_delete，删过的内容还躺在空闲页里。只管「从现在起删干净」的话，这些永远留着。
        using (Filled(wal))
        {
        }

        SqlitePools.ReleaseCache(_path);
        using (var old = Raw()) Run(old, "DELETE FROM archives");
        Assert.True(Found(_lyric) > 0);

        using var cache = new TranslationCache(_path);
        Assert.Equal(0, cache.CountArchives());
        cache.ClearArchives();

        Assert.Equal(0, Found(_lyric));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 别处也开着这个库时照样清得掉(bool wal)
    {
        // 设置窗口清缓存用的是自己的连接，控制器那条一直开着。
        using var controller = Filled(wal);
        Assert.Equal(Songs, controller.CountArchives());

        using (var settings = new TranslationCache(_path)) settings.Clear();

        Assert.Equal(0, Found(_lyric) + Found(_translation));
        Assert.Equal(0, controller.CountArchives());
        controller.PutArchive(Archive("AFTER"));
        Assert.Equal(1, controller.CountArchives());
    }

    [Fact]
    public void 删完还没重写就断了_下次打开接着做完()
    {
        using (Filled(wal: false))
        {
        }

        SqlitePools.ReleaseCache(_path);
        using (var crashed = Raw()) Run(crashed, "BEGIN; DELETE FROM archives; PRAGMA user_version = 1; COMMIT;");
        Assert.True(Found(_lyric) > 0);

        using var cache = new TranslationCache(_path);
        Assert.Equal(0, Found(_lyric));

        // 做完要把记号抹掉，不然每次打开都重写一遍整个文件。
        using var raw = Raw();
        Assert.Equal(2L, Scalar(raw, "PRAGMA user_version"));
    }

    [Fact]
    public void 老版本清空过的库_启动时补擦一次()
    {
        // 用户在老版本里点过「清除」：表已经空了，现在再点一次，设置页只会说「本来就没有」。
        using (Filled(wal: false))
        {
        }

        SqlitePools.ReleaseCache(_path);
        using (var old = Raw()) Run(old, "DELETE FROM archives; DELETE FROM translations");
        Assert.True(Found(_lyric) > 0);

        // 设置窗口开库不做这件事，只有控制器启动那一次做。
        using (new TranslationCache(_path)) Assert.True(Found(_lyric) > 0);

        using var cache = new TranslationCache(_path, verify: true);
        Assert.Equal(0, Found(_lyric) + Found(_translation));
        Assert.Equal([0L, 10_000L, 20_000L], cache.GetTimeline("FP3"));

        using var raw = Raw();
        Assert.Equal(2L, Scalar(raw, "PRAGMA user_version"));   // 只做这一次
    }

    /// <summary>
    /// 老版本清空过、空出来的页后来又被用掉了：没有空闲页，旧内容还留在那些页的空隙里。
    /// 启动时看不出来，不许替它记成「干净」；用户再点一次清除时要擦净。
    /// </summary>
    [Fact]
    public void 空闲页用完了不等于干净_再点一次清除时擦()
    {
        using (Filled(wal: false))
        {
        }

        SqlitePools.ReleaseCache(_path);
        using (var old = Raw())
        {
            // 用的是没开 secure_delete 的裸连接，和老版本一样；再写一批小的把空闲页用完。
            Run(old, "DELETE FROM archives; CREATE TABLE filler (x TEXT)");
            for (var i = 0; i < 20_000 && !Equals(Scalar(old, "PRAGMA freelist_count"), 0L); i++) Run(old, "INSERT INTO filler VALUES ('0123456789')");
            Assert.Equal(0L, Scalar(old, "PRAGMA freelist_count"));
        }

        Assert.True(Found(_lyric) > 0);   // 前提：真的还有残留

        using (new TranslationCache(_path, verify: true))
        {
            using var raw = Raw();
            Assert.Equal(0L, Scalar(raw, "PRAGMA user_version"));
        }

        using (var settings = new TranslationCache(_path)) settings.EraseLeftovers();
        Assert.Equal(0, Found(_lyric));

        // 擦过一次就不再重写整个文件。
        SqlitePools.ReleaseCache(_path);
        var before = File.ReadAllBytes(_path);
        using (var settings = new TranslationCache(_path)) settings.EraseLeftovers();
        SqlitePools.ReleaseCache(_path);
        Assert.Equal(before, File.ReadAllBytes(_path));
    }

    [Fact]
    public void 没清空过的库启动时不重写()
    {
        using (Filled(wal: false))
        {
        }

        SqlitePools.ReleaseCache(_path);
        var before = File.ReadAllBytes(_path);
        using (var cache = new TranslationCache(_path, verify: true)) Assert.Equal(Songs, cache.CountArchives());
        SqlitePools.ReleaseCache(_path);

        // 除了库头那一页，别的一个字节都没动。
        var after = File.ReadAllBytes(_path);
        Assert.Equal(before.Length, after.Length);
        Assert.True(before.AsSpan(4096).SequenceEqual(after.AsSpan(4096)));
    }

    [Fact]
    public void 有人正在读旧内容时截不掉日志_记着_下次打开补上()
    {
        var cache = Filled(wal: true);
        using (var reader = Raw())
        {
            Run(reader, "BEGIN");
            Assert.Equal((long)Songs, Scalar(reader, "SELECT COUNT(*) FROM archives"));

            cache.ClearArchives();   // 不抛：行已经删了
            Assert.Equal(0, cache.CountArchives());

            // 旧内容这时确实还在，记号不许抹。
            Assert.True(Found(_lyric) > 0);
            using (var other = Raw()) Assert.Equal(1L, Scalar(other, "PRAGMA user_version"));
            Run(reader, "ROLLBACK");
        }

        cache.Dispose();
        SqlitePools.ReleaseCache(_path);

        using var next = new TranslationCache(_path);
        Assert.Equal(0, Found(_lyric));
        Assert.Equal(Songs, next.Count());
    }

    [Fact]
    public void 平时按行改写也不留旧内容()
    {
        // 重译、补译都是把同一行改写掉，不经过「清除」。旧的长、新的短，多出来的那一截就看删的时候盖没盖零。
        var second = "SECOND" + Guid.NewGuid().ToString("N");
        using var cache = new TranslationCache(_path);
        cache.Put(
            new TranslationResult("FP", [.. Enumerable.Repeat(_translation, 40)], "Fake/test"),
            "简体中文", "Song", "Artist", "test");
        Assert.True(Found(_translation) > 0);
        cache.Put(new TranslationResult("FP", [second], "Fake/test"), "简体中文", "Song", "Artist", "test");

        Assert.Equal(0, Found(_translation));
        Assert.True(Found(second) > 0);
    }

    // ==================== 夹具 ====================

    private const int Songs = 120;

    private TranslationCache Filled(bool wal)
    {
        if (wal)
        {
            // 本程序自己不用 WAL，但用户拿别的工具打开过一次就会变成 WAL，而且这个设置记在文件里。
            using var raw = Raw();
            Run(raw, "PRAGMA journal_mode = WAL");
        }

        var cache = new TranslationCache(_path);
        for (var i = 0; i < Songs; i++)
        {
            cache.PutArchive(Archive("FP" + i));
            cache.Put(Translated("FP" + i, _translation), "简体中文", "Song", "Artist", "test");
            cache.PutTimeline("FP" + i, [0, 10_000, 20_000]);
        }

        return cache;
    }

    private LyricArchive Archive(string fingerprint) => new(
        TrackIdentity.KeyFor("Song", "Artist"), fingerprint, "Song", "Artist", "Album",
        [_lyric + " one", _lyric + " two", _lyric + " three"], [], 200_000, LyricOrigin.Observed, DateTimeOffset.UtcNow);

    private static TranslationResult Translated(string fingerprint, string marker) =>
        new(fingerprint, [marker + "a", marker + "b", marker + "c"], "Fake/test");

    private int Found(string marker) => Files.Sum(suffix =>
    {
        if (!File.Exists(_path + suffix)) return 0;
        using var stream = new FileStream(_path + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return Encoding.Latin1.GetString(bytes).Split(marker).Length - 1;
    });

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

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
