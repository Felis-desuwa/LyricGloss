using System.IO;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Translation;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 段落结构的落库（<c>song_structure</c> 表）。
///
/// 三条错了都不报错：库里被手改过的一行被读成一张对不齐的表（副歌亮到主歌上）；
/// 用户点了「清空歌词档案」/「清除译文缓存」而派生结构留在盘上（以为清掉了，其实没有）；
/// 以及哪天有人给这张表加了一列原文 —— 这张表的前提就是**只有派生数据**。
/// </summary>
public class SongStructureStoreTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"lyricgloss-structure-store-{Guid.NewGuid():N}.db");
    private readonly TranslationCache _cache;

    public SongStructureStoreTests() => _cache = new TranslationCache(_path);

    public void Dispose()
    {
        _cache.Dispose();
        SqlitePools.ReleaseCache(_path);   // 不用 ClearAllPools：它会伸进别的测试类的池，见 SqlitePools
        try
        {
            File.Delete(_path);
        }
        catch (IOException)
        {
        }

        GC.SuppressFinalize(this);
    }

    private static SongStructure Sample(string fingerprint = "FP-STRUCT")
    {
        var s = AppleTtml.Parse(TtmlFixture.Json(TtmlFixture.LabeledSong()), out _)!.Structure;
        return new SongStructure(fingerprint, [.. s.Parts], [.. s.Sections], [.. s.Begins], [.. s.Ends], s.Timing, s.Source);
    }

    [Fact]
    public void 存进去原样读回来()
    {
        var structure = Sample();
        _cache.PutStructure(structure);

        var loaded = _cache.GetStructure("FP-STRUCT");

        Assert.NotNull(loaded);
        Assert.Equal(structure.Parts, loaded.Parts);
        Assert.Equal(structure.Sections, loaded.Sections);
        Assert.Equal(structure.Begins, loaded.Begins);
        Assert.Equal(structure.Ends, loaded.Ends);
        Assert.Equal(TtmlTiming.Line, loaded.Timing);
        Assert.Equal(SongStructure.AppleTtmlSource, loaded.Source);
        Assert.Equal(1, _cache.CountStructures());
        Assert.Null(_cache.GetStructure("FP-OTHER"));
    }

    /// <summary>同一个指纹后来者覆盖（Apple 改过标注；指纹相同意味着文本一字不差）。</summary>
    [Fact]
    public void 同一个指纹后来者覆盖()
    {
        _cache.PutStructure(Sample());
        var relabeled = new SongStructure("FP-STRUCT", new SongPart[14], new int[14], new long[14], new long[14],
            TtmlTiming.None, SongStructure.AppleTtmlSource);
        _cache.PutStructure(relabeled);

        var loaded = _cache.GetStructure("FP-STRUCT");
        Assert.NotNull(loaded);
        Assert.False(loaded.HasChorusLabels);
        Assert.Equal(1, _cache.CountStructures());
    }

    /// <summary>库被手改过：JSON 坏了、四列长度与 line_count 不一致、段落码越界 —— 一律当没有，宁可退回纯文本也不亮错行。</summary>
    [Theory]
    [InlineData("UPDATE song_structure SET parts = 'not json'")]
    [InlineData("UPDATE song_structure SET parts = '[1,2]'")]
    [InlineData("UPDATE song_structure SET line_count = 15")]
    [InlineData("UPDATE song_structure SET begins = '[]'")]
    [InlineData("UPDATE song_structure SET parts = '[1,1,1,3,3,2,2,2,1,1,1,2,2,99]'")]
    [InlineData("UPDATE song_structure SET parts = '[1,1,1,3,3,2,2,2,1,1,1,2,2,-1]'")]
    public void 坏行当没有(string corrupt)
    {
        _cache.PutStructure(Sample());
        Execute(corrupt);

        Assert.Null(_cache.GetStructure("FP-STRUCT"));
    }

    /// <summary>
    /// 结构是从听过的歌词派生出来的：「清空歌词档案」与「清除译文缓存」都要连它一起删。
    /// 留在盘上就是「以为清掉了、其实没有」，而且没有任何症状提示用户。
    /// </summary>
    [Fact]
    public void 清空档案与清除缓存都连结构一起删()
    {
        _cache.PutStructure(Sample("FP-1"));
        _cache.ClearArchives();
        Assert.Equal(0, _cache.CountStructures());
        Assert.Null(_cache.GetStructure("FP-1"));

        _cache.PutStructure(Sample("FP-2"));
        _cache.Clear();
        Assert.Equal(0, _cache.CountStructures());
    }

    /// <summary>
    /// 这张表只许有派生数据。列名钉死：哪天有人加一列 lines / ttml / text，这条会红 ——
    /// 那时候要回头看的是 README 的隐私一节和设置里那句「不存歌词」，不是改这条测试的期望。
    /// 顺带核一下存进去的值里没有任何记号文本。
    /// </summary>
    [Fact]
    public void 表里只有派生数据没有歌词()
    {
        _cache.PutStructure(Sample());

        var columns = new List<string>();
        var values = new List<string>();
        using (var connection = Open())
        {
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA table_info(song_structure)";
                using var reader = command.ExecuteReader();
                while (reader.Read()) columns.Add(reader.GetString(1));
            }

            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT * FROM song_structure";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    for (var i = 0; i < reader.FieldCount; i++) values.Add(Convert.ToString(reader.GetValue(i)) ?? string.Empty);
                }
            }
        }

        Assert.Equal(
            ["fingerprint", "line_count", "parts", "sections", "begins", "ends", "timing", "source", "updated_at"],
            columns);
        Assert.All(values, v => Assert.DoesNotContain("tok", v));
    }

    [Fact]
    public void 档案指纹列表去重()
    {
        LyricArchive Archive(string track, string fp) => new(
            track, fp, "t", "a", string.Empty, ["tok 1", "tok 2"], [], 1000, LyricOrigin.Observed, DateTimeOffset.UtcNow);

        _cache.PutArchive(Archive("track-a", "FP-1"));
        _cache.PutArchive(Archive("track-b", "FP-1"));   // 同一首歌挂在两个曲目键下（本机 6 组）
        _cache.PutArchive(Archive("track-c", "FP-2"));

        var list = _cache.ListArchiveFingerprints();

        Assert.Equal(2, list.Count);
        Assert.All(list, e => Assert.Equal(2, e.LineCount));
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection($"Data Source={_path};Pooling=False");
        connection.Open();
        return connection;
    }

    private void Execute(string sql)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
