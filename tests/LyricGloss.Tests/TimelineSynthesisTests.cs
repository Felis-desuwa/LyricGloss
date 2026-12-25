using System.IO;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Translation;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 离线时间轴的合成（<see cref="TimelineSynthesis.Compose"/>）：学到的优先，空洞用 Apple TTML + 偏移补。
///
/// 这里最要紧的是方向：TTML 是音频时间，学到的比它早约 1.27 秒；补上的值取错了方向，
/// 推算时就会**提前**换行 —— 硬约束 3 唯一被弯折的地方再被弯一次。错了不报错，用户只会觉得「歌词条抢拍」。
/// </summary>
public class TimelineSynthesisTests
{
    private static readonly TimelineCalibration Global = new(-1_200, 50, true);

    private static long[] None(int count) => Enumerable.Repeat(-1L, count).ToArray();

    [Fact]
    public void 一行没学到时全部按TTML加偏移补偏移往晚的一侧多留余量()
    {
        var structure = TimelineFixtures.Structure("FP", [5_000, 10_000, 15_000]);

        var composed = TimelineSynthesis.Compose(None(3), structure, 3, Global);

        var offset = Global.CenterMs + TimelineSynthesis.MarginMs;
        Assert.Equal([5_000 + offset, 10_000 + offset, 15_000 + offset], composed.Offsets);
        Assert.All(composed.Basis, b => Assert.Equal(AnchorBasis.Ttml, b));
        Assert.Equal(3, composed.FromTtml);
        Assert.Equal(0, composed.Learned);
        Assert.False(composed.SongOffset);
    }

    [Fact]
    public void 学到的锚点优先不被TTML改掉()
    {
        // 第 1 行学到的比 TTML 推出来的晚 2 秒（没到否决门槛，而且晚的一侧本来就不否决）：照用学到的。
        var structure = TimelineFixtures.Structure("FP", [5_000, 10_000, 15_000, 20_000]);
        long[] learned = [3_800, 10_800, 13_800, -1];

        var composed = TimelineSynthesis.Compose(learned, structure, 4, Global);

        Assert.Equal(3_800, composed.Offsets[0]);
        Assert.Equal(10_800, composed.Offsets[1]);
        Assert.Equal(13_800, composed.Offsets[2]);
        Assert.Equal(AnchorBasis.Learned, composed.Basis[1]);
        Assert.Equal(AnchorBasis.Ttml, composed.Basis[3]);
    }

    [Fact]
    public void 这首自己的常量比全局早时用全局的()
    {
        // 本首 −1600（三对算出来的，会抖），全局 −1200：取较晚的那个。回放里只用本首 3 对时早的行 20%，取较晚的那个是 4%。
        var structure = TimelineFixtures.Structure("FP", [5_000, 10_000, 15_000, 20_000, 25_000]);
        long[] learned = [3_400, 8_400, 13_400, -1, -1];

        var composed = TimelineSynthesis.Compose(learned, structure, 5, Global);

        Assert.True(composed.SongOffset);
        Assert.Equal(Global.CenterMs + TimelineSynthesis.MarginMs, composed.OffsetMs);
        Assert.Equal(20_000 + composed.OffsetMs, composed.Offsets[3]);
    }

    [Fact]
    public void 这首自己的常量比全局晚时用这首的lrclib播种的歌就是这样()
    {
        // lrclib 的时刻与 TTML 一样是音频时间，本首常量在 0 附近。按全局补的话，补上的行比它自己的锚点早 1.2 秒。
        var structure = TimelineFixtures.Structure("FP", [5_000, 10_000, 15_000, 20_000]);
        long[] learned = [5_000, 10_010, 14_990, -1];

        var composed = TimelineSynthesis.Compose(learned, structure, 4, Global);

        Assert.Equal(TimelineSynthesis.MarginMs, composed.OffsetMs);
        Assert.Equal(20_000 + TimelineSynthesis.MarginMs, composed.Offsets[3]);
    }

    [Fact]
    public void 补上的值必须夹在两侧学到的锚点之间否则不补()
    {
        // 第 1 行按 TTML 补出来是 13.2 秒，可第 2 行学到的是 12 秒：补了就倒挂，
        // TimelineIndex 的非递减过滤会为了迁就它剔掉一个学到的锚点。宁可留空（停在第 0 行，滞后）。
        var structure = TimelineFixtures.Structure("FP", [10_000, 14_000, 15_000]);
        long[] learned = [10_000, -1, 12_000];

        var composed = TimelineSynthesis.Compose(learned, structure, 3, new TimelineCalibration(-1_200, 50, true));

        Assert.Equal(-1, composed.Offsets[1]);
        Assert.Equal(AnchorBasis.None, composed.Basis[1]);
        Assert.Equal(0, composed.FromTtml);
    }

    [Fact]
    public void 早得离谱的学到锚点被否决晚的不否决()
    {
        // 本机实测的那一首：26 行都与 TTML 差 −1.5 秒左右，只有第 9 行早了 24 秒（落在间奏里的「下一行」），
        // 不倒挂，旧值优先让它永远留着。推算时会提前 24 秒换到那一行。
        var begins = Enumerable.Range(0, 26).Select(i => 10_000L + (i * 4_000)).ToArray();
        begins[9] = 97_600;
        for (var i = 10; i < 26; i++) begins[i] = 100_000 + ((i - 10) * 4_000);
        var learned = begins.Select(b => b - 1_500).ToArray();
        learned[9] = 72_000;                 // 早 24 秒（夹在第 8 行与第 10 行之间，不倒挂）
        learned[20] = begins[20] - 1_500 + 1_900; // 晚 1.9 秒：正常范围内的晚
        learned[21] = begins[21] - 1_500 + 3_500; // 晚 3.5 秒：晚的一侧，不否决（错在滞后那边），仍不倒挂

        var structure = TimelineFixtures.Structure("FP", begins);
        var composed = TimelineSynthesis.Compose(learned, structure, 26, Global);

        Assert.Equal(1, composed.Vetoed);
        Assert.Equal(AnchorBasis.Ttml, composed.Basis[9]);
        Assert.True(composed.Offsets[9] >= begins[9] + composed.OffsetMs);
        Assert.True(composed.Offsets[9] > 72_000 + 20_000);
        Assert.Equal(learned[21], composed.Offsets[21]);
        Assert.Equal(AnchorBasis.Learned, composed.Basis[21]);
    }

    /// <summary>
    /// 认错行的那几遍会连着记错一串（2026-12-24：一首 45 行的歌学到 35 行，22 行早了 29–50 秒）。错的占多数时中位数就是错的，
    /// 不倒挂的最长一串也是错的那串 —— 原来一个都否决不掉，推算时歌词条提前半分钟换行。
    /// </summary>
    [Fact]
    public void 错的锚点占多数时照样认得出来()
    {
        var begins = Enumerable.Range(0, 30).Select(i => 10_000L + (i * 4_000)).ToArray();
        var learned = begins.Select((b, i) => i is >= 8 and < 26 ? b - 33_000 : b - 1_300).ToArray();

        var composed = TimelineSynthesis.Compose(learned, TimelineFixtures.Structure("FP", begins), 30, Global);

        Assert.Equal(18, composed.Vetoed);
        for (var i = 0; i < 30; i++)
        {
            Assert.InRange(composed.Offsets[i], begins[i] - 1_300, begins[i]);
            Assert.Equal(i is >= 8 and < 26 ? AnchorBasis.Ttml : AnchorBasis.Learned, composed.Basis[i]);
        }

        // 补洞用的常量按剩下的对的算，不许被错的那串带偏。
        Assert.Equal(Math.Max(-1_300, Global.CenterMs) + TimelineSynthesis.MarginMs, composed.OffsetMs);
    }

    /// <summary>
    /// lrclib 播种的歌自己的常量在 0 附近，比全局晚 1.2 秒：早多少要拿它自己的常量量。拿全局的量，早 3.6 秒的那行就漏过去了。
    /// </summary>
    [Fact]
    public void 早多少按这首自己的常量量()
    {
        var begins = Enumerable.Range(0, 10).Select(i => 20_000L + (i * 5_000)).ToArray();
        var learned = begins.ToArray();
        learned[6] -= 3_600;

        var composed = TimelineSynthesis.Compose(learned, TimelineFixtures.Structure("FP", begins), 10, Global);

        Assert.Equal(1, composed.Vetoed);
        Assert.Equal(AnchorBasis.Ttml, composed.Basis[6]);
    }

    /// <summary>只学到一两行（没有自己的常量）而且是错的：拿全局的当尺子照样否决。</summary>
    [Fact]
    public void 只学到一行而且错了也否决()
    {
        var begins = Enumerable.Range(0, 10).Select(i => 20_000L + (i * 4_000)).ToArray();
        var learned = None(10);
        learned[8] = 9_000;

        var composed = TimelineSynthesis.Compose(learned, TimelineFixtures.Structure("FP", begins), 10, Global);

        Assert.Equal(1, composed.Vetoed);
        Assert.Equal(0, composed.Learned);
        Assert.True(composed.Offsets[8] > begins[8] - 1_300);
    }

    [Fact]
    public void TTML起点为零的行不补()
    {
        // 本机 193 份里 2 份第 0 行写着 0；其中一份学到的是 17 秒、下一行 TTML 是 44 秒 —— 那个 0 更像占位。
        var structure = TimelineFixtures.Structure("FP", [0, 44_000, 48_000]);

        var composed = TimelineSynthesis.Compose(None(3), structure, 3, Global);

        Assert.Equal(-1, composed.Offsets[0]);
        Assert.Equal(AnchorBasis.Ttml, composed.Basis[1]);
    }

    [Fact]
    public void 没有结构不逐行计时或行数不符时与只用学到的逐位相同()
    {
        long[] learned = [1_000, -1, 3_000, 2_000];   // 第 3 行倒挂：照旧被非递减过滤剔掉
        var expected = TimelineOffsets.KeepLongestNonDecreasing(learned);

        var none = TimelineSynthesis.Compose(learned, null, 4, Global);
        var untimed = TimelineSynthesis.Compose(learned, TimelineFixtures.Structure("FP", [1, 2, 3, 4], TtmlTiming.None), 4, Global);
        var mismatch = TimelineSynthesis.Compose(learned, TimelineFixtures.Structure("FP", [1, 2, 3]), 4, Global);

        Assert.Equal(expected, none.Offsets);
        Assert.Equal(expected, untimed.Offsets);
        Assert.Equal(expected, mismatch.Offsets);
        Assert.False(none.UsedTtml);
    }

    [Fact]
    public void TTML补上的值永远不早于TTML加全局常量加余量而且整张表非递减()
    {
        // 随机输入扫一遍这条性质。它就是「宁可晚、不可早」落在代码里的样子：
        // 本首常量只许把补上的值往后推（max），否决只许删掉早的锚点。
        var random = new Random(20261031);
        for (var round = 0; round < 500; round++)
        {
            var count = random.Next(2, 40);
            var begins = new long[count];
            var at = (long)random.Next(1, 20_000);
            for (var i = 0; i < count; i++)
            {
                at += random.Next(500, 9_000);
                begins[i] = random.Next(0, 30) == 0 ? 0 : at;
            }

            var learned = new long[count];
            for (var i = 0; i < count; i++)
            {
                learned[i] = random.Next(0, 3) == 0 ? -1 : Math.Max(0, begins[i] - 1_300 + random.Next(-6_000, 6_000));
            }

            var calibration = new TimelineCalibration(random.Next(-2_000, 300), 20, true);
            var composed = TimelineSynthesis.Compose(learned, TimelineFixtures.Structure("FP", begins), count, calibration);

            var last = long.MinValue;
            for (var i = 0; i < count; i++)
            {
                var value = composed.Offsets[i];
                if (value < 0) continue;
                Assert.True(value >= last, $"第 {round} 轮第 {i} 行倒挂");
                last = value;

                if (composed.Basis[i] == AnchorBasis.Ttml)
                {
                    Assert.True(value >= begins[i] + calibration.CenterMs + TimelineSynthesis.MarginMs,
                        $"第 {round} 轮第 {i} 行补得比 TTML + 全局 + 余量还早");
                }
            }
        }
    }
}

/// <summary>全局常量的标定（<see cref="TimelineSynthesis.Calibrate"/>）。</summary>
public class TimelineCalibrationTests
{
    /// <summary>每行起点从 100 秒开始，学到的 = TTML + shift（shift 再大也不会让学到的变成负数、被当成「没学到」）。</summary>
    private static (IReadOnlyList<long>, IReadOnlyList<long>) Song(long shift, int lines = 6)
    {
        var begins = Enumerable.Range(1, lines).Select(i => 100_000 + (i * 5_000L)).ToArray();
        return (begins.Select(b => b + shift).ToArray(), begins);
    }

    [Fact]
    public void 不到十首时用默认值()
    {
        var calibration = TimelineSynthesis.Calibrate(Enumerable.Range(0, 9).Select(_ => Song(-500)));

        Assert.False(calibration.Measured);
        Assert.Equal(TimelineSynthesis.DefaultCenterMs, calibration.CenterMs);
        Assert.Equal(9, calibration.Songs);
    }

    [Fact]
    public void 取每首中位数的四分之三分位往晚的一侧()
    {
        // 12 首：常量 −1650 … −1100，每首相差 50。中位 −1375，四分之三分位 −1237.5。
        var songs = Enumerable.Range(0, 12).Select(i => Song(-1_650 + (i * 50))).ToList();

        var calibration = TimelineSynthesis.Calibrate(songs);

        Assert.True(calibration.Measured);
        Assert.Equal(12, calibration.Songs);
        Assert.InRange(calibration.CenterMs, -1_238, -1_237);
    }

    [Fact]
    public void 对数不够的歌不参与标定()
    {
        var songs = Enumerable.Range(0, 12).Select(_ => Song(-1_200)).ToList();
        songs.Add(([-1, -1, 4_000, -1, -1, -1], Song(0).Item2));   // 只有一对

        Assert.Equal(12, TimelineSynthesis.Calibrate(songs).Songs);
    }

    [Fact]
    public void 离谱的标定结果夹回理智范围()
    {
        var calibration = TimelineSynthesis.Calibrate(Enumerable.Range(0, 12).Select(_ => Song(-60_000)));

        Assert.Equal(TimelineSynthesis.MinCenterMs, calibration.CenterMs);
    }
}

/// <summary>
/// 离线来源用上 TTML 补的时间轴（<see cref="OfflineLyricSource"/>）：开关、晚到的结构、给日志的依据。
/// </summary>
public class OfflineTtmlTimingTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"lyricgloss-offline-ttml-{Guid.NewGuid():N}.db");
    private readonly TranslationCache _cache;
    private bool _appleTiming = true;

    public OfflineTtmlTimingTests() => _cache = new TranslationCache(_path);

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
        }

        GC.SuppressFinalize(this);
    }

    private static readonly string[] Lines = ["line one", "line two", "line three", "line four"];
    private static readonly long[] Begins = [20_000, 30_000, 40_000, 50_000];

    private static TrackInfo Track() => new("Song", "Artist", "Album");

    private OfflineLyricSource NewSource() => new(_cache, () => _appleTiming);

    /// <summary>归档一份**从没学到时间轴**的原文（timelines 里没有这份指纹）。</summary>
    private void Archive(string fingerprint = "FP-A") =>
        _cache.PutArchive(new LyricArchive(
            TrackIdentity.KeyFor("Song", "Artist"), fingerprint, "Song", "Artist", "Album",
            Lines, [], 200_000, LyricOrigin.Observed, DateTimeOffset.UtcNow));

    [Fact]
    public void 没学到时间轴但TTML对得上的档案能离线显示()
    {
        Archive();
        _cache.PutStructure(TimelineFixtures.Structure("FP-A", Begins));
        var source = NewSource();

        Assert.True(source.Load(Track(), TimeSpan.FromMilliseconds(200_000)));

        // 本机没有可标定的歌：用默认常量。第 1 行在 TTML 30 秒 + 默认常量 + 余量之前不显示。
        var start = 30_000 + TimelineSynthesis.DefaultCenterMs + TimelineSynthesis.MarginMs;
        Assert.Equal(0, source.Locate(TimeSpan.FromMilliseconds(start - 1))!.Index);
        Assert.Equal(1, source.Locate(TimeSpan.FromMilliseconds(start))!.Index);

        // 进度只数学到的：用户能做的事只跟学到的有关。
        Assert.Equal(0, source.Progress.Learned);
        Assert.Equal(AnchorBasis.Ttml, source.BasisAt(1));
        Assert.Equal(4, source.Composition!.FromTtml);
    }

    [Fact]
    public void 开关关着时与原来一样不可用()
    {
        _appleTiming = false;
        Archive();
        _cache.PutStructure(TimelineFixtures.Structure("FP-A", Begins));
        var source = NewSource();

        Assert.False(source.Load(Track(), TimeSpan.FromMilliseconds(200_000)));
        Assert.Null(source.Composition);
    }

    [Fact]
    public void 拨开关同一首立刻换一份表()
    {
        // 判重的输入里要有这个开关：拨了它，同一首歌（曲目、时长、库版本都没变）该换一份表。
        Archive();
        _cache.PutStructure(TimelineFixtures.Structure("FP-A", Begins));
        var source = NewSource();

        Assert.True(source.Load(Track(), TimeSpan.FromMilliseconds(200_000)));
        _appleTiming = false;
        Assert.False(source.Load(Track(), TimeSpan.FromMilliseconds(200_000)));
        _appleTiming = true;
        Assert.True(source.Load(Track(), TimeSpan.FromMilliseconds(200_000)));
    }

    [Fact]
    public void 段落结构晚到也马上用得上()
    {
        // Apple 写缓存往往比我们挑档案晚。结构落库不让库版本前进的话，这首会一直报「时间轴 0/4」到换歌为止。
        Archive();
        var source = NewSource();
        Assert.False(source.Load(Track(), TimeSpan.FromMilliseconds(200_000)));

        _cache.PutStructure(TimelineFixtures.Structure("FP-A", Begins));

        Assert.True(source.Load(Track(), TimeSpan.FromMilliseconds(200_000)));
    }

    [Fact]
    public void 学到的锚点与TTML补的混用时依据各报各的()
    {
        Archive();
        _cache.PutTimeline("FP-A", [18_700, 28_800, -1, -1]);
        _cache.PutStructure(TimelineFixtures.Structure("FP-A", Begins));
        var source = NewSource();

        Assert.True(source.Load(Track(), TimeSpan.FromMilliseconds(200_000)));

        Assert.Equal(AnchorBasis.Learned, source.BasisAt(0));
        Assert.Equal(AnchorBasis.Learned, source.BasisAt(1));
        Assert.Equal(AnchorBasis.Ttml, source.BasisAt(2));
        Assert.Equal(2, source.Progress.Learned);
        Assert.Equal(2, source.Composition!.Learned);
        Assert.Equal(2, source.Composition.FromTtml);

        // 库里的 timelines 一个字节没动：TTML 补的值不落库，学到的一来就能替换它。
        Assert.Equal([18_700, 28_800, -1, -1], _cache.GetTimeline("FP-A"));
    }

    [Fact]
    public void 指纹不同的结构不会被拿来补()
    {
        // 采信闸是指纹逐字节相等：别的指纹（主窗口 58 行 vs 迷你播放器 57 行那种）的结构一行都不用。
        Archive();
        _cache.PutStructure(TimelineFixtures.Structure("FP-OTHER", Begins));
        var source = NewSource();

        Assert.False(source.Load(Track(), TimeSpan.FromMilliseconds(200_000)));
    }
}

/// <summary>
/// 两把尺子本身（<see cref="TimelineEvaluation"/>）。它们定下了余量与分位，也是「学错的锚点」那条的改前改后对照 ——
/// 尺子错了，量出来的数就是错的，而那些数写进了 docs/DEVELOPMENT.md 与提交信息。
/// </summary>
public class TimelineEvaluationTests
{
    private static TimelineSample Sample(long shift, int lines = 10, long jitter = 0)
    {
        var begins = Enumerable.Range(1, lines).Select(i => i * 5_000L).ToArray();
        var learned = begins.Select((b, i) => b + shift + (i % 2 == 0 ? jitter : -jitter)).ToArray();
        return new TimelineSample(learned, TimelineFixtures.Structure("FP", begins));
    }

    [Fact]
    public void 残差按早晚两侧分开数离群锚点()
    {
        var clean = Sample(-1_300);
        var bad = Sample(-1_300);
        var learned = bad.Learned.ToArray();
        learned[4] -= 4_000;                   // 早 4 秒
        learned[7] += 5_000;                   // 晚 5 秒
        var dirty = new TimelineSample(learned, bad.Structure);

        var stats = TimelineEvaluation.Residuals(
            new[] { clean, dirty }.Select(s => (s.Learned, s.Begins, (IReadOnlyList<AnchorBasis>?)null)));

        Assert.Equal(2, stats.Songs);
        Assert.Equal(1, stats.EarlyOutliers);
        Assert.Equal(1, stats.EarlyOutlierSongs);
        Assert.Equal(1, stats.LateOutliers);
        Assert.InRange(stats.MaxEarlyMs, 3_999, 4_001);
    }

    [Fact]
    public void 留一法回放里补上的行一律比真实晚时一行都不算早()
    {
        // 每首都是 −1300 整齐地平移，±100 抖动：其余各首标定出来约 −1300，补上的是 −1300 + 余量 400，
        // 每行都比真实晚 300 ~ 500 ms。
        var songs = Enumerable.Range(0, 12).Select(_ => Sample(-1_300, jitter: 100)).ToList();

        var stats = TimelineEvaluation.LeaveOneOut(songs, songs, TimelineEvaluation.HideAll);

        Assert.Equal(12, stats.Songs);
        Assert.Equal(120, stats.Compared);
        Assert.Equal(0, stats.Early);
        Assert.InRange(stats.LateP50, 300, 500);
    }

    [Fact]
    public void 留一法回放不拿这一首自己去标定()
    {
        // 正好 10 首、都是 −300（lrclib 播种的那种）。留一之后每首只剩 9 首可标定 → 不够，用默认常量 −1179，
        // 补上的比真实早 479 ms —— 每一行都算早。拿它自己也去标定的话就够 10 首、标出 −300、一行都不早：
        // 回放会把「这首自己的答案」偷偷递给它自己，量出来的早晚比运行时（这首没学到时根本没有它自己的数）乐观。
        var songs = Enumerable.Range(0, 10).Select(_ => Sample(-300)).ToList();

        var stats = TimelineEvaluation.LeaveOneOut(songs, songs, TimelineEvaluation.HideAll);

        Assert.Equal(stats.Compared, stats.Early);
        Assert.InRange(stats.EarlyP50, 478, 480);
    }
}
