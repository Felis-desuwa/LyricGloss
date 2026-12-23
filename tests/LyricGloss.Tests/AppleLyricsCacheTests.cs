using System.IO;
using System.Text;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// Apple Music 本机歌词缓存的目录扫描与增量索引（<see cref="AppleLyricsCache"/>），全在临时目录里搭的假缓存上跑。
///
/// 最要紧的一条是**只打开名字在白名单里的文件**（<c>ttmlLyrics</c> 与 Apple Music 1.1792 起的 <c>syllable-lyrics</c>）：
/// 同一批目录里还有搜索记录、推荐、账户相关的响应，读了不会报错、不会有任何症状，只是悄悄越了界。
/// 所以这里用一个会记账的打开函数，逐个核对到底开了哪些文件。
/// </summary>
public class AppleLyricsCacheTests : IDisposable
{
    private readonly TtmlFixture.CacheDirectory _dir = new();
    private readonly List<string> _opened = [];

    public void Dispose()
    {
        _dir.Dispose();
        GC.SuppressFinalize(this);
    }

    // 数一数打开了哪些文件，打开本身走生产那个方法 —— 不在这里另抄一份共享方式。
    private AppleLyricsCache Create() => new([_dir.Root], path =>
    {
        _opened.Add(Path.GetFileName(path));
        return AppleLyricsCache.OpenShared(path);
    });

    private static string FingerprintOf(TtmlFixture.Div[] divs) =>
        LyricSnapshot.ComputeFingerprint((IReadOnlyList<string>)TtmlFixture.LinesOf(divs));

    /// <summary>
    /// 同目录下的 search / suggestions 故意也塞一份**合法的** TTML（新旧两种外壳都有）：假如哪天有人把白名单放宽，
    /// 这份会被解析进索引（能按指纹查到）—— 这条就会红，而不是靠「文件打不开」碰巧绿。
    /// 白名单是前缀：名字里只是**含着**那两个词的（xttmlLyrics、xsyllable-lyrics）、只有一半的（syllable、lyrics）都不开。
    /// </summary>
    [Fact]
    public void 只打开白名单里那两种歌词文件()
    {
        var song = TtmlFixture.LabeledSong();
        var newer = TtmlFixture.LabeledSong(" newer");
        var bait = TtmlFixture.LabeledSong(" bait");
        _dir.Write("ttmlLyrics[1].json", TtmlFixture.Json(song));
        _dir.Write("ttmlLyricsZPHDAG97.json", TtmlFixture.Empty());
        _dir.Write("syllable-lyrics[3].json", TtmlFixture.SyllableJson(TtmlFixture.Ttml(newer)));
        _dir.Write("search[1].json", TtmlFixture.Json(bait));
        _dir.Write("suggestions.json", TtmlFixture.SyllableJson(TtmlFixture.Ttml(bait)));
        _dir.Write("recommendations[3].json", Encoding.UTF8.GetBytes("{}"));
        _dir.Write("profile[1].json", TtmlFixture.SyllableJson(TtmlFixture.Ttml(bait)));
        _dir.Write("xttmlLyrics.json", TtmlFixture.Json(bait));
        _dir.Write("xsyllable-lyrics.json", TtmlFixture.SyllableJson(TtmlFixture.Ttml(bait)));
        _dir.Write("syllable[1].json", TtmlFixture.SyllableJson(TtmlFixture.Ttml(bait)));
        _dir.Write("lyrics[1].json", TtmlFixture.SyllableJson(TtmlFixture.Ttml(bait)));

        var cache = Create();
        var scan = cache.Rescan();

        // 序数序：s（0x73）在 t（0x74）前；Z（0x5A）排在 [（0x5B）前。
        Assert.Equal(
            ["syllable-lyrics[3].json", "ttmlLyricsZPHDAG97.json", "ttmlLyrics[1].json"],
            _opened.Order(StringComparer.Ordinal));
        Assert.Equal(3, scan.Files);
        Assert.Equal(2, scan.Documents);
        Assert.Equal(0, scan.Failed);   // 空响应是正常结论，不算失败
        Assert.NotNull(cache.Find(FingerprintOf(song)));
        Assert.NotNull(cache.Find(FingerprintOf(newer)));
        Assert.Null(cache.Find(FingerprintOf(bait)));
    }

    /// <summary>
    /// 1.1792 起 Apple 只写 syllable-lyrics：只认旧前缀的话这个功能对新歌一份都读不到（2026-11-08 到 11-24 就是这样），而且一声不吭。
    /// 里面那份 Apple 罗马音按指纹查得到（只在内存里，见 <see cref="AppleRomaji"/>）。
    /// </summary>
    [Fact]
    public void 新格式的歌词文件读得出结构与罗马音()
    {
        TtmlFixture.Div[] song = [new("Verse", "tok a1", "tok a2"), new("Chorus", "tok c1")];
        _dir.Write("syllable-lyrics[2].json", TtmlFixture.SyllableJson(TtmlFixture.Ttml(song, romaji: ["roma a1", null, "roma c1"])));

        var cache = Create();
        var scan = cache.Rescan();

        Assert.Equal(1, scan.Documents);
        Assert.Equal(1, scan.WithRomaji);
        var structure = cache.Find(FingerprintOf(song));
        Assert.NotNull(structure);
        Assert.Equal(1, structure.ChorusLineCount);
        Assert.Equal(["roma a1", null, "roma c1"], cache.FindRomaji(FingerprintOf(song))!.Lines);
    }

    /// <summary>同一首既有旧的 ttmlLyrics（没有罗马音）、又有更新的 syllable-lyrics：结构取新的，罗马音取带罗马音的那份。</summary>
    [Fact]
    public void 新旧两份同一首时罗马音取带罗马音的那份()
    {
        var t0 = new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc);
        TtmlFixture.Div[] song = [new("Verse", "tok a1", "tok a2")];
        _dir.Write("syllable-lyrics[1].json", TtmlFixture.SyllableJson(TtmlFixture.Ttml(song, romaji: ["roma a1", "roma a2"])), t0);
        _dir.Write("ttmlLyrics[1].json", TtmlFixture.Json(song), t0.AddHours(1));

        var cache = Create();
        cache.Rescan();

        Assert.NotNull(cache.Find(FingerprintOf(song)));
        Assert.Equal(["roma a1", "roma a2"], cache.FindRomaji(FingerprintOf(song))!.Lines);
    }

    /// <summary>
    /// 逐词计时的文件（Apple Music 自己画逐字填色用的那种）：逐字时刻按指纹查得到，只在内存里；逐行计时的那份没有。
    /// 同一首新旧两份时取带逐字时刻、行数对得上的那份 —— 取了逐行计时的那份，副歌灯管就只能整句一起亮。
    /// </summary>
    [Fact]
    public void 逐词计时的文件读得出逐字时刻()
    {
        var t0 = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
        TtmlFixture.Div[] song = [new("Verse", "tok a1", "tok a2"), new("Chorus", "tok c1")];
        TtmlFixture.Div[] lineOnly = [new("Verse", "tok b1", "tok b2")];
        _dir.Write("syllable-lyrics[3].json", TtmlFixture.SyllableJson(TtmlFixture.Ttml(song, words: true)), t0);
        _dir.Write("syllable-lyrics[4].json", TtmlFixture.SyllableJson(TtmlFixture.Ttml(song)), t0.AddHours(1));
        _dir.Write("syllable-lyrics[5].json", TtmlFixture.SyllableJson(TtmlFixture.Ttml(lineOnly)), t0);

        var cache = Create();
        var scan = cache.Rescan();

        Assert.Equal(1, scan.WithWords);
        var words = cache.FindWordTiming(FingerprintOf(song));
        Assert.NotNull(words);
        Assert.Equal(3, words.Count);
        Assert.Equal(3, words.Present);
        Assert.Equal((0, 417), words[2]!.ElementTime(0));
        Assert.Null(cache.FindWordTiming(FingerprintOf(lineOnly)));
        Assert.NotNull(cache.Find(FingerprintOf(lineOnly)));
    }

    /// <summary>发布者哈希（本机是 nzyj5cx40ttqa）不写死：换一台机器、换一个签名，按前缀照样找得到；别的包一个不碰。</summary>
    [Fact]
    public void 按包名前缀找缓存目录不写死发布者哈希()
    {
        Directory.CreateDirectory(Path.Combine(_dir.LocalAppData, "Packages", "Some.Other.App_abc", "AC", "INetCache"));
        Directory.CreateDirectory(Path.Combine(_dir.LocalAppData, "Packages", "AppleInc.AppleMusicWin_nocache", "AC"));

        var roots = AppleLyricsCache.FindCacheRoots(_dir.LocalAppData);

        Assert.Equal([_dir.Root], roots);
        Assert.Empty(AppleLyricsCache.FindCacheRoots(Path.Combine(_dir.LocalAppData, "does-not-exist")));
    }

    /// <summary>
    /// 每个文件只解析一次，按 (路径, 修改时间, 大小) 判变没变。不增量的话，FileSystemWatcher 每报一次变化
    /// （这个目录底下是五千多个封面在进进出出）就要把一百多个文件全读一遍。
    /// </summary>
    [Fact]
    public void 增量扫描只读新文件与改过的文件()
    {
        var t0 = new DateTime(2026, 9, 21, 10, 0, 0, DateTimeKind.Utc);
        _dir.Write("ttmlLyrics[1].json", TtmlFixture.Json(TtmlFixture.LabeledSong("x")), t0);
        _dir.Write("ttmlLyrics[2].json", TtmlFixture.Json(TtmlFixture.LabeledSong("y")), t0.AddHours(1));
        var cache = Create();

        var first = cache.Rescan();
        Assert.Equal(2, first.Parsed);
        Assert.Equal(t0, first.OldestWriteUtc);

        _opened.Clear();
        var second = cache.Rescan();
        Assert.Equal(0, second.Parsed);
        Assert.Empty(_opened);

        // 改写一个：它重读；新增一个：它读；删掉一个：从索引里摘掉。
        _dir.Write("ttmlLyrics[2].json", TtmlFixture.Json(TtmlFixture.LabeledSong("z")), t0.AddHours(2));
        _dir.Write("ttmlLyrics[3].json", TtmlFixture.Json(TtmlFixture.LabeledSong("w")), t0.AddHours(3));
        File.Delete(Path.Combine(_dir.Sub, "ttmlLyrics[1].json"));

        var third = cache.Rescan();
        Assert.Equal(2, third.Parsed);
        Assert.Equal(1, third.Removed);
        Assert.Equal(2, third.Documents);
        Assert.Null(cache.Find(FingerprintOf(TtmlFixture.LabeledSong("x"))));
        Assert.Null(cache.Find(FingerprintOf(TtmlFixture.LabeledSong("y"))));
        Assert.NotNull(cache.Find(FingerprintOf(TtmlFixture.LabeledSong("z"))));
        Assert.NotNull(cache.Find(FingerprintOf(TtmlFixture.LabeledSong("w"))));
    }

    /// <summary>同一份歌词缓存了两次（新旧两份，比如 Apple 后来改过标注）：取修改时间最新的那份。</summary>
    [Fact]
    public void 同一份歌词缓存了两次时取最新的()
    {
        var t0 = new DateTime(2026, 9, 21, 10, 0, 0, DateTimeKind.Utc);
        TtmlFixture.Div[] old = [new("Verse", "tok a1", "tok a2"), new("Verse", "tok b1", "tok b2")];
        TtmlFixture.Div[] relabeled = [new("Verse", "tok a1", "tok a2"), new("Chorus", "tok b1", "tok b2")];
        _dir.Write("ttmlLyrics[5].json", TtmlFixture.Json(relabeled, "AP_1"), t0.AddMinutes(5));
        _dir.Write("ttmlLyrics[1].json", TtmlFixture.Json(old, "AP_1"), t0);

        var cache = Create();
        cache.Rescan();

        var found = cache.Find(FingerprintOf(old));
        Assert.NotNull(found);
        Assert.Equal(2, found.ChorusLineCount);
        Assert.Equal(1, cache.DocumentCount);
    }

    /// <summary>超过 1 MB 的根本不打开（按目录项里的大小判），也不进索引。</summary>
    [Fact]
    public void 超大的文件不打开()
    {
        var huge = new byte[AppleTtml.MaxBytes + 10];
        Array.Fill(huge, (byte)' ');
        _dir.Write("ttmlLyrics[9].json", huge);

        var scan = Create().Rescan();

        Assert.Empty(_opened);
        Assert.Equal(1, scan.Failed);
        Assert.Equal(0, scan.Documents);
    }

    /// <summary>
    /// WinINet 正独占着写的文件：这次读不了就不记，下次扫描再试。要是记成「这个 (路径, 时间, 大小) 解析失败」，
    /// 而写完之后时间与大小恰好没变，这首就永远用不上了。
    /// </summary>
    [Fact]
    public void 被占着的文件下次再读()
    {
        var song = TtmlFixture.LabeledSong();
        var path = _dir.Write("ttmlLyrics[1].json", TtmlFixture.Json(song));
        var cache = new AppleLyricsCache([_dir.Root]);   // 生产路径的打开方式：共享读写删

        AppleCacheScan blocked;
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            blocked = cache.Rescan();
        }

        Assert.Equal(1, blocked.Failed);
        Assert.Null(cache.Find(FingerprintOf(song)));

        var retried = cache.Rescan();
        Assert.Equal(1, retried.Parsed);
        Assert.NotNull(cache.Find(FingerprintOf(song)));
    }

    /// <summary>
    /// 我们以只读、共享读写删的方式打开：WinINet 同时要改写或清掉这个文件时不会被我们挡住。
    /// 用独占打开的话，清缓存会失败、或者 Apple Music 取歌词时写不进去 —— 那是在拖累别人。
    /// 用的是生产代码那个打开方法（原来测试自己 new 了一个 FileStream，验的是 .NET，产品代码改成独占打开它照样绿）。
    /// </summary>
    [Fact]
    public void 读的时候不挡别人写和删()
    {
        var path = _dir.Write("ttmlLyrics[1].json", TtmlFixture.Json(TtmlFixture.LabeledSong()));
        using var ours = AppleLyricsCache.OpenShared(path);
        Assert.NotEqual(-1, ours.ReadByte());                 // 句柄真的开着、读得出来

        // 模拟 WinINet：另开一个可写句柄、再把文件删掉。都不该抛。
        using (var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            writer.WriteByte((byte)'{');
        }

        File.Delete(path);
    }

    /// <summary>
    /// 缓存目录与文件可能带隐藏 / 系统属性。默认的枚举选项会跳过它们 —— 于是一个文件都找不到、而且不报错。
    /// </summary>
    [Fact]
    public void 隐藏与系统属性的目录和文件照样找得到()
    {
        var song = TtmlFixture.LabeledSong();
        var path = _dir.Write("ttmlLyrics[1].json", TtmlFixture.Json(song));
        File.SetAttributes(path, FileAttributes.Hidden | FileAttributes.System);
        File.SetAttributes(_dir.Sub, FileAttributes.Directory | FileAttributes.Hidden | FileAttributes.System);

        var cache = Create();
        cache.Rescan();

        Assert.NotNull(cache.Find(FingerprintOf(song)));
    }
}
