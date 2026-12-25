using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Translation;

namespace LyricGloss.Core.Lyrics;

/// <summary>离线推算出来的一行。</summary>
public sealed record OfflineLine(int Index, string Original, TimelineConfidence Confidence);

/// <summary>
/// 歌词页看不见时的歌词来源：从本机档案里按播放时间推算当前行。
///
/// **它永远排在实时 UIA 之后。** 只有当没有合格宿主、或者宿主有但连
/// <c>ApplyHold</c> 都救不回高亮行时，才轮到它出场，且界面上要标记为推算。
///
/// 这里只负责"挑哪一份档案"和"此刻是第几行"。译文的取用仍然走渲染层原本那三道校验 ——
/// 原文与译文这次都来自同一个库，人会下意识觉得"肯定对得上"从而省掉逐行比对，
/// 那正是错行最容易溜进来的地方。
///
/// 时间轴 = 学到的锚点，空洞按 Apple TTML 的逐行起点补（<see cref="TimelineSynthesis"/>，开关可关）。
/// 补洞**只在这里、只在内存里**做，不写进 <c>timelines</c>：那张表旧值优先，写进去就再也被真实观测盖不掉了。
/// </summary>
public sealed class OfflineLyricSource
{
    /// <summary>
    /// 全局标定多久重算一次。它要扫一遍 timelines ⨝ song_structure（本机 ~130 行 JSON，几毫秒），
    /// 只在需要用 TTML 补洞时才算；一小时一次足够跟上「又学全了几首」。
    /// </summary>
    private const long CalibrationRefreshMs = 60 * 60 * 1000;

    /// <summary>库读不出来时隔多久再试一次。每一拍都会来问，坏着的库不能每拍都读一遍。</summary>
    private const long UnreadableRetryMs = 10_000;

    private const string UnreadableNotice = "本机档案读不出来 —— 打开歌词页照常显示";

    private readonly TranslationCache _cache;
    private readonly CacheGuard _guard;
    private readonly Func<bool> _useAppleTiming;
    private readonly Func<long> _clock;

    private LyricArchive? _archive;
    private TimelineIndex? _index;
    private TimelineComposition? _composition;

    private TimelineCalibration? _calibration;
    private long _calibratedAtMs;

    // 上一次尝试用的全部输入。都没变才敢复用上次的结论 —— 尤其是**失败**的那个。
    private string _attemptKey = string.Empty;
    private long _attemptDurationMs = -1;
    private long _attemptRevision = -1;
    private bool _attemptAppleTiming;
    private bool _attemptSucceeded;

    /// <summary>上一次是库读不出来（不是「没有档案」）：到这个时刻再试。没在等时是 null。</summary>
    private long? _unreadableUntilMs;

    /// <param name="useAppleTiming">
    /// 要不要拿 Apple TTML 的逐行起点补时间轴的空洞（设置「读取 Apple Music 的段落标注」与「用段落标注里的时刻补时间轴」都开着）。
    /// 不给就是不用 —— 只按学到的走，与原来逐位相同。
    /// </param>
    /// <param name="clock">毫秒时钟（默认 <c>Environment.TickCount64</c>），决定标定多久重算一次、库读不出来时隔多久再试。</param>
    /// <param name="guard">读库的兜底。控制器传它自己那一份（库被占用时大家一起歇）；不给就自己建一份。</param>
    public OfflineLyricSource(
        TranslationCache cache, Func<bool>? useAppleTiming = null, Func<long>? clock = null, CacheGuard? guard = null)
    {
        _cache = cache;
        _guard = guard ?? new CacheGuard(cache);
        _useAppleTiming = useAppleTiming ?? (static () => false);
        _clock = clock ?? (static () => Environment.TickCount64);
    }

    /// <summary>当前选中的档案。没有可用档案时为 null。</summary>
    public LyricArchive? Archive => _archive;

    public string DocFingerprint => _archive?.DocFingerprint ?? string.Empty;

    public IReadOnlyList<string> Lines => _archive?.Lines ?? [];

    /// <summary>
    /// 上一次 <see cref="Load"/> 为什么没成，给用户看的一句话。成功时是空串。
    ///
    /// 分开说是必要的：「从没听过」与「听过但时间轴没学全」的解法完全不同 ——
    /// 后者要的是**开着歌词页播放**（暂停时 Apple Music 会把高亮整个淡掉，学不到东西），
    /// 而不是再打开一次歌词页。两种情况给同一句话，用户只能反复试。
    /// </summary>
    public string LastFailure { get; private set; } = string.Empty;

    /// <summary>
    /// 上一次挑档案时，最好的那一份学到了多少。没有任何档案时是 <see cref="TimelineProgress.None"/>。
    ///
    /// 给界面用：用户唯一能做的事就是"开着歌词页再放一遍"，
    /// 而他需要看得见这件事到底有没有进展 —— 看不见数字的时候，
    /// "再听一遍"和"已经听过了"在他那边是同一种体验。
    /// </summary>
    public TimelineProgress Progress { get; private set; } = TimelineProgress.None;

    /// <summary>
    /// 挑不出可用档案时，候选里最好的那一份（锚点最多）。都能用时为 null。
    ///
    /// 给上层拿去补时间轴用：**它的 <c>Lines</c> 是 Apple Music 自己的原文**，
    /// 与实时快照同源，只是一个来自 UIA、一个来自磁盘。
    /// 拿它跟 lrclib 逐行比对，与拿实时快照比对是同一件事、同样的安全性 ——
    /// 而它不需要用户把歌词页开着。
    /// </summary>
    public LyricArchive? BestCandidate { get; private set; }

    /// <summary>
    /// 挑中的那份时间轴是怎么合成的（学到几行、TTML 补了几行、否决了几行、偏移多少）。没挑中时为 null。
    /// 只有计数与毫秒，给日志用。
    /// </summary>
    public TimelineComposition? Composition => _composition;

    /// <summary>某一行的起点是学到的还是 TTML 补的。给帧日志用；没挑中档案、下标越界时是 <see cref="AnchorBasis.None"/>。</summary>
    public AnchorBasis BasisAt(int index) =>
        _composition is { } c && index >= 0 && index < c.Basis.Length ? c.Basis[index] : AnchorBasis.None;

    /// <summary>
    /// 为这首歌挑一份档案。曲目没变时是空操作，不会重复查库。
    /// </summary>
    /// <returns>挑到了可用档案返回 true。</returns>
    public bool Load(TrackInfo track, TimeSpan duration)
    {
        var key = TrackIdentity.KeyFor(track.Title, track.Artist);
        if (key.Length == 0)
        {
            Clear();
            return false;
        }

        // 曲目身份用 (曲名, 艺人, 专辑) 而不是 TrackKey：TrackKey 只含前两者，
        // 而同一位艺人在单曲版与专辑版里的同名曲歌词可能不同。
        var identity = key + '\u0001' + track.Album;
        var durationMs = (long)duration.TotalMilliseconds;
        var revision = _cache.ArchiveRevision;
        var appleTiming = _useAppleTiming();

        // **失败也是一个会过期的结论，不能永久固化。**
        // 原本这里只比曲目：一旦失败就再也不重查，直到用户切歌。于是两件事都坏了 ——
        // 边听边学新添的锚点永远不会被看见；而换歌那一瞬 SMTC 的时长还是上一首的
        // （曲目与时间轴是两个独立事件，到达顺序不保证），被它误杀掉的好档案
        // 会一直被误杀下去。实测：42/42 全满的档案被卡在"时间轴没学全"上不动。
        //
        // 所以判重要连输入一起比，都没变时才复用结论 —— 那时确实无事可做。
        // 「用 TTML 补时间轴」的开关也是输入：拨了它，同一首歌该换一份表。
        if (identity == _attemptKey
            && durationMs == _attemptDurationMs
            && revision == _attemptRevision
            && appleTiming == _attemptAppleTiming
            && (_unreadableUntilMs is not { } retryAt || _clock() < retryAt))
        {
            return _attemptSucceeded;
        }

        _attemptKey = identity;
        _attemptDurationMs = durationMs;
        _attemptRevision = revision;
        _attemptAppleTiming = appleTiming;
        _attemptSucceeded = false;
        _archive = null;
        _index = null;
        _composition = null;
        BestCandidate = null;
        Progress = TimelineProgress.None;
        _unreadableUntilMs = null;

        // 这里跑在界面线程上（推算定时器、看门狗、每一拍采集）。原来没有兜底，库里坏一页就整个程序退出。
        // 「读不出来」和「没有档案」要分开：后者会劝用户再听一遍，前者听多少遍都没用。
        var candidates = _guard.Read<IReadOnlyList<LyricArchive>?>(
            "读档案",
            cache => MisfiledArchives.Exclude(
                cache.FindArchives(track.Title, track.Artist), durationMs, cache.FindArchiveTracks),
            null);

        if (candidates is null)
        {
            _unreadableUntilMs = _clock() + UnreadableRetryMs;
            LastFailure = UnreadableNotice;
            return false;
        }

        if (candidates.Count == 0)
        {
            LastFailure = "这首还没听过 —— 开着歌词页放一遍就有了";
            Log.WriteDeduped("[歌词条]", "离线：本机没有这首歌的档案");
            return false;
        }

        // 每份候选都先合成一遍：学到的锚点优先，空洞按 TTML 补（开关开着、库里有这份指纹的逐行起点时）。
        // 「能不能用」按合成之后的表判 —— 一首从没学到时间轴、但 Apple 的 TTML 逐字节对得上的歌，这就能离线显示了。
        // 档案本身（BestCandidate、失败提示、进度）仍然按**学到的**说：用户能做的事只跟学到的有关。
        var calibration = appleTiming ? Calibration() : TimelineCalibration.Default;
        var composed = new Dictionary<LyricArchive, TimelineComposition>(ReferenceEqualityComparer.Instance);
        foreach (var candidate in candidates)
        {
            var structure = appleTiming ? ReadStructure(candidate.DocFingerprint) : null;
            composed[candidate] = TimelineSynthesis.Compose(candidate.Offsets, structure, candidate.Lines.Count, calibration);
        }

        var usable = candidates
            .Where(a => IsUsable(a, composed[a]) && a.DurationMatches(durationMs))
            .OrderByDescending(a => a.LastLiveAt)
            .ThenByDescending(a => a.AnchorCount)
            .ToArray();

        if (usable.Length == 0)
        {
            var best = candidates.OrderByDescending(a => a.AnchorCount).First();
            BestCandidate = best;
            Progress = new TimelineProgress(best.AnchorCount, best.Lines.Count);
            LastFailure = Describe(best, durationMs);

            // **判据要写进日志，不能只写数字。** 上一版这里只记锚点数，
            // 于是排障时看到"42/42 个锚点却不可用"完全无从下手，只能回去读代码推理
            // 它是被哪一道判据毙掉的 —— 而这个项目已经因为靠猜浪费过两整轮。
            Log.WriteDeduped("[歌词条]",
                $"离线：{candidates.Count} 份档案都不可用｜最好的一份 " +
                $"{best.AnchorCount}/{best.Lines.Count} 锚点，偏移表 {best.Offsets.Count} 项，" +
                $"档案时长 {best.DurationMs / 1000}s，当前时长 {durationMs / 1000}s，" +
                $"判据={RejectReason(best, durationMs)}，" +
                $"TTML={(!appleTiming ? "关" : composed[best].TtmlTimed ? $"补了{composed[best].FromTtml}行" : "没有")}");
            return false;
        }

        // 两份档案在同一秒被实时确认过、且行数不同 —— 分不清哪一份对应当前这个宿主。
        // 挑错的后果是整首歌稳定差一行，而用户只能描述成"有时候差一行"，无从定位。
        // 宁可不显示，把"宁可无译文"推广成"宁可无行"。
        if (usable.Length > 1
            && usable[0].LastLiveAt == usable[1].LastLiveAt
            && usable[0].Lines.Count != usable[1].Lines.Count)
        {
            LastFailure = "分不清是哪一版排版 —— 开着歌词页把这首放完就能定下来";
            Progress = new TimelineProgress(usable[0].AnchorCount, usable[0].Lines.Count);
            Log.WriteDeduped("[歌词条]",
                $"离线：{usable.Length} 份档案难分伯仲（{usable[0].Lines.Count} 行 vs {usable[1].Lines.Count} 行），不显示");
            return false;
        }

        var chosen = usable[0];
        var composition = composed[chosen];
        var index = TimelineIndex.Build(composition.Offsets, chosen.Lines.Count);
        if (index is null)
        {
            Progress = new TimelineProgress(chosen.AnchorCount, chosen.Lines.Count);
            LastFailure = "时间轴还不够完整 —— 开着歌词页把这首放完就好了";
            Log.WriteDeduped("[歌词条]",
                $"离线：档案有时间轴但造不出索引（{chosen.AnchorCount}/{chosen.Lines.Count} 锚点，" +
                $"偏移表 {chosen.Offsets.Count} 项）");
            return false;
        }

        _archive = chosen;
        _index = index;
        _composition = composition;
        BestCandidate = null;
        _attemptSucceeded = true;
        LastFailure = string.Empty;

        // 进度只数**学到的**（TTML 补的不算）：歌词条上那句「时间轴 n/m」是在告诉用户再听一遍还有没有用。
        Progress = new TimelineProgress(chosen.AnchorCount, chosen.Lines.Count);

        // 依据只记数字：学到几行、TTML 补了几行、否决了几行、偏移多少、偏移取的是这首自己的还是全局的。
        var basis = composition.UsedTtml
            ? $" 依据=学到{composition.Learned}+TTML补{composition.FromTtml}" +
              (composition.Vetoed > 0 ? $" 否决={composition.Vetoed}" : string.Empty) +
              $" 偏移={composition.OffsetMs}ms 本首={composition.SongPairs}对 " +
              $"全局={calibration.CenterMs}ms{(calibration.Measured ? string.Empty : "(默认)")}"
            : $" 依据=学到{composition.Learned}";

        Log.Write($"[歌词条] 离线档案就绪 指纹={Short(chosen.DocFingerprint)} " +
                  $"行数={chosen.Lines.Count} 锚点={index.AnchorCount} " +
                  $"覆盖={index.Coverage:P0} 过期阈值={index.StaleLimit.TotalSeconds:F0}s " +
                  $"候选={candidates.Count}{basis}");

        return true;
    }

    /// <summary>合成之后的表够不够用：与 <see cref="LyricArchive.IsUsable"/> 同一个判据（长度相符、至少两个锚点）。</summary>
    private static bool IsUsable(LyricArchive archive, TimelineComposition composition)
    {
        if (archive.Lines.Count == 0 || composition.Offsets.Length != archive.Lines.Count) return false;

        var anchors = 0;
        foreach (var offset in composition.Offsets)
        {
            if (offset >= 0 && ++anchors >= 2) return true;
        }

        return false;
    }

    /// <summary>补洞是附加的：读不到结构就只按学到的走，不能让挑档案整个失败。</summary>
    private SongStructure? ReadStructure(string fingerprint) =>
        _guard.Read("读段落结构", cache => cache.GetStructure(fingerprint), null);

    /// <summary>
    /// 全局标定（学到的 − TTML 的常量）。按需算、一小时重算一次；结论变了才记日志。
    /// 只在要用 TTML 补洞时才走到这里，开关关着时一次都不扫。
    /// </summary>
    private TimelineCalibration Calibration()
    {
        var now = _clock();
        if (_calibration is { } cached && now - _calibratedAtMs < CalibrationRefreshMs) return cached;

        // 读不出来就用默认值。
        var fresh = _guard.Read(
            "读时间轴标定", cache => TimelineSynthesis.Calibrate(cache.ListTimelineCalibration()), TimelineCalibration.Default);

        if (_calibration != fresh)
        {
            Log.Write($"[时间轴] TTML 标定 歌数={fresh.Songs} 常量={fresh.CenterMs}ms" +
                      $"（{(fresh.Measured ? $"本机每首中位数的 {TimelineSynthesis.CalibrationQuantile:P0} 分位" : $"不到 {TimelineSynthesis.MinCalibrationSongs} 首，用默认值")}）" +
                      $" 补洞偏移={fresh.CenterMs + TimelineSynthesis.MarginMs}ms");
        }

        _calibration = fresh;
        _calibratedAtMs = now;
        return fresh;
    }

    public void Clear()
    {
        _archive = null;
        _index = null;
        _composition = null;
        BestCandidate = null;
        _attemptKey = string.Empty;
        _attemptDurationMs = -1;
        _attemptRevision = -1;
        _attemptAppleTiming = false;
        _attemptSucceeded = false;
        _unreadableUntilMs = null;
        LastFailure = string.Empty;
        Progress = TimelineProgress.None;
    }

    /// <summary>
    /// 这份档案为什么用不了，给用户看的一句话。
    ///
    /// 分四种说，因为**解法完全不同**：换一版歌 / 要真的按播放 / 要放完 / 档案本身坏了。
    /// 上一版把它们全归成"开着歌词页把这首放完"，于是 42/42 全满的档案也照样劝人再听一遍 ——
    /// 用户照做，撞第二次，然后合理地断定这个功能就是不能用。
    /// </summary>
    private static string Describe(LyricArchive best, long durationMs)
    {
        // 时长对不上放在最前面，但只在这份档案本来就完整时才这么说 ——
        // 一份既不完整又对不上时长的档案，"再放一遍"仍然是对的建议（它会重新归档）。
        if (best.IsUsable && !best.DurationMatches(durationMs))
        {
            return $"档案是另一个版本（档案 {Seconds(best.DurationMs)}，正在放的 {Seconds(durationMs)}）";
        }

        if (best.Offsets.Count > 0 && best.Offsets.Count != best.Lines.Count)
        {
            return $"时间轴与歌词行数对不上（{best.Offsets.Count} / {best.Lines.Count}）—— 再放一遍会重建";
        }

        return best.AnchorCount == 0
            ? $"时间轴 0/{best.Lines.Count} —— 要开着歌词页**播放**，暂停时学不到"
            : $"时间轴 {best.AnchorCount}/{best.Lines.Count} —— 开着歌词页把这首放完";
    }

    /// <summary>日志用的短判据名。与 <see cref="Describe"/> 一一对应。</summary>
    private static string RejectReason(LyricArchive best, long durationMs)
    {
        if (best.Lines.Count == 0) return "档案没有原文";
        if (best.Offsets.Count != best.Lines.Count) return "偏移表长度不符";
        if (best.AnchorCount < 2) return "锚点不足 2";
        if (!best.DurationMatches(durationMs)) return "时长不符";
        return "未知";
    }

    private static string Seconds(long ms) =>
        ms <= 0 ? "未知" : $"{ms / 60000}:{ms / 1000 % 60:00}";

    /// <summary>
    /// 此刻该显示第几行。没有档案、位置在第一个锚点之前、或者锚点已过期时返回 null。
    /// </summary>
    /// <param name="position">播放位置，**调用方要先减掉时间轴补偿**。</param>
    public OfflineLine? Locate(TimeSpan position)
    {
        if (_archive is null || _index is null) return null;

        var hit = _index.Locate(position);
        if (!hit.HasLine) return null;
        if (hit.Index >= _archive.Lines.Count) return null;

        return new OfflineLine(hit.Index, _archive.Lines[hit.Index], hit.Confidence);
    }

    private static string Short(string fingerprint) =>
        fingerprint.Length <= 8 ? fingerprint : fingerprint[..8];
}
