using System.IO;
using LyricGloss.Core.Audio;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Translation;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 和声轮廓的落库（<c>audio_features</c> 表）与「两遍合并」。
///
/// 错了都不报错：同名不同版本的两份按帧平均成一份糊的；每一遍的毫秒差让键漂走、同一首在库里变成两行；
/// 新版本程序写的格式被旧程序当坏档覆盖（用户得再听一遍）；用户点了「清空歌词档案」/「清除译文缓存」
/// 而和声轮廓留在盘上；以及哪天有人给这张表加一列声音 —— 这张表的前提就是**只有派生特征**。
/// </summary>
public class AudioFeatureStoreTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"lyricgloss-audio-store-{Guid.NewGuid():N}.db");
    private readonly TranslationCache _cache;

    private static readonly string Key = TrackIdentity.KeyFor("T-A", "AR-A");

    public AudioFeatureStoreTests() => _cache = new TranslationCache(_path);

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

    /// <summary>一遍合成的收听：每 2 秒一个和弦（C/G/Am/F 循环），整首覆盖，可以整体挪几帧、叠点噪声。</summary>
    private static ChromaFeatures Listen(long durationMs, int shiftFrames = 0, int seed = 1, int[][]? chords = null)
    {
        chords ??= [ChromaSynth.CMajor, ChromaSynth.GMajor, ChromaSynth.AMinor, ChromaSynth.FMajor];
        var random = new Random(seed);
        var features = new ChromaFeatures(ChromaFeatures.FrameAt(durationMs) + 1);
        Span<byte> chroma = stackalloc byte[12];
        for (var k = 20; k < features.FrameCount - 20; k++)
        {
            var source = k - shiftFrames;
            ChromaSynth.SyntheticFrame(chords[(source / 20) % chords.Length], 0, 0.3, random, chroma);
            features.SetFrame(k, chroma, 180);
        }

        return features;
    }

    private AudioFeatureSave Save(long durationMs, ChromaFeatures listen) =>
        AudioFeatureStore.Save(_cache, Key, durationMs, listen, 2000, 2000, DateTimeOffset.UtcNow);

    [Fact]
    public void 存进去原样读回来()
    {
        var listen = Listen(120_000);
        var save = Save(120_000, listen);

        Assert.Equal(string.Empty, save.Skipped);
        Assert.Equal(ListenMergeDecision.First, save.Decision);
        Assert.Equal(1, save.Listens);
        Assert.True(save.Coverage > 0.95, $"{save.Coverage:P1}");

        var row = _cache.GetAudioFeatures(Key, 120_000);
        Assert.NotNull(row);
        Assert.Equal(ChromaBlobStatus.Ok, row.Status);
        Assert.Equal(listen.FrameCount, row.Features!.FrameCount);
        for (var k = 0; k < listen.FrameCount; k++)
        {
            Assert.Equal(listen.IsCovered(k), row.Features.IsCovered(k));
            Assert.True(listen.GetChroma(k).SequenceEqual(row.Features.GetChroma(k)));
        }

        Assert.Empty(row.Checks);
        Assert.Equal(1, _cache.CountAudioFeatures());
    }

    [Fact]
    public void 时长差两秒以内算同一份超出就是另一个版本()
    {
        // 键是 (曲目键, 时长)：同名的现场版比录音室版长几十秒，混进一行就全乱了。
        // 容差比档案的 3 秒严（AudioFeatureDurationToleranceMs）。
        Save(200_000, Listen(200_000));

        Assert.NotNull(_cache.GetAudioFeatures(Key, 201_900));
        Assert.Null(_cache.GetAudioFeatures(Key, 202_500));
        Assert.Null(_cache.GetAudioFeatures(Key, 0));     // 时长不知道时不猜
        Assert.Null(_cache.GetAudioFeatures(TrackIdentity.KeyFor("T-B", "AR-A"), 200_000));
    }

    [Fact]
    public void 第二遍对得上就合并并记下两遍一致性()
    {
        // 第二遍比第一遍晚 3 帧（两次的 SMTC 锚点差了 300 ms）：先量出偏移、对齐之后再平均，
        // 不对齐直接平均会把两个和弦糊成一个。量到的一致性就是 G0-2 要的数，记进那一行。
        Save(120_000, Listen(120_000, seed: 1));
        var save = Save(120_500, Listen(120_000, shiftFrames: 3, seed: 2));

        Assert.Equal(ListenMergeDecision.Merged, save.Decision);
        Assert.Equal(2, save.Listens);
        Assert.True(save.Consistency.Known);
        Assert.Equal(3, save.Consistency.OffsetFrames);
        Assert.True(save.Consistency.MedianCosine > 0.9, $"{save.Consistency.MedianCosine:F3}");

        var row = _cache.GetAudioFeatures(Key, 120_000)!;
        Assert.Equal(2, row.Listens);

        // 键里的时长还是第一次存的那个（120 000），不跟着第二遍的 120 500 漂 —— 漂几次就超出容差、变成两行。
        Assert.Equal(120_000, row.DurationMs);
        Assert.Equal(1, _cache.CountAudioFeatures());

        var check = Assert.Single(row.Checks);
        Assert.Equal(3, check.Offset);
        Assert.Equal(nameof(ListenMergeDecision.Merged), check.Decision);
    }

    [Fact]
    public void 两遍对不上就换成新的一遍从一遍重新数()
    {
        // 两遍的和声完全不同（一遍被别的声音盖住、或者其实不是同一首）：谁对谁错看不出来，
        // 换成新的一遍 —— 留旧的，坏了的第一遍就永远锁在库里。
        Save(120_000, Listen(120_000, seed: 1));
        var other = Listen(120_000, seed: 5, chords: [[50, 54, 57], [52, 56, 59], [49, 53, 56], [51, 55, 58]]);
        var save = Save(120_000, other);

        Assert.Equal(ListenMergeDecision.Replaced, save.Decision);
        Assert.Equal(1, save.Listens);

        var row = _cache.GetAudioFeatures(Key, 120_000)!;
        Assert.Equal(1, row.Listens);
        Assert.True(other.GetChroma(100).SequenceEqual(row.Features!.GetChroma(100)));
        Assert.Equal(nameof(ListenMergeDecision.Replaced), Assert.Single(row.Checks).Decision);
    }

    [Fact]
    public void 一致性记录只留最近八条()
    {
        Save(60_000, Listen(60_000, seed: 1));
        for (var i = 0; i < 10; i++) Save(60_000, Listen(60_000, seed: 10 + i));

        var row = _cache.GetAudioFeatures(Key, 60_000)!;
        Assert.Equal(ListenCheck.MaxKept, row.Checks.Count);
    }

    [Fact]
    public void 更新的格式原样留着不当坏档覆盖()
    {
        // 新版本程序写的块，旧程序读不懂 —— 那是用户听了整首歌才攒出来的，覆盖掉就得再听一遍。
        Save(60_000, Listen(60_000));
        using (var connection = new SqliteConnection($"Data Source={_path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT features FROM audio_features";
            var blob = (byte[])command.ExecuteScalar()!;
            blob[4] = 0x7F;                                    // 版本号改成一个不认识的
            command.CommandText = "UPDATE audio_features SET features = $f";
            command.Parameters.AddWithValue("$f", blob);
            command.ExecuteNonQuery();
        }

        var save = Save(60_000, Listen(60_000, seed: 3));
        Assert.NotEqual(string.Empty, save.Skipped);
        Assert.Equal(ChromaBlobStatus.UnsupportedVersion, _cache.GetAudioFeatures(Key, 60_000)!.Status);
    }

    [Fact]
    public void 坏了的那份当没有这一遍当第一份()
    {
        Save(60_000, Listen(60_000));
        using (var connection = new SqliteConnection($"Data Source={_path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE audio_features SET features = x'414D4348010000'";   // 截断
            command.ExecuteNonQuery();
        }

        var save = Save(60_000, Listen(60_000, seed: 3));
        Assert.Equal(ListenMergeDecision.First, save.Decision);
        Assert.Equal(ChromaBlobStatus.Ok, _cache.GetAudioFeatures(Key, 60_000)!.Status);
    }

    [Fact]
    public void 清空歌词档案与清除译文缓存都连和声轮廓一起删()
    {
        // 用户点了清空，和声轮廓却留在盘上 —— 这是「以为清掉了、其实没有」，而且没有任何症状提示。
        Save(60_000, Listen(60_000));
        var before = _cache.AudioFeaturesRevision;
        _cache.ClearArchives();
        Assert.Equal(0, _cache.CountAudioFeatures());
        Assert.True(_cache.AudioFeaturesRevision > before);

        Save(60_000, Listen(60_000));
        _cache.Clear();
        Assert.Equal(0, _cache.CountAudioFeatures());
    }

    [Fact]
    public void 表里只有派生特征没有声音或原文()
    {
        // 这张表的前提。哪天有人想「顺手」存一段 PCM 或者歌词，这条先红。
        using var connection = new SqliteConnection($"Data Source={_path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(audio_features)";
        var columns = new List<string>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) columns.Add(reader.GetString(1));
        }

        Assert.Equal(
            ["track_key", "duration_ms", "version", "features", "listens", "coverage", "consistency", "updated_at"],
            columns);
    }

    [Fact]
    public void 按指纹从档案里认出是哪首歌()
    {
        // 音频补认手上只有指纹，和声轮廓按曲目存 —— 中间靠档案那张表认。
        var snapshotTrack = new TrackInfo("T-A", "AR-A", "AL-A");
        _cache.PutArchive(new LyricArchive(
            TrackIdentity.KeyFor(snapshotTrack.Title, snapshotTrack.Artist), "FP-1", "T-A", "AR-A", "AL-A",
            ["L1", "L2"], [], 180_000, LyricOrigin.Observed, DateTimeOffset.UtcNow));

        var tracks = _cache.FindArchiveTracks("FP-1");
        var (trackKey, durationMs) = Assert.Single(tracks);
        Assert.Equal(Key, trackKey);
        Assert.Equal(180_000, durationMs);
        Assert.Empty(_cache.FindArchiveTracks("FP-UNKNOWN"));
    }
}
