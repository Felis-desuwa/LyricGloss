using System.IO;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Translation;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 学错的锚点要有一条改掉的出路（<see cref="TimelineOffsets.MergeObservation"/>）。
///
/// 旧值优先挡的是「稀疏表盖掉完整表」，可它假定第一次观测是对的。实测本机一首 26/26 全满的歌有一行早了约 25 秒，
/// 重听一遍还在 —— 推算时提前 25 秒换行。这一批钉的是纠错的边界：既要改得掉，又不能让一遍的抖动、
/// 同一遍反复落库、第三方的数据把好端端的旧值改掉。错了都不报错，只会在几周后表现为「这首老是在某处提前」。
/// </summary>
public class TimelineMergeObservationTests
{
    private const long SessionA = 11;
    private const long SessionB = 22;
    private const long SessionC = 33;

    /// <summary>第 2 行学错了：真实约 45 秒，库里记成 20 秒（不倒挂，非递减过滤剔不掉）。</summary>
    private static readonly long[] Stored = [0, 10_000, 20_000, 60_000];

    private static long[] Only(int index, long value)
    {
        var table = new long[] { -1, -1, -1, -1 };
        table[index] = value;
        return table;
    }

    [Fact]
    public void 一遍说旧值不对只记成候补不改旧值()
    {
        var result = TimelineOffsets.MergeObservation(Stored, null, Only(2, 45_000), SessionA);

        Assert.Equal(20_000, result.Merged[2]);
        Assert.Equal(45_000, result.Pending.Values[2]);
        Assert.Equal(SessionA, result.Pending.Sessions[2]);
        Assert.Empty(result.Corrected);
    }

    [Fact]
    public void 同一遍反复落库不能自己给自己作证()
    {
        // 学习器一轮的观测会落库好多次（20 秒兜底、宿主消失、切歌、导出、退出）。
        // 不按轮次区分的话，一遍错的观测落两次库就把旧值改掉了 —— 纠错反而成了新的错值入口。
        var first = TimelineOffsets.MergeObservation(Stored, null, Only(2, 45_000), SessionA);
        var again = TimelineOffsets.MergeObservation(first.Merged, first.Pending, Only(2, 45_000), SessionA);

        Assert.Equal(20_000, again.Merged[2]);
        Assert.Empty(again.Corrected);
    }

    [Fact]
    public void 两遍独立观测彼此一致才换掉旧值而且取较晚的那个()
    {
        var first = TimelineOffsets.MergeObservation(Stored, null, Only(2, 45_000), SessionA);
        var second = TimelineOffsets.MergeObservation(first.Merged, first.Pending, Only(2, 44_200), SessionB);

        // 两遍差 0.8 秒，都与旧值差 20 多秒：换。取较晚的 45 秒 —— 宁可晚、不可早。
        Assert.Equal(45_000, second.Merged[2]);
        Assert.Equal([2], second.Corrected);
        Assert.Equal(-1, second.Pending.Values[2]);
    }

    [Fact]
    public void 中间夹着一遍印证旧值的候补就作废()
    {
        // 偶尔一遍判错（间奏里像素判高亮认错一行）不能和很久以后另一遍偶然的错凑成「两遍一致」。
        var a = TimelineOffsets.MergeObservation(Stored, null, Only(2, 45_000), SessionA);
        var b = TimelineOffsets.MergeObservation(a.Merged, a.Pending, Only(2, 20_400), SessionB);
        var c = TimelineOffsets.MergeObservation(b.Merged, b.Pending, Only(2, 45_300), SessionC);

        Assert.Equal(-1, b.Pending.Values[2]);
        Assert.Equal(20_000, c.Merged[2]);
        Assert.Empty(c.Corrected);
        Assert.Equal(45_300, c.Pending.Values[2]);
    }

    [Fact]
    public void 每一遍零点几秒的抖动不改旧值()
    {
        // 学到的时刻来自 SMTC 的播放位置，同一行两遍之间本来就差零点几秒到一秒。
        // 「最近三次取中位数」会让每一遍都挪一下库里的值 —— 旧值优先原本的意义就没了。
        var a = TimelineOffsets.MergeObservation(Stored, null, Only(2, 21_200), SessionA);
        var b = TimelineOffsets.MergeObservation(a.Merged, a.Pending, Only(2, 21_900), SessionB);

        Assert.Equal(20_000, b.Merged[2]);
        Assert.True(b.Pending.IsEmpty);
        Assert.Empty(b.Corrected);
    }

    [Fact]
    public void 两遍互相也对不上时不纠正()
    {
        var a = TimelineOffsets.MergeObservation(Stored, null, Only(2, 45_000), SessionA);
        var b = TimelineOffsets.MergeObservation(a.Merged, a.Pending, Only(2, 33_000), SessionB);

        Assert.Equal(20_000, b.Merged[2]);
        Assert.Empty(b.Corrected);
        Assert.Equal(33_000, b.Pending.Values[2]);
        Assert.Equal(SessionB, b.Pending.Sessions[2]);
    }

    [Fact]
    public void lrclib种子永远推翻不了本机观测()
    {
        // 编号 0 = 不参与纠错的来源。「用第三方数据推翻本机观测」那个方向不能开（docs/DEVELOPMENT.md lrclib 一节）。
        var a = TimelineOffsets.MergeObservation(Stored, null, Only(2, 45_000), SessionA);
        var seeded = TimelineOffsets.MergeObservation(a.Merged, a.Pending, Only(2, 45_000), session: 0);

        Assert.Equal(20_000, seeded.Merged[2]);
        Assert.Empty(seeded.Corrected);
        Assert.Equal(45_000, seeded.Pending.Values[2]);   // 候补原样留着，不被 lrclib 那一下动到
    }

    [Fact]
    public void 空洞照旧直接填上()
    {
        var holes = new long[] { 0, -1, 20_000, 60_000 };
        var result = TimelineOffsets.MergeObservation(holes, null, Only(1, 9_000), SessionA);

        Assert.Equal([0, 9_000, 20_000, 60_000], result.Merged);
    }

    [Fact]
    public void 纠正之后的表仍然非递减()
    {
        var table = new long[] { 0, 10_000, 20_000, 30_000 };
        var a = TimelineOffsets.MergeObservation(table, null, Only(1, 25_000), SessionA);
        var b = TimelineOffsets.MergeObservation(a.Merged, a.Pending, Only(1, 25_500), SessionB);

        var kept = b.Merged.Where(v => v >= 0).ToArray();
        Assert.Equal(kept.Order(), kept);
    }

    [Fact]
    public void 长度对不上时整份换成新的而且候补清空()
    {
        var result = TimelineOffsets.MergeObservation([0, 1_000], null, [0, 1_000, 2_000], SessionA);

        Assert.Equal([0, 1_000, 2_000], result.Merged);
        Assert.True(result.Pending.IsEmpty);
    }

    [Fact]
    public void 候补的落库格式读得回来坏了就当没有()
    {
        var a = TimelineOffsets.MergeObservation(Stored, null, Only(2, 45_000), SessionA);
        var json = a.Pending.ToJson();

        var back = TimelinePending.Parse(json, 4);
        Assert.NotNull(back);
        Assert.Equal(a.Pending.Values, back.Values);
        Assert.Equal(a.Pending.Sessions, back.Sessions);

        Assert.Equal(string.Empty, TimelinePending.Empty(4).ToJson());   // 没有候补 = 空串，与老库的默认值一样
        Assert.Null(TimelinePending.Parse(json, 5));                    // 长度对不上
        Assert.Null(TimelinePending.Parse("{坏", 4));
        Assert.Null(TimelinePending.Parse(string.Empty, 4));
    }
}

/// <summary>
/// 纠错落在库里：候补要跨进程留得住（两遍观测往往隔着好几天、好几次重启），老库要能自动补上那一列，
/// 「忘掉这首的时间轴」只删这首的时间轴。
/// </summary>
public class TimelineCorrectionStoreTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"lyricgloss-timeline-fix-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqlitePools.ReleaseCache(_path);
        try
        {
            File.Delete(_path);
        }
        catch (IOException)
        {
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public void 候补跨进程留得住第二遍来了才纠正()
    {
        using (var cache = new TranslationCache(_path))
        {
            cache.PutTimeline("FP", [0, 10_000, 20_000, 60_000]);                    // 第一遍学到的（含错值）
            cache.PutTimeline("FP", [-1, -1, 45_000, -1], session: 101);               // 第二遍：说第 2 行不对
            cache.PutTimeline("FP", [-1, -1, 45_000, -1], session: 101);               // 同一遍又落了一次库
            Assert.Equal(20_000, cache.GetTimeline("FP")![2]);
        }

        // 重启之后第三遍（另一个编号）也说是 45 秒附近。
        using (var cache = new TranslationCache(_path))
        {
            Assert.Equal(45_000, cache.GetTimelinePending("FP")!.Values[2]);

            cache.PutTimeline("FP", [-1, -1, 44_600, -1], session: 202);

            Assert.Equal(45_000, cache.GetTimeline("FP")![2]);
            Assert.Null(cache.GetTimelinePending("FP"));   // 用掉了：空串读回来就是没有
        }
    }

    [Fact]
    public void 默认的合并不纠错与原来一样只填空洞()
    {
        // lrclib 种子与所有不带编号的调用：行为与原来的 Merge 逐位相同。
        using var cache = new TranslationCache(_path);
        cache.PutTimeline("FP", [0, 10_000, 20_000, -1]);
        cache.PutTimeline("FP", [0, 10_000, 45_000, 50_000]);
        cache.PutTimeline("FP", [0, 10_000, 45_000, 50_000]);

        Assert.Equal([0, 10_000, 20_000, 50_000], cache.GetTimeline("FP"));
    }

    [Fact]
    public void 老库打开后自动补上候补列而且时间轴一条不丢()
    {
        // 造一个加这一列之前的库：timelines 只有三列。
        using (var connection = new SqliteConnection($"Data Source={_path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE timelines (
                    fingerprint TEXT NOT NULL PRIMARY KEY,
                    offsets_json TEXT NOT NULL,
                    updated_at  INTEGER NOT NULL
                );
                INSERT INTO timelines VALUES ('OLD-FP', '[0,10000,20000]', 1);
                """;
            command.ExecuteNonQuery();
        }

        using var cache = new TranslationCache(_path);
        Assert.Equal([0, 10_000, 20_000], cache.GetTimeline("OLD-FP"));
        Assert.Null(cache.GetTimelinePending("OLD-FP"));

        // 新列能用：候补写得进去、读得回来。
        cache.PutTimeline("OLD-FP", [-1, -1, 40_000], session: 7);
        Assert.Equal(40_000, cache.GetTimelinePending("OLD-FP")!.Values[2]);
        Assert.Equal(20_000, cache.GetTimeline("OLD-FP")![2]);
    }

    [Fact]
    public void 忘掉这首的时间轴只删这几份指纹的时间轴()
    {
        using var cache = new TranslationCache(_path);
        cache.PutTimeline("FP-A", [0, 10_000]);
        cache.PutTimeline("FP-A2", [0, 11_000]);
        cache.PutTimeline("FP-B", [0, 12_000]);
        cache.Put(new TranslationResult("FP-A", ["译一", "译二"], "Ollama"), "简体中文", "歌", "人");
        cache.PutArchive(new LyricArchive(
            TrackIdentity.KeyFor("歌", "人"), "FP-A", "歌", "人", "", ["one", "two"], [], 200_000,
            LyricOrigin.Observed, DateTimeOffset.UtcNow));
        var revision = cache.ArchiveRevision;

        var removed = cache.DeleteTimelines(["FP-A", "FP-A2", "FP-NONE"]);

        Assert.Equal(2, removed);
        Assert.Null(cache.GetTimeline("FP-A"));
        Assert.Null(cache.GetTimeline("FP-A2"));
        Assert.NotNull(cache.GetTimeline("FP-B"));                          // 别的歌不动
        Assert.NotNull(cache.Get("FP-A", "Ollama", "简体中文"));             // 译文不动
        Assert.Equal(1, cache.CountArchives());                              // 档案原文不动
        Assert.True(cache.ArchiveRevision > revision);                       // 离线来源要知道库变了
    }

    [Fact]
    public void 段落结构落库会让档案版本号前进()
    {
        // 离线来源现在读这张表去补时间轴。结构晚到（Apple 写缓存比我们挑档案晚）时版本号不动的话，
        // 离线来源的判重看不出库变过，一份马上就能用的档案会一直报「时间轴 0/N」直到换歌。
        using var cache = new TranslationCache(_path);
        var revision = cache.ArchiveRevision;

        cache.PutStructure(TimelineFixtures.Structure("FP", [1_000, 5_000, 9_000]));

        Assert.True(cache.ArchiveRevision > revision);
    }
}

/// <summary>
/// 学习器的两个新口子：<see cref="TimelineLearner.Unseed"/>（看不见的那段之后先播种再记）、
/// <see cref="TimelineLearner.Forget"/>（托盘「忘掉这首的时间轴」），以及每一轮的观测编号。
/// </summary>
public class TimelineLearnerSessionTests
{
    private static void Observe(TimelineLearner learner, int index, int seconds) =>
        learner.Observe(index, TimeSpan.FromSeconds(seconds), TimeSpan.Zero, afterJump: false);

    [Fact]
    public void 回到未播种之后第一次只记下标不记时刻()
    {
        // 歌词页关掉再打开：关掉之前停在第 2 行，再打开时已经唱到第 7 行。
        // 不回到未播种的话，「2 → 7」被当成一次移动，第 7 行被记成此刻开唱 —— 它其实早开唱了。
        var learner = new TimelineLearner();
        learner.Reset("FP", 10);
        Observe(learner, 1, 10);
        Observe(learner, 2, 20);

        learner.Unseed();
        Observe(learner, 7, 70);
        Observe(learner, 8, 80);

        var offsets = learner.BuildSnapshot()!;
        Assert.Equal(20_000, offsets[2]);
        Assert.Equal(-1, offsets[7]);
        Assert.Equal(80_000, offsets[8]);
    }

    [Fact]
    public void 忘掉之后这一轮学到的全清掉而且换一个编号()
    {
        var learner = new TimelineLearner();
        learner.Reset("FP", 5);
        Observe(learner, 0, 0);
        Observe(learner, 1, 10);
        Observe(learner, 2, 20);
        var before = learner.Session;

        learner.Forget();

        Assert.Equal(0, learner.ObservedCount);
        Assert.Null(learner.BuildObservation());
        Assert.NotEqual(before, learner.Session);
        Assert.Equal("FP", learner.DocFingerprint);

        // 接着听就接着学（先播种）。
        Observe(learner, 3, 30);
        Observe(learner, 4, 40);
        Assert.Equal(1, learner.ObservedCount);
    }

    [Fact]
    public void 同一份歌词的编号不变换了歌词才换()
    {
        // 编号是「两遍独立观测」的依据：同一首里重复 Reset（换宿主、重新抓到快照）不能变成「又一遍」。
        var learner = new TimelineLearner();
        learner.Reset("FP", 5);
        var session = learner.Session;

        learner.Reset("FP", 5);
        Assert.Equal(session, learner.Session);
        Assert.NotEqual(0, session);

        learner.Reset("FP-OTHER", 5);
        Assert.NotEqual(session, learner.Session);
    }

    [Fact]
    public void 交出去的观测带着这一轮的编号()
    {
        var learner = new TimelineLearner();
        learner.Reset("FP", 4);
        Observe(learner, 0, 0);
        Observe(learner, 1, 10);
        Observe(learner, 2, 20);

        var observation = learner.BuildObservation()!;
        Assert.Equal(learner.Session, observation.Session);
        Assert.Equal(learner.BuildSnapshot(), observation.Offsets);
    }
}

/// <summary>
/// 哪一拍能喂给学习器（<see cref="TimelineFeedGate"/>）。堵的是两个**确定**产出错锚点的入口：
/// 歌词页关掉再打开、歌词页刚出现还在滚动的那 1.2 秒（托管点开、用户打开、换宿主）。
/// </summary>
public class TimelineFeedGateTests
{
    private const nint Main = 0x100;
    private const nint Mini = 0x200;

    private sealed class Rig
    {
        public readonly TimelineLearner Learner = new();
        public readonly TimelineFeedGate Gate;
        public long LyricsPageOpenedMs = long.MinValue / 2;

        public Rig()
        {
            Gate = new TimelineFeedGate(Learner);
            Learner.Reset("FP", 30);
        }

        /// <summary>按控制器的顺序走一拍：宿主在就问门，门放行才观测。</summary>
        public void Tick(nint owner, long nowMs, int index, int seconds)
        {
            if (owner == 0)
            {
                Gate.Absent();
                return;
            }

            if (Gate.Admit(owner, nowMs, LyricsPageOpenedMs))
            {
                Learner.Observe(index, TimeSpan.FromSeconds(seconds), TimeSpan.Zero, afterJump: false);
            }
        }

        public long[] Offsets() => [.. Learner.BuildSnapshot() ?? Enumerable.Repeat(-1L, 30)];
    }

    [Fact]
    public void 歌词页关掉再打开滚动中判错的行与此刻那一行都不记()
    {
        var rig = new Rig();
        rig.Tick(Main, 0, 0, 0);
        rig.Tick(Main, 1_300, 1, 10);      // 稳定期过后第一拍：播种
        rig.Tick(Main, 1_500, 2, 20);      // 2 从 20 秒开唱：记
        rig.Tick(Main, 1_700, 3, 30);      // 记

        rig.Tick(0, 2_000, -1, 0);         // 歌词页关掉
        rig.Tick(0, 60_000, -1, 0);

        // 重新打开：页面还在往当前行滚，先判成第 8 行（实测见过），再到真正的第 17 行。
        rig.Tick(Main, 100_000, 8, 150);
        rig.Tick(Main, 100_300, 17, 150);
        rig.Tick(Main, 101_300, 17, 151);  // 稳定期过了：这一拍只播种
        rig.Tick(Main, 105_000, 18, 155);  // 真正看见的一次移动：记

        var offsets = rig.Offsets();
        Assert.Equal(20_000, offsets[2]);
        Assert.Equal(30_000, offsets[3]);
        Assert.Equal(-1, offsets[8]);
        Assert.Equal(-1, offsets[17]);
        Assert.Equal(155_000, offsets[18]);
    }

    [Fact]
    public void 托管替用户点开歌词页的那一秒多不采信()
    {
        // 宿主没换（托管拦下最小化、挪到屏幕外、再点开歌词页）。点开那一下之后 1.2 秒里页面在滚。
        var rig = new Rig();
        rig.Tick(Main, 0, 0, 0);
        rig.Tick(Main, 1_300, 1, 10);
        rig.Tick(Main, 1_500, 2, 20);

        rig.LyricsPageOpenedMs = 50_000;
        rig.Tick(Main, 50_100, 8, 100);
        rig.Tick(Main, 50_600, 17, 100);
        rig.Tick(Main, 51_300, 17, 101);   // 过了：播种
        rig.Tick(Main, 53_000, 18, 103);   // 记

        var offsets = rig.Offsets();
        Assert.Equal(-1, offsets[8]);
        Assert.Equal(-1, offsets[17]);
        Assert.Equal(103_000, offsets[18]);
    }

    [Fact]
    public void 主窗口与迷你播放器之间换宿主也先等稳定()
    {
        var rig = new Rig();
        rig.Tick(Main, 0, 0, 0);
        rig.Tick(Main, 1_300, 1, 10);
        rig.Tick(Main, 1_500, 2, 20);

        rig.Tick(Mini, 30_000, 5, 50);     // 换到迷你播放器：它的歌词面板刚出来
        rig.Tick(Mini, 30_400, 6, 51);
        rig.Tick(Mini, 31_300, 6, 52);     // 播种
        rig.Tick(Mini, 33_000, 7, 54);     // 记

        var offsets = rig.Offsets();
        Assert.Equal(-1, offsets[5]);
        Assert.Equal(-1, offsets[6]);
        Assert.Equal(54_000, offsets[7]);
    }

    [Fact]
    public void 一直开着的歌词页照常学()
    {
        var rig = new Rig();
        rig.Tick(Main, 0, 0, 0);
        rig.Tick(Main, 1_300, 0, 1);
        for (var i = 1; i <= 5; i++) rig.Tick(Main, 1_300 + (i * 5_000), i, i * 5);

        var offsets = rig.Offsets();
        for (var i = 1; i <= 5; i++) Assert.Equal(i * 5_000, offsets[i]);
    }
}

/// <summary>测试里造段落结构的小工具。只有毫秒，没有歌词。</summary>
internal static class TimelineFixtures
{
    public static SongStructure Structure(string fingerprint, long[] begins, TtmlTiming timing = TtmlTiming.Line)
    {
        var count = begins.Length;
        var ends = new long[count];
        for (var i = 0; i < count; i++) ends[i] = i + 1 < count ? begins[i + 1] : begins[i] + 4_000;
        return new SongStructure(fingerprint, new SongPart[count], new int[count], [.. begins], ends, timing,
            SongStructure.AppleTtmlSource);
    }
}
