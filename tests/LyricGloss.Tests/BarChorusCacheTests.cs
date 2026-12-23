using System.Runtime;
using System.Runtime.CompilerServices;
using LyricGloss.Core.Lyrics;
using LyricGloss.Overlay;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 歌词条的副歌表缓存（<see cref="BarChorusCache"/>）。
///
/// 错了都不报错：命中时还去取文本 / 重算，是 UI 线程上每 50–250ms 一次的白活；
/// 只存一条，托管刚点开歌词页那 1.2 秒里实时与档案两个指纹来回重算；
/// 只认指纹不认行数，指纹碰撞、库被手改时亮的就是别的句子；日志里混进一个字的歌词就违反了硬规矩。
/// </summary>
public class BarChorusCacheTests
{
    /// <summary>一首有副歌的歌（抽象记号，不是真歌词）：hook 1–4 出现三次。</summary>
    private static string[] Song(string tag = "")
    {
        List<string> lines = [];
        void Add(string prefix, int n)
        {
            for (var i = 1; i <= n; i++) lines.Add($"{prefix}{tag} {i}");
        }

        Add("verse a", 4);
        Add("hook", 4);
        Add("verse b", 4);
        Add("hook", 4);
        Add("verse c", 3);
        Add("hook", 4);
        Add("verse d", 2);
        return [.. lines];
    }

    private sealed class Counting
    {
        public int Detections;
        public int TextFetches;
        public List<string> Logs { get; } = [];

        public BarChorusCache Create() => new(
            lines =>
            {
                Detections++;
                return ChorusDetector.Detect(lines);
            },
            Logs.Add);

        public IReadOnlyList<string> Fetch(string[] lines)
        {
            TextFetches++;
            return lines;
        }
    }

    [Fact]
    public void 同一个指纹只算一次()
    {
        var counting = new Counting();
        var cache = counting.Create();
        var song = Song();

        for (var i = 0; i < 100; i++)
        {
            cache.IsChorus("FP-A", song.Length, song, counting.Fetch, 4, "实时");
        }

        Assert.Equal(1, counting.Detections);
        Assert.Equal(1, counting.TextFetches);   // 命中时连文本都不取
        Assert.Single(counting.Logs);            // 每个指纹只记一行
        Assert.True(cache.IsChorus("FP-A", song.Length, song, counting.Fetch, 4, "实时"));
        Assert.False(cache.IsChorus("FP-A", song.Length, song, counting.Fetch, 0, "实时"));
    }

    /// <summary>
    /// 实时（快照，<c>ToTextArray</c> 取文本）与推算（档案，直接是 IReadOnlyList）同一个指纹共用一份：
    /// 档案的原文与指纹就是归档那一刻快照的，两条链路上行文本逐字相同。
    /// </summary>
    [Fact]
    public void 实时与档案同一指纹共用一份()
    {
        var counting = new Counting();
        var cache = counting.Create();
        var song = Song();
        IReadOnlyList<string> archive = song.ToList();

        Assert.True(cache.IsChorus("FP-A", song.Length, song, counting.Fetch, 4, "实时"));
        Assert.True(cache.IsChorus("FP-A", archive.Count, archive, static s => s, 4, "档案"));

        Assert.Equal(1, counting.Detections);
    }

    [Fact]
    public void 换歌清空之后重算()
    {
        var counting = new Counting();
        var cache = counting.Create();
        var song = Song();

        cache.IsChorus("FP-A", song.Length, song, counting.Fetch, 4, "实时");
        cache.Clear();
        Assert.Equal(0, cache.Count);
        cache.IsChorus("FP-A", song.Length, song, counting.Fetch, 4, "实时");

        Assert.Equal(2, counting.Detections);
    }

    /// <summary>
    /// 键是 (指纹, 行数)：同一个指纹报出不同的行数（碰撞 / 库被手改）算另一份；
    /// 取回来的文本行数与报的对不上时不认、不缓存 —— 宁可不亮，也不亮错行。
    /// </summary>
    [Fact]
    public void 行数对不上时不认()
    {
        var counting = new Counting();
        var cache = counting.Create();
        var song = Song();

        cache.IsChorus("FP-A", song.Length, song, counting.Fetch, 4, "实时");
        Assert.False(cache.IsChorus("FP-A", song.Length + 1, song, counting.Fetch, 4, "实时"));
        Assert.Equal(1, counting.Detections);   // 文本 25 行、报的 26 行：没判，也没缓存
        Assert.Equal(1, cache.Count);

        Assert.False(cache.IsChorus("FP-A", song.Length + 1, song, counting.Fetch, 4, "实时"));
        Assert.Equal(3, counting.TextFetches);  // 没缓存，所以每次都会再取

        // 越界与空指纹：不判不记。
        Assert.False(cache.IsChorus("FP-A", song.Length, song, counting.Fetch, -1, "实时"));
        Assert.False(cache.IsChorus("FP-A", song.Length, song, counting.Fetch, song.Length, "实时"));
        Assert.False(cache.IsChorus(string.Empty, song.Length, song, counting.Fetch, 4, "实时"));
        Assert.Equal(1, counting.Detections);
    }

    /// <summary>
    /// 主窗口（58 行）+ 迷你播放器（57 行）+ 档案：同时活着的几份都留得住（容量 4），
    /// 第五份进来挤掉**最久没用**的那一份 —— 不是最早插进来的那一份。
    ///
    /// 三轮都按 FP-0..FP-3 的同一顺序访问的话，按最近使用排与按插入顺序排完全一样，
    /// 删掉「命中时移到队首」退化成先进先出，这条照样绿。所以插第五份之前先用一次 FP-0：
    /// 最近使用的话被挤掉的是 FP-1，先进先出的话被挤掉的仍是 FP-0。
    /// （退化成先进先出的后果是最早插入、却每拍都在用的那份被挤掉之后要重算一次，不是每拍都重算。）
    /// </summary>
    [Fact]
    public void 几份指纹同时活着时各算一次()
    {
        var counting = new Counting();
        var cache = counting.Create();
        var songs = Enumerable.Range(0, 4).Select(i => Song("x" + i)).ToArray();

        for (var round = 0; round < 3; round++)
        {
            for (var i = 0; i < 4; i++) cache.IsChorus("FP-" + i, songs[i].Length, songs[i], counting.Fetch, 4, "实时");
        }

        Assert.Equal(4, counting.Detections);

        // 插第五份之前先用一次 FP-0：它就不是最久没用的了，该被挤掉的是 FP-1。
        cache.IsChorus("FP-0", songs[0].Length, songs[0], counting.Fetch, 4, "实时");
        Assert.Equal(4, counting.Detections);

        var fifth = Song("x4");
        cache.IsChorus("FP-4", fifth.Length, fifth, counting.Fetch, 4, "实时");
        Assert.Equal(5, counting.Detections);

        cache.IsChorus("FP-0", songs[0].Length, songs[0], counting.Fetch, 4, "实时");
        Assert.Equal(5, counting.Detections);   // 刚用过，还在（先进先出的话它已经被挤掉，这里会红）
        cache.IsChorus("FP-3", songs[3].Length, songs[3], counting.Fetch, 4, "实时");
        Assert.Equal(5, counting.Detections);
        cache.IsChorus("FP-1", songs[1].Length, songs[1], counting.Fetch, 4, "实时");
        Assert.Equal(6, counting.Detections);   // 最久没用的那份被挤掉了，重算
        Assert.Equal(BarChorusCache.Capacity, cache.Count);
    }

    /// <summary>
    /// 命中时零分配：实时链路每 50–200ms 一拍、全在 UI 线程上。调用方写 static lambda、
    /// 状态参数单独传，缓存里只做字符串比较与数组下标。
    /// </summary>
    [Fact]
    public void 命中时不分配()
    {
        var cache = new BarChorusCache(log: _ => { });
        var song = Song();
        cache.IsChorus("FP-A", song.Length, song, static s => s, 4, "实时");
        cache.IsChorus("FP-B", song.Length, song, static s => s, 4, "实时");

        // 一万次命中。按次分配的话哪怕一个闭包（24 字节起）也是 240KB。
        // 量法（预热、为什么单独成方法、为什么取三轮里最少的）见 MeasureHits；实测 0 字节，1KB 的门槛只是余量。
        var rounds = MeasureHits(() => HitAlternating(cache, song));
        Assert.True(rounds.Min(r => r.Bytes) < 1024, Describe(rounds));
    }

    /// <summary>一万次命中，FP-A / FP-B 交替（最近使用那一格来回挪）。为什么要标 AggressiveOptimization 见 <see cref="MeasureHits"/>。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void HitAlternating(BarChorusCache cache, string[] song)
    {
        for (var i = 0; i < 10_000; i++)
        {
            cache.IsChorus(i % 2 == 0 ? "FP-A" : "FP-B", song.Length, song, static s => s, i % 25, "实时");
        }
    }

    /// <summary>
    /// 同一段一万次命中先整跑一遍预热，再连跑三轮，每轮量这条线程分配了多少字节；顺带数每轮里
    /// 本线程编译了几个方法，只放进失败信息 —— 哪天再红，先看它是不是 0。
    ///
    /// **预热与测量必须跑同一个方法，而且那个方法要标 <see cref="MethodImplOptions.AggressiveOptimization"/>。**
    /// 原来测量的循环直接写在测试方法里：测试方法只调一次，一直跑在 tier0 上，循环里带着 OSR 补丁点。
    /// 实测 2026-09-30（JIT 事件按线程过滤，单跑 6 遍 6 遍一样）：量的那一万次里第 9997 次，
    /// 本线程当场把测试方法自己编成 OSR 版本（OptimizedTier1OSR）。单跑时这一下不分配；
    /// 整套并行跑时常常分配（量到 1312–8136 字节，是编译时在本线程上顺手建的对象，
    /// 多少取决于别的线程已经加载过什么），门槛 1KB，于是约十遍红一遍。带着线程 JIT 计数的探针
    /// 在整套里抓到的每一次尖峰，都与「本线程刚编译过」同时出现。
    /// 标了 AggressiveOptimization 的方法第一次调用就直接编成优化代码，不经 tier0、没有补丁点；
    /// 它调的那几个方法在预热那一遍里已经编过，之后的分层升级在后台线程上编，不记在这条线程头上。
    /// 原来注释说的「0–64 字节一次性杂项」也不是分层编译的簿记，而是测量循环里那个 static lambda
    /// 是另一处调用点，它的委托缓存在测量期间才第一次建（64 字节）；现在它在预热那一遍就建好了。
    /// 只把原来那 2000 次预热加长到两万次也能躲开（实测 OSR 改在预热循环里编，编出来的 OSR 版本
    /// 连带把后面的测量循环一起编成了优化代码），但那靠的是运行时「循环跑约一万次才编 OSR」这个默认阈值；
    /// AggressiveOptimization 根本不经 tier0，跟那个数无关。
    ///
    /// **断言取三轮里最少的那一轮。** 换成上面这种量法之后还剩一种尖峰：整套并行跑时三十遍里一遍，
    /// 量到 1552 字节，本线程一个方法都没编。按线程抓运行时事件的探针在整套里又抓到两次（5800 / 7536 字节），
    /// 那两窗里没有编译、没有类型加载、没有异常；单跑、或者从第一次调用起连着量 3 秒
    /// （罩住这几个方法整个分层升级过程，单跑与整套里各跑了几遍），一次都没出现 —— 源头没抓到，
    /// 只知道是运行时在并行负载下偶发的一次性动作。按次分配是每一轮都有的（每轮都 ≥ 240KB），
    /// 一次性的杂项撞不上三轮，所以取最少那轮既没有放宽 1KB 的门槛，也漏不掉按次分配；三轮的数都进失败信息。
    /// 这条做过变异检查：命中路径上每次 new 一个对象，三轮都是 240000 字节，两条测试都红。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static (long Bytes, long Jitted)[] MeasureHits(Action hits)
    {
        hits();

        var rounds = new (long Bytes, long Jitted)[3];
        for (var i = 0; i < rounds.Length; i++)
        {
            var jitted = JitInfo.GetCompiledMethodCount(currentThread: true);
            var before = GC.GetAllocatedBytesForCurrentThread();
            hits();
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            rounds[i] = (bytes, JitInfo.GetCompiledMethodCount(currentThread: true) - jitted);
        }

        return rounds;
    }

    private static string Describe((long Bytes, long Jitted)[] rounds) =>
        "一万次命中，三轮各分配了 " + string.Join(" / ", rounds.Select(r => $"{r.Bytes} 字节（本线程编译 {r.Jitted} 个方法）"));

    /// <summary>日志一行一个指纹，**只有数字**：一个字的歌词都不许进日志（docs/DEVELOPMENT.md 硬规矩）。</summary>
    [Fact]
    public void 日志只记数字不记歌词()
    {
        var counting = new Counting();
        var cache = counting.Create();
        var song = Song("secretword");

        cache.IsChorus("0123456789ABCDEF", song.Length, song, counting.Fetch, 4, "档案");

        var line = Assert.Single(counting.Logs);
        Assert.DoesNotContain("secretword", line);
        Assert.DoesNotContain("hook", line);
        Assert.DoesNotContain("verse", line);
        Assert.StartsWith("[歌词条] 副歌 指纹=01234567 行数=25 ", line);
        Assert.Contains("原因=Found", line);
        Assert.Contains("来源=档案", line);
        Assert.Contains("标记=12", line);
        Assert.EndsWith("依据=文本", line);
    }

    /// <summary>
    /// 同一首歌的 Apple 段落结构：hook 那几段标 Chorus，其余标 Verse。行数与 <see cref="Song"/> 一致。
    /// 故意只把**第二遍** hook 标成 Chorus（第一、三遍标 Bridge），这样按标注与按文本的结果一眼能分开。
    /// </summary>
    private static SongStructure LabeledStructure(string fingerprint, string[] song)
    {
        var parts = new SongPart[song.Length];
        var sections = new int[song.Length];
        var section = -1;
        string? previous = null;
        for (var i = 0; i < song.Length; i++)
        {
            var kind = song[i].Split(' ')[0] + (song[i].StartsWith("verse") ? song[i].Split(' ')[1] : string.Empty);
            if (kind != previous) section++;
            previous = kind;
            sections[i] = section;
            parts[i] = song[i].StartsWith("hook") ? (section == 3 ? SongPart.Chorus : SongPart.Bridge) : SongPart.Verse;
        }

        return new SongStructure(fingerprint, parts, sections, new long[song.Length], new long[song.Length],
            TtmlTiming.Line, SongStructure.AppleTtmlSource);
    }

    /// <summary>
    /// 结构晚到：歌词页一开快照就到了，Apple 的 TTML 要过一会儿才从缓存里读出来。键里带着结构版本，
    /// 同一个指纹会按新依据重算一次 —— 不带的话，这首歌会一直抱着那张先算出来的纯文本表，直到换歌。
    /// 之后设置关掉（结构变回「没有」）也要退回文本，而不是继续按标注亮。
    /// </summary>
    [Fact]
    public void 结构晚到时同一个指纹按新依据重算()
    {
        var counting = new Counting();
        var cache = counting.Create();
        var song = Song();
        var structure = LabeledStructure("FP-A", song);

        Assert.True(cache.IsChorus("FP-A", song.Length, StructureLookup.None, song, counting.Fetch, 4, "实时"));
        Assert.Equal(ChorusBasis.Text, cache.BasisOf("FP-A", song.Length));

        var arrived = new StructureLookup(structure, 1);
        Assert.False(cache.IsChorus("FP-A", song.Length, arrived, song, counting.Fetch, 4, "实时"));    // 第一遍 hook 标的是 Bridge
        Assert.True(cache.IsChorus("FP-A", song.Length, arrived, song, counting.Fetch, 12, "实时"));    // 第二遍 hook 是 Chorus
        Assert.Equal(ChorusBasis.AppleLabels, cache.BasisOf("FP-A", song.Length));
        Assert.Equal(1, cache.Count);   // 换掉了旧的那条，不是多存一条

        // 同一个版本再问：命中，不重算。
        cache.IsChorus("FP-A", song.Length, arrived, song, counting.Fetch, 13, "实时");
        Assert.Equal(1, counting.Detections);   // 文本检测器只在最开始跑过一次（有标注时不跑）
        Assert.Equal(2, counting.TextFetches);

        // 设置关掉：没有结构了，退回文本。
        Assert.True(cache.IsChorus("FP-A", song.Length, StructureLookup.None, song, counting.Fetch, 4, "实时"));
        Assert.Equal(ChorusBasis.Text, cache.BasisOf("FP-A", song.Length));

        Assert.Equal(3, counting.Logs.Count);
        Assert.EndsWith("依据=文本", counting.Logs[0]);
        Assert.EndsWith("依据=苹果标注", counting.Logs[1]);
        Assert.EndsWith("依据=文本", counting.Logs[2]);
    }

    /// <summary>结构的行数与键对不上：当没有结构（AppleStructureSource 核过一遍，这里是第二道），不按它亮。</summary>
    [Fact]
    public void 结构行数对不上时不按它亮()
    {
        var counting = new Counting();
        var cache = counting.Create();
        var song = Song();
        var structure = LabeledStructure("FP-A", [.. song, "hook 9"]);

        Assert.True(cache.IsChorus("FP-A", song.Length, new StructureLookup(structure, 5), song, counting.Fetch, 4, "实时"));
        Assert.Equal(ChorusBasis.Text, cache.BasisOf("FP-A", song.Length));
    }

    private sealed class StampedAugmenter : IChorusAugmenter
    {
        public long Stamp;
        public int Calls;

        public long StampFor(string fingerprint) => Stamp;

        public bool[]? Augment(in ChorusAugmentInput input)
        {
            Calls++;
            return null;
        }
    }

    /// <summary>补强的依据（音频边听边学）变了也要重算：键里带着补强版本。版本不变时命中，不再调补强。</summary>
    [Fact]
    public void 补强版本变了也重算()
    {
        var augmenter = new StampedAugmenter();
        var cache = new BarChorusCache(log: _ => { }, augmenter: augmenter);
        var song = Song();

        cache.IsChorus("FP-A", song.Length, song, static s => s, 4, "实时");
        cache.IsChorus("FP-A", song.Length, song, static s => s, 4, "实时");
        Assert.Equal(1, augmenter.Calls);

        augmenter.Stamp = 1;
        cache.IsChorus("FP-A", song.Length, song, static s => s, 4, "实时");
        Assert.Equal(2, augmenter.Calls);
    }

    /// <summary>带着结构查、命中时照样零分配（StructureLookup 是值类型，版本比较是两个 long）。</summary>
    [Fact]
    public void 带结构命中时也不分配()
    {
        var cache = new BarChorusCache(log: _ => { });
        var song = Song();
        var lookup = new StructureLookup(LabeledStructure("FP-A", song), 3);
        cache.IsChorus("FP-A", song.Length, lookup, song, static s => s, 4, "实时");

        var rounds = MeasureHits(() => HitWithStructure(cache, song, lookup));
        Assert.True(rounds.Min(r => r.Bytes) < 1024, Describe(rounds));
    }

    /// <summary>同 <see cref="HitAlternating"/>：为什么要标 AggressiveOptimization 见 <see cref="MeasureHits"/>。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void HitWithStructure(BarChorusCache cache, string[] song, StructureLookup lookup)
    {
        for (var i = 0; i < 10_000; i++) cache.IsChorus("FP-A", song.Length, lookup, song, static s => s, i % 25, "实时");
    }
}
