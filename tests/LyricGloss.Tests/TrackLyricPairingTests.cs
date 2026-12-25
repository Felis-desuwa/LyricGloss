using System.IO;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Translation;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 换歌那一瞬，歌名与歌词页说的不是同一首。
///
/// 实测 2026-10-04：一首 243 秒的歌名下存进了另一首（211 秒）的 45 行歌词，一秒后才存进自己的 65 行。
/// 之后每次放 211 秒那首，按指纹刷新时把错的那份也刷成最新，于是关着歌词页放 243 秒那首时挑中的就是它。
/// </summary>
public sealed class TrackLyricPairingTests : IDisposable
{
    private static readonly TrackInfo A = new("Song A", "Artist", "Album");
    private static readonly TrackInfo B = new("Song B", "Artist", "Album");
    private static readonly TrackInfo C = new("Song C", "Artist", "Album");
    private static readonly TrackInfo N = new("Song N", "Artist", "Album");

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"lyricgloss-pair-{Guid.NewGuid():N}.db");
    private readonly TranslationCache _cache;

    public TrackLyricPairingTests() => _cache = new TranslationCache(_path);

    public void Dispose()
    {
        _cache.Dispose();
        SqlitePools.ReleaseCache(_path);
        try
        {
            File.Delete(_path);
        }
        catch (IOException)
        {
            // 临时库删不掉不该让测试失败。
        }
    }

    // ==================== 站稳了没有 ====================

    /// <summary>按 200ms 一拍放一段，返回这段里第一次算站稳是在第几毫秒（从这一段开头算）；没站稳返回 null。</summary>
    private sealed class Player
    {
        private readonly TrackLyricPairing _pairing = new();
        private long _now = 50_000;

        public long? Play(TrackInfo track, string fingerprint, long ms, bool playing = true, long step = 200)
        {
            long? settled = null;
            for (var t = 0L; t < ms; t += step)
            {
                if (_pairing.Observe(track, fingerprint, playing, _now)) settled ??= t;
                _now += step;
            }

            return settled;
        }

        public void Skip(long ms) => _now += ms;

        /// <summary>放一段手上没有歌词的（没有歌词的歌、歌词页关着）：控制器那时只喂歌名。</summary>
        public void PlayWithoutLyrics(TrackInfo track, long ms)
        {
            for (var t = 0L; t < ms; t += 200)
            {
                _pairing.SeeTrack(track, true, _now);
                _now += 200;
            }
        }
    }

    private static Player Settled(TrackInfo track, string fingerprint)
    {
        var player = new Player();
        Assert.NotNull(player.Play(track, fingerprint, 5_000));
        return player;
    }

    [Theory]
    [InlineData(1_000)]
    [InlineData(5_000)]
    [InlineData(10_000)]   // SMTC 最多晚过约 10 秒
    public void 歌名先换歌词后换_中间那一对不算数(long lag)
    {
        var player = Settled(A, "FP-A");

        Assert.Null(player.Play(B, "FP-A", lag));
        Assert.Equal(TrackLyricPairing.FreshMs, player.Play(B, "FP-B", 20_000));
    }

    [Theory]
    [InlineData(1_000)]
    [InlineData(5_000)]
    [InlineData(10_000)]
    public void 歌词先换歌名后换_中间那一对不算数(long lag)
    {
        var player = Settled(A, "FP-A");

        Assert.Null(player.Play(A, "FP-B", lag));
        Assert.Equal(TrackLyricPairing.FreshMs, player.Play(B, "FP-B", 20_000));
    }

    /// <summary>
    /// 连着切两首：歌名已经是第三首，歌词还停在第二首（或者反过来）。两边和站稳的那一对都不一样，
    /// 看着像「两边都换了」，其实只换了一半。
    /// </summary>
    [Theory]
    [InlineData(200)]
    [InlineData(1_000)]
    [InlineData(2_800)]
    public void 连着切两首_一边慢了一步也不算数(long onSecond)
    {
        var titleAhead = Settled(A, "FP-A");
        Assert.Null(titleAhead.Play(B, "FP-B", onSecond));
        Assert.Null(titleAhead.Play(C, "FP-B", 11_000));
        Assert.Equal(TrackLyricPairing.FreshMs, titleAhead.Play(C, "FP-C", 20_000));

        var lyricsAhead = Settled(A, "FP-A");
        Assert.Null(lyricsAhead.Play(B, "FP-B", onSecond));
        Assert.Null(lyricsAhead.Play(B, "FP-C", 11_000));
        Assert.Equal(TrackLyricPairing.FreshMs, lyricsAhead.Play(C, "FP-C", 20_000));
    }

    [Fact]
    public void 中间隔着一首没有歌词的_下一首的歌词先到_不算数()
    {
        // N 没有歌词，放完换到 B：歌词页先换成 B 的词，歌名还报着 N。两边各换了一次，只有「隔了多久」看得出来。
        // 换齐之后歌名比歌词多换了一次（N 那一次没有歌词），分不清，按只换了一半的等：晚几秒归档而已。
        var player = Settled(A, "FP-A");
        player.PlayWithoutLyrics(N, 200_000);
        Assert.Null(player.Play(N, "FP-B", 11_000));
        Assert.Equal(TrackLyricPairing.HalfChangedMs, player.Play(B, "FP-B", 20_000));

        // 站稳了就重新数：多出来的那一次不能一直带着，否则之后每一首都要多等。
        Assert.Equal(TrackLyricPairing.FreshMs, player.Play(C, "FP-C", 20_000));
    }

    [Fact]
    public void 正常换歌_中间差几秒_不用多等()
    {
        var player = Settled(A, "FP-A");
        foreach (var (track, fingerprint) in new[] { (B, "FP-B"), (C, "FP-C"), (N, "FP-N") })
        {
            Assert.Equal(TrackLyricPairing.FreshMs, player.Play(track, fingerprint, 30_000));
        }
    }

    [Fact]
    public void 刚启动时也要站一会儿()
    {
        // 启动正好撞上换歌：没有上一对可比，只能等。
        var player = new Player();
        Assert.Null(player.Play(A, "FP-B", 1_000));
        Assert.Equal(TrackLyricPairing.FreshMs, player.Play(B, "FP-B", 10_000));
    }

    [Fact]
    public void 单曲循环与切回听过的那首不用重新等()
    {
        var player = Settled(A, "FP-A");
        Assert.Equal(0, player.Play(A, "FP-A", 200_000));

        player.Play(B, "FP-A", 1_000);
        player.Play(B, "FP-B", 10_000);
        player.Play(A, "FP-B", 1_000);
        Assert.Equal(0, player.Play(A, "FP-A", 1_000));
    }

    [Fact]
    public void 同一首换到迷你播放器_只是晚一会儿()
    {
        // 两个窗口行数不同（58 / 57），指纹不同。看起来与换歌换到一半一模一样，只能多等。
        var player = Settled(A, "FP-MAIN");
        Assert.Equal(TrackLyricPairing.HalfChangedMs, player.Play(A, "FP-MINI", 20_000));

        // 之后来回切都当场算数。
        Assert.Equal(0, player.Play(A, "FP-MAIN", 1_000));
        Assert.Equal(0, player.Play(A, "FP-MINI", 1_000));
    }

    [Fact]
    public void 暂停着切歌_停多久都不算站稳()
    {
        // 暂停时歌词页什么时候跟上没量过，钟走着就会把上一首的歌词站成新歌的。
        var player = Settled(A, "FP-A");

        Assert.Null(player.Play(B, "FP-A", 60_000, playing: false));
        Assert.Null(player.Play(B, "FP-A", 1_000));   // 继续放，歌词页这才换
        Assert.Equal(TrackLyricPairing.FreshMs, player.Play(B, "FP-B", 10_000));
    }

    [Fact]
    public void 中间看不见歌词页就从头算()
    {
        var player = new Player();
        Assert.Null(player.Play(A, "FP-A", 2_800));
        player.Skip(60_000);
        Assert.Equal(TrackLyricPairing.FreshMs, player.Play(A, "FP-A", 10_000));
    }

    [Fact]
    public void 空的一边不算数_也不留下痕迹()
    {
        var player = new Player();
        Assert.Null(player.Play(TrackInfo.Unknown, "FP-A", 60_000));
        Assert.Null(player.Play(A, string.Empty, 60_000));
        Assert.Equal(TrackLyricPairing.FreshMs, player.Play(A, "FP-A", 10_000));
    }

    [Fact]
    public void 同一份歌词挂在两首歌名下是两个键()
    {
        Assert.NotEqual(TrackLyricPairing.KeyFor(A, "FP"), TrackLyricPairing.KeyFor(B, "FP"));
        Assert.NotEqual(TrackLyricPairing.KeyFor(A, "FP"), TrackLyricPairing.KeyFor(A, "FP2"));

        // 换歌那一瞬按错的歌名问 lrclib 问到「没有」，不许挡住对的歌名再去问。
        var schedule = new LrcSeedSchedule();
        var now = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        schedule.TryBegin(TrackLyricPairing.KeyFor(A, "FP-B"), now);
        schedule.Complete(TrackLyricPairing.KeyFor(A, "FP-B"), LrcSeedConclusion.NotFound, 0, now);
        Assert.True(schedule.IsDue(TrackLyricPairing.KeyFor(B, "FP-B"), now));
        Assert.False(schedule.IsDue(TrackLyricPairing.KeyFor(A, "FP-B"), now));
    }

    [Fact]
    public void 控制器归档与问lrclib之前都看站稳了没有()
    {
        // 起不了控制器，按源码守接线。
        var bar = File.ReadAllText(Path.Combine(ControllerDirectory(), "LyricsOverlayController.Bar.cs"));
        var main = File.ReadAllText(Path.Combine(ControllerDirectory(), "LyricsOverlayController.cs"));

        Assert.Contains("!_pairSettled) return;", Body(bar, "private void ArchiveSnapshot("));
        Assert.Contains("!_pairSettled) return;", Body(main, "private void TrySeedTimelineFromLrcLib("));

        // 喂的那一句要排在两处用它之前，而且每一拍先清掉上一拍的结论。
        var learn = Body(main, "private void LearnTimeline(");

        // 只看歌名的那一句要排在所有提前返回之前：它就是为没有歌词的那些拍子加的。
        Assert.InRange(learn.IndexOf("_pairing.SeeTrack(", StringComparison.Ordinal), 0, learn.IndexOf("return;", StringComparison.Ordinal));
        Assert.InRange(learn.IndexOf("_pairSettled = false;", StringComparison.Ordinal), 0, learn.IndexOf("return;", StringComparison.Ordinal));
        Assert.InRange(
            learn.IndexOf("_pairSettled = _pairing.Observe(", StringComparison.Ordinal),
            1, learn.IndexOf("TrySeedTimelineFromLrcLib(snapshot)", StringComparison.Ordinal));
    }

    private static string Body(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, signature);
        var end = source.IndexOf("\n    }", start, StringComparison.Ordinal);
        return source[start..end];
    }

    private static string ControllerDirectory([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "LyricGloss", "Overlay");

    // ==================== 已经存错的 ====================

    private static readonly string[] LinesOfA = ["a one", "a two", "a three", "a four"];
    private static readonly string[] LinesOfB = ["b one", "b two", "b three", "b four"];

    private void Store(
        TrackInfo track, string fingerprint, string[] lines, int seconds, int daysAgo = 0, bool timeline = true)
    {
        _cache.PutArchive(new LyricArchive(
            TrackIdentity.KeyFor(track.Title, track.Artist), fingerprint, track.Title, track.Artist, track.Album,
            lines, [], seconds * 1000L, LyricOrigin.Observed, DateTimeOffset.UtcNow.AddDays(-daysAgo)));
        if (timeline) _cache.PutTimeline(fingerprint, [0, 10_000, 20_000, 30_000]);
    }

    private OfflineLyricSource Load(TrackInfo track, int seconds, bool expected = true)
    {
        var source = new OfflineLyricSource(_cache);
        Assert.Equal(expected, source.Load(track, TimeSpan.FromSeconds(seconds)));
        return source;
    }

    [Theory]
    [InlineData(0)]     // 换歌那一瞬时长还没报出来，存成了 0
    [InlineData(243)]   // 或者已经是新歌的了
    public void 存错的那份不会压过对的那份(int misfiledSeconds)
    {
        Store(A, "FP-A", LinesOfA, 211);
        Store(B, "FP-B", LinesOfB, 243, daysAgo: 3);
        Store(B, "FP-A", LinesOfA, misfiledSeconds);   // 错的，而且「最近确认过」

        Assert.Equal("FP-B", Load(B, 243).DocFingerprint);
        Assert.Equal("FP-A", Load(A, 211).DocFingerprint);
        Assert.Equal(3, _cache.CountArchives());       // 只是不挑，不删
    }

    [Fact]
    public void 对的那份还没学全时宁可不出词_进度也按对的那份说()
    {
        Store(A, "FP-A", LinesOfA, 211);
        Store(B, "FP-B", LinesOfB, 243, daysAgo: 3, timeline: false);
        Store(B, "FP-A", LinesOfA, 0);

        var source = Load(B, 243, expected: false);
        Assert.Equal("FP-B", source.BestCandidate?.DocFingerprint);
    }

    [Fact]
    public void 放对的那首时不再把错的那份刷成最新()
    {
        // 两边时长差不到 3 秒，分不清谁是错的，只能靠「最近确认过」。
        Store(A, "FP-A", LinesOfA, 211, daysAgo: 9);
        Store(B, "FP-A", LinesOfA, 0, daysAgo: 9);
        Store(B, "FP-B", LinesOfB, 212, daysAgo: 5);

        _cache.TouchArchive(TrackIdentity.KeyFor(A.Title, A.Artist), "FP-A");

        Assert.Equal("FP-B", Load(B, 212).DocFingerprint);
    }

    [Fact]
    public void 同一首的两份排版不会被当成存错的()
    {
        // 主窗口与迷你播放器差一两行；同一份又挂在另一个版本（时长不同）的名下。
        Store(new TrackInfo("Song A (Extended)", "Artist", "Album"), "FP-MINI", LinesOfA, 300);
        Store(A, "FP-MAIN", [.. LinesOfA, "a five"], 211, daysAgo: 3);
        Store(A, "FP-MINI", LinesOfA, 211);

        Assert.Equal("FP-MINI", Load(A, 211).DocFingerprint);
    }

    [Fact]
    public void 分不清就保持原样()
    {
        IReadOnlyList<LyricArchive> both = [Row(B, "FP-A", LinesOfA, 0), Row(B, "FP-B", LinesOfB, 243)];
        var keyA = TrackIdentity.KeyFor(A.Title, A.Artist);
        var keyC = TrackIdentity.KeyFor("Song C", "Artist");

        // 两份都只挂在这首名下。
        Assert.Same(both, MisfiledArchives.Exclude(both, 243_000, _ => []));

        // 两份都还挂在别处、都对不上。
        Assert.Same(both, MisfiledArchives.Exclude(both, 243_000, fp => fp == "FP-A" ? [(keyA, 211_000)] : [(keyC, 180_000)]));

        // 别处那份没记下时长。
        Assert.Same(both, MisfiledArchives.Exclude(both, 243_000, fp => fp == "FP-A" ? [(keyA, 0)] : []));

        // 别处的时长对得上：同一首歌的两个名字。
        Assert.Same(both, MisfiledArchives.Exclude(both, 243_000, fp => fp == "FP-A" ? [(keyA, 245_000)] : []));

        // 只有一份：没有对照，留着。
        IReadOnlyList<LyricArchive> one = [both[0]];
        Assert.Same(one, MisfiledArchives.Exclude(one, 243_000, _ => [(keyA, 211_000)]));
    }

    [Fact]
    public void 此刻的时长还不知道时按对照的那份算()
    {
        IReadOnlyList<LyricArchive> both = [Row(B, "FP-A", LinesOfA, 0), Row(B, "FP-B", LinesOfB, 243)];
        var kept = MisfiledArchives.Exclude(
            both, 0, fp => fp == "FP-A" ? [(TrackIdentity.KeyFor(A.Title, A.Artist), 211_000)] : []);
        Assert.Equal("FP-B", Assert.Single(kept).DocFingerprint);
    }

    private static LyricArchive Row(TrackInfo track, string fingerprint, string[] lines, int seconds) => new(
        TrackIdentity.KeyFor(track.Title, track.Artist), fingerprint, track.Title, track.Artist, track.Album,
        lines, [], seconds * 1000L, LyricOrigin.Observed, DateTimeOffset.UtcNow);
}
