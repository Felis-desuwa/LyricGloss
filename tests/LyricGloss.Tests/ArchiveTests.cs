using System.IO;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Translation;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 离线歌词档案：存进去、按曲目查回来、在多份指纹之间挑一份。
///
/// 这一批钉的全是"错了不会当场报错"的东西。挑错档案的后果是整首歌稳定差一行，
/// 而用户能给出的描述只会是"歌词条有时候不太准" —— 那句话对定位毫无帮助。
/// </summary>
public class ArchiveTests : IDisposable
{
    private readonly string _path;
    private readonly TranslationCache _cache;

    public ArchiveTests()
    {
        _path = Path.Combine(Path.GetTempPath(), $"lyricgloss-test-{Guid.NewGuid():N}.db");
        _cache = new TranslationCache(_path);
    }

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
            // 测试临时库删不掉不该让测试失败。
        }

        GC.SuppressFinalize(this);
    }

    private static readonly string[] Source = ["line one", "line two", "line three", "line four"];

    private static LyricArchive Archive(
        string fingerprint,
        long[]? offsets = null,
        long durationMs = 200_000,
        int lineCount = 4,
        LyricOrigin origin = LyricOrigin.Observed,
        string title = "Song",
        string artist = "Artist",
        string album = "Album") =>
        new(
            TrackIdentity.KeyFor(title, artist),
            fingerprint,
            title, artist, album,
            [.. Source.Take(lineCount)],
            offsets ?? new long[] { 0, 10_000, 20_000, 30_000 }[..lineCount],
            durationMs,
            origin,
            DateTimeOffset.UtcNow);

    /// <summary>
    /// 按真实调用顺序落库：原文进 archives，时间轴进 timelines。
    /// 生产里这两步发生在不同时刻，这里合成一个辅助方法只是为了写测试方便。
    /// </summary>
    private LyricArchive Store(
        string fingerprint,
        long[]? offsets = null,
        long durationMs = 200_000,
        int lineCount = 4,
        LyricOrigin origin = LyricOrigin.Observed,
        string title = "Song",
        string artist = "Artist",
        string album = "Album")
    {
        var archive = Archive(fingerprint, offsets, durationMs, lineCount, origin, title, artist, album);
        _cache.PutArchive(archive);
        if (archive.Offsets.Count > 0) _cache.PutTimeline(fingerprint, archive.Offsets);
        return archive;
    }

    // ==================== 失败结论会过期 ====================

    [Fact]
    public void 换歌那一瞬时长对不上不会把好档案永久毙掉()
    {
        // 实测 2026-08-30 撞上的那个 bug。Apple Music 把「曲目」与「时长」放在两个
        // 独立的 SMTC 事件里推送，到达顺序不保证 —— 换歌那一瞬读到的常常还是上一首的时长。
        // 拿它去校验这一首的档案，一份锚点全满的好档案会被判成"另一个版本"。
        //
        // 真正致命的是第二步：上一版把**失败**也记进了缓存键，于是这个瞬时错配
        // 被永久固化，直到用户切歌为止。用户看到的是一句永远不动的"时间轴 42/42 ——
        // 开着歌词页把这首放完"，而时间轴其实早就学满了。
        Store("FP-A");
        var source = NewSource();

        Assert.False(source.Load(Track(), TimeSpan.FromMilliseconds(320_000)));  // 上一首的时长
        Assert.True(source.Load(Track(), TimeSpan.FromMilliseconds(200_000)));   // 归位后必须重查
    }

    [Fact]
    public void 边听边学新添的锚点会被立刻看见()
    {
        // 学习进度是用户唯一能拿到的反馈。结论缓存住不重查的话，他会一直看到"0/4"，
        // 而库里其实已经在长了 —— 那等于告诉他这个功能坏了。
        Store("FP-A", offsets: [-1, -1, -1, -1]);
        var source = NewSource();

        Assert.False(source.Load(Track(), TimeSpan.FromMilliseconds(200_000)));
        Assert.Equal(0, source.Progress.Learned);

        _cache.PutTimeline("FP-A", [0, 10_000, 20_000, 30_000]);

        Assert.True(source.Load(Track(), TimeSpan.FromMilliseconds(200_000)));
        Assert.Equal(4, source.Progress.Learned);
    }

    [Fact]
    public void 锚点全满的档案不会被说成没学全()
    {
        // 42/42 却提示"开着歌词页把这首放完"是在撒谎。用户会照做，撞第二次，
        // 然后合理地断定这个功能不能用 —— 而真正的原因是版本对不上，解法完全不同。
        Store("FP-A");
        var source = NewSource();

        Assert.False(source.Load(Track(), TimeSpan.FromMilliseconds(320_000)));
        Assert.Contains("另一个版本", source.LastFailure);
        Assert.DoesNotContain("放完", source.LastFailure);
    }

    [Fact]
    public void 一个锚点都没有时要说清必须在播放而不只是打开歌词页()
    {
        // Apple Music 一暂停就把高亮整个淡掉（实测对比度 4.2 → 1.0，判定门槛 1.7），
        // 那时候歌词页开着也学不到任何东西。"打开歌词页"和"按下播放"是两件事，
        // 提示把它们混成一句，用户就会一直做对一半。
        Store("FP-A", offsets: [-1, -1, -1, -1]);
        var source = NewSource();

        Assert.False(source.Load(Track(), TimeSpan.FromMilliseconds(200_000)));
        Assert.Contains("0/4", source.LastFailure);
        Assert.Contains("播放", source.LastFailure);
    }

    [Fact]
    public void 挑到档案之后进度是满的()
    {
        Store("FP-A");
        var source = NewSource();

        Assert.True(source.Load(Track(), TimeSpan.FromMilliseconds(200_000)));
        Assert.True(source.Progress.IsComplete);
        Assert.Equal(string.Empty, source.LastFailure);
    }

    // ==================== 存与取 ====================

    [Fact]
    public void 归档之后能按曲名与艺人查回来()
    {
        Store("FP-A");

        var found = _cache.FindArchives("Song", "Artist");

        Assert.Single(found);
        Assert.Equal("FP-A", found[0].DocFingerprint);
        Assert.Equal(Source, found[0].Lines);
        Assert.Equal(4, found[0].AnchorCount);
    }

    [Fact]
    public void 曲名艺人的大小写与多余空白不影响命中()
    {
        // 离线时手上只有 SMTC 报的字符串，它偶尔会带首尾空格或连续空格。
        // 归一化不到位的后果是"明明听过却查不到档案"，而且完全没有报错。
        Store("FP-A", title: "Song", artist: "Artist");

        Assert.Single(_cache.FindArchives("  song  ", "ARTIST"));
        Assert.Single(_cache.FindArchives("Song", "Art ist".Replace(" ", string.Empty)));
    }

    [Fact]
    public void 后缀不同的两首歌不共用一条档案()
    {
        // 刻意不剥 "(Remastered)" / "- Single" 这类后缀：那是模糊匹配，
        // 会把现场版和录音室版折叠成同一个键 —— 那两者的歌词是不一样的。
        Store("FP-A", title: "Song");
        Store("FP-B", title: "Song (Live)");

        Assert.Single(_cache.FindArchives("Song", "Artist"));
        Assert.Single(_cache.FindArchives("Song (Live)", "Artist"));
    }

    [Fact]
    public void lrclib来源的歌词永远不写入档案()
    {
        // **这是一条不能靠"记得别那么调"来维持的约束，所以闸放在存储层。**
        //
        // 离线路径上没有任何东西能证伪 lrclib 的歌词：实时链路里 MatchesExactly 拿真实快照
        // 逐行比对，对不上就整份作废；离线时根本没有比对对象。同名不同版本（现场版、重录版、
        // 翻唱）会静默地显示另一首歌的词，还带着看起来很权威的时间戳。
        // 一旦落盘，这个错误会永久留在库里，且无法被后续的实时观测纠正。
        _cache.PutArchive(Archive("FP-LRC", origin: LyricOrigin.LrcLib));

        Assert.Empty(_cache.FindArchives("Song", "Artist"));
        Assert.Equal(0, _cache.CountArchives());
    }

    [Fact]
    public void 清空缓存会连歌词原文档案一起清掉()
    {
        // 这一整套里伦理后果最重的一条：用户点了"清空缓存"、以为原文没了、
        // 实际还躺在盘上，而且永远不会有任何症状提示他。
        _cache.PutArchive(Archive("FP-A"));
        _cache.Put(new TranslationResult("FP-A", ["一", "二", "三", "四"], "Ollama"), "简体中文", "Song", "Artist");

        Assert.Equal(1, _cache.CountArchives());

        _cache.Clear();

        Assert.Equal(0, _cache.CountArchives());
        Assert.Empty(_cache.FindArchives("Song", "Artist"));
    }

    [Fact]
    public void 单独清档案不会动到译文缓存()
    {
        // 译文是真金白银换来的 token，清原文不该把它一起赔进去。
        _cache.PutArchive(Archive("FP-A"));
        _cache.Put(new TranslationResult("FP-A", ["一", "二", "三", "四"], "Ollama"), "简体中文", "Song", "Artist");

        _cache.ClearArchives();

        Assert.Equal(0, _cache.CountArchives());
        Assert.NotNull(_cache.Get("FP-A", "Ollama", "简体中文"));
    }

    [Fact]
    public void 清空档案会让档案版本号前进()
    {
        // **删也是一次写。** 其余四条写路径（PutTimeline / PutArchive / TouchArchive / Clear）
        // 都自增了 ArchiveRevision，唯独 ClearArchives 曾经漏掉 —— 而漏掉的后果不是
        // "少更新一个数字"，是下面那条测试里的整个症状。这一条只钉住那个自增本身，
        // 因为它是个一眼看不出缺失的东西：没有任何调用方会因为少加一次而编译不过。
        Store("FP-A");
        var before = _cache.ArchiveRevision;

        _cache.ClearArchives();

        Assert.NotEqual(before, _cache.ArchiveRevision);
    }

    [Fact]
    public void 清空档案之后离线来源必须重查而不是接着出已经删掉的词()
    {
        // 这是上面那个自增真正防的事，而且是这一整套里伦理后果最重的一类失败：
        // **用户点了"清空歌词档案"，屏幕上却还在唱着他以为已经删干净的词。**
        //
        // OfflineLyricSource 按 (曲目 + 时长 + ArchiveRevision) 三元组判重。清空之后
        // 曲目没变、时长没变，revision 再不动的话三者全等，它就直接复用上一次那个
        // _attemptSucceeded=true，连库都不查，抱着内存里那份 _archive 继续出词。
        // 注意这里刻意用**同一个** source 实例、传**同样**的曲目与时长 ——
        // 换个实例或换个输入都会绕开判重，测出来的就不是这件事了。
        Store("FP-A");
        var source = NewSource();

        Assert.True(source.Load(Track(), TimeSpan.FromMilliseconds(200_000)));
        Assert.Equal("FP-A", source.DocFingerprint);

        _cache.ClearArchives();

        Assert.False(source.Load(Track(), TimeSpan.FromMilliseconds(200_000)));
    }

    [Fact]
    public void 清空之后刷新时间戳不会把档案救回来()
    {
        // TouchArchive 是 UPDATE，档案没了就匹配 0 行、静默地什么也不做 —— 不报错。
        //
        // 记这一条是因为控制器那边有一张**进程级**去重表（_archived：(曲目, 指纹) → 归档时长），
        // 归档过的指纹之后每一拍只走 TouchArchive。清空档案时不把它一起清掉，
        // 本会话内再听同一首就永远停在这个"UPDATE 0 行"上：用户听完整整一首歌
        // 回设置页仍然是"已存档 0 首"，必须重启程序才恢复。
        // 修在控制器的 ClearArchives() 里（清 _archived），存储层这条只钉住前提。
        Store("FP-A");
        _cache.ClearArchives();

        _cache.TouchArchive(TrackIdentity.KeyFor("Song", "Artist"), "FP-A");

        Assert.Equal(0, _cache.CountArchives());
        Assert.Empty(_cache.FindArchives("Song", "Artist"));
    }

    [Fact]
    public void 重复归档同一份指纹不会产生第二条()
    {
        _cache.PutArchive(Archive("FP-A"));
        _cache.PutArchive(Archive("FP-A"));

        Assert.Equal(1, _cache.CountArchives());
    }

    // ==================== 挑哪一份 ====================

    private OfflineLyricSource NewSource() => new(_cache);

    private static TrackInfo Track(string album = "Album") => new("Song", "Artist", album);

    [Fact]
    public void 挑最近一次被实时确认过的那一份()
    {
        // 同一首歌在主窗口与迷你播放器下有两份指纹（实测 58 行 vs 57 行）。
        // "最近一次被实时链路确认过"是唯一基于观测的判据，其余（行数多、更新晚）都只是启发式。
        Store("FP-MAIN", lineCount: 4);
        Store("FP-MINI", lineCount: 3, offsets: [0, 10_000, 20_000]);

        _cache.TouchArchive(TrackIdentity.KeyFor("Song", "Artist"), "FP-MINI");

        var source = NewSource();
        Assert.True(source.Load(Track(), TimeSpan.FromMilliseconds(200_000)));
        Assert.Equal("FP-MINI", source.DocFingerprint);
    }

    [Fact]
    public void 时长对不上的档案不会被选中()
    {
        // 同名同艺人的现场版与录音室版，歌词完全不同，但时长几乎必然差出几十秒。
        // 这是最便宜也最强的版本鉴别手段，只花一列。
        Store("FP-STUDIO", durationMs: 200_000);

        var source = NewSource();

        Assert.False(source.Load(Track(), TimeSpan.FromMilliseconds(320_000)));
        Assert.True(source.Load(Track("别的专辑"), TimeSpan.FromMilliseconds(201_000)));
    }

    [Fact]
    public void 任一侧时长未知时不做时长判断()
    {
        // 拿不到时长（SMTC 有时不报）不该等于"全都不能用"，那会让离线模式在某些机器上整个失效。
        Store("FP-A", durationMs: 0);

        Assert.True(NewSource().Load(Track(), TimeSpan.FromMilliseconds(200_000)));
        Assert.True(NewSource().Load(Track(), TimeSpan.Zero));
    }

    [Fact]
    public void 没有时间轴的档案不会被选中()
    {
        // 有原文没时间轴 = 知道唱什么但不知道唱到哪。显示第一行不如什么都不显示。
        Store("FP-A", offsets: [-1, -1, -1, -1]);

        Assert.False(NewSource().Load(Track(), TimeSpan.FromMilliseconds(200_000)));
    }

    [Fact]
    public void 两份档案难分伯仲时宁可不显示()
    {
        // 同一秒被确认过、行数又不同 —— 分不清哪一份对应当前这个宿主。
        // 挑错的后果是整首歌稳定差一行。把"宁可无译文"推广成"宁可无行"。
        var now = DateTimeOffset.UtcNow;
        _cache.PutArchive(Archive("FP-MAIN", lineCount: 4) with { LastLiveAt = now });
        _cache.PutTimeline("FP-MAIN", [0, 10_000, 20_000, 30_000]);
        _cache.PutArchive(Archive("FP-MINI", lineCount: 3) with { LastLiveAt = now });
        _cache.PutTimeline("FP-MINI", [0, 10_000, 20_000]);

        Assert.False(NewSource().Load(Track(), TimeSpan.FromMilliseconds(200_000)));
    }

    [Fact]
    public void 本机没有档案时安静地返回失败()
    {
        Assert.False(NewSource().Load(Track(), TimeSpan.FromMilliseconds(200_000)));
        Assert.Null(NewSource().Locate(TimeSpan.FromSeconds(10)));
    }

    // ==================== 推算当前行 ====================

    [Fact]
    public void 按播放位置推算出当前行的原文()
    {
        Store("FP-A");

        var source = NewSource();
        Assert.True(source.Load(Track(), TimeSpan.FromMilliseconds(200_000)));

        var line = source.Locate(TimeSpan.FromSeconds(15));
        Assert.NotNull(line);
        Assert.Equal(1, line.Index);
        Assert.Equal("line two", line.Original);
        Assert.Equal(TimelineConfidence.Anchored, line.Confidence);
    }

    [Fact]
    public void 前奏期间不返回任何行()
    {
        Store("FP-A", offsets: [20_000, 30_000, 40_000, 50_000]);

        var source = NewSource();
        Assert.True(source.Load(Track(), TimeSpan.FromMilliseconds(200_000)));

        Assert.Null(source.Locate(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void 没加载过档案时推算返回空而不是抛()
    {
        // 渲染路径上抛异常等于整个功能失灵，而且是在用户看着屏幕的时候。
        var source = NewSource();

        Assert.Null(source.Locate(TimeSpan.FromSeconds(10)));
        Assert.Empty(source.Lines);
        Assert.Equal(string.Empty, source.DocFingerprint);
    }

    // ==================== 迁移 ====================

    [Fact]
    public void 旧库打开后档案表自动补建且译文一条不丢()
    {
        var legacy = Path.Combine(Path.GetTempPath(), $"lyricgloss-legacy-{Guid.NewGuid():N}.db");

        try
        {
            // 造一个"加 model 列之前"的老库：三列主键，没有 model / missing_json。
            // 不进池：关掉就放开文件，下面不必再去清池。
            using (var connection = new SqliteConnection($"Data Source={legacy};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE translations (
                        fingerprint TEXT NOT NULL,
                        engine      TEXT NOT NULL,
                        language    TEXT NOT NULL,
                        title       TEXT NOT NULL DEFAULT '',
                        artist      TEXT NOT NULL DEFAULT '',
                        lines_json  TEXT NOT NULL,
                        updated_at  INTEGER NOT NULL,
                        PRIMARY KEY (fingerprint, engine, language)
                    );
                    INSERT INTO translations VALUES
                        ('OLD-FP', 'Ollama', '简体中文', '老歌', '老艺人', '["旧译一","旧译二"]', 1);
                    """;
                command.ExecuteNonQuery();
            }

            using (var upgraded = new TranslationCache(legacy))
            {
                // 老记录还在
                var cached = upgraded.Get("OLD-FP", "Ollama", "简体中文");
                Assert.NotNull(cached);
                Assert.Equal(["旧译一", "旧译二"], cached.Lines);

                // 新表已经补建，能正常读写
                upgraded.PutArchive(Archive("NEW-FP"));
                Assert.Equal(1, upgraded.CountArchives());
            }
        }
        finally
        {
            SqlitePools.ReleaseCache(legacy);
            try
            {
                File.Delete(legacy);
            }
            catch (IOException)
            {
            }
        }
    }
}
