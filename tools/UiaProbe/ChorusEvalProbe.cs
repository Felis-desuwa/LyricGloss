using System.IO;
using System.Text.Json;
using LyricGloss.Core.Audio;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Translation;
using Microsoft.Data.Sqlite;

namespace UiaProbe;

/// <summary>
/// Apple Music 本机歌词缓存（TTML 段落标注）与副歌评估的尺子。**不碰 Apple Music 的进程与窗口**：
/// 只读 <c>ttmlLyrics*</c> 文件，和本机 <c>cache.db</c> 的一份**副本**（只读打开，用完即删）。
///
/// <c>--apple-cache</c>：只扫缓存，报文件数、解析出多少份、耗时、段落标注的分类。
/// <c>--chorus-eval</c>：再对上本机档案，报采信闸通过率、银标准（有 Chorus 标注、按 TTML 去重）上
/// 各个变体的行级 P/R/F（严格 / 去掉 Outro）、检出首数、块与段落边界的对齐，以及 TTML 时刻与学到的时间轴的偏差；
/// 然后是「和声轮廓」一节（边听边记住歌曲结构）：两遍一致性（G0-2）、可分性 AUC（G0-3）、
/// 音频补认对 Apple 标注的 P/R 与 G1 闸。
/// 最后是「时间轴」一节：学到的锚点相对 TTML 的残差与离群锚点（改前 = 库里存的、改后 = 运行时合成之后实际用的），
/// 以及「用 TTML 补时间轴」的留一法回放。这一节的 TTML 取自副本里的 <c>song_structure</c>（运行时用的就是它），
/// 不是此刻 Apple 的缓存目录 —— 后者会被清。
///
/// **只打印数字**：一个字的歌词都不打印（docs/DEVELOPMENT.md）。<c>--show-text</c> 对这里无效。
/// </summary>
internal static class ChorusEvalProbe
{
    private sealed record ArchiveRow(string TrackKey, string Fingerprint, long UpdatedAt, string[] Lines, long DurationMs);

    /// <summary>库里的一行和声轮廓（副本里读出来的）。</summary>
    private sealed record FeatureRow(string TrackKey, long DurationMs, ChromaBlobStatus Status, ChromaFeatures? Features,
        int Listens, double Coverage, IReadOnlyList<ListenCheck> Checks);

    public static int Run(bool evaluate)
    {
        Console.WriteLine("=== Apple Music 本机歌词缓存 ===");
        var roots = AppleLyricsCache.FindCacheRoots();
        Console.WriteLine($"INetCache 目录: {roots.Count}");
        if (roots.Count == 0)
        {
            Console.WriteLine("找不到 Apple Music（商店版）的缓存目录。");
            return 1;
        }

        var cache = new AppleLyricsCache(roots);
        var first = cache.Rescan();
        var second = cache.Rescan();
        Console.WriteLine($"ttmlLyrics* 文件: {first.Files}  解析出歌词: {first.Documents}  失败: {first.Failed}  " +
                          $"不同指纹: {cache.DocumentCount}");
        Console.WriteLine($"首次扫描 {first.ElapsedMs:F1}ms（解析 {first.Parsed} 个）  增量重扫 {second.ElapsedMs:F1}ms（解析 {second.Parsed} 个）");
        Console.WriteLine($"最早修改时间: {first.OldestWriteUtc?.ToLocalTime():yyyy-MM-dd}");

        var docs = cache.Documents.ToList();
        Console.WriteLine($"按指纹去重 {docs.Count} 份: 有 Chorus {docs.Count(d => d.HasChorusLabels)}  " +
                          $"只有 Verse {docs.Count(d => !d.HasChorusLabels && d.HasAnyPart && d.Parts.All(p => p is SongPart.Verse or SongPart.None))}  " +
                          $"其它标注无 Chorus {docs.Count(d => !d.HasChorusLabels && d.HasAnyPart && !d.Parts.All(p => p is SongPart.Verse or SongPart.None))}  " +
                          $"没有 songPart {docs.Count(d => !d.HasAnyPart)}");
        Console.WriteLine($"计时: Line {docs.Count(d => d.Timing == TtmlTiming.Line)}  None {docs.Count(d => d.Timing == TtmlTiming.None)}  " +
                          $"Word {docs.Count(d => d.Timing == TtmlTiming.Word)}  其它/缺失 {docs.Count(d => d.Timing is TtmlTiming.Other or TtmlTiming.Unknown)}  " +
                          $"逐行都有起点 {docs.Count(d => d.IsLineTimed)}");
        Console.WriteLine($"段落数合计 {docs.Sum(d => d.SectionCount)}  行数合计 {docs.Sum(d => d.LineCount)}");

        if (!evaluate) return 0;

        var (rows, timelines, featureRows, storedStructures) = ReadArchiveCopy();
        Console.WriteLine();
        Console.WriteLine("=== 与本机档案对照（cache.db 副本，只读，用完已删）===");
        Console.WriteLine($"档案行: {rows.Count}  曲目键: {rows.Select(r => r.TrackKey).Distinct().Count()}  " +
                          $"指纹: {rows.Select(r => r.Fingerprint).Distinct().Count()}");

        // 与探查脚本同一个去重规则：每个曲目键取非空行最多的那一份，并列取最新的。
        var tracks = rows
            .GroupBy(r => r.TrackKey)
            .Select(g => g.OrderByDescending(r => r.Lines.Count(l => !string.IsNullOrWhiteSpace(l)))
                          .ThenByDescending(r => r.UpdatedAt)
                          .First())
            .ToList();

        var matchedTracks = tracks.Where(t => Gate(cache, t) is not null).ToList();
        var matchedFingerprints = matchedTracks.Select(t => t.Fingerprint).Distinct().ToList();
        var allMatched = rows.Where(r => Gate(cache, r) is not null).Select(r => r.Fingerprint).Distinct().Count();
        var sameFingerprintOtherCount = rows.Count(r =>
            cache.Find(r.Fingerprint) is { } s && s.LineCount != r.Lines.Length);

        Console.WriteLine($"去重后 {tracks.Count} 首，整份相等（指纹 + 行数）{matchedTracks.Count} 个曲目键 → " +
                          $"{matchedFingerprints.Count} 份不同的 TTML；全部档案行里对上的不同指纹 {allMatched}；" +
                          $"指纹相同而行数不同 {sameFingerprintOtherCount}");

        // 采信闸通过率：没对上的曲目里，有没有「几乎一样」的 TTML（被闸拒掉的）。只在内存里比，不打印。
        var near = CountNearMisses(roots, tracks.Where(t => Gate(cache, t) is null).ToList(), matchedFingerprints);
        Console.WriteLine($"没对上的 {tracks.Count - matchedTracks.Count} 首里，行数差 ≤2、逐行 LCS ≥90% 的近似文档 {near.Count} 份 " +
                          $"（行数 {string.Join(",", near.Select(n => $"{n.ArchiveLines}/{n.TtmlLines}"))}，相同 {string.Join(",", near.Select(n => $"{n.Ratio:P0}"))}）");
        Console.WriteLine($"采信闸：找到的文档里逐字节相等 {matchedFingerprints.Count}/{matchedFingerprints.Count + near.Count}");

        var byFingerprint = rows.GroupBy(r => r.Fingerprint).ToDictionary(g => g.Key, g => g.First().Lines);
        var matchedDocs = matchedFingerprints.Select(f => (Fingerprint: f, Lines: byFingerprint[f], Structure: cache.Find(f)!)).ToList();
        Console.WriteLine($"对上的 {matchedDocs.Count} 首按标注分：有 Chorus {matchedDocs.Count(d => d.Structure.HasChorusLabels)}  " +
                          $"只有 Verse {matchedDocs.Count(d => !d.Structure.HasChorusLabels && d.Structure.HasAnyPart)}  " +
                          $"没有 songPart {matchedDocs.Count(d => !d.Structure.HasAnyPart)}");

        // ---- 银标准 ----
        var silver = matchedDocs.Where(d => d.Structure.HasChorusLabels).ToList();
        Console.WriteLine();
        Console.WriteLine($"=== 银标准：对上档案、TTML 里至少一段 Chorus，按 TTML 去重 → {silver.Count} 首 ===");
        Console.WriteLine($"Chorus 行合计 {silver.Sum(d => d.Structure.ChorusLineCount)}  Outro 行合计 " +
                          $"{silver.Sum(d => d.Structure.Parts.Count(p => p == SongPart.Outro))}  PreChorus 行合计 " +
                          $"{silver.Sum(d => d.Structure.Parts.Count(p => p == SongPart.PreChorus))}");

        var variants = new (string Name, Func<ChorusMap, SongStructure, string[], ChorusMap> Apply)[]
        {
            ("(a) 纯文本（现状）", (m, _, _) => m),
            ($"(b) 文本+吸附 容差{ChorusResolver.SnapTolerance}", (m, s, l) => ChorusResolver.SnapToSections(m, s.Sections, ChorusResolver.SnapTolerance, l)),
            ("    敏感性：容差1", (m, s, l) => ChorusResolver.SnapToSections(m, s.Sections, 1, l)),
            ("    敏感性：容差3", (m, s, l) => ChorusResolver.SnapToSections(m, s.Sections, 3, l)),
            ("    敏感性：按段多数票", (m, s, l) => ChorusResolver.MajorityBySection(m, s.Sections, l)),
        };

        var cards = new List<(string Name, ChorusScoreCard Strict, ChorusScoreCard NoOutro)>();
        foreach (var (name, apply) in variants)
        {
            var strict = new ChorusScoreCard();
            var noOutro = new ChorusScoreCard();
            foreach (var doc in silver)
            {
                // 装作这首没有 Chorus 标注：只用文本检测器 + div 边界。标注只拿来当参照。
                var text = ChorusDetector.Detect(doc.Lines);
                var marks = ChorusEvaluation.Marks(apply(text, doc.Structure, doc.Lines));
                strict.Add(marks, doc.Structure);
                noOutro.Add(marks, doc.Structure, excludeOutro: true);
            }

            cards.Add((name, strict, noOutro));
            Console.WriteLine($"{name,-24} 严格 P {strict.Precision:P1} R {strict.Recall:P1} F {strict.F1:P1} " +
                              $"(TP {strict.TruePositives} FP {strict.FalsePositives} FN {strict.FalseNegatives}) | " +
                              $"去掉 Outro P {noOutro.Precision:P1} R {noOutro.Recall:P1} F {noOutro.F1:P1} (不计 {noOutro.Excluded} 行) | " +
                              $"检出 {strict.Detected}/{strict.Songs} | 块 {strict.Segments} 起点对齐 {strict.StartAligned} " +
                              $"终点对齐 {strict.EndAligned} 两端 {strict.BothAligned} ({strict.BothAlignedRate:P1})");
        }

        var pass = ChorusEvaluation.PassesSnapGate(cards[0].Strict, cards[1].Strict);
        Console.WriteLine($"A5 闸（精确率不降、召回不降、两端对齐占比升且个数不少）: {(pass ? "通过" : "不通过")}" +
                          $"（ChorusResolver.SnapUnlabeled 现在是 {ChorusResolver.SnapUnlabeled}）");

        // ---- 吸附若上线，会动到多少首没标注的歌（它真正作用的那批）----
        var unlabeled = matchedDocs.Where(d => !d.Structure.HasChorusLabels).ToList();
        int affected = 0, added = 0, removed = 0, detected = 0;
        foreach (var doc in unlabeled)
        {
            var text = ChorusDetector.Detect(doc.Lines);
            if (!text.IsFound) continue;
            detected++;
            var snapped = ChorusResolver.SnapToSections(text, doc.Structure.Sections, ChorusResolver.SnapTolerance, doc.Lines);
            var a = ChorusEvaluation.Marks(text);
            var b = ChorusEvaluation.Marks(snapped);
            var plus = a.Zip(b).Count(p => !p.First && p.Second);
            var minus = a.Zip(b).Count(p => p.First && !p.Second);
            if (plus + minus > 0) affected++;
            added += plus;
            removed += minus;
        }

        Console.WriteLine($"没标注的 {unlabeled.Count} 首里文本检出 {detected} 首；吸附会改动 {affected} 首（加 {added} 行、减 {removed} 行）");

        // ---- 运行时会按什么定 ----
        Console.WriteLine($"运行时依据（对上的 {matchedDocs.Count} 首）：苹果标注 {matchedDocs.Count(d => d.Structure.HasChorusLabels)}  " +
                          $"文本 {matchedDocs.Count(d => !d.Structure.HasChorusLabels)}；档案里没对上 TTML 的 {tracks.Count - matchedTracks.Count} 首只有文本");

        TimingReport(matchedDocs.Select(d => (d.Fingerprint, d.Structure)).ToList(), timelines);

        AudioReport(
            silver.Select(d => (d.Fingerprint, d.Lines, d.Structure)).ToList(),
            matchedDocs.Where(d => !d.Structure.HasChorusLabels).Select(d => (d.Fingerprint, d.Lines, d.Structure)).ToList(),
            rows, timelines, featureRows);

        TimelineSection(timelines, storedStructures,
            rows.GroupBy(r => r.Fingerprint).Select(g => (g.Key, g.First().Lines.Length)).ToList());
        return 0;
    }

    /// <summary>采信闸：指纹相等 + 行数相等，与运行时（AppleStructureSource）一致。</summary>
    private static SongStructure? Gate(AppleLyricsCache cache, ArchiveRow row) =>
        cache.Find(row.Fingerprint) is { } s && s.LineCount == row.Lines.Length ? s : null;

    private static (List<ArchiveRow> Rows, Dictionary<string, long[]> Timelines, List<FeatureRow> Features,
        Dictionary<string, SongStructure> Structures) ReadArchiveCopy()
    {
        var source = TranslationCache.DefaultPath;
        var copy = Path.Combine(Path.GetTempPath(), $"lyricgloss-chorus-eval-{Guid.NewGuid():N}.db");
        File.Copy(source, copy);
        try
        {
            var rows = new List<ArchiveRow>();
            var timelines = new Dictionary<string, long[]>(StringComparer.Ordinal);
            var features = new List<FeatureRow>();
            var structures = new Dictionary<string, SongStructure>(StringComparer.Ordinal);

            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                   {
                       DataSource = copy,
                       Mode = SqliteOpenMode.ReadOnly,
                       Pooling = false,
                   }.ToString()))
            {
                connection.Open();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT track_key, fingerprint, updated_at, source_json, duration_ms FROM archives";
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        var lines = JsonSerializer.Deserialize<string[]>(reader.GetString(3)) ?? [];
                        rows.Add(new ArchiveRow(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), lines, reader.GetInt64(4)));
                    }
                }

                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT fingerprint, offsets_json FROM timelines";
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        var offsets = JsonSerializer.Deserialize<long[]>(reader.GetString(1));
                        if (offsets is not null) timelines[reader.GetString(0)] = offsets;
                    }
                }

                // 段落结构（只取逐行起点要用的几列；坏行与运行时 TranslationCache.GetStructure 一样当没有）。
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'song_structure'";
                    if (Convert.ToInt32(command.ExecuteScalar()) > 0)
                    {
                        command.CommandText =
                            "SELECT fingerprint, line_count, parts, sections, begins, ends, timing, source FROM song_structure";
                        using var reader = command.ExecuteReader();
                        while (reader.Read())
                        {
                            if (ParseStructure(reader) is { } structure) structures[structure.Fingerprint] = structure;
                        }
                    }
                }

                // 和声轮廓那张表是新加的：老库里没有，当作一首都没有。
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'audio_features'";
                    var exists = Convert.ToInt32(command.ExecuteScalar()) > 0;
                    if (exists)
                    {
                        command.CommandText =
                            "SELECT track_key, duration_ms, features, listens, coverage, consistency FROM audio_features";
                        using var reader = command.ExecuteReader();
                        while (reader.Read())
                        {
                            var status = ChromaFeatures.TryDeserialize((byte[])reader.GetValue(2), out var parsed);
                            features.Add(new FeatureRow(reader.GetString(0), reader.GetInt64(1), status, parsed,
                                reader.GetInt32(3), reader.GetDouble(4), ListenCheck.Parse(reader.GetString(5))));
                        }
                    }
                }
            }

            return (rows, timelines, features, structures);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(copy);
        }
    }

    private static SongStructure? ParseStructure(SqliteDataReader reader)
    {
        try
        {
            var count = reader.GetInt32(1);
            var parts = JsonSerializer.Deserialize<int[]>(reader.GetString(2));
            var sections = JsonSerializer.Deserialize<int[]>(reader.GetString(3));
            var begins = JsonSerializer.Deserialize<long[]>(reader.GetString(4));
            var ends = JsonSerializer.Deserialize<long[]>(reader.GetString(5));
            if (parts is null || sections is null || begins is null || ends is null) return null;
            if (count <= 0 || parts.Length != count || sections.Length != count || begins.Length != count || ends.Length != count)
            {
                return null;
            }

            if (parts.Any(p => p < 0 || p > (int)SongPart.Other)) return null;
            var timing = Enum.TryParse<TtmlTiming>(reader.GetString(6), out var t) && Enum.IsDefined(t) ? t : TtmlTiming.Unknown;
            return new SongStructure(reader.GetString(0), parts.Select(p => (SongPart)p).ToArray(), sections, begins, ends,
                timing, reader.GetString(7));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 「时间轴」一节：只打印数字。
    ///
    /// 残差那一段是「学错的锚点永远改不掉」的尺子：改前 = 库里存的学到的表，改后 = 运行时
    /// （<see cref="TimelineSynthesis.Compose"/>，与 <c>OfflineLyricSource</c> 同一个函数、同一个标定）合成之后**还在用**的学到锚点。
    /// 回放那一段是「用 TTML 补时间轴」上线前的闸：学全的歌假装没学到，看补上的行会不会比真实换行早。
    /// </summary>
    private static void TimelineSection(
        Dictionary<string, long[]> timelines, Dictionary<string, SongStructure> structures,
        List<(string Fingerprint, int LineCount)> archiveFingerprints)
    {
        Console.WriteLine();
        Console.WriteLine("=== 时间轴（学到的 vs Apple TTML 逐行起点；库副本里的 song_structure）===");

        var samples = new List<TimelineSample>();
        foreach (var (fingerprint, offsets) in timelines)
        {
            if (!structures.TryGetValue(fingerprint, out var structure)) continue;
            if (!structure.IsLineTimed || structure.LineCount != offsets.Length) continue;
            samples.Add(new TimelineSample(offsets, structure));
        }

        var calibration = TimelineSynthesis.Calibrate(samples.Select(s => (s.Learned, s.Begins)));
        var median = TimelineSynthesis.Calibrate(samples.Select(s => (s.Learned, s.Begins)), 0.5);
        var complete = samples.Where(s => s.IsComplete).ToList();
        var learnedBase = complete
            .Where(s => TimelineSynthesis.SongMedian(s.Learned, s.Begins) is { } m && m <= -600)
            .ToList();

        Console.WriteLine($"timelines {timelines.Count} 份，song_structure {structures.Count} 份；两边都有、行数相等、逐行计时 {samples.Count} 首，" +
                          $"其中学全 {complete.Count} 首（本首常量 ≤ −600ms、即本机学到的时基 {learnedBase.Count} 首，其余多半是 lrclib 播种）");
        Console.WriteLine($"标定（学到 − TTML，每首中位数）：{calibration.Songs} 首，中位 {median.CenterMs}ms，" +
                          $"{TimelineSynthesis.CalibrationQuantile:P0} 分位 {calibration.CenterMs}ms" +
                          $"{(calibration.Measured ? string.Empty : "（不够标定，用默认值）")}；补洞偏移 = max(本首, 全局) + {TimelineSynthesis.MarginMs}ms");

        // ---- 残差：改前（库里的学到表）vs 改后（运行时合成之后还在用的学到锚点）----
        var before = TimelineEvaluation.Residuals(samples.Select(s => (s.Learned, s.Begins, (IReadOnlyList<AnchorBasis>?)null)));
        var composed = samples
            .Select(s => (Sample: s, Composition: TimelineSynthesis.Compose(s.Learned, s.Structure, s.LineCount, calibration)))
            .ToList();
        var after = TimelineEvaluation.Residuals(
            composed.Select(c => ((IReadOnlyList<long>)c.Composition.Offsets, c.Sample.Begins, (IReadOnlyList<AnchorBasis>?)c.Composition.Basis)),
            AnchorBasis.Learned);

        PrintResiduals("改前（库里学到的表）", before);
        PrintResiduals("改后（合成之后还在用的学到锚点）", after);
        Console.WriteLine($"合成：否决 {composed.Sum(c => c.Composition.Vetoed)} 个（{composed.Count(c => c.Composition.Vetoed > 0)} 首），" +
                          $"TTML 补洞 {composed.Sum(c => c.Composition.FromTtml)} 行（{composed.Count(c => c.Composition.FromTtml > 0)} 首）");

        // 档案（按指纹去重）：今天按学到的离线能不能用（≥ 2 个锚点、长度相符），补上之后呢。与 OfflineLyricSource 同一个判据。
        int before2 = 0, after2 = 0, withTtml = 0;
        foreach (var (fingerprint, lineCount) in archiveFingerprints)
        {
            timelines.TryGetValue(fingerprint, out var learned);
            var raw = learned is not null && learned.Length == lineCount && learned.Count(v => v >= 0) >= 2;
            structures.TryGetValue(fingerprint, out var structure);
            if (structure is { IsLineTimed: true } && structure.LineCount == lineCount) withTtml++;
            var composition = TimelineSynthesis.Compose(learned, structure, lineCount, calibration);
            var usable = composition.Offsets.Length == lineCount && composition.Offsets.Count(v => v >= 0) >= 2;
            if (raw) before2++;
            if (usable) after2++;
        }

        Console.WriteLine($"档案 {archiveFingerprints.Count} 个指纹（其中有逐行计时 TTML 且行数相等的 {withTtml} 个）：" +
                          $"按学到的离线可用 {before2} 个 → 补上之后 {after2} 个");

        // ---- 留一法回放 ----
        Console.WriteLine();
        Console.WriteLine("留一法回放（Early = TTML 补上的比真实学到的早；真值里离群 >3s 的行不计；标定用其余所有歌）：");
        var scenarios = new (string Name, Func<IReadOnlyList<long>, long[]> Keep)[]
        {
            ("只用 TTML（一行没学到）", TimelineEvaluation.HideAll),
            ("只学到前 3 行", TimelineEvaluation.KeepFirst(3)),
            ("只学到前 5 行", TimelineEvaluation.KeepFirst(5)),
            ("隔一行学到一行", TimelineEvaluation.KeepEven),
        };

        foreach (var (setName, set) in new[] { ($"学全 {complete.Count} 首", complete), ($"本机时基 {learnedBase.Count} 首", learnedBase) })
        {
            Console.WriteLine($"  -- {setName} --");
            foreach (var (name, keep) in scenarios)
            {
                PrintReplay($"{name}", TimelineEvaluation.LeaveOneOut(samples, set, keep));
            }

            Console.WriteLine("    敏感性（只用 TTML）：");
            foreach (var quantile in new[] { 0.5, 0.75 })
            {
                foreach (var margin in new long[] { 0, 300, 350, 400, 500 })
                {
                    PrintReplay($"  分位 {quantile:P0} 余量 {margin}ms",
                        TimelineEvaluation.LeaveOneOut(samples, set, TimelineEvaluation.HideAll, margin, quantile));
                }
            }
        }
    }

    private static void PrintResiduals(string name, TimelineResidualStats r) =>
        Console.WriteLine($"{name}: {r.Songs} 首 {r.Pairs} 对；|残差| p50 {r.P50:F0} p75 {r.P75:F0} p90 {r.P90:F0}ms；" +
                          $"早 >3s {r.EarlyOutliers} 个 / {r.EarlyOutlierSongs} 首（最大 {r.MaxEarlyMs / 1000:F1}s），" +
                          $"晚 >3s {r.LateOutliers} 个 / {r.LateOutlierSongs} 首（最大 {r.MaxLateMs / 1000:F1}s）");

    private static void PrintReplay(string name, TimelineReplayStats r) =>
        Console.WriteLine($"    {name,-22} 歌 {r.Songs} 藏 {r.Hidden} 补 {r.Filled} 不计 {r.Excluded} 比 {r.Compared}｜" +
                          $"早 {r.Early}（{r.EarlyRate:P1}）>300ms {r.EarlyOver300} >500ms {r.EarlyOver500} >1s {r.EarlyOver1000}，" +
                          $"早的 p50 {Fmt(r.EarlyP50)} p90 {Fmt(r.EarlyP90)} 最大 {Fmt(r.EarlyMax)}ms；有一行早过 0.5s 的歌 {r.SongsEarlyOver500}｜" +
                          $"晚 p50 {Fmt(r.LateP50)} p90 {Fmt(r.LateP90)}ms");

    private static string Fmt(double value) => double.IsFinite(value) ? value.ToString("F0") : "-";

    private sealed record NearMiss(int ArchiveLines, int TtmlLines, double Ratio);

    /// <summary>
    /// 被采信闸拒掉的「几乎一样」的文档：行数差 ≤2、逐行完全相同的最长公共子序列 ≥ 90%。
    /// 原文只在内存里比，不打印；每个 TTML 最多算一次。
    /// </summary>
    private static List<NearMiss> CountNearMisses(
        IReadOnlyList<string> roots, List<ArchiveRow> unmatched, List<string> matchedFingerprints)
    {
        var taken = new HashSet<string>(matchedFingerprints, StringComparer.Ordinal);
        var ttml = new List<(string Fingerprint, IReadOnlyList<string> Lines)>();
        foreach (var file in AppleLyricsCache.EnumerateLyricFiles(roots))
        {
            try
            {
                using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length > AppleTtml.MaxBytes) continue;
                var bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
                var doc = AppleTtml.Parse(bytes, out _);
                if (doc is not null && taken.Add(doc.Structure.Fingerprint)) ttml.Add((doc.Structure.Fingerprint, doc.Lines));
            }
            catch (IOException)
            {
            }
        }

        var result = new List<NearMiss>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in unmatched)
        {
            NearMiss? best = null;
            string? bestFingerprint = null;
            foreach (var (fingerprint, lines) in ttml)
            {
                if (used.Contains(fingerprint) || Math.Abs(lines.Count - row.Lines.Length) > 2) continue;
                var ratio = (double)Lcs(row.Lines, lines) / Math.Max(lines.Count, row.Lines.Length);
                if (ratio >= 0.9 && (best is null || ratio > best.Ratio))
                {
                    best = new NearMiss(row.Lines.Length, lines.Count, ratio);
                    bestFingerprint = fingerprint;
                }
            }

            if (best is not null)
            {
                result.Add(best);
                used.Add(bestFingerprint!);
            }
        }

        return result;
    }

    private static int Lcs(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        var dp = new int[b.Count + 1];
        for (var i = 0; i < a.Count; i++)
        {
            var previous = 0;
            for (var j = 0; j < b.Count; j++)
            {
                var current = dp[j + 1];
                dp[j + 1] = string.Equals(a[i], b[j], StringComparison.Ordinal) ? previous + 1 : Math.Max(dp[j + 1], dp[j]);
                previous = current;
            }
        }

        return dp[b.Count];
    }

    /// <summary>
    /// TTML 的逐行起点与本机学到的时间轴（同一行下标）差多少。每首取中位数，只报分布。
    /// 这两者不是同一个时间基准 —— 这一段就是为了把那个常量量出来，**不拿 TTML 的时刻去显示**。
    /// </summary>
    private static void TimingReport(List<(string Fingerprint, SongStructure Structure)> docs, Dictionary<string, long[]> timelines)
    {
        var perSong = new List<double>();
        var residuals = new List<double>();
        var pairs = 0;
        foreach (var (fingerprint, structure) in docs)
        {
            if (!structure.IsLineTimed || !timelines.TryGetValue(fingerprint, out var offsets)) continue;
            if (offsets.Length != structure.LineCount) continue;

            var diffs = new List<double>();
            for (var i = 0; i < offsets.Length; i++)
            {
                if (offsets[i] >= 0 && structure.Begins[i] >= 0) diffs.Add(offsets[i] - structure.Begins[i]);
            }

            if (diffs.Count < 5) continue;
            var median = Median(diffs);
            perSong.Add(median);
            residuals.AddRange(diffs.Select(d => Math.Abs(d - median)));
            pairs += diffs.Count;
        }

        Console.WriteLine();
        if (perSong.Count == 0)
        {
            Console.WriteLine("时间轴对照：没有可比的歌");
            return;
        }

        perSong.Sort();
        residuals.Sort();
        Console.WriteLine($"时间轴对照（学到的 − TTML begin，同一行）：{perSong.Count} 首、{pairs} 行对；" +
                          $"每首中位数的中位 {Median(perSong):F0}ms，四分位 {Quantile(perSong, 0.25):F0} ~ {Quantile(perSong, 0.75):F0}ms，" +
                          $"范围 {perSong[0]:F0} ~ {perSong[^1]:F0}ms；|中位| < 200ms 的 {perSong.Count(m => Math.Abs(m) < 200)} 首（多半是 lrclib 播种）");
        Console.WriteLine($"扣掉每首常量后的残差 p50 {Quantile(residuals, 0.5):F0}ms p75 {Quantile(residuals, 0.75):F0}ms p90 {Quantile(residuals, 0.9):F0}ms");
    }

    /// <summary>G1 至少要这么多首既有整曲和声轮廓、又有 Apple Chorus 标注（和时间轴）的歌。</summary>
    private const int G1MinSongs = 15;

    /// <summary>
    /// 「和声轮廓」一节：只打印数字。数据不够时照样把能算的算出来，并说明差多少。
    /// </summary>
    private static void AudioReport(
        List<(string Fingerprint, string[] Lines, SongStructure Structure)> silver,
        List<(string Fingerprint, string[] Lines, SongStructure Structure)> unlabeled,
        List<ArchiveRow> rows,
        Dictionary<string, long[]> timelines,
        List<FeatureRow> featureRows)
    {
        Console.WriteLine();
        Console.WriteLine("=== 和声轮廓（边听边记住歌曲结构）===");
        var ok = featureRows.Where(f => f.Features is not null).ToList();
        Console.WriteLine($"audio_features: {featureRows.Count} 行（能解开 {ok.Count}，" +
                          $"状态 {string.Join(" ", featureRows.GroupBy(f => f.Status).Select(g => $"{g.Key}={g.Count()}"))}）  " +
                          $"听过几遍 {string.Join(" ", ok.GroupBy(f => Math.Min(f.Listens, 5)).OrderBy(g => g.Key).Select(g => $"{(g.Key >= 5 ? "≥5" : g.Key.ToString())}遍={g.Count()}"))}  " +
                          $"覆盖中位 {(ok.Count == 0 ? "-" : $"{ok.Select(f => f.Coverage).OrderBy(c => c).ElementAt(ok.Count / 2):P0}")}  " +
                          $"平均大小 {(ok.Count == 0 ? "-" : $"{ok.Average(f => f.Features!.Serialize().Length) / 1024.0:F1} KB")}");

        // ---- G0-2：两遍一致性（每次合并时量的，存在 consistency 列里）----
        var checks = featureRows.SelectMany(f => f.Checks).ToList();
        if (checks.Count == 0)
        {
            Console.WriteLine("两遍一致性：还没有听过两遍的歌（0 条记录）");
        }
        else
        {
            var medians = checks.Select(c => c.Median).OrderBy(v => v).ToList();
            var spreads = checks.Select(c => (double)c.Spread).OrderBy(v => v).ToList();
            var offsets = checks.Select(c => (double)c.Offset).OrderBy(v => v).ToList();
            var pass = checks.Count(c => c.Spread <= 2 && c.Median >= 0.9);
            Console.WriteLine($"两遍一致性：{checks.Count} 条（{featureRows.Count(f => f.Checks.Count > 0)} 首）；" +
                              $"对齐后逐帧余弦中位数 p10/p50/p90 = {Quantile(medians, 0.1):F3}/{Quantile(medians, 0.5):F3}/{Quantile(medians, 0.9):F3}；" +
                              $"偏移抖动 p50/p90 = {Quantile(spreads, 0.5):F0}/{Quantile(spreads, 0.9):F0} 帧；" +
                              $"偏移 p10/p50/p90 = {Quantile(offsets, 0.1):F0}/{Quantile(offsets, 0.5):F0}/{Quantile(offsets, 0.9):F0} 帧；" +
                              $"过 G0-2（抖动 ≤ 2 帧且中位 ≥ 0.9）{pass}/{checks.Count}；" +
                              $"合并 {checks.Count(c => c.Decision == nameof(ListenMergeDecision.Merged))} 换掉 {checks.Count(c => c.Decision == nameof(ListenMergeDecision.Replaced))}");
        }

        // ---- 把档案（歌词 + 时间轴）对到和声轮廓上 ----
        var byFingerprint = rows.GroupBy(r => r.Fingerprint).ToDictionary(g => g.Key, g => g.ToList());

        FeatureRow? FeaturesFor(string fingerprint)
        {
            if (!byFingerprint.TryGetValue(fingerprint, out var archives)) return null;
            foreach (var archive in archives)
            {
                var match = ok
                    .Where(f => f.TrackKey == archive.TrackKey
                                && (archive.DurationMs <= 0 || Math.Abs(f.DurationMs - archive.DurationMs) <= TranslationCache.AudioFeatureDurationToleranceMs))
                    .OrderBy(f => Math.Abs(f.DurationMs - archive.DurationMs))
                    .FirstOrDefault();
                if (match is not null) return match;
            }

            return null;
        }

        var usable = new List<(string[] Lines, SongStructure Structure, long[] Offsets, FeatureRow Features)>();
        foreach (var (fingerprint, lines, structure) in silver)
        {
            if (FeaturesFor(fingerprint) is not { } f) continue;
            if (!timelines.TryGetValue(fingerprint, out var offsets) || offsets.Length != lines.Length) continue;
            usable.Add((lines, structure, offsets, f));
        }

        var withFeatures = silver.Count(d => FeaturesFor(d.Fingerprint) is not null);
        Console.WriteLine($"银标准 {silver.Count} 首里有和声轮廓的 {withFeatures} 首，其中时间轴也齐的 {usable.Count} 首" +
                          $"（没标注、有和声轮廓的 {unlabeled.Count(d => FeaturesFor(d.Fingerprint) is not null)} 首）");

        if (usable.Count == 0)
        {
            Console.WriteLine($"尚无足够的和声轮廓数据（{usable.Count} 首）");
            return;
        }

        // ---- G0-3：可分性 ----
        // 时间基准：学到的时间轴 + ChorusFusionBridge.TimelineShiftMs（运行时就是这么用的），另外扫一圈偏移看哪个最好；
        // TTML 自己的起点也算一遍（它是真实的曲目时间，拿来和学到的时间轴对照）。
        Console.WriteLine($"可分性（副歌行 vs 另一遍副歌对应行 ↔ 副歌行 vs 主歌行，AUC，G0-3 门槛 ≥ 0.85）：");
        foreach (var shift in new long[] { -2000, -1500, -1000, -500, 0, 500, 1000 })
        {
            var sample = new SeparabilitySample();
            foreach (var (lines, structure, offsets, f) in usable)
            {
                var starts = offsets.Select(o => o >= 0 ? Math.Max(0, o + shift) : -1).ToArray();
                AudioChorusEvaluation.CollectSeparability(f.Features!, structure, lines, starts, f.DurationMs, sample);
            }

            var mark = shift == ChorusFusionBridge.TimelineShiftMs ? "（运行时）" : string.Empty;
            Console.WriteLine($"  学到的时间轴 {shift,6:+0;-0;0}ms{mark}: {sample.Songs} 首 正例 {sample.Positives.Count}（换了词的 {sample.ChangedWords.Count}） " +
                              $"负例 {sample.Negatives.Count}  AUC 不移调 {Format(sample.AucNoShift)}（换了词的 {Format(sample.AucChangedWordsNoShift)}）  " +
                              $"逐对取最好移调 {Format(sample.Auc)}（换了词的 {Format(sample.AucChangedWords)}）");
        }

        var ttml = new SeparabilitySample();
        foreach (var (lines, structure, _, f) in usable.Where(u => u.Structure.IsLineTimed))
        {
            AudioChorusEvaluation.CollectSeparability(f.Features!, structure, lines, structure.Begins.ToArray(), f.DurationMs, ttml);
        }

        Console.WriteLine($"  TTML 起点（不偏移）: {ttml.Songs} 首 正例 {ttml.Positives.Count}（换了词的 {ttml.ChangedWords.Count}） 负例 {ttml.Negatives.Count}  " +
                          $"AUC 不移调 {Format(ttml.AucNoShift)}（换了词的 {Format(ttml.AucChangedWordsNoShift)}）  " +
                          $"逐对取最好移调 {Format(ttml.Auc)}（换了词的 {Format(ttml.AucChangedWords)}）");

        // ---- G1：音频补认对 Apple 标注（装作没有 Chorus 标注：文本 + 段落吸附，与运行时一致）----
        var textCard = new ChorusScoreCard();
        var combinedCard = new ChorusScoreCard();
        var detectedText = new ChorusScoreCard();
        var detectedCombined = new ChorusScoreCard();
        int augmentedTrue = 0, augmentedFalse = 0, augmentedSongs = 0;
        var reasons = new Dictionary<string, int>();
        foreach (var (lines, structure, offsets, f) in usable)
        {
            var text = ChorusDetector.Detect(lines);
            var current = ChorusResolver.SnapUnlabeled
                ? ChorusResolver.SnapToSections(text, structure.Sections, ChorusResolver.SnapTolerance, lines)
                : text;
            var marks = ChorusEvaluation.Marks(current);
            var outcome = ChorusFusionBridge.Run(text, marks, offsets, f.Features, f.DurationMs);

            reasons[outcome.Reason] = reasons.GetValueOrDefault(outcome.Reason) + 1;
            textCard.Add(marks, structure);
            combinedCard.Add(outcome.Combined, structure);
            if (marks.Any(m => m))
            {
                detectedText.Add(marks, structure);
                detectedCombined.Add(outcome.Combined, structure);
            }

            if (outcome.AugmentedLines > 0) augmentedSongs++;
            for (var i = 0; i < lines.Length; i++)
            {
                if (!outcome.AudioLines[i]) continue;
                if (structure.Parts[i] == SongPart.Chorus) augmentedTrue++;
                else augmentedFalse++;
            }
        }

        var augmented = augmentedTrue + augmentedFalse;
        Console.WriteLine($"音频补认（{usable.Count} 首，影子模式下的同一套算法）：补了 {augmentedSongs} 首 {augmented} 行，" +
                          $"其中 Apple 标 Chorus 的 {augmentedTrue} 行（补标精确率 {(augmented == 0 ? "-" : $"{augmentedTrue / (double)augmented:P1}")}）；" +
                          $"原因 {string.Join(" ", reasons.OrderByDescending(r => r.Value).Select(r => $"{r.Key}={r.Value}"))}");
        Console.WriteLine($"  文本（+吸附）   P {textCard.Precision:P1} R {textCard.Recall:P1} F {textCard.F1:P1} (TP {textCard.TruePositives} FP {textCard.FalsePositives} FN {textCard.FalseNegatives})");
        Console.WriteLine($"  文本 + 音频补认 P {combinedCard.Precision:P1} R {combinedCard.Recall:P1} F {combinedCard.F1:P1} (TP {combinedCard.TruePositives} FP {combinedCard.FalsePositives} FN {combinedCard.FalseNegatives})");
        Console.WriteLine($"  文本已检出的 {detectedText.Songs} 首上召回 {detectedText.Recall:P1} → {detectedCombined.Recall:P1}" +
                          $"（+{(detectedCombined.Recall - detectedText.Recall) * 100:F1} 个点）");

        var passes = AudioChorusEvaluation.PassesG1(
            usable.Count, augmentedTrue, augmentedFalse, detectedText.Recall, detectedCombined.Recall, G1MinSongs);
        Console.WriteLine($"G1 闸（≥ {G1MinSongs} 首、补标精确率 ≥ 90%、文本已检出的歌上召回 +15 个点）：{(passes ? "通过" : "不通过")}" +
                          $"（ChorusFusion.ApplyToDisplay 现在是 {ChorusFusion.ApplyToDisplay}）");
        if (usable.Count < G1MinSongs) Console.WriteLine($"尚无足够的和声轮廓数据（{usable.Count} 首）");
    }

    private static string Format(double value) => double.IsFinite(value) ? value.ToString("F3") : "-";

    private static double Median(List<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        var n = sorted.Count;
        return n % 2 == 1 ? sorted[n / 2] : (sorted[n / 2 - 1] + sorted[n / 2]) / 2;
    }

    private static double Quantile(List<double> sorted, double q) =>
        sorted[Math.Min(sorted.Count - 1, (int)(q * sorted.Count))];
}
