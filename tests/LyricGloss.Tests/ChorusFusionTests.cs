using LyricGloss.Core.Audio;
using LyricGloss.Core.Lyrics;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 文本定种子、音频补漏。只做加法：它失败的方式应当是"少补"，不是"标错一整家"。
///
/// 每一条都在守一种"错了不会报错"的情形：换了词的副歌补不上（最主要的目标）、同和弦的主歌被当成副歌
/// （套路进行，Goto 2006 的失败形态之二）、转调的最后一遍漏掉、没听完整也硬补、补得比文本还多。
/// 全部用合成的和弦特征 —— 行只是一串抽象的和弦与时长，没有任何歌词。
/// </summary>
public class ChorusFusionTests
{
    // 和弦（MIDI）。
    internal static readonly int[] C = [60, 64, 67], G = [55, 59, 62], Am = [57, 60, 64], Em = [52, 55, 59];
    private static readonly int[] F = [53, 57, 60], Dm = [50, 53, 57], E = [52, 56, 59], Bb = [58, 62, 65];
    private static readonly int[] D = [50, 54, 57], Bm = [59, 62, 66], Eb = [51, 55, 58], Ab = [56, 60, 63];
    private static readonly int[] FsM = [54, 57, 61], CsM = [49, 52, 56], B = [59, 63, 66], Gs = [56, 59, 63];

    /// <summary>副歌：四行，每行两个和弦。</summary>
    internal static readonly SongLine[] Chorus =
    [
        new(C, G, 2600), new(Am, Em, 2400), new(F, G, 2800), new(Dm, E, 2600),
    ];

    internal static SongLine[] Verse(int variant) => variant switch
    {
        0 => [new(Eb, Bb, 3000), new(Ab, Eb, 2200), new(Bm, FsM, 3200), new(CsM, D, 2000)],
        1 => [new(Bb, Eb, 2800), new(Eb, Ab, 2500), new(FsM, Bm, 3000), new(D, CsM, 2300)],
        2 => [new(B, Gs, 2700), new(Gs, CsM, 2600), new(Ab, Bb, 2900), new(Eb, B, 2400)],
        3 => [new(D, Bm, 2500), new(Bm, Gs, 3100), new(CsM, FsM, 2200), new(B, Eb, 2800)],
        4 => [new(Gs, B, 3300), new(FsM, D, 2100), new(Bb, Ab, 2600), new(CsM, Eb, 3000)],
        _ => [new(Ab, Gs, 2400), new(Eb, CsM, 2900), new(B, FsM, 2700), new(Bm, Bb, 2300)],
    };

    internal readonly record struct SongLine(int[] ChordA, int[] ChordB, int DurationMs);

    /// <summary>一段：若干行 + 是否被文本标 + 移调 + 段后停顿。</summary>
    internal sealed record Section(SongLine[] Lines, bool Marked = false, int Transpose = 0, int GapAfterMs = 3000);

    /// <summary>
    /// 合成一首歌：开头 2 s 静音，每段后面接 3 s 间奏（每段一个不同的和弦，模拟真实歌曲里各段之后的间奏不一样）。
    /// 每行前一半是第一个和弦、后一半是第二个，每帧叠 0.3 的均匀噪声（同一个和弦两次出现的逐帧余弦约 0.9）。
    /// </summary>
    internal sealed class Song
    {
        public required ChromaFeatures Features { get; init; }

        public required long[] Starts { get; init; }

        public required bool[] Marked { get; init; }

        public required int[] SectionStart { get; init; }

        public long DurationMs { get; init; }

        public int LineCount => Starts.Length;

        public static Song Build(int seed, params Section[] sections)
        {
            var random = new Random(seed);
            var starts = new List<long>();
            var marked = new List<bool>();
            var sectionStart = new List<int>();
            var spans = new List<(long From, long To, int[] Chord, int Transpose)>();
            int[][] interludes = [[49, 53, 56], [51, 54, 58], [54, 58, 61], [56, 59, 63], [58, 61, 65], [53, 56, 60]];
            long t = 2000;
            var sectionIndex = 0;
            foreach (var section in sections)
            {
                sectionStart.Add(starts.Count);
                foreach (var line in section.Lines)
                {
                    starts.Add(t);
                    marked.Add(section.Marked);
                    var half = t + (line.DurationMs / 2);
                    spans.Add((t, half, line.ChordA, section.Transpose));
                    spans.Add((half, t + line.DurationMs, line.ChordB, section.Transpose));
                    t += line.DurationMs;
                }

                if (section.GapAfterMs > 0)
                {
                    spans.Add((t, t + section.GapAfterMs, interludes[sectionIndex % interludes.Length], 0));
                }

                t += section.GapAfterMs;
                sectionIndex++;
            }

            var duration = t;
            var features = new ChromaFeatures(ChromaFeatures.FrameAt(duration) + 1);
            Span<byte> chroma = stackalloc byte[12];
            for (var k = 0; k < features.FrameCount; k++)
            {
                var ms = ChromaFeatures.PositionMsOf(k);
                var span = spans.FirstOrDefault(s => ms >= s.From && ms < s.To);
                if (span.Chord is null)
                {
                    features.SetFrame(k, new byte[12], 20);     // 开头：听到了，是静音
                    continue;
                }

                ChromaSynth.SyntheticFrame(span.Chord, span.Transpose, 0.3, random, chroma);
                features.SetFrame(k, chroma, 180);
            }

            return new Song
            {
                Features = features,
                Starts = [.. starts],
                Marked = [.. marked],
                SectionStart = [.. sectionStart],
                DurationMs = duration,
            };
        }

        public ChorusFusionInput Input(
            IReadOnlyList<ChorusOccurrence> exact,
            IReadOnlyList<ChorusPartialOccurrence>? partial = null,
            IReadOnlyList<bool>? negatives = null) => new()
            {
                LineCount = LineCount,
                TextMarked = Marked,
                ExactOccurrences = exact,
                PartialOccurrences = partial ?? [],
                LineStartMs = Starts,
                DurationMs = DurationMs,
                Features = Features,
                NegativeLines = negatives,
            };

        public ChorusOccurrence Occurrence(int section, int length = 4) => new(SectionStart[section], length);

        public void Uncover(int fromLine, int toLineExclusive)
        {
            var from = ChromaFeatures.FrameAt(Starts[fromLine]);
            var to = toLineExclusive < LineCount ? ChromaFeatures.FrameAt(Starts[toLineExclusive]) : Features.FrameCount;
            for (var k = from; k < to; k++) Features.ClearFrame(k);
        }
    }

    /// <summary>行时长各抖 ±3%（同一副歌两次出现的行时长逐行相对误差中位 0.06，这里取更紧的一半）。</summary>
    internal static SongLine[] Jitter(SongLine[] lines, int seed)
    {
        var random = new Random(seed);
        return lines.Select(l => l with { DurationMs = (int)(l.DurationMs * (0.97 + (0.06 * random.NextDouble()))) }).ToArray();
    }

    private static SongLine[] SameChords(SongLine[] lines, params int[] durations) =>
        lines.Select((l, i) => l with { DurationMs = durations[i] }).ToArray();

    /// <summary>
    /// 典型的日系曲式：两段主歌、副歌，重复三遍；第二遍副歌换了词（文本没标），第一、三遍文本标了。
    /// 换了词的那一遍自己也在负例里，它贡献一个高分窗；负例窗有 22 个，那一个落在 P95 之外。
    /// </summary>
    internal static Section[] TypicalSong(Section secondChorus) =>
    [
        new(Verse(0)), new(Verse(1)),
        new(Chorus, Marked: true),
        new(Verse(2)), new(Verse(3)),
        secondChorus,
        new(Verse(4)), new(Verse(5)),
        new(Chorus, Marked: true),
    ];

    [Fact]
    public void 第二遍副歌换了词但和声节奏相同时补上()
    {
        var song = Song.Build(1, TypicalSong(new Section(Jitter(Chorus, 7))));
        var result = ChorusFusion.Augment(song.Input([song.Occurrence(2), song.Occurrence(8)]));

        var d = result.Diagnostics;
        Assert.Equal(ChorusFusionReason.Augmented, d.Reason);
        Assert.Equal(4, d.AugmentedLines);
        Assert.Equal(1, d.AugmentedSegments);
        Assert.Equal(0, d.Shift);
        Assert.Equal(4, d.Positives);          // 两遍精确出现 × 4 行
        Assert.Equal(5 + 17, d.Negatives);     // 没被标的行连成的 4 行窗：前两段主歌 8 行 → 5 个，中间 20 行 → 17 个
        Assert.True(d.Threshold < d.PositiveP50);

        var second = song.SectionStart[5];
        for (var i = 0; i < song.LineCount; i++)
        {
            var expected = song.Marked[i] ? ChorusLineSource.Text
                : i >= second && i < second + 4 ? ChorusLineSource.Audio
                : ChorusLineSource.None;
            Assert.Equal(expected, result.Lines[i]);
        }
    }

    [Fact]
    public void 文本已标的行一行不动()
    {
        // 只做加法：文本标的行结论永远是 Text，哪怕音频上它和种子一点都不像。
        var song = Song.Build(2, TypicalSong(new Section(Jitter(Chorus, 3))));
        var result = ChorusFusion.Augment(song.Input([song.Occurrence(2), song.Occurrence(8)]));
        for (var i = 0; i < song.LineCount; i++)
        {
            if (song.Marked[i]) Assert.Equal(ChorusLineSource.Text, result.Lines[i]);
        }
    }

    [Fact]
    public void 同和弦但节奏不同的主歌不补()
    {
        // 套路进行：一段主歌用的正是副歌那几个和弦，但行时长完全不同（逐行相对误差中位约 0.25）。
        // 音频门拦不住它（和声一模一样），能拦住它的是节奏门。
        var sameChordsVerse = new Section(SameChords(Chorus, 3400, 1900, 3300, 1800));
        var song = Song.Build(3, TypicalSong(sameChordsVerse));
        var result = ChorusFusion.Augment(song.Input([song.Occurrence(2), song.Occurrence(8)]));

        Assert.Equal(ChorusFusionReason.NothingToAdd, result.Diagnostics.Reason);
        Assert.True(result.Diagnostics.RhythmRejected >= 1);
        Assert.DoesNotContain(ChorusLineSource.Audio, result.Lines);

        // 对照：同一段、节奏改成与副歌一致，就会被补上 —— 证明上面拦住它的确实是节奏门，而不是别的什么。
        var control = Song.Build(3, TypicalSong(new Section(Jitter(Chorus, 5))));
        Assert.Equal(ChorusFusionReason.Augmented,
            ChorusFusion.Augment(control.Input([control.Occurrence(2), control.Occurrence(8)])).Diagnostics.Reason);
    }

    [Fact]
    public void 段落中间开始的行窗不补()
    {
        // 位置门：行窗起点前要有段落停顿，或紧跟在文本已标的行后面。
        // 这里换了词的副歌紧贴在一段主歌后面、中间没有停顿 —— 它和种子一样像，但位置不像段落开头。
        var song = Song.Build(4,
            new(Verse(0)), new(Verse(1)),
            new(Chorus, Marked: true),
            new(Verse(2)), new(Verse(3), GapAfterMs: 0),
            new(Jitter(Chorus, 7)),
            new(Verse(4)), new(Verse(5)),
            new(Chorus, Marked: true));
        var result = ChorusFusion.Augment(song.Input([song.Occurrence(2), song.Occurrence(8)]));

        Assert.True(result.Diagnostics.PositionRejected >= 1);
        Assert.DoesNotContain(ChorusLineSource.Audio, result.Lines);
    }

    [Fact]
    public void 升调的最后一遍副歌也补上并报出移调()
    {
        // 第一、二遍文本标了，最后一遍换了词而且升了一个全音。
        var song = Song.Build(5,
            new(Verse(0)), new(Verse(1)),
            new(Chorus, Marked: true),
            new(Verse(2)), new(Verse(3)),
            new(Chorus, Marked: true),
            new(Verse(4)), new(Verse(5)),
            new(Jitter(Chorus, 9), Transpose: 2));
        var result = ChorusFusion.Augment(song.Input([song.Occurrence(2), song.Occurrence(5)]));

        Assert.Equal(ChorusFusionReason.Augmented, result.Diagnostics.Reason);
        Assert.Equal(2, result.Diagnostics.Shift);
        var last = song.SectionStart[8];
        for (var i = last; i < last + 4; i++) Assert.Equal(ChorusLineSource.Audio, result.Lines[i]);
        Assert.Equal(2, Assert.Single(result.Diagnostics.Segments).Shift);
    }

    [Fact]
    public void 整首一套和弦时判为分不开而不是乱补()
    {
        // 每一段都是副歌那几个和弦、节奏也一样：负例和正例一样像，门限高过正例中位数 → 这首歌不补。
        var song = Song.Build(6,
            new(Jitter(Chorus, 1)), new(Jitter(Chorus, 2)),
            new(Chorus, Marked: true),
            new(Jitter(Chorus, 3)), new(Jitter(Chorus, 4)),
            new(Jitter(Chorus, 5)),
            new(Chorus, Marked: true));
        var result = ChorusFusion.Augment(song.Input([song.Occurrence(2), song.Occurrence(6)]));

        Assert.Equal(ChorusFusionReason.NotSeparable, result.Diagnostics.Reason);
        Assert.DoesNotContain(ChorusLineSource.Audio, result.Lines);
        Assert.True(result.Diagnostics.Threshold > result.Diagnostics.PositiveP50);
    }

    [Fact]
    public void 正例不够时不补()
    {
        // 两行的块只出现两遍：正例只有 2 个，没法标定"副歌对副歌"有多像。
        var song = Song.Build(7, TypicalSong(new Section(Jitter(Chorus, 7))));
        var result = ChorusFusion.Augment(song.Input([song.Occurrence(2, 2), song.Occurrence(8, 2)]));
        Assert.Equal(ChorusFusionReason.TooFewPositives, result.Diagnostics.Reason);
        Assert.Equal(2, result.Diagnostics.Positives);
        Assert.DoesNotContain(ChorusLineSource.Audio, result.Lines);
    }

    [Fact]
    public void 负例不够时不补()
    {
        var song = Song.Build(8, TypicalSong(new Section(Jitter(Chorus, 7))));
        var negatives = new bool[song.LineCount];
        for (var i = 0; i < 4; i++) negatives[i] = true;     // 只给第一段主歌当负例：连成 1 个 4 行窗 < 5
        var result = ChorusFusion.Augment(song.Input([song.Occurrence(2), song.Occurrence(8)], negatives: negatives));
        Assert.Equal(ChorusFusionReason.TooFewNegatives, result.Diagnostics.Reason);
        Assert.Equal(1, result.Diagnostics.Negatives);
        Assert.DoesNotContain(ChorusLineSource.Audio, result.Lines);
    }

    [Fact]
    public void 种子那一遍没听到时不补()
    {
        var song = Song.Build(9, TypicalSong(new Section(Jitter(Chorus, 7))));
        song.Uncover(song.SectionStart[2], song.SectionStart[2] + 4);
        song.Uncover(song.SectionStart[8], song.LineCount);

        var result = ChorusFusion.Augment(song.Input([song.Occurrence(2), song.Occurrence(8)]));
        Assert.Equal(ChorusFusionReason.SeedNotCovered, result.Diagnostics.Reason);
        Assert.True(result.Diagnostics.Coverage < 0.9);
        Assert.DoesNotContain(ChorusLineSource.Audio, result.Lines);
    }

    [Fact]
    public void 候选那一段没听到时不补()
    {
        // 没听到 = 不知道，不是"不像"也不是"像"：结论是没有可补的，而不是硬补。
        var song = Song.Build(10, TypicalSong(new Section(Jitter(Chorus, 7))));
        var second = song.SectionStart[5];
        song.Uncover(second, second + 4);

        var result = ChorusFusion.Augment(song.Input([song.Occurrence(2), song.Occurrence(8)]));
        Assert.Equal(ChorusFusionReason.NothingToAdd, result.Diagnostics.Reason);
        Assert.True(result.Diagnostics.AudioRejected >= 1);
        Assert.DoesNotContain(ChorusLineSource.Audio, result.Lines);
    }

    [Fact]
    public void 没有种子没有特征没有时间轴各报各的原因()
    {
        var song = Song.Build(11, TypicalSong(new Section(Jitter(Chorus, 7))));
        var exact = new[] { song.Occurrence(2), song.Occurrence(8) };

        Assert.Equal(ChorusFusionReason.NoSeed, ChorusFusion.Augment(song.Input([])).Diagnostics.Reason);

        var noFeatures = new ChorusFusionInput
        {
            LineCount = song.LineCount, TextMarked = song.Marked, ExactOccurrences = exact,
            LineStartMs = song.Starts, DurationMs = song.DurationMs, Features = null,
        };
        Assert.Equal(ChorusFusionReason.NoFeatures, ChorusFusion.Augment(noFeatures).Diagnostics.Reason);

        var untimed = new ChorusFusionInput
        {
            LineCount = song.LineCount, TextMarked = song.Marked, ExactOccurrences = exact,
            LineStartMs = Enumerable.Repeat(-1L, song.LineCount).ToArray(), DurationMs = song.DurationMs,
            Features = song.Features,
        };
        Assert.Equal(ChorusFusionReason.SeedNotTimed, ChorusFusion.Augment(untimed).Diagnostics.Reason);

        var mismatched = new ChorusFusionInput
        {
            LineCount = song.LineCount, TextMarked = song.Marked.Take(3).ToArray(), ExactOccurrences = exact,
            LineStartMs = song.Starts, DurationMs = song.DurationMs, Features = song.Features,
        };
        var invalid = ChorusFusion.Augment(mismatched);
        Assert.Equal(ChorusFusionReason.InvalidInput, invalid.Diagnostics.Reason);
        Assert.Equal(song.LineCount, invalid.Lines.Count);

        var unevenBlocks = song.Input([song.Occurrence(2, 4), song.Occurrence(8, 3)]);
        Assert.Equal(ChorusFusionReason.InvalidInput, ChorusFusion.Augment(unevenBlocks).Diagnostics.Reason);
    }

    [Fact]
    public void 补的行数不超过文本已标的行数()
    {
        // 文本标了 8 行；三段换了词的副歌一共 12 行 —— 最多只许补 8 行，按相似度高的先要。
        // 负例只取真正的主歌行：这条测的是护栏，不是标定。
        var song = Song.Build(12,
            new(Verse(0)), new(Chorus, Marked: true),
            new(Verse(1)), new(Jitter(Chorus, 1)),
            new(Verse(2)), new(Jitter(Chorus, 2)),
            new(Verse(3)), new(Jitter(Chorus, 3)),
            new(Verse(4)), new(Chorus, Marked: true));
        var negatives = song.Marked.Select((_, i) => song.SectionStart.Where((_, s) => s % 2 == 0).Any(s => i >= s && i < s + 4)).ToArray();
        var result = ChorusFusion.Augment(song.Input([song.Occurrence(1), song.Occurrence(9)], negatives: negatives));

        Assert.Equal(ChorusFusionReason.Augmented, result.Diagnostics.Reason);
        Assert.Equal(8, result.Diagnostics.AugmentedLines);
        Assert.Equal(2, result.Diagnostics.AugmentedSegments);
        Assert.Equal(1, result.Diagnostics.GuardRejected);
        Assert.Equal(8, result.Lines.Count(l => l == ChorusLineSource.Audio));
    }

    [Fact]
    public void 补完之后总占比不超过百分之八十五()
    {
        // 56 行里文本已标 44 行（79%），再补 4 行就是 86% —— 超过上限（与文本检测的 MaxFrac 同值），一行都不补。
        // 负例只给开头两段主歌（8 行 → 5 个窗）：这条测的是护栏，不是标定。
        var sections = new List<Section> { new(Verse(0)), new(Verse(1)) };
        for (var i = 0; i < 5; i++) sections.Add(new(Chorus, Marked: true));
        sections.Add(new(Jitter(Chorus, 4)));
        for (var i = 0; i < 6; i++) sections.Add(new(Chorus, Marked: true));
        var song = Song.Build(13, [.. sections]);
        var negatives = Enumerable.Range(0, song.LineCount).Select(i => i < 8).ToArray();
        var exact = Enumerable.Range(2, 12).Where(s => s != 7).Select(s => song.Occurrence(s)).ToArray();
        var result = ChorusFusion.Augment(song.Input(exact, negatives: negatives));

        Assert.Equal(56, song.LineCount);
        Assert.Equal(ChorusFusionReason.BlockedByGuards, result.Diagnostics.Reason);
        Assert.Equal(1, result.Diagnostics.GuardRejected);
        Assert.DoesNotContain(ChorusLineSource.Audio, result.Lines);

        // 对照：上限放宽到 0.9，同一段就补上了 —— 证明拦住它的是总占比这一道。
        var loose = ChorusFusion.Augment(song.Input(exact, negatives: negatives), new ChorusFusionOptions { MaxMarkedFraction = 0.9 });
        Assert.Equal(ChorusFusionReason.Augmented, loose.Diagnostics.Reason);
    }

    [Fact]
    public void 补出来不到三行的不补()
    {
        // 两行的块出现三遍（正例 6 个），换了词的那遍也只有两行：补出的连续段 < 3。
        var shortChorus = Chorus[..2];
        var song = Song.Build(14,
            new(Verse(0)), new(shortChorus, Marked: true),
            new(Verse(1)), new(shortChorus, Marked: true),
            new(Verse(2)), new(Jitter(shortChorus, 3)),
            new(Verse(3)), new(Verse(4)), new(Verse(5)), new(Verse(0)), new(Verse(1)),
            new(shortChorus, Marked: true));
        var result = ChorusFusion.Augment(song.Input(
            [song.Occurrence(1, 2), song.Occurrence(3, 2), song.Occurrence(11, 2)]));

        Assert.Equal(ChorusFusionReason.BlockedByGuards, result.Diagnostics.Reason);
        Assert.DoesNotContain(ChorusLineSource.Audio, result.Lines);
    }

    /// <summary>五行的副歌：第五行单独一个和弦对。</summary>
    private static readonly SongLine[] LongChorus = [.. Chorus, new(Am, G, 2500)];

    private static Section[] LongChorusSong(Section candidate) =>
    [
        new(Verse(0)), new(Verse(1)),
        new(LongChorus, Marked: true),
        new(Verse(2)), new(Verse(3)),
        candidate,
        new(Verse(4)), new(Verse(5)),
        new(LongChorus, Marked: true),
    ];

    [Fact]
    public void 五行的块允许一个内部行不像()
    {
        // 与文本检测「实行 ≥ 5 的块允许 1 个内部实行不同」同一口径。
        var altered = Jitter(LongChorus, 2);
        altered[2] = altered[2] with { ChordA = Bm, ChordB = CsM };      // 第三行换了和弦
        var song = Song.Build(15, LongChorusSong(new Section(altered)));
        var result = ChorusFusion.Augment(song.Input([song.Occurrence(2, 5), song.Occurrence(8, 5)]));

        Assert.Equal(ChorusFusionReason.Augmented, result.Diagnostics.Reason);
        Assert.Equal(5, result.Diagnostics.AugmentedLines);   // 例外那一行跟着整块一起标
    }

    [Fact]
    public void 首行不像时整块不补()
    {
        var altered = Jitter(LongChorus, 2);
        altered[0] = altered[0] with { ChordA = Bm, ChordB = CsM };
        var song = Song.Build(16, LongChorusSong(new Section(altered)));
        var result = ChorusFusion.Augment(song.Input([song.Occurrence(2, 5), song.Occurrence(8, 5)]));

        Assert.DoesNotContain(ChorusLineSource.Audio, result.Lines);
        Assert.True(result.Diagnostics.AudioRejected >= 1);
    }

    [Fact]
    public void 四行的块不许内部例外()
    {
        var altered = Jitter(Chorus, 2);
        altered[1] = altered[1] with { ChordA = Bm, ChordB = CsM };
        var song = Song.Build(17, TypicalSong(new Section(altered)));
        var result = ChorusFusion.Augment(song.Input([song.Occurrence(2), song.Occurrence(8)]));

        Assert.DoesNotContain(ChorusLineSource.Audio, result.Lines);
    }

    [Fact]
    public void 部分出现往后补全()
    {
        // 最后一遍只保留了开头两行（文本标成部分出现），后三行换了词：按种子块对应的行逐行补。
        var tail = Jitter(LongChorus, 4);
        var song = Song.Build(18,
            new(Verse(0)), new(Verse(1)),
            new(LongChorus, Marked: true),
            new(Verse(2)), new(Verse(3)),
            new(LongChorus, Marked: true),
            new(Verse(4)), new(Verse(5)),
            new(tail[..2], Marked: true, GapAfterMs: 0),
            new(tail[2..]));
        var partialStart = song.SectionStart[8];
        var result = ChorusFusion.Augment(song.Input(
            [song.Occurrence(2, 5), song.Occurrence(5, 5)],
            [new ChorusPartialOccurrence(partialStart, 2, 0)]));

        Assert.Equal(ChorusFusionReason.Augmented, result.Diagnostics.Reason);
        var segment = Assert.Single(result.Diagnostics.Segments);
        Assert.True(segment.Extension);
        Assert.Equal(partialStart + 2, segment.Start);
        Assert.Equal(3, segment.Length);
        for (var i = partialStart + 2; i < partialStart + 5; i++) Assert.Equal(ChorusLineSource.Audio, result.Lines[i]);
    }

    [Fact]
    public void 部分出现补到第一行不像就停()
    {
        // 后三行里第二行就不像了：只补出 1 行，不到 3 行，护栏拦下。
        var tail = Jitter(LongChorus, 4);
        tail[3] = tail[3] with { ChordA = Bm, ChordB = CsM };
        var song = Song.Build(19,
            new(Verse(0)), new(Verse(1)),
            new(LongChorus, Marked: true),
            new(Verse(2)), new(Verse(3)),
            new(LongChorus, Marked: true),
            new(Verse(4)), new(Verse(5)),
            new(tail[..2], Marked: true, GapAfterMs: 0),
            new(tail[2..]));
        var result = ChorusFusion.Augment(song.Input(
            [song.Occurrence(2, 5), song.Occurrence(5, 5)],
            [new ChorusPartialOccurrence(song.SectionStart[8], 2, 0)]));

        Assert.DoesNotContain(ChorusLineSource.Audio, result.Lines);
        Assert.Equal(ChorusFusionReason.BlockedByGuards, result.Diagnostics.Reason);
    }

    [Fact]
    public void 同样的输入永远给出同样的结论()
    {
        // 平局必须有确定的顺序：同一首歌两次启动标出不同的行，用户只会觉得"时灵时不灵"。
        var song = Song.Build(20, TypicalSong(new Section(Jitter(Chorus, 7))));
        var input = song.Input([song.Occurrence(2), song.Occurrence(8)]);
        var a = ChorusFusion.Augment(input);
        var b = ChorusFusion.Augment(input);

        Assert.Equal(a.Lines, b.Lines);
        Assert.Equal(a.Diagnostics with { Segments = [] }, b.Diagnostics with { Segments = [] });
        Assert.Equal(a.Diagnostics.Segments, b.Diagnostics.Segments);
    }

    [Fact]
    public void 端到端从合成音频一路补到行上()
    {
        // 真的合成一首歌的音频（44.1 kHz，和弦 + 旋律），过一遍提取器、按帧号落进特征，再融合。
        // 换了词的那一遍用不同的"音节节奏"调制旋律的包络（模拟换了词的咬字），和声不变。
        const int rate = 44_100;
        var sections = TypicalSong(new Section(Jitter(Chorus, 7)));
        var skeleton = Song.Build(21, sections);        // 只借它的行起点与标记

        var pcm = new float[(int)(skeleton.DurationMs * rate / 1000) + rate];
        var lineIndex = 0;
        for (var s = 0; s < sections.Length; s++)
        {
            var syllableHz = s == 5 ? 5.5 : 4.0;
            foreach (var line in sections[s].Lines)
            {
                var start = (int)(skeleton.Starts[lineIndex] * rate / 1000);
                var half = line.DurationMs * rate / 2000;
                ChromaSynth.AddChord(pcm, rate, line.ChordA, 0.08, start, half);
                ChromaSynth.AddChord(pcm, rate, line.ChordB, 0.08, start + half, half);

                // 旋律：和弦根音高八度，按音节节奏开关。
                var melody = new float[half * 2];
                ChromaSynth.AddNote(melody, rate, line.ChordA[0] + 12, 0.06, 0, half, harmonics: 4);
                ChromaSynth.AddNote(melody, rate, line.ChordB[0] + 12, 0.06, half, half, harmonics: 4);
                for (var i = 0; i < melody.Length && start + i < pcm.Length; i++)
                {
                    var gate = Math.Sin(2 * Math.PI * syllableHz * i / rate) > -0.3 ? 1f : 0.2f;
                    pcm[start + i] += melody[i] * gate;
                }

                lineIndex++;
            }
        }

        ChromaSynth.AddWhiteNoise(pcm, 0.002, seed: 21);
        var features = ChromaFeaturesTests.ToFeatures(ChromaExtractor.ExtractAll(pcm, rate));
        var input = new ChorusFusionInput
        {
            LineCount = skeleton.LineCount,
            TextMarked = skeleton.Marked,
            ExactOccurrences = [skeleton.Occurrence(2), skeleton.Occurrence(8)],
            LineStartMs = skeleton.Starts,
            DurationMs = skeleton.DurationMs,
            Features = features,
        };

        var result = ChorusFusion.Augment(input);
        Assert.Equal(ChorusFusionReason.Augmented, result.Diagnostics.Reason);
        var second = skeleton.SectionStart[5];
        Assert.Equal(new ChorusAugmentedSegment(second, 4, 0, result.Diagnostics.Segments[0].MeanSimilarity, false),
            Assert.Single(result.Diagnostics.Segments));
        Assert.Equal(4, result.Lines.Count(l => l == ChorusLineSource.Audio));
    }
}
