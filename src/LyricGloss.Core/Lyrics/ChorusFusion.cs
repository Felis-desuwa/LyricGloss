using LyricGloss.Core.Audio;

namespace LyricGloss.Core.Lyrics;

/// <summary>
/// 「文本定种子、音频按种子去找」：在文本检测的结论上，用听过一遍记下的音级特征补标
/// **换了词的那几遍副歌**。纯函数、确定性（同样的输入永远给出同样的结论）。
///
/// 为什么是种子式，而不是让音频自己挑哪一段是副歌：纯音频方法最难的一步是「几组重复里哪一组是副歌」，
/// 文献里的失败主要出在这里（Goto 2006：副歌没比别的段重复得更多、整首伴奏都差不多）；
/// 不训练的重复法按全部副歌帧算 F1 只有 0.27–0.53（Wang 2021）。文本检测器已经回答了这一步，
/// 剩下的只是「这段音乐在别处还出现在哪」—— 成熟的段内匹配。
///
/// 只做**加法**：文本已标的行一行不动；音频只能在种子块的**同长度行窗**上补，而且必须同时过
/// 节奏门、位置门、音频门，再过三道护栏。它失败的方式是「少补」，不是「标错一整家」。
///
/// 门限**按歌自标定**：文本同文的行对是正例，不是副歌的行窗对种子是负例，门限取在两组之间。
/// 这样绕开了环回增益、均衡器、录音风格造成的全局尺度问题 —— 每首歌只跟自己比。
///
/// 流程与参数照 loopback-hybrid 调研报告 §6.3。与伪代码不同的四处：标定按整块移调（见 Augment 里
/// 「按歌自标定」的注释，合成测试量出来的）、<see cref="ChorusFusionOptions.SeedMinCoverage"/>、
/// <see cref="ChorusFusionOptions.InteriorExceptionMinLength"/>、<see cref="ChorusFusionOptions.MaxSegmentFactor"/>。
/// </summary>
public static class ChorusFusion
{
    /// <summary>
    /// 音频补认的结论要不要真的改变歌词条上亮不亮。**现在是 false：影子模式** ——
    /// 运行时照样跑、照样记日志（「[副歌] 音频补认(影子) …」），但 <c>IsChorus</c> 返回的仍是文本 / Apple 标注的结论。
    ///
    /// 理由：G1 那道闸还没量。闸是综合报告里定的（synthesis.md §3 推荐 2）：在至少 15 首既有整曲和声轮廓、
    /// 又有 Apple Chorus 标注的歌上，补标的精确率 ≥ 90%；在文本已检出的歌上，Apple 副歌行的召回绝对值提高 ≥ 15 个点。
    /// 这之前的全部数字来自合成信号（ChorusFusionTests），真实歌曲里「整首一套和弦」「预副歌直接接副歌」
    /// 这些失败方式有多常见，一个都没量过。量法：<c>UiaProbe --chorus-eval</c> 的「和声轮廓」那一节。
    /// 过了闸再改成 true，并把量到的数字写在这里。
    /// </summary>
    public const bool ApplyToDisplay = false;

    public static ChorusFusionResult Augment(ChorusFusionInput input, ChorusFusionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        options ??= ChorusFusionOptions.Default;

        var n = input.LineCount;
        var lines = new ChorusLineSource[Math.Max(0, n)];
        if (input.TextMarked is not null)
        {
            for (var i = 0; i < Math.Min(n, input.TextMarked.Count); i++)
            {
                lines[i] = input.TextMarked[i] ? ChorusLineSource.Text : ChorusLineSource.None;
            }
        }

        if (!IsValid(input, out var blockLength))
        {
            return Stop(lines, ChorusFusionReason.InvalidInput);
        }

        if (input.ExactOccurrences.Count == 0) return Stop(lines, ChorusFusionReason.NoSeed);

        var features = input.Features;
        if (features is null || features.FrameCount == 0) return Stop(lines, ChorusFusionReason.NoFeatures);

        var coverage = OverallCoverage(features, input.DurationMs);
        var timing = LineTiming.Build(input, options);
        if (timing is null)
        {
            return Stop(lines, ChorusFusionReason.SeedNotTimed, new ChorusFusionDiagnostics { Coverage = coverage });
        }

        // ---- 种子：第一次行段齐全、特征覆盖够的精确出现 ----
        ChorusOccurrence? seed = null;
        var anyTimed = false;
        var seedCoverage = 0.0;
        foreach (var occ in input.ExactOccurrences)
        {
            if (!timing.AllUsable(occ.Start, occ.Length)) continue;
            anyTimed = true;

            // 只看真正拿去比对的那些帧（各行的行段），不看最后一行后面的间奏。
            var c = timing.SegmentCoverage(features, occ.Start, occ.Length);
            if (c < options.SeedMinCoverage)
            {
                seedCoverage = Math.Max(seedCoverage, c);
                continue;
            }

            seed = occ;
            seedCoverage = c;
            break;
        }

        var baseDiag = new ChorusFusionDiagnostics { Coverage = coverage, SeedCoverage = seedCoverage };
        if (seed is null)
        {
            return Stop(lines, anyTimed ? ChorusFusionReason.SeedNotCovered : ChorusFusionReason.SeedNotTimed, baseDiag);
        }

        var seedOcc = seed.Value;
        var matcher = new LineMatcher(ChromaSequence.From(features, options.SmoothFrames), timing, options);
        baseDiag = baseDiag with { SeedStart = seedOcc.Start };

        // ---- 1. 按歌自标定 ----
        //
        // 正例与负例都按**整块取同一个移调**来算，和音频门用的是同一个统计量。调研伪代码里的
        // sim(i, j) 是逐行对逐行各取 12 个移调里最高的那个 —— 合成测试（ChorusFusionTests 那几首）里
        // 这样标定出来的负例 P95 是 0.993、正例中位 0.994，每一个场景都判「分不开」：和弦只有大三 / 小三两种，
        // 一行只有一两个和弦，两行之间总能找到一个移调让它们对上（I→V 的一行升三个半音就是另一行的 I→V）。
        // 真实歌曲有旋律、和弦更杂，会好一些，但方向相同（推断，G1 量）。
        // 音频门那边一整块只许一个移调，负例若逐行各挑移调，就是拿一个宽松得多的尺子去量门限。
        var positives = new List<double>();
        for (var a = 0; a < input.ExactOccurrences.Count; a++)
        {
            for (var b = a + 1; b < input.ExactOccurrences.Count; b++)
            {
                var oa = input.ExactOccurrences[a];
                var ob = input.ExactOccurrences[b];
                BlockValues(matcher, oa.Start, ob.Start, blockLength, positives);
            }
        }

        var partials = input.PartialOccurrences ?? [];
        foreach (var p in partials)
        {
            foreach (var e in input.ExactOccurrences)
            {
                var partner = e.Start + p.OffsetInBlock;
                if (p.Start < partner + p.Length && partner < p.Start + p.Length) continue;   // 部分出现就在这次精确出现里
                BlockValues(matcher, p.Start, partner, p.Length, positives);
            }
        }

        // 负例：每一个由"可当负例的行"连成的 L 行窗，到了音频门面前会拿到的**窗分**（见 WindowScore）——
        // 一个窗过音频门当且仅当窗分 ≥ 门限，所以 P95(负例) 控制的正是"不是副歌的行窗有多少能过音频门"。
        // 逐行取值再求 P95 不对：合成测试里整块移调下逐行负例的 P95 仍有 0.949（正例中位 0.994），
        // 因为总有几行碰巧在那个移调下和种子的某一行一模一样；而音频门要求**每一行**都过，
        // 单行的尾巴并不代表一个窗能过门。
        // 换了词的副歌自己也在负例里（它文本唯一），但它只贡献对齐的那一个窗（错开一两行的窗分很低），
        // 负例里一个高分窗落在 P95 之外只要窗数 ≥ 21；逐行口径下同样一遍副歌贡献 L 个高分。
        var negatives = new List<double>();
        var scratch = new double[blockLength][];
        for (var t = 0; t < blockLength; t++) scratch[t] = new double[12];
        for (var p = 0; p + blockLength <= n; p++)
        {
            var eligible = true;
            for (var i = p; i < p + blockLength && eligible; i++)
            {
                eligible = lines[i] == ChorusLineSource.None
                    && timing.Usable(i)
                    && (input.NegativeLines is null || input.NegativeLines[i]);
            }

            if (eligible && WindowScore(matcher, p, seedOcc.Start, blockLength, options, scratch, out _, out _) is { } score)
            {
                negatives.Add(score);
            }
        }

        baseDiag = baseDiag with { Positives = positives.Count, Negatives = negatives.Count };
        if (positives.Count < options.MinPositives) return Stop(lines, ChorusFusionReason.TooFewPositives, baseDiag);
        if (negatives.Count < options.MinNegatives) return Stop(lines, ChorusFusionReason.TooFewNegatives, baseDiag);

        var p10 = StructureEval.Percentile(positives, 10);
        var p50 = StructureEval.Percentile(positives, 50);
        var n95 = StructureEval.Percentile(negatives, 95);
        var threshold = Math.Max(p10 * options.PositiveFactor, n95 + options.NegativeMargin);
        baseDiag = baseDiag with { Threshold = threshold, PositiveP10 = p10, PositiveP50 = p50, NegativeP95 = n95 };
        if (threshold > p50) return Stop(lines, ChorusFusionReason.NotSeparable, baseDiag);

        // ---- 2. 补整块 ----
        var candidates = new List<ChorusAugmentedSegment>();
        int tried = 0, rhythmRejected = 0, positionRejected = 0, audioRejected = 0;

        for (var p = 0; p + blockLength <= n; p++)
        {
            if (!AllUnmarkedAndUsable(lines, timing, p, blockLength)) continue;
            tried++;

            if (Rhythm(timing, p, seedOcc.Start, blockLength) > options.RhythmGate)
            {
                rhythmRejected++;
                continue;
            }

            var boundary = p == 0
                || lines[p - 1] == ChorusLineSource.Text
                || (timing.Duration(p - 1) is var gap && gap > 0 && gap >= options.BoundaryGapFactor * timing.MedianInterval);
            if (!boundary)
            {
                positionRejected++;
                continue;
            }

            var windowScore = WindowScore(matcher, p, seedOcc.Start, blockLength, options, scratch, out var shift, out var mean);
            if (windowScore is not { } ws || ws < threshold)
            {
                audioRejected++;
                continue;
            }

            candidates.Add(new ChorusAugmentedSegment(p, blockLength, shift, mean, Extension: false));
        }

        // 块之间贪心不重叠：均值高的先要，平局按起点。
        var blocks = new List<ChorusAugmentedSegment>();
        foreach (var c in candidates.OrderByDescending(c => c.MeanSimilarity).ThenBy(c => c.Start))
        {
            if (blocks.Any(b => Overlaps(b, c))) continue;
            blocks.Add(c);
        }

        // ---- 3. 把部分出现往后补全 ----
        var extensions = new List<ChorusAugmentedSegment>();
        foreach (var partial in partials)
        {
            var ext = Extend(partial, lines, timing, matcher, seedOcc, blockLength, threshold, blocks, extensions);
            if (ext is { } e) extensions.Add(e);
        }

        // ---- 4. 护栏 ----
        var textCount = lines.Count(l => l == ChorusLineSource.Text);
        var totalCap = (int)Math.Floor((options.MaxMarkedFraction * n) + 1e-9);
        var accepted = new List<ChorusAugmentedSegment>();
        var augmented = 0;
        var guardRejected = 0;
        foreach (var c in blocks.Concat(extensions).OrderByDescending(c => c.MeanSimilarity).ThenBy(c => c.Start))
        {
            if (c.Length < options.MinAugmentedRun
                || augmented + c.Length > textCount
                || textCount + augmented + c.Length > totalCap)
            {
                guardRejected++;
                continue;
            }

            accepted.Add(c);
            augmented += c.Length;
            for (var i = c.Start; i < c.Start + c.Length; i++) lines[i] = ChorusLineSource.Audio;
        }

        var ordered = accepted.OrderBy(c => c.Start).ToArray();
        var reason = accepted.Count > 0
            ? ChorusFusionReason.Augmented
            : blocks.Count + extensions.Count > 0 ? ChorusFusionReason.BlockedByGuards : ChorusFusionReason.NothingToAdd;

        var best = accepted.Count > 0
            ? accepted.OrderByDescending(c => c.MeanSimilarity).ThenBy(c => c.Start).First().Shift
            : -1;

        return new ChorusFusionResult(lines, baseDiag with
        {
            Reason = reason,
            Shift = best,
            AugmentedLines = augmented,
            AugmentedSegments = accepted.Count,
            WindowsTried = tried,
            RhythmRejected = rhythmRejected,
            PositionRejected = positionRejected,
            AudioRejected = audioRejected,
            GuardRejected = guardRejected,
            Segments = ordered,
        });
    }

    /// <summary>
    /// 一段行对一段参考行：整块取同一个移调 s* = argmax_s mean_t sim_s（只算"知道"的行，平局取较小的 s），
    /// 把各行在 s* 下的相似度加进 <paramref name="target"/>。不知道的行跳过（正例只是在标定"副歌对副歌有多像"，少一行不影响）。
    /// </summary>
    private static void BlockValues(LineMatcher matcher, int lineStart, int referenceStart, int length, List<double> target)
    {
        var sums = new double[12];
        var known = new bool[length];
        var count = 0;
        for (var t = 0; t < length; t++)
        {
            if (!matcher.Match(lineStart + t, referenceStart + t).Known) continue;

            known[t] = true;
            count++;
            var ps = matcher.PerShift(lineStart + t, referenceStart + t);
            for (var s = 0; s < 12; s++) sums[s] += ps[s];
        }

        if (count == 0) return;

        var shift = 0;
        for (var s = 1; s < 12; s++)
        {
            if (sums[s] > sums[shift]) shift = s;
        }

        for (var t = 0; t < length; t++)
        {
            if (known[t]) target.Add(matcher.PerShift(lineStart + t, referenceStart + t)[shift]);
        }
    }

    /// <summary>
    /// 窗分：一个行窗对种子那一遍，整块取同一个移调 s* = argmax_s mean_t sim_s（平局取较小的 s），
    /// 然后问"门限最高设到多少这个窗还能过音频门"—— 首行、末行、以及内部行里允许例外之后最差的那一行，
    /// 三者取最小。音频门就是 <c>窗分 ≥ 门限</c>：每一行在 s* 下都要 ≥ 门限，块长 ≥ 5 时允许一个内部行例外
    /// （与文本检测的 1 行容错同一口径，首末行不许例外）。
    ///
    /// 整块同一个移调而不是逐行各取最高：逐行各取最高会让一个窗靠 12 次机会东拼西凑出"每行都像"，
    /// 而一遍真的副歌要转调也是整遍一起转。有一行"不知道"（没听到）时返回 null —— 不补，也不当负例。
    /// </summary>
    private static double? WindowScore(
        LineMatcher matcher, int lineStart, int referenceStart, int length, ChorusFusionOptions options,
        double[][] scratch, out int shift, out double mean)
    {
        shift = 0;
        mean = double.NaN;
        for (var t = 0; t < length; t++)
        {
            if (!matcher.Match(lineStart + t, referenceStart + t).Known) return null;
            matcher.PerShift(lineStart + t, referenceStart + t).CopyTo(scratch[t], 0);
        }

        var best = double.NegativeInfinity;
        for (var s = 0; s < 12; s++)
        {
            var sum = 0.0;
            for (var t = 0; t < length; t++) sum += scratch[t][s];
            if (sum > best)
            {
                best = sum;
                shift = s;
            }
        }

        mean = best / length;

        var score = Math.Min(scratch[0][shift], scratch[length - 1][shift]);
        if (length > 2)
        {
            var interior = new double[length - 2];
            for (var t = 1; t < length - 1; t++) interior[t - 1] = scratch[t][shift];
            Array.Sort(interior);
            var allowed = length >= options.InteriorExceptionMinLength ? Math.Max(0, options.InteriorExceptions) : 0;
            if (allowed < interior.Length) score = Math.Min(score, interior[allowed]);
        }

        return score;
    }

    /// <summary>
    /// 部分出现往后补全：它后面的行逐行对种子块里对应的行过音频门（同一个门限；移调取这次部分出现
    /// 自己那几行相对种子最像的那个 —— 部分出现本身文本相同，它的移调就是这一遍的移调），
    /// 遇到第一行不过就停。不过节奏门：部分出现的前几行已经把位置钉死了。
    /// </summary>
    private static ChorusAugmentedSegment? Extend(
        ChorusPartialOccurrence partial,
        ChorusLineSource[] lines,
        LineTiming timing,
        LineMatcher matcher,
        ChorusOccurrence seed,
        int blockLength,
        double threshold,
        List<ChorusAugmentedSegment> blocks,
        List<ChorusAugmentedSegment> extensions)
    {
        var sums = new double[12];
        var knownCount = 0;
        for (var j = 0; j < partial.Length; j++)
        {
            var line = partial.Start + j;
            var partner = seed.Start + partial.OffsetInBlock + j;
            if (line == partner || !matcher.Match(line, partner).Known) continue;
            var ps = matcher.PerShift(line, partner);
            for (var s = 0; s < 12; s++) sums[s] += ps[s];
            knownCount++;
        }

        if (knownCount == 0) return null;

        var shift = 0;
        for (var s = 1; s < 12; s++)
        {
            if (sums[s] > sums[shift]) shift = s;
        }

        var start = partial.Start + partial.Length;
        var length = 0;
        var total = 0.0;
        for (var j = partial.OffsetInBlock + partial.Length; j < blockLength; j++)
        {
            var line = partial.Start + (j - partial.OffsetInBlock);
            if (line >= lines.Length || lines[line] != ChorusLineSource.None || !timing.Usable(line)) break;
            if (blocks.Any(b => line >= b.Start && line < b.Start + b.Length)) break;
            if (extensions.Any(e => line >= e.Start && line < e.Start + e.Length)) break;

            var m = matcher.Match(line, seed.Start + j);
            if (!m.Known) break;
            var sim = matcher.PerShift(line, seed.Start + j)[shift];
            if (sim < threshold) break;

            length++;
            total += sim;
        }

        return length == 0 ? null : new ChorusAugmentedSegment(start, length, shift, total / length, Extension: true);
    }

    /// <summary>节奏门的量：两段行窗逐行 |d(W_t) − d(种子_t)| / d(种子_t) 的中位数。</summary>
    private static double Rhythm(LineTiming timing, int window, int seed, int length)
    {
        var errors = new double[length];
        for (var t = 0; t < length; t++)
        {
            var reference = timing.Duration(seed + t);
            errors[t] = Math.Abs(timing.Duration(window + t) - reference) / reference;
        }

        return StructureEval.Percentile(errors, 50);
    }

    private static bool AllUnmarkedAndUsable(ChorusLineSource[] lines, LineTiming timing, int start, int length)
    {
        for (var i = start; i < start + length; i++)
        {
            if (lines[i] != ChorusLineSource.None || !timing.Usable(i)) return false;
        }

        return true;
    }

    private static bool Overlaps(ChorusAugmentedSegment a, ChorusAugmentedSegment b) =>
        a.Start < b.Start + b.Length && b.Start < a.Start + a.Length;

    private static double OverallCoverage(ChromaFeatures features, long durationMs)
    {
        var end = durationMs > 0 ? ChromaFeatures.FrameAt(durationMs) : features.FrameCount;
        return features.CoveredFraction(0, Math.Max(1, end));
    }

    private static bool IsValid(ChorusFusionInput input, out int blockLength)
    {
        blockLength = 0;
        var n = input.LineCount;
        if (n < 0 || input.TextMarked is null || input.LineStartMs is null || input.ExactOccurrences is null) return false;
        if (input.TextMarked.Count != n || input.LineStartMs.Count != n) return false;
        if (input.NegativeLines is not null && input.NegativeLines.Count != n) return false;

        foreach (var occ in input.ExactOccurrences)
        {
            if (occ.Length <= 0 || occ.Start < 0 || occ.Start + occ.Length > n) return false;
            if (blockLength == 0) blockLength = occ.Length;
            else if (occ.Length != blockLength) return false;
        }

        foreach (var p in input.PartialOccurrences ?? [])
        {
            if (p.Length <= 0 || p.Start < 0 || p.Start + p.Length > n) return false;
            if (p.OffsetInBlock < 0 || (blockLength > 0 && p.OffsetInBlock + p.Length > blockLength)) return false;
        }

        return true;
    }

    private static ChorusFusionResult Stop(
        ChorusLineSource[] lines, ChorusFusionReason reason, ChorusFusionDiagnostics? diagnostics = null) =>
        new(lines, (diagnostics ?? new ChorusFusionDiagnostics()) with { Reason = reason });

    /// <summary>每行的时间：起点、行距、行段帧范围、能不能用。</summary>
    private sealed class LineTiming
    {
        private readonly long[] _start;
        private readonly long[] _end;
        private readonly bool[] _usable;
        private readonly int[] _frameFrom;
        private readonly int[] _frameTo;

        private LineTiming(long[] start, long[] end, bool[] usable, int[] from, int[] to, double median)
        {
            _start = start;
            _end = end;
            _usable = usable;
            _frameFrom = from;
            _frameTo = to;
            MedianInterval = median;
        }

        public double MedianInterval { get; }

        public bool Usable(int line) => (uint)line < (uint)_usable.Length && _usable[line];

        public bool AllUsable(int start, int length)
        {
            for (var i = start; i < start + length; i++)
            {
                if (!Usable(i)) return false;
            }

            return true;
        }

        /// <summary>行距 = 下一行起点 − 本行起点；不知道时 -1。</summary>
        public double Duration(int line) =>
            (uint)line < (uint)_start.Length && _start[line] >= 0 && _end[line] > _start[line]
                ? _end[line] - _start[line]
                : -1;

        /// <summary>这几行的行段里被覆盖的帧占多少。</summary>
        public double SegmentCoverage(ChromaFeatures features, int start, int length)
        {
            var covered = 0;
            var total = 0;
            for (var i = start; i < start + length; i++)
            {
                for (var k = _frameFrom[i]; k < _frameTo[i]; k++)
                {
                    total++;
                    if (features.IsCovered(k)) covered++;
                }
            }

            return total == 0 ? 0 : covered / (double)total;
        }

        public int FrameFrom(int line) => _frameFrom[line];

        public int FrameCount(int line) => _frameTo[line] - _frameFrom[line];

        /// <summary>
        /// 行段 = [T(i) + 裁, T(i+1) − 裁)。最后一行拿时长当"下一行起点"。
        /// 下一行起点不知道、或者行距超过 3 倍中位行距（后面是间奏）→ 这一行不可用。
        /// 一个行距都算不出来时返回 null。
        /// </summary>
        public static LineTiming? Build(ChorusFusionInput input, ChorusFusionOptions options)
        {
            var n = input.LineCount;
            var start = new long[n];
            var end = new long[n];
            var intervals = new List<double>();
            for (var i = 0; i < n; i++)
            {
                start[i] = input.LineStartMs[i];
                var next = i + 1 < n ? input.LineStartMs[i + 1] : input.DurationMs > 0 ? input.DurationMs : -1;
                end[i] = start[i] >= 0 && next > start[i] ? next : -1;
                if (i + 1 < n && end[i] > 0) intervals.Add(end[i] - start[i]);
            }

            if (intervals.Count == 0) return null;
            var median = StructureEval.Percentile(intervals, 50);

            var usable = new bool[n];
            var from = new int[n];
            var to = new int[n];
            for (var i = 0; i < n; i++)
            {
                if (end[i] < 0 || end[i] - start[i] > options.MaxGapFactor * median) continue;

                // 帧 k 的中心在 k×100 ms：取中心落在 [起 + 裁, 止 − 裁) 里的帧；止最多到 起 + 1.5 倍中位行距。
                var segmentEnd = Math.Min(end[i], start[i] + (options.MaxSegmentFactor * median));
                var a = (int)Math.Ceiling((start[i] + options.TrimMs) / (double)ChromaFeatures.FrameMs);
                var b = (int)Math.Ceiling((segmentEnd - options.TrimMs) / (double)ChromaFeatures.FrameMs);
                if (b - a < options.MinSegmentFrames) continue;

                from[i] = a;
                to[i] = b;
                usable[i] = true;
            }

            return new LineTiming(start, end, usable, from, to, median);
        }
    }

    /// <summary>行对行的比对，带缓存（同一对行在标定与各个行窗里会被问好几遍）。</summary>
    private sealed class LineMatcher
    {
        private readonly ChromaSequence _sequence;
        private readonly LineTiming _timing;
        private readonly ChorusFusionOptions _options;
        private readonly Dictionary<(int, int), (SegmentMatch Match, double[] PerShift)> _cache = [];

        public LineMatcher(ChromaSequence sequence, LineTiming timing, ChorusFusionOptions options)
        {
            _sequence = sequence;
            _timing = timing;
            _options = options;
        }

        public SegmentMatch Match(int line, int reference) => Get(line, reference).Match;

        /// <summary>12 个移调各自的相似度（<paramref name="reference"/> 升高 s 个半音后比 <paramref name="line"/>）。</summary>
        public double[] PerShift(int line, int reference) => Get(line, reference).PerShift;

        private (SegmentMatch Match, double[] PerShift) Get(int line, int reference)
        {
            if (_cache.TryGetValue((line, reference), out var hit)) return hit;

            var perShift = new double[12];
            var match = SegmentMatch.Unknown;
            if (_timing.Usable(line) && _timing.Usable(reference) && line != reference)
            {
                // 参考行（种子那一遍）放在前面，候选行放在后面：Shift 就是"候选比种子高几个半音"。
                match = ChromaSimilarity.Compare(
                    _sequence,
                    _timing.FrameFrom(reference), _timing.FrameCount(reference),
                    _timing.FrameFrom(line), _timing.FrameCount(line),
                    perShift,
                    _options.DtwBand);
            }

            var entry = (match, perShift);
            _cache[(line, reference)] = entry;
            return entry;
        }
    }
}
