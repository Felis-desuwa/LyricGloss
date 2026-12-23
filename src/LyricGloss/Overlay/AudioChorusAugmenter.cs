using System.Collections.Concurrent;
using System.Diagnostics;
using LyricGloss.Core.Audio;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Lyrics;

namespace LyricGloss.Overlay;

/// <summary>音频补认要的三样东西：这首歌的和声轮廓、这份歌词学到的时间轴、时长。<see cref="FeaturesStamp"/> 写一次变一次。</summary>
internal sealed record FusionMaterial(ChromaFeatures Features, long FeaturesStamp, IReadOnlyList<long> Offsets, long DurationMs);

/// <summary>
/// 副歌的音频补强（<see cref="IChorusAugmenter"/> 的实现）：拿听过一遍记下的和声轮廓，补认**换了词的那几遍副歌**。
///
/// <para>
/// **现在是影子模式**（<see cref="ChorusFusion.ApplyToDisplay"/> = false）：照样在后台跑、照样记一条
/// 「[副歌] 音频补认(影子) …」，但 <see cref="Augment"/> 永远返回 null、<see cref="StampFor"/> 永远是 0 ——
/// 于是副歌表缓存里那张表与没有这个类时逐位相同，歌词条上亮不亮一点不变。为什么先影子：见那个常量的注释（G1 还没量）。
/// </para>
///
/// <para>
/// 只在文本那条路上被问到（<see cref="ChorusResolver"/>：有 Apple Chorus 标注的歌标注说了算，不补强）。
/// 每个 (指纹, 特征版本, 时间轴版本) 只跑一次，跑在后台（线程池）；UI 线程上只有字典查找。
/// 歌词与歌的对应只认档案（<c>TranslationCache.FindArchiveTracks</c>），不认「此刻 SMTC 报的是哪首」——
/// 换歌那一瞬快照可能还是上一首的。
/// </para>
///
/// 日志只有数字与原因码，不含任何歌词。
/// </summary>
internal sealed class AudioChorusAugmenter : IChorusAugmenter, IDisposable
{
    private readonly Func<bool> _enabled;
    private readonly Func<string, int, (FusionMaterial? Material, string Why)> _load;
    private readonly Action<Action> _run;
    private readonly Action<string> _log;
    private readonly bool _apply;

    /// <summary>生效模式下跑出来的结论（影子模式下永远是空的）。</summary>
    private readonly ConcurrentDictionary<string, Applied> _applied = new(StringComparer.Ordinal);

    /// <summary>正在后台跑的指纹。</summary>
    private readonly ConcurrentDictionary<string, byte> _inflight = new(StringComparer.Ordinal);

    /// <summary>每个指纹上一次跑的时候用的是哪一版输入（特征版本 | 时间轴哈希，或者没跑成的原因）。一样就不再跑、不再记。</summary>
    private readonly ConcurrentDictionary<string, string> _evaluated = new(StringComparer.Ordinal);

    private long _generation;
    private long _stamp;
    private volatile bool _disposed;

    private sealed record Applied(long Stamp, int LineCount, bool[] Audio);

    /// <param name="enabled">设置「边听边记住歌曲结构」。关着时不跑，存着的和声轮廓也不用。</param>
    /// <param name="load">在后台线程上取这份指纹的材料；取不到时返回 (null, 原因)。</param>
    /// <param name="run">测试用：怎么把活交给后台。默认线程池。</param>
    /// <param name="log">测试用。默认写诊断日志（只有数字）。</param>
    /// <param name="applyToDisplay">测试用。默认 <see cref="ChorusFusion.ApplyToDisplay"/>。</param>
    public AudioChorusAugmenter(
        Func<bool> enabled,
        Func<string, int, (FusionMaterial? Material, string Why)> load,
        Action<Action>? run = null,
        Action<string>? log = null,
        bool applyToDisplay = ChorusFusion.ApplyToDisplay)
    {
        _enabled = enabled;
        _load = load;
        _run = run ?? (static work => Task.Run(work));
        _log = log ?? Log.Write;
        _apply = applyToDisplay;
    }

    /// <summary>生效模式下，一份指纹的补认结论一落地就换一个新号，副歌表按它重算；影子模式下永远是 0。</summary>
    public long StampFor(string fingerprint) =>
        _apply && _applied.TryGetValue(fingerprint, out var applied) ? applied.Stamp : 0;

    /// <summary>
    /// 副歌表缓存没命中时在 UI 线程上调。**影子模式下永远返回 null**（只把活排进后台）；
    /// 生效模式下有结论就返回「当前标记 ∪ 音频补认」。
    /// </summary>
    public bool[]? Augment(in ChorusAugmentInput input)
    {
        if (_disposed || !_enabled()) return null;

        var fingerprint = input.Fingerprint;
        if (fingerprint.Length == 0 || input.Lines.Count == 0) return null;

        var marks = ChorusEvaluation.Marks(input.Current);
        Schedule(fingerprint, input.Lines, marks);

        if (!_apply || !_applied.TryGetValue(fingerprint, out var applied) || applied.LineCount != marks.Length) return null;

        var combined = (bool[])marks.Clone();
        for (var i = 0; i < combined.Length; i++) combined[i] |= applied.Audio[i];
        return combined;
    }

    /// <summary>清空档案 / 缓存时调：跑到一半的结论不再落地，记住的「跑过了」也忘掉。</summary>
    public void Forget()
    {
        Interlocked.Increment(ref _generation);
        _applied.Clear();
        _evaluated.Clear();
    }

    private void Schedule(string fingerprint, IReadOnlyList<string> lines, bool[] marks)
    {
        if (!_inflight.TryAdd(fingerprint, 0)) return;

        // 原文拷一份：实时快照那份是每拍新建的数组，档案那份是只读列表，拷一份最省心。只在内存里用，不落任何地方。
        var text = lines.ToArray();
        var generation = Interlocked.Read(ref _generation);

        try
        {
            _run(() => Evaluate(fingerprint, text, marks, generation));
        }
        catch (Exception ex)
        {
            _inflight.TryRemove(fingerprint, out _);
            _log($"[副歌] 音频补认排不进后台：{ex.GetType().Name}");
        }
    }

    private void Evaluate(string fingerprint, string[] lines, bool[] marks, long generation)
    {
        try
        {
            if (_disposed) return;

            var (material, why) = _load(fingerprint, lines.Length);
            if (material is null)
            {
                // 同一个原因只记一次（每次播放都会问一遍，没听完一整遍之前答案不会变）。
                if (_evaluated.TryGetValue(fingerprint, out var last) && last == why) return;
                if (Interlocked.Read(ref _generation) != generation) return;
                _evaluated[fingerprint] = why;
                _log($"[副歌] 音频补认({Mode}) 指纹={Short(fingerprint)} 跳过：{why}");
                return;
            }

            var key = $"{material.FeaturesStamp}|{TimelineHash(material.Offsets)}";
            if (_evaluated.TryGetValue(fingerprint, out var previous) && previous == key) return;

            var clock = Stopwatch.StartNew();
            var detected = ChorusDetector.Detect(lines);
            var outcome = ChorusFusionBridge.Run(detected, marks, material.Offsets, material.Features, material.DurationMs);
            clock.Stop();

            if (_disposed || Interlocked.Read(ref _generation) != generation) return;
            _evaluated[fingerprint] = key;

            var d = outcome.Fusion?.Diagnostics;
            _log($"[副歌] 音频补认({Mode}) 指纹={Short(fingerprint)} 补 {outcome.AugmentedLines} 行 / {outcome.AugmentedSegments} 段 " +
                 $"τa={Number(d?.Threshold)} 原因={outcome.Reason} 正例={d?.Positives ?? 0} 负例={d?.Negatives ?? 0} " +
                 $"P10={Number(d?.PositiveP10)} P50={Number(d?.PositiveP50)} N95={Number(d?.NegativeP95)} " +
                 $"移调={d?.Shift ?? -1} 覆盖={(d?.Coverage ?? 0):P0} 种子覆盖={(d?.SeedCoverage ?? 0):P0} " +
                 $"窗={d?.WindowsTried ?? 0} 拒(节奏/位置/音频/护栏)={d?.RhythmRejected ?? 0}/{d?.PositionRejected ?? 0}/" +
                 $"{d?.AudioRejected ?? 0}/{d?.GuardRejected ?? 0} 耗时={clock.Elapsed.TotalMilliseconds:F1}ms");

            if (_apply && outcome.AugmentedLines > 0)
            {
                _applied[fingerprint] = new Applied(Interlocked.Increment(ref _stamp), lines.Length, outcome.AudioLines);
            }
        }
        catch (Exception ex)
        {
            // 补认是纯附加的东西（而且现在是影子），出错只记一条，绝不影响副歌表与出帧。
            Log.WriteDeduped("[副歌]", $"音频补认失败：{ex.GetType().Name}");
        }
        finally
        {
            _inflight.TryRemove(fingerprint, out _);
        }
    }

    private string Mode => _apply ? "生效" : "影子";

    private static string Number(double? value) =>
        value is { } v && double.IsFinite(v) ? v.ToString("F3") : "-";

    /// <summary>时间轴的指纹：FNV-1a 过一遍毫秒表。学到新锚点就变，补认跟着重跑。</summary>
    private static string TimelineHash(IReadOnlyList<long> offsets)
    {
        unchecked
        {
            var hash = 14695981039346656037UL;
            foreach (var value in offsets)
            {
                hash ^= (ulong)value;
                hash *= 1099511628211UL;
            }

            return hash.ToString("x16");
        }
    }

    private static string Short(string fingerprint) =>
        fingerprint.Length <= 8 ? fingerprint : fingerprint[..8];

    public void Dispose() => _disposed = true;
}
