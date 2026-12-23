using LyricGloss.Core.Audio;
using LyricGloss.Core.Lyrics;
using LyricGloss.Overlay;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 一首合成的歌：ChorusFusionTests 的典型曲式（两段主歌、副歌，重复三遍，第二遍副歌换了词），
/// 配上一份**抽象记号**的原文：第一、三遍副歌的四行逐字相同，其余每一行全曲唯一（包括换了词的第二遍）。
/// 于是文本检测器恰好认出第一、三遍，音频补认该补的恰好是第二遍（第 5 段）。没有任何真实歌词。
/// </summary>
internal sealed class SyntheticChorusSong
{
    public required string[] Lines { get; init; }

    public required long[] Starts { get; init; }

    public required ChromaFeatures Features { get; init; }

    public required long DurationMs { get; init; }

    /// <summary>第 5 段（换了词的那一遍副歌）四行在 <see cref="Lines"/> 里的下标。</summary>
    public required int[] SecondChorus { get; init; }

    /// <summary>每一行属于第几段（空行记在前一段）。</summary>
    public required int[] SectionOf { get; init; }

    /// <param name="blankBetweenSections">段与段之间插一个空行（检测器压缩掉空行，补认要把结论换回原文行号）。</param>
    public static SyntheticChorusSong Build(bool blankBetweenSections = false, int seed = 1)
    {
        var sections = ChorusFusionTests.TypicalSong(new ChorusFusionTests.Section(ChorusFusionTests.Jitter(ChorusFusionTests.Chorus, 7)));
        var song = ChorusFusionTests.Song.Build(seed, sections);

        var lines = new List<string>();
        var starts = new List<long>();
        var sectionOf = new List<int>();
        var second = new List<int>();
        var source = 0;
        for (var s = 0; s < sections.Length; s++)
        {
            for (var t = 0; t < sections[s].Lines.Length; t++)
            {
                if (s == 5) second.Add(lines.Count);
                lines.Add(sections[s].Marked ? $"chorus row {t} token" : $"section {s} row {t} token");
                starts.Add(song.Starts[source++]);
                sectionOf.Add(s);
            }

            if (blankBetweenSections && s < sections.Length - 1)
            {
                lines.Add(string.Empty);
                starts.Add(-1);
                sectionOf.Add(s);
            }
        }

        return new SyntheticChorusSong
        {
            Lines = [.. lines],
            Starts = [.. starts],
            Features = song.Features,
            DurationMs = song.DurationMs,
            SecondChorus = [.. second],
            SectionOf = [.. sectionOf],
        };
    }
}

/// <summary>
/// 检测器交出块的出现、转接层把融合的结论换回原文行号。错了都不报错：出现的下标错一行，
/// 种子就对到了主歌上；换回行号错一行，补认亮在副歌前一句上。
/// </summary>
public class ChorusFusionBridgeTests
{
    [Fact]
    public void 检测器交出的块出现是非空行下标而且不改变标记()
    {
        var song = SyntheticChorusSong.Build(blankBetweenSections: true);
        var map = ChorusDetector.Detect(song.Lines);

        Assert.True(map.IsFound);
        Assert.Equal(4, map.BlockLength);

        // 两遍精确出现：非空行下标 8 与 32（每段 4 行，空行被压缩掉）。
        var exact = map.BlockOccurrences.Where(o => o.Kind == ChorusOccurrenceKind.Exact).ToArray();
        Assert.Equal([8, 32], exact.Select(o => o.Start));
        Assert.All(exact, o => Assert.Equal(4, o.Length));

        // 非空行下标 → 原文行号：第 8 个非空行是第 2 段第 0 行 = 原文第 10 行（前两段各 4 行 + 1 空行）。
        Assert.Equal(song.Lines.Length - 8, map.NonBlankIndices.Count);
        Assert.Equal(10, map.NonBlankIndices[8]);
        Assert.Equal(map.MarkedIndices(), exact.SelectMany(o => Enumerable.Range(o.Start, o.Length)).Select(c => map.NonBlankIndices[c]));
    }

    [Fact]
    public void 部分出现带着它对应块里的第几行()
    {
        // 块 = 四行 A B C D；别处只出现了后半段 C D（最后一遍只唱后半段）。补认要从 D 后面接着比，
        // 所以得知道这一次对的是块里的第 2 行起。
        string[] lines =
        [
            "row a1 x", "row a2 x", "row a3 x",
            "blk a", "blk b", "blk c", "blk d",
            "row b1 x", "row b2 x", "row b3 x",
            "blk a", "blk b", "blk c", "blk d",
            "row c1 x", "row c2 x",
            "blk c", "blk d",
            "row d1 x", "row d2 x",
        ];

        var map = ChorusDetector.Detect(lines);
        Assert.True(map.IsFound);
        var partial = Assert.Single(map.BlockOccurrences, o => o.Kind == ChorusOccurrenceKind.Partial);
        Assert.Equal(16, partial.Start);
        Assert.Equal(2, partial.Length);
        Assert.Equal(2, partial.OffsetInBlock);
    }

    [Fact]
    public void 音频补认按原文行号换回来()
    {
        var song = SyntheticChorusSong.Build(blankBetweenSections: true);
        var detected = ChorusDetector.Detect(song.Lines);
        var outcome = ChorusFusionBridge.Run(
            detected, ChorusEvaluation.Marks(detected), song.Starts, song.Features, song.DurationMs, timelineShiftMs: 0);

        Assert.Equal(string.Empty, outcome.Skip);
        Assert.Equal(ChorusFusionReason.Augmented, outcome.Fusion!.Diagnostics.Reason);
        Assert.Equal(4, outcome.AugmentedLines);

        var audio = Enumerable.Range(0, song.Lines.Length).Where(i => outcome.AudioLines[i]).ToArray();
        Assert.Equal(song.SecondChorus, audio);

        // 合起来 = 文本 ∪ 音频；空行永远不标。
        for (var i = 0; i < song.Lines.Length; i++)
        {
            Assert.Equal(detected.IsChorus(i) || outcome.AudioLines[i], outcome.Combined[i]);
            if (song.Lines[i].Length == 0) Assert.False(outcome.Combined[i]);
        }
    }

    [Fact]
    public void 材料不全时不跑而且说清楚缺哪样()
    {
        var song = SyntheticChorusSong.Build();
        var detected = ChorusDetector.Detect(song.Lines);
        var marks = ChorusEvaluation.Marks(detected);

        Assert.Equal("没有时间轴", ChorusFusionBridge.Run(detected, marks, null, song.Features, song.DurationMs).Skip);
        Assert.Equal("没有时间轴", ChorusFusionBridge.Run(detected, marks, song.Starts[..^1], song.Features, song.DurationMs).Skip);
        Assert.Equal("没有和声轮廓", ChorusFusionBridge.Run(detected, marks, song.Starts, null, song.DurationMs).Skip);

        var nothing = ChorusDetector.Detect(song.Lines.Select((_, i) => $"unique row {i} z").ToArray());
        var skipped = ChorusFusionBridge.Run(nothing, ChorusEvaluation.Marks(nothing), song.Starts, song.Features, song.DurationMs);
        Assert.Equal("文本没检出", skipped.Skip);
        Assert.All(skipped.AudioLines, Assert.False);
    }
}

/// <summary>
/// 音频补认接在副歌表的补强口子上，**影子模式**：照样跑、照样记日志，但亮不亮一点不变。
/// 这是整件事现在最要紧的一条 —— G1 还没量，补认的结论不许漏到屏幕上。
/// </summary>
public class AudioChorusAugmenterTests
{
    private const string Fingerprint = "FP-FUSION-TEST";

    private static (FusionMaterial? Material, string Why) Load(SyntheticChorusSong song, long stamp = 1) =>
        (new FusionMaterial(song.Features, stamp, song.Starts, song.DurationMs), string.Empty);

    private static bool[] Glow(BarChorusCache cache, string[] lines) =>
        Enumerable.Range(0, lines.Length)
            .Select(i => cache.IsChorus(Fingerprint, lines.Length, lines, static l => l, i, "测试"))
            .ToArray();

    [Fact]
    public void 影子模式下亮不亮与没有补认时逐行相同()
    {
        // 这条测的是**出厂配置**：不传 applyToDisplay，与控制器（LyricsOverlayController.Bar.cs）构造补认器走同一个默认值
        // ChorusFusion.ApplyToDisplay。原来这里显式传 false，常量或构造函数默认值被改成 true 时它照样绿。
        // G1 过闸、把那个常量翻成 true 的时候这条会红 —— 那时连同 G1 量到的数字一起改它（改成显式传 false），不要只改常量。
        Assert.False(ChorusFusion.ApplyToDisplay, "G1 还没量过，补认的结论不许漏到屏幕上");

        var song = SyntheticChorusSong.Build();
        var logs = new List<string>();
        using var augmenter = new AudioChorusAugmenter(
            () => true, (_, _) => Load(song), run: work => work(), log: logs.Add);

        var plain = Glow(new BarChorusCache(log: _ => { }), song.Lines);
        var shadowCache = new BarChorusCache(log: _ => { }, augmenter: augmenter);
        var first = Glow(shadowCache, song.Lines);
        var second = Glow(shadowCache, song.Lines);     // 补认已经跑完、结论已经有了

        Assert.Equal(plain, first);
        Assert.Equal(plain, second);
        Assert.All(song.SecondChorus, i => Assert.False(second[i]));

        // 它确实跑了、确实补出了那四行 —— 只是没漏到亮不亮上。
        var line = Assert.Single(logs, l => l.Contains("音频补认(影子)"));
        Assert.Contains("补 4 行 / 1 段", line);
        Assert.Contains("原因=Augmented", line);
        Assert.Equal(0, augmenter.StampFor(Fingerprint));
    }

    [Fact]
    public void 对照组生效模式下换了词的副歌会亮()
    {
        // 上一条的对照：同样的材料、同样的算法，把常量翻过来就亮。没有这一条，上一条可能只是「补认根本没补出东西」。
        var song = SyntheticChorusSong.Build();
        using var augmenter = new AudioChorusAugmenter(
            () => true, (_, _) => Load(song), run: work => work(), log: _ => { }, applyToDisplay: true);
        var cache = new BarChorusCache(log: _ => { }, augmenter: augmenter);

        Glow(cache, song.Lines);
        var glow = Glow(cache, song.Lines);

        Assert.All(song.SecondChorus, i => Assert.True(glow[i]));
        Assert.True(augmenter.StampFor(Fingerprint) > 0);
    }

    [Fact]
    public void 学习关着时不跑也不读库()
    {
        var song = SyntheticChorusSong.Build();
        var loads = 0;
        using var augmenter = new AudioChorusAugmenter(
            () => false, (_, _) => { loads++; return Load(song); }, run: work => work(), log: _ => { });

        Glow(new BarChorusCache(log: _ => { }, augmenter: augmenter), song.Lines);
        Assert.Equal(0, loads);
    }

    [Fact]
    public void 同一版输入只跑一次换了特征版本才重跑()
    {
        // 每次播放、每个指纹都会问一遍；特征与时间轴没变就不重复跑、不重复记。
        var song = SyntheticChorusSong.Build();
        var logs = new List<string>();
        var stamp = 1L;
        using var augmenter = new AudioChorusAugmenter(
            () => true, (_, _) => Load(song, stamp), run: work => work(), log: logs.Add, applyToDisplay: false);
        var cache = new BarChorusCache(log: _ => { }, augmenter: augmenter);

        Glow(cache, song.Lines);
        cache.Clear();
        Glow(cache, song.Lines);
        Assert.Single(logs, l => l.Contains("补 "));

        stamp = 2;                                          // 又听完一遍，库里那份合并过了
        cache.Clear();
        Glow(cache, song.Lines);
        Assert.Equal(2, logs.Count(l => l.Contains("补 ")));
    }

    [Fact]
    public void 材料不全时同一个原因只记一次()
    {
        var logs = new List<string>();
        using var augmenter = new AudioChorusAugmenter(
            () => true, (_, _) => (null, "没有时间轴"), run: work => work(), log: logs.Add);
        var song = SyntheticChorusSong.Build();
        var cache = new BarChorusCache(log: _ => { }, augmenter: augmenter);

        Glow(cache, song.Lines);
        cache.Clear();
        Glow(cache, song.Lines);

        Assert.Single(logs, l => l.Contains("跳过：没有时间轴"));
    }

    [Fact]
    public void 日志里没有一个字的原文()
    {
        // Log 从不写歌词（docs/DEVELOPMENT.md）。合成原文里每一行都带着 "token"，日志里一次都不许出现。
        var song = SyntheticChorusSong.Build();
        var logs = new List<string>();
        using var augmenter = new AudioChorusAugmenter(
            () => true, (_, _) => Load(song), run: work => work(), log: logs.Add, applyToDisplay: false);
        Glow(new BarChorusCache(log: logs.Add, augmenter: augmenter), song.Lines);

        Assert.NotEmpty(logs);
        Assert.DoesNotContain(logs, l => l.Contains("token", StringComparison.Ordinal) || l.Contains("row", StringComparison.Ordinal));
    }
}

/// <summary>
/// 离线评估（<c>--chorus-eval</c> 的「和声轮廓」一节）用的纯函数。行段的切法必须与融合一致，
/// 否则评估量的和运行时看到的不是同一个东西。
/// </summary>
public class AudioChorusEvaluationTests
{
    [Fact]
    public void 行段与融合同一套切法()
    {
        // 行段 = [起点 + 100 ms, min(下一行起点, 起点 + 中位行距) − 100 ms)；后面是长间奏（> 3 倍中位行距）的行不用。
        long[] starts = [1000, 4000, 7000, 10_000, 30_000];
        var segments = AudioChorusEvaluation.LineSegments(starts, 33_000)!;

        Assert.Equal((11, 28), segments[0]);             // 1100 ms → 帧 11；3900 ms → 帧 39
        Assert.Equal(0, segments[3].Count);              // 10 s → 30 s 是 20 s 的间奏：不用
        Assert.Equal((301, 28), segments[4]);            // 最后一行拿时长当下一行起点，也截到一个中位行距
        Assert.Null(AudioChorusEvaluation.LineSegments([-1, -1, -1], 10_000));
    }

    [Fact]
    public void 可分性里副歌对副歌高于副歌对主歌而且认得出换了词的()
    {
        var song = SyntheticChorusSong.Build();
        var parts = song.SectionOf.Select(s => s is 2 or 5 or 8 ? SongPart.Chorus : SongPart.Verse).ToArray();
        var gold = new SongStructure("FP", parts, song.SectionOf, new long[parts.Length], new long[parts.Length],
            TtmlTiming.Line, SongStructure.AppleTtmlSource);

        var sample = new SeparabilitySample();
        AudioChorusEvaluation.CollectSeparability(song.Features, gold, song.Lines, song.Starts, song.DurationMs, sample);

        Assert.Equal(1, sample.Songs);
        Assert.Equal(12, sample.Positives.Count);        // 三遍副歌两两配对 × 4 行
        Assert.Equal(8, sample.ChangedWords.Count);      // 其中牵涉换了词的第二遍的 8 对
        Assert.Equal(12 * 24, sample.Negatives.Count);   // 12 个副歌行 × 24 个主歌行
        Assert.True(sample.AucNoShift > 0.95, $"AUC {sample.AucNoShift:F3}");
        Assert.True(sample.AucChangedWordsNoShift > 0.95, $"AUC {sample.AucChangedWordsNoShift:F3}");

        // 「逐对取最好移调」的负例被 12 次机会抬高 —— 这正是评估要两种口径都报的原因。它不会比不移调更好分。
        Assert.True(sample.Auc <= sample.AucNoShift + 1e-9, $"逐对取最好 {sample.Auc:F3} vs 不移调 {sample.AucNoShift:F3}");
    }

    [Fact]
    public void G1闸三条同时成立才过()
    {
        Assert.True(AudioChorusEvaluation.PassesG1(15, 90, 10, 0.50, 0.66));
        Assert.False(AudioChorusEvaluation.PassesG1(14, 90, 10, 0.50, 0.66));   // 歌不够
        Assert.False(AudioChorusEvaluation.PassesG1(15, 89, 11, 0.50, 0.66));   // 补标精确率 89%
        Assert.False(AudioChorusEvaluation.PassesG1(15, 90, 10, 0.50, 0.64));   // 召回只 +14 个点
        Assert.False(AudioChorusEvaluation.PassesG1(15, 0, 0, 0.50, 0.66));     // 一行都没补
    }
}
