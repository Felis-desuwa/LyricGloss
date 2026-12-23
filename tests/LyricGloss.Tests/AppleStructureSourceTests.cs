using System.Collections.Concurrent;
using System.IO;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Translation;
using LyricGloss.Overlay;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 歌词条的段落结构来源（<see cref="AppleStructureSource"/>）：采信闸、先库后缓存、落库、放弃、设置开关、清空、日志。
/// 不起后台工作者，由测试自己 <c>Pump</c>，时钟也是假的 —— 结论不靠睡几百毫秒碰运气。
///
/// 采信闸是这一整条路的安全性所在：指纹逐字节相等**而且**行数相等，全有或全无。放宽一点点
/// （比如「差一行也行」）就意味着段落与行对不齐，副歌亮到主歌上，而且没有任何报错。
/// </summary>
public class AppleStructureSourceTests : IDisposable
{
    private readonly TtmlFixture.CacheDirectory _dir = new();
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"lyricgloss-structure-{Guid.NewGuid():N}.db");
    private readonly TranslationCache _store;
    private readonly List<string> _logs = [];
    private long _now = 1_000_000;
    private DateTime _today = new(2026, 9, 22, 12, 0, 0);
    private volatile bool _enabled = true;   // 后台工作者那两条测试里由工作者线程读
    private int _rootCalls;

    public AppleStructureSourceTests() => _store = new TranslationCache(_dbPath);

    public void Dispose()
    {
        _store.Dispose();
        SqlitePools.ReleaseCache(_dbPath);   // 不用 ClearAllPools：它会伸进别的测试类的池，见 SqlitePools
        try
        {
            File.Delete(_dbPath);
        }
        catch (IOException)
        {
        }

        _dir.Dispose();
        GC.SuppressFinalize(this);
    }

    private AppleStructureSource Create(bool withRoots = true) => new(
        _store,
        () => _enabled,
        _logs.Add,
        () =>
        {
            _rootCalls++;
            return withRoots ? [_dir.Root] : [];
        },
        startWorker: false,
        clock: () => _now,
        now: () => _today);

    private static (string Fingerprint, int Count) Key(TtmlFixture.Div[] divs)
    {
        var lines = TtmlFixture.LinesOf(divs);
        return (LyricSnapshot.ComputeFingerprint((IReadOnlyList<string>)lines), lines.Length);
    }

    [Fact]
    public void 指纹与行数都相等才采信并且落库()
    {
        var song = TtmlFixture.LabeledSong();
        _dir.Write("ttmlLyrics[1].json", TtmlFixture.Json(song));
        using var source = Create();
        var (fp, count) = Key(song);

        source.Request(fp, count);
        source.Pump();

        var lookup = source.Lookup(fp, count);
        Assert.NotNull(lookup.Structure);
        Assert.True(lookup.Revision > 0);
        Assert.Equal(6, lookup.Structure.ChorusLineCount);

        var stored = _store.GetStructure(fp);
        Assert.NotNull(stored);
        Assert.Equal(lookup.Structure.Parts, stored.Parts);

        Assert.Contains(_logs, l => l.StartsWith($"[副歌] Apple 段落标注 指纹={fp[..8]} 命中 等了 0ms 段=5 副歌行=6 来源=缓存"));
    }

    /// <summary>档案里那份与缓存里那份只差一个字（Apple 后来改过词）：指纹不同，整份不用 —— 不会退而求其次按「差不多」配。</summary>
    [Fact]
    public void 差一个字就整份不用()
    {
        _dir.Write("ttmlLyrics[1].json", TtmlFixture.Json(TtmlFixture.LabeledSong()));
        using var source = Create();

        var edited = TtmlFixture.LabeledSong();
        edited[2] = new TtmlFixture.Div("Chorus", "tok c1", "tok c2 edited", "tok c3");
        var (fp, count) = Key(edited);

        source.Request(fp, count);
        source.Pump();
        Assert.Null(source.Lookup(fp, count).Structure);

        // 等到放弃：记一条「未命中」，之后同一个指纹一段时间内不再查。
        _now += (long)AppleStructureSource.GiveUpAfter.TotalMilliseconds;
        source.Pump();
        Assert.Contains(_logs, l => l.Contains($"指纹={fp[..8]} 未命中 等了 30000ms 原因=缓存里没有"));
        Assert.Null(_store.GetStructure(fp));
    }

    /// <summary>指纹相同、行数不同（碰撞，或调用方的数与文本不是同一份）：不采信、不落库。</summary>
    [Fact]
    public void 行数对不上就不采信()
    {
        var song = TtmlFixture.LabeledSong();
        _dir.Write("ttmlLyrics[1].json", TtmlFixture.Json(song));
        using var source = Create();
        var (fp, count) = Key(song);

        source.Request(fp, count + 1);
        source.Pump();

        Assert.Null(source.Lookup(fp, count + 1).Structure);
        Assert.Null(source.Lookup(fp, count).Structure);
        Assert.Null(_store.GetStructure(fp));
        Assert.Contains(_logs, l => l.Contains("未命中") && l.Contains("原因=行数不符"));
    }

    /// <summary>Apple 的缓存会被清（实测 09-12 与 09-17 的已经没了）：以前存过的先从自己的库里拿，不必等 Apple 再取一次。</summary>
    [Fact]
    public void 先查自己的库()
    {
        var song = TtmlFixture.LabeledSong();
        var parsed = AppleTtml.Parse(TtmlFixture.Json(song), out _)!.Structure;
        _store.PutStructure(parsed);
        using var source = Create(withRoots: false);   // 连缓存目录都没有
        var (fp, count) = Key(song);

        source.Request(fp, count);
        source.Pump();

        Assert.NotNull(source.Lookup(fp, count).Structure);
        Assert.Contains(_logs, l => l.Contains("命中") && l.EndsWith("来源=库"));
    }

    /// <summary>
    /// 结构往往比快照晚到：歌词页一开快照就有了，Apple 取 TTML、写进缓存要再过一会儿。
    /// 这时要靠目录变化或退避重扫再看一遍，而不是查一次没有就算了。
    /// </summary>
    [Fact]
    public void 文件晚到时退避重扫能接上()
    {
        var song = TtmlFixture.LabeledSong();
        using var source = Create();
        var (fp, count) = Key(song);

        source.Request(fp, count);
        source.Pump();
        Assert.Null(source.Lookup(fp, count).Structure);

        _dir.Write("ttmlLyrics[7].json", TtmlFixture.Json(song));
        _now += 600;   // 过了第一档退避（500ms）
        source.Pump();

        Assert.NotNull(source.Lookup(fp, count).Structure);
        Assert.Contains(_logs, l => l.Contains("命中 等了 600ms"));
    }

    /// <summary>
    /// 设置关着：不扫描（连目录都不找）、不查库、不给存着的结构。拨回来之后照常。
    /// 用户关掉这一项就是不想让我们去碰 Apple 的缓存，「顺手扫一下」都不行。
    /// </summary>
    [Fact]
    public void 设置关着时不扫描也不给存着的结构()
    {
        var song = TtmlFixture.LabeledSong();
        _dir.Write("ttmlLyrics[1].json", TtmlFixture.Json(song));
        _enabled = false;
        using var source = Create();
        var (fp, count) = Key(song);

        source.Request(fp, count);
        source.Pump();
        Assert.Equal(0, _rootCalls);
        Assert.Null(source.Lookup(fp, count).Structure);

        _enabled = true;
        source.Request(fp, count);
        source.Pump();
        Assert.NotNull(source.Lookup(fp, count).Structure);

        _enabled = false;
        Assert.Null(source.Lookup(fp, count).Structure);
    }

    /// <summary>清空档案 / 清除缓存之后，内存里的结构与等着的请求一并作废，版本号变了（副歌表会跟着重算）。</summary>
    [Fact]
    public void 清空之后内存里的也忘掉()
    {
        var song = TtmlFixture.LabeledSong();
        _dir.Write("ttmlLyrics[1].json", TtmlFixture.Json(song));
        using var source = Create();
        var (fp, count) = Key(song);
        source.Request(fp, count);
        source.Pump();
        var before = source.Revision;

        source.ForgetAll();

        Assert.Null(source.Lookup(fp, count).Structure);
        Assert.NotEqual(before, source.Revision);
    }

    /// <summary>
    /// 档案里已经见过的歌，趁 Apple 的缓存还在把结构补录下来（缓存会被清）。只存派生结构，一条汇总日志。
    /// </summary>
    [Fact]
    public void 启动后补录档案里见过的歌()
    {
        var song = TtmlFixture.LabeledSong();
        var other = TtmlFixture.LabeledSong(" other");
        _dir.Write("ttmlLyrics[1].json", TtmlFixture.Json(song));
        var (fp, _) = Key(song);
        var (otherFp, _) = Key(other);
        _store.PutArchive(Archive("track-a", fp, TtmlFixture.LinesOf(song)));
        _store.PutArchive(Archive("track-b", otherFp, TtmlFixture.LinesOf(other)));   // 缓存里没有这首

        using var source = Create();
        source.Pump();

        Assert.NotNull(_store.GetStructure(fp));
        Assert.Null(_store.GetStructure(otherFp));
        Assert.Equal(1, _store.CountStructures());
        Assert.Contains(_logs, l => l.StartsWith("[副歌] Apple 段落标注 补录 档案指纹=2 新存=1 已有=0 行数不符=0"));
    }

    /// <summary>A4：每天只记一次缓存里有多少文件、最早是哪天。每拍都记的话日志会被它刷满。</summary>
    [Fact]
    public void 缓存概况每天只记一次()
    {
        _dir.Write("ttmlLyrics[1].json", TtmlFixture.Json(TtmlFixture.LabeledSong()));
        _dir.Write("ttmlLyrics[2].json", TtmlFixture.Empty());
        using var source = Create();

        source.Request("FP-1", 3);
        source.Pump();
        _now += 10_000;
        source.Request("FP-2", 3);
        source.Pump();
        Assert.Single(_logs, l => l.StartsWith("[副歌] Apple 歌词缓存 "));
        Assert.Contains(_logs, l => l.StartsWith("[副歌] Apple 歌词缓存 目录=1 文件=2 有词=1 "));

        _today = _today.AddDays(1);
        _now += 10_000;
        source.Request("FP-3", 3);
        source.Pump();
        Assert.Equal(2, _logs.Count(l => l.StartsWith("[副歌] Apple 歌词缓存 ")));
    }

    /// <summary>
    /// 补录列完档案之后、扫缓存的那几十毫秒里用户点了「清空歌词档案」（控制器先 ForgetAll、再删库）：
    /// 补录不能按清空之前的那份列表把结构写回刚清空的库。原来代号是在扫完缓存之后才读的，读到的已经是清空之后的新号，
    /// 锁里那道比对永远成立，拦不住。
    /// </summary>
    [Fact]
    public void 补录进行中清空之后不把结构写回去()
    {
        var song = TtmlFixture.LabeledSong();
        _dir.Write("ttmlLyrics[1].json", TtmlFixture.Json(song));
        var (fp, _) = Key(song);
        _store.PutArchive(Archive("track-a", fp, TtmlFixture.LinesOf(song)));

        AppleStructureSource? source = null;
        using var created = new AppleStructureSource(
            _store,
            () => _enabled,
            _logs.Add,
            () =>
            {
                // 补录列完档案、第一次去找缓存目录的这一刻（EnsureIndex 只调一次这个回调）。
                source!.ForgetAll();
                _store.ClearArchives();
                return [_dir.Root];
            },
            startWorker: false,
            clock: () => _now,
            now: () => _today);
        source = created;

        source.Pump();

        Assert.Equal(0, _store.CountStructures());
        Assert.Null(_store.GetStructure(fp));
    }

    /// <summary>
    /// 放弃之后本来要冷却两分钟 —— 但目录在那之后报过变化就不等：歌词页关着时按档案推算，30 秒后记了「未命中」，
    /// 随后用户打开歌词页、Apple 这才去取 TTML。原来监视器看见了新文件也没用，冷却挡着，这首大半按纯文本发光。
    /// </summary>
    [Fact]
    public void 放弃之后目录报了变化就不等冷却()
    {
        var song = TtmlFixture.LabeledSong();
        using var source = Create();
        var (fp, count) = Key(song);

        source.Request(fp, count);
        source.Pump();
        _now += (long)AppleStructureSource.GiveUpAfter.TotalMilliseconds;
        source.Pump();
        Assert.Contains(_logs, l => l.Contains($"指纹={fp[..8]} 未命中"));

        // 文件已经在了，但目录没报过变化：冷却照旧（不然每拍都会重新排队、每 30 秒扫一轮）。
        _dir.Write("ttmlLyrics[3].json", TtmlFixture.Json(song));
        _now += 1000;
        source.Request(fp, count);
        source.Pump();
        Assert.Null(source.Lookup(fp, count).Structure);

        source.NotifyCacheChanged();
        _now += 10;
        source.Request(fp, count);
        source.Pump();
        Assert.NotNull(source.Lookup(fp, count).Structure);
    }

    /// <summary>
    /// 真的起一个 <see cref="FileSystemWatcher"/>（其余测试都不起）：新写进来的 <c>ttmlLyrics*</c> 要报变化，
    /// 同一目录里别的文件（搜索记录、推荐）不报 —— 那些文件我们连「变没变」都不该关心。
    /// </summary>
    [Fact]
    public void 目录监视看得见新写进来的歌词文件()
    {
        var song = TtmlFixture.LabeledSong();
        using var source = new AppleStructureSource(
            _store, () => _enabled, _logs.Add, () => [_dir.Root],
            startWorker: false, clock: () => _now, now: () => _today, watch: true);
        var (fp, count) = Key(song);

        source.Request(fp, count);
        source.Pump();                                         // 建索引、起监视；这时还没有文件
        Assert.True(source.IsWatching);
        Assert.False(source.IsDirty);

        File.WriteAllText(Path.Combine(_dir.Sub, "search.json"), "{}");
        Assert.False(SpinWait.SpinUntil(() => source.IsDirty, TimeSpan.FromMilliseconds(500)), "别的文件也报了变化");

        _dir.Write("ttmlLyrics[2].json", TtmlFixture.Json(song));
        Assert.True(SpinWait.SpinUntil(() => source.IsDirty, TimeSpan.FromSeconds(5)), "5 秒内没收到目录变化");

        source.Pump();
        Assert.NotNull(source.Lookup(fp, count).Structure);
    }

    /// <summary>
    /// 设置关掉之后要真的拆掉目录监视与索引（设置里写的是「关着时不盯目录」）。拆只在工作者上做，
    /// 而没有等着的请求时工作者无限期睡着 —— 原来关掉之后没有任何东西叫醒它，监视一直留到进程退出。
    /// 这条起真的工作者：拆没拆看的是工作者自己跑出来的结果，不是测试替它调 Pump。
    /// </summary>
    [Fact]
    public void 关掉读取之后不再盯着缓存目录()
    {
        var song = TtmlFixture.LabeledSong();
        _dir.Write("ttmlLyrics[1].json", TtmlFixture.Json(song));
        var (fp, count) = Key(song);
        var logs = new ConcurrentQueue<string>();
        var wait = TimeSpan.FromSeconds(5);
        using var source = new AppleStructureSource(
            _store, () => _enabled, logs.Enqueue, () => [_dir.Root],
            startWorker: true, clock: () => Interlocked.Read(ref _now), now: () => _today);

        source.Request(fp, count);
        Assert.True(SpinWait.SpinUntil(() => source.Lookup(fp, count).Structure is not null, wait), "没命中");
        Assert.True(source.IsWatching);

        // 设置里拨掉（控制器 RefreshBarStyle → SettingsChanged）。此刻没有等着的请求，工作者睡着。
        _enabled = false;
        source.SettingsChanged();
        Assert.True(SpinWait.SpinUntil(() => !source.IsWatching, wait), "拨掉之后还盯着目录");

        // 再开、让一个查不到的请求放弃掉（工作者又睡着、手上又有监视），然后拨掉 —— 这回只有歌词条下一拍的 Request 来。
        _enabled = true;
        source.Request("0123456789ABCDEF", 5);
        Assert.True(SpinWait.SpinUntil(() => source.IsWatching, wait), "重新打开之后没建索引");
        Interlocked.Add(ref _now, (long)AppleStructureSource.GiveUpAfter.TotalMilliseconds);
        Assert.True(SpinWait.SpinUntil(() => logs.Any(l => l.Contains("指纹=01234567 未命中")), wait), "没放弃");

        _enabled = false;
        source.Request(fp, count);
        Assert.True(SpinWait.SpinUntil(() => !source.IsWatching, wait), "关着时的 Request 没叫醒工作者");
    }

    /// <summary>日志一个字的歌词都不许有（docs/DEVELOPMENT.md 硬规矩）：只有指纹前 8 位、毫秒、段数、行数、来源。</summary>
    [Fact]
    public void 日志只有数字不记歌词()
    {
        var song = TtmlFixture.LabeledSong(" secretword");
        _dir.Write("ttmlLyrics[1].json", TtmlFixture.Json(song));
        var (fp, count) = Key(song);
        _store.PutArchive(Archive("track-a", fp, TtmlFixture.LinesOf(song)));
        using var source = Create();

        source.Request(fp, count);
        source.Request("0123456789ABCDEF", 5);
        source.Pump();
        _now += (long)AppleStructureSource.GiveUpAfter.TotalMilliseconds;
        source.Pump();

        Assert.NotEmpty(_logs);
        Assert.All(_logs, l =>
        {
            Assert.DoesNotContain("secretword", l);
            Assert.DoesNotContain("tok", l);
            Assert.DoesNotContain(fp, l);   // 完整指纹也不写，只写前 8 位
        });
    }

    // ==================== Apple 的罗马音（syllable-lyrics 里那份 transliteration） ====================

    private static readonly TtmlFixture.Div[] RomajiSong = [new("Verse", "tok r1", "tok r2"), new("Chorus", "tok r3")];
    private static readonly string?[] RomajiLines = ["romatoken one", null, "romatoken three"];

    private void WriteRomajiSong(string name = "syllable-lyrics[1].json") =>
        _dir.Write(name, TtmlFixture.SyllableJson(TtmlFixture.Ttml(RomajiSong, romaji: RomajiLines)));

    /// <summary>新格式的文件命中：结构照旧落库、发布，罗马音同一道闸（指纹 + 行数）之后只给内存。</summary>
    [Fact]
    public void 新格式的缓存命中时一并给出罗马音()
    {
        WriteRomajiSong();
        using var source = Create();
        var (fp, count) = Key(RomajiSong);

        source.Request(fp, count);
        source.Pump();

        Assert.NotNull(source.Lookup(fp, count).Structure);
        Assert.Equal(RomajiLines, source.LookupRomaji(fp, count)!.Lines);
        Assert.Null(source.LookupRomaji(fp, count + 1));
        Assert.Contains(_logs, l => l.Contains("罗马音=2/3"));
    }

    /// <summary>
    /// **罗马音不落库**：它是歌词派生的文字，而 song_structure 那张表的规矩是「不存一个字」。
    /// 把库里每张表的每个值都翻一遍，一个罗马音的字都不许有。
    /// </summary>
    [Fact]
    public void 罗马音不落库()
    {
        WriteRomajiSong();
        using (var source = Create())
        {
            var (fp, count) = Key(RomajiSong);
            source.Request(fp, count);
            source.Pump();
            Assert.NotNull(source.LookupRomaji(fp, count));
        }

        var values = new List<string>();
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath};Pooling=False"))
        {
            connection.Open();
            var tables = new List<string>();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
                using var reader = command.ExecuteReader();
                while (reader.Read()) tables.Add(reader.GetString(0));
            }

            Assert.Contains("song_structure", tables);
            foreach (var table in tables)
            {
                using var command = connection.CreateCommand();
                command.CommandText = $"SELECT * FROM \"{table}\"";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        if (reader.GetValue(i) is string text) values.Add(text);
                        else if (reader.GetValue(i) is byte[] blob) values.Add(System.Text.Encoding.UTF8.GetString(blob));
                    }
                }
            }
        }

        Assert.NotEmpty(values);   // 结构落了库（否则这条什么也没查）
        Assert.All(values, v => Assert.DoesNotContain("romatoken", v));
    }

    /// <summary>
    /// 结构是从自己的库里来的（以前存过）那首：库里没有罗马音，到 Apple 的缓存里再找一次。
    /// 缓存被清掉了就没有 —— 歌词条先用 Windows 词典的读音（缓存里还没有这一份时等着，见「结构来自库而缓存里还没有时等着」）。
    /// </summary>
    [Fact]
    public void 结构来自库时到缓存里再找一次罗马音()
    {
        var (fp, count) = Key(RomajiSong);
        WriteRomajiSong();
        using (var first = Create())
        {
            first.Request(fp, count);
            first.Pump();
        }

        using (var second = Create())
        {
            second.Request(fp, count);
            second.Pump();
            Assert.NotNull(second.Lookup(fp, count).Structure);
            Assert.Equal(RomajiLines, second.LookupRomaji(fp, count)!.Lines);
            Assert.Contains(_logs, l => l.Contains("Apple 罗马音") && l.Contains("来源=缓存（结构来自库）"));
        }

        File.Delete(Path.Combine(_dir.Sub, "syllable-lyrics[1].json"));
        using (var third = Create())
        {
            third.Request(fp, count);
            third.Pump();
            Assert.NotNull(third.Lookup(fp, count).Structure);
            Assert.Null(third.LookupRomaji(fp, count));
        }
    }

    [Fact]
    public void 设置关着或者清空之后不给罗马音()
    {
        WriteRomajiSong();
        using var source = Create();
        var (fp, count) = Key(RomajiSong);
        source.Request(fp, count);
        source.Pump();
        Assert.NotNull(source.LookupRomaji(fp, count));

        _enabled = false;
        Assert.Null(source.LookupRomaji(fp, count));

        // 关着时工作者真的跑了一轮（拆目录监视），再打开：罗马音照样在 —— 这一首的结构已经发布过，Request 不会再去找它。
        source.Pump();
        Assert.False(source.IsWatching);
        _enabled = true;
        source.Request(fp, count);
        source.Pump();
        Assert.NotNull(source.LookupRomaji(fp, count));

        source.ForgetAll();
        Assert.Null(source.LookupRomaji(fp, count));
    }

    // ==================== 逐字时刻（副歌灯管跟着逐字走） ====================

    private static readonly TtmlFixture.Div[] WordSong = [new("Verse", "wtok one", "wtok two"), new("Chorus", "wtok three four")];

    private void WriteWordSong(string name = "syllable-lyrics[7].json") =>
        _dir.Write(name, TtmlFixture.SyllableJson(TtmlFixture.Ttml(WordSong, words: true)));

    /// <summary>
    /// 逐词计时的文件命中：逐字时刻过同一道闸（指纹 + 行数）之后只给内存；行数对不上不给，设置关着不给，清空之后忘掉。
    /// 日志里只有「逐字=有几行/共几行」这两个数。
    /// </summary>
    [Fact]
    public void 逐词计时的缓存命中时一并给出逐字时刻()
    {
        WriteWordSong();
        using var source = Create();
        var (fp, count) = Key(WordSong);

        source.Request(fp, count);
        source.Pump();

        var words = source.LookupWordTiming(fp, count);
        Assert.NotNull(words);
        Assert.NotNull(words.ForLine(2, "wtok three four"));
        Assert.Null(source.LookupWordTiming(fp, count + 1));
        Assert.Null(source.LookupWordTiming("", count));
        Assert.Contains(_logs, l => l.Contains("逐字=3/3"));
        Assert.All(_logs, l => Assert.DoesNotContain("wtok", l));

        _enabled = false;
        Assert.Null(source.LookupWordTiming(fp, count));
        _enabled = true;
        Assert.NotNull(source.LookupWordTiming(fp, count));

        source.ForgetAll();
        Assert.Null(source.LookupWordTiming(fp, count));
    }

    /// <summary>
    /// **逐字时刻不落库**：库里只许有派生的结构。重开一个来源（结构从库里来）时到缓存里再找一次；
    /// 缓存被清掉了就没有 —— 副歌灯管整句一起亮（缓存里还没有这一份时等着，见下一条）。
    /// </summary>
    [Fact]
    public void 逐字时刻不落库_结构来自库时到缓存里再找一次()
    {
        var (fp, count) = Key(WordSong);
        WriteWordSong();
        using (var first = Create())
        {
            first.Request(fp, count);
            first.Pump();
            Assert.NotNull(first.LookupWordTiming(fp, count));
        }

        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_dbPath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            // 表的列一个没多：逐字时刻在这张表里没有地方放（时刻是从缓存现读的，见上面那句）。
            command.CommandText = "SELECT * FROM song_structure";
            using var reader = command.ExecuteReader();
            var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
            Assert.Equal(["fingerprint", "line_count", "parts", "sections", "begins", "ends", "timing", "source", "updated_at"], columns);
            var rows = 0;
            while (reader.Read())
            {
                rows++;
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    if (reader.GetValue(i) is string text) Assert.DoesNotContain("wtok", text);
                }
            }

            Assert.Equal(1, rows);
        }

        using (var second = Create())
        {
            second.Request(fp, count);
            second.Pump();
            Assert.NotNull(second.Lookup(fp, count).Structure);
            Assert.NotNull(second.LookupWordTiming(fp, count));
            Assert.Contains(_logs, l => l.Contains("Apple 逐字时刻") && l.Contains("来源=缓存（结构来自库）"));
        }

        File.Delete(Path.Combine(_dir.Sub, "syllable-lyrics[7].json"));
        using (var third = Create())
        {
            third.Request(fp, count);
            third.Pump();
            Assert.NotNull(third.Lookup(fp, count).Structure);
            Assert.Null(third.LookupWordTiming(fp, count));
        }
    }

    /// <summary>结构先落库，再把缓存里那份删掉（Apple 清过缓存）。</summary>
    private (string Fingerprint, int Count) StoreWordSongThenClearCache()
    {
        var (fp, count) = Key(WordSong);
        WriteWordSong();
        using (var first = Create())
        {
            first.Request(fp, count);
            first.Pump();
        }

        File.Delete(Path.Combine(_dir.Sub, "syllable-lyrics[7].json"));
        return (fp, count);
    }

    /// <summary>
    /// 结构从库里来、Apple 的缓存被清过的那首：换歌那一刻控制器按档案就来要，Apple 要过一会儿才重新下载、写回缓存。
    /// 原来只找一次、没有就算了 —— 逐字时刻没有第二个来源，这一首这次运行一直整句亮（代码审查查出来的）。
    /// 现在与结构那一路一样等着：目录一报变化就再看。做过变异：去掉等待（找不到就移出待办）、目录变化时只看结构那一路的待办
    /// 叫不叫醒工作者、只看结构那一路的待办算下一次自己醒，各自都会红。
    /// </summary>
    [Fact]
    public void 结构来自库而缓存里还没有时等着_写进来就取到()
    {
        var (fp, count) = StoreWordSongThenClearCache();
        using var source = Create();
        source.Request(fp, count);
        source.Pump();
        Assert.NotNull(source.Lookup(fp, count).Structure);
        Assert.Null(source.LookupWordTiming(fp, count));

        // 只有罗马音 / 逐字时刻在等时，工作者也要按退避自己醒、目录一变也要叫醒它 —— 不然它无限期睡着，等也白等。
        Assert.NotEqual(Timeout.InfiniteTimeSpan, source.NextWakeForTest);
        while (source.TakeWake())
        {
        }

        _now += 600;
        WriteWordSong();
        source.NotifyCacheChanged();
        Assert.True(source.TakeWake(), "目录变了没叫醒工作者");
        source.Pump();
        Assert.NotNull(source.LookupWordTiming(fp, count));
        Assert.Contains(_logs, l => l.Contains("Apple 逐字时刻") && l.Contains("来源=缓存（结构来自库）") && l.Contains("等了 600ms"));
        Assert.All(_logs, l => Assert.DoesNotContain("wtok", l));
    }

    /// <summary>
    /// 等满 30 秒还没有就算了（记一条「未命中」）；之后目录又报过变化、控制器又来要，再等一轮 ——
    /// 典型情形：歌词页关着时按档案推算，过了半分钟用户打开歌词页，Apple 这才去取 TTML。
    /// 目录没变过就不再找（每拍都来要，不能每拍都排一次活）。做过变异：Request 里不看目录变没变过、放弃之后永远不再找，各自都会红。
    /// </summary>
    [Fact]
    public void 结构来自库时等满了就算了_目录再变过才再等一轮()
    {
        var (fp, count) = StoreWordSongThenClearCache();
        using var source = Create();
        source.Request(fp, count);
        source.Pump();
        _now += 31_000;
        source.Pump();
        Assert.Contains(_logs, l => l.Contains("罗马音与逐字时刻") && l.Contains("未命中"));

        // 文件出现了，但目录监视还没报：Request 不再排活。
        WriteWordSong();
        _now += 100;
        source.Request(fp, count);
        source.Pump();
        Assert.Null(source.LookupWordTiming(fp, count));

        source.NotifyCacheChanged();
        _now += 100;
        source.Request(fp, count);
        source.Pump();
        Assert.NotNull(source.LookupWordTiming(fp, count));
    }

    /// <summary>
    /// 等着的时候（结构来自库、缓存里还没有）用户关掉「读取 Apple Music 的段落标注」又打开：原来关掉那一下把等着的直接清掉，
    /// 而结构已经发布，重新打开之后 Request 见结构在就直接返回 —— 这首这次运行一直整句亮（代码审查查出来的）。
    /// 关着的时候没人盯目录，Apple 写进来的文件也不报变化，所以等了 30 秒放弃过的那些同样要再找一轮。
    /// 做过变异：关掉时不记下等着的、不把「目录变过」推到此刻，各自都会红。
    /// </summary>
    [Fact]
    public void 等着的时候关掉又打开_重新打开之后接着找()
    {
        var (fp, count) = StoreWordSongThenClearCache();
        using var source = Create();
        source.Request(fp, count);
        source.Pump();
        Assert.Null(source.LookupWordTiming(fp, count));

        _enabled = false;
        _now += 100;
        source.Request(fp, count);
        source.Pump();

        // 关着的时候 Apple 写进来了（没人盯，不报变化）。
        WriteWordSong();
        _now += 100;
        _enabled = true;
        source.Request(fp, count);
        source.Pump();
        Assert.NotNull(source.LookupWordTiming(fp, count));
    }

    /// <summary>同上，等满 30 秒放弃过的那首：关掉期间 Apple 写了文件，重新打开要能找到。</summary>
    [Fact]
    public void 放弃过的那首关掉期间写进了缓存_重新打开之后找得到()
    {
        var (fp, count) = StoreWordSongThenClearCache();
        using var source = Create();
        source.Request(fp, count);
        source.Pump();
        _now += 31_000;
        source.Pump();
        Assert.Contains(_logs, l => l.Contains("罗马音与逐字时刻") && l.Contains("未命中"));

        _enabled = false;
        _now += 100;
        source.Request(fp, count);
        source.Pump();

        WriteWordSong();
        _now += 100;
        _enabled = true;
        source.Request(fp, count);
        source.Pump();
        Assert.NotNull(source.LookupWordTiming(fp, count));
    }

    /// <summary>真的起一个目录监视：1.1792 之后 Apple 写的是 syllable-lyrics，只盯 ttmlLyrics 的话新歌永远不报变化。</summary>
    [Fact]
    public void 目录监视也看得见新格式的歌词文件()
    {
        using var source = new AppleStructureSource(
            _store, () => _enabled, _logs.Add, () => [_dir.Root],
            startWorker: false, clock: () => _now, now: () => _today, watch: true);
        var (fp, count) = Key(RomajiSong);

        source.Request(fp, count);
        source.Pump();
        Assert.True(source.IsWatching);
        Assert.False(source.IsDirty);

        File.WriteAllText(Path.Combine(_dir.Sub, "suggestions[2].json"), "{}");
        Assert.False(SpinWait.SpinUntil(() => source.IsDirty, TimeSpan.FromMilliseconds(500)), "别的文件也报了变化");

        WriteRomajiSong("syllable-lyrics[4].json");
        Assert.True(SpinWait.SpinUntil(() => source.IsDirty, TimeSpan.FromSeconds(5)), "5 秒内没收到目录变化");

        source.Pump();
        Assert.NotNull(source.LookupRomaji(fp, count));
    }

    private static LyricArchive Archive(string trackKey, string fingerprint, string[] lines) => new(
        trackKey, fingerprint, "title", "artist", string.Empty, lines, [], 180_000,
        LyricOrigin.Observed, DateTimeOffset.UtcNow);
}
