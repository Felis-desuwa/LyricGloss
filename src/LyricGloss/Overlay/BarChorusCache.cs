using System.Diagnostics;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Lyrics;

namespace LyricGloss.Overlay;

/// <summary>
/// 歌词条的副歌表，按 (指纹, 行数, 结构版本, 补强版本) 缓存。控制器每出一帧问一次「这一行是不是副歌」。
///
/// 依据按 <see cref="ChorusResolver"/> 的顺序定：Apple 的段落标注（本机 TTML 缓存里有 Chorus 的，约四分之一）
/// 优先，其次纯文本检测器，再留一个补强的口子（<see cref="IChorusAugmenter"/>；运行时接的是环回音频那条路 <c>AudioChorusAugmenter</c>，影子模式 —— 只跑不改亮不亮）。
///
/// 单看文本时结果是行文本的纯函数，而指纹就是行文本的哈希，同一个键永远对应同一个结果。
/// **但段落结构是晚到的**：歌词页一开、快照先到，Apple Music 那份 TTML 要过几百毫秒到几秒才落到缓存里、
/// 再被后台读出来。所以键里带着结构的版本号 —— 不带的话，同一个指纹会一直抱着那张先算出来的纯文本表，
/// 直到换歌才轮到 Apple 的标注，而那时这首已经唱完了。补强版本同理（音频是边听边学的）。
///
/// 单独成类是为了能测。错了都不报错：
/// <list type="bullet">
///   <item>命中时还去取行文本（<c>ToTextArray</c> 每次新分配一个数组）或者重新规范化 ——
///         实时链路 50–200ms 一拍、推算 250ms 一拍，全在 UI 线程上。所以取文本的回调带着
///         状态参数传进来，调用方写 <c>static</c> lambda，命中时一个对象都不分配；</item>
///   <item>只存一条 —— 同一首歌同时活着好几份指纹：主窗口的实时快照（实测 58 行）、
///         迷你播放器的（57 行）、离线挑中的档案（可能是其中任一份）。托管刚点开歌词页的
///         1.2 秒里实时会回落到推算，只存一条就会在两个指纹之间来回重算。容量给 4；</item>
///   <item>只按指纹认 —— 指纹碰撞、库被手改时行数会对不上，多比一个行数几乎不花钱
///         （照 <c>ResolveArchiveTranslation</c> 的顾虑）。</item>
/// </list>
///
/// **不是线程安全的，也不必是**：出帧全在 UI 线程上。只许从 UI 线程上的路径清
/// （<c>ResetBarForNewTrack</c> / <c>AttachBar(null)</c> / <c>DisposeBar</c> / <c>ClearArchives</c>）——
/// 绝不能挂到 <c>InvalidateHold</c> 或 SMTC 的事件处理器上，那两处是在 WinRT / 采样线程上直接调的。
/// </summary>
internal sealed class BarChorusCache
{
    /// <summary>主窗口 + 迷你播放器 + 档案，再留一格给切歌那一瞬的上一首。</summary>
    public const int Capacity = 4;

    private readonly Func<IReadOnlyList<string>, ChorusMap> _detect;
    private readonly Action<string> _log;
    private readonly IChorusAugmenter _augmenter;

    /// <summary>最近用过的在前。最多 <see cref="Capacity"/> 条，线性找比字典快，也不分配。</summary>
    private readonly List<Entry> _entries = new(Capacity);

    private sealed record Entry(
        string Fingerprint, int LineCount, long StructureRevision, long AugmentStamp, ChorusMap Map, ChorusBasis Basis);

    /// <param name="detect">测试用：换成一个会数次数的委托。默认就是 <see cref="ChorusDetector.Detect"/>。</param>
    /// <param name="log">测试用。默认写诊断日志（只有数字）。</param>
    /// <param name="augmenter">补强步骤（音频那条路以后接在这里）。默认不补强。</param>
    public BarChorusCache(
        Func<IReadOnlyList<string>, ChorusMap>? detect = null, Action<string>? log = null,
        IChorusAugmenter? augmenter = null)
    {
        _detect = detect ?? ChorusDetector.Detect;
        _log = log ?? Log.Write;
        _augmenter = augmenter ?? NoChorusAugmentation.Instance;
    }

    /// <summary>现在缓存着几条。测试用。</summary>
    public int Count => _entries.Count;

    /// <summary>
    /// 第 <paramref name="index"/> 行是不是副歌。没命中时才通过 <paramref name="lines"/> 取整首原文、判一次、记一行日志。
    /// </summary>
    /// <param name="source">日志里的来源标签（「实时」/「档案」）。</param>
    public bool IsChorus<TState>(
        string fingerprint, int lineCount, TState state, Func<TState, IReadOnlyList<string>> lines, int index,
        string source) =>
        IsChorus(fingerprint, lineCount, StructureLookup.None, state, lines, index, source);

    /// <summary>同上，带着这一份的段落结构（设置关着、没找到时传 <see cref="StructureLookup.None"/>）。</summary>
    public bool IsChorus<TState>(
        string fingerprint, int lineCount, StructureLookup structure, TState state,
        Func<TState, IReadOnlyList<string>> lines, int index, string source)
    {
        // 越界不判、不记：-1 是「没有当前行」。
        if (index < 0 || index >= lineCount) return false;

        return Get(fingerprint, lineCount, structure, state, lines, source).IsChorus(index);
    }

    /// <summary>取这一份的整张副歌表（没命中就算）。</summary>
    public ChorusMap Get<TState>(
        string fingerprint, int lineCount, TState state, Func<TState, IReadOnlyList<string>> lines, string source) =>
        Get(fingerprint, lineCount, StructureLookup.None, state, lines, source);

    /// <summary>取这一份的整张副歌表（没命中、或结构 / 补强的版本变了就重算）。</summary>
    public ChorusMap Get<TState>(
        string fingerprint, int lineCount, StructureLookup structure, TState state,
        Func<TState, IReadOnlyList<string>> lines, string source)
    {
        // 没有指纹就没法认「是不是同一份」，宁可不亮。
        if (fingerprint.Length == 0 || lineCount <= 0) return ChorusMap.Empty;

        // 结构行数对不上就当没有（采信闸的后一半；AppleStructureSource 已经核过，这里是第二道）。
        if (structure.Structure is { } s && s.LineCount != lineCount) structure = StructureLookup.None;

        var stamp = _augmenter.StampFor(fingerprint);

        for (var i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];
            if (entry.LineCount != lineCount
                || !string.Equals(entry.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                continue;
            }

            // 同一份歌词，但依据变了（Apple 的结构刚到、设置刚关、音频刚学到东西）：摘掉旧的，往下重算。
            if (entry.StructureRevision != structure.Revision || entry.AugmentStamp != stamp)
            {
                _entries.RemoveAt(i);
                break;
            }

            if (i > 0)
            {
                _entries.RemoveAt(i);
                _entries.Insert(0, entry);
            }

            return entry.Map;
        }

        var text = lines(state);

        // 取回来的行数与键对不上（调用方的数与文本不是同一份）：不认，也不缓存。
        if (text.Count != lineCount) return ChorusMap.Empty;

        var clock = Stopwatch.StartNew();
        var resolution = ChorusResolver.Resolve(fingerprint, text, structure.Structure, _detect, _augmenter);
        clock.Stop();

        var map = resolution.Map;
        if (_entries.Count >= Capacity) _entries.RemoveAt(_entries.Count - 1);
        _entries.Insert(0, new Entry(fingerprint, lineCount, structure.Revision, stamp, map, resolution.Basis));

        // 每个 (指纹, 依据版本) 只记一次（没命中才走到这里）。**只写数字** —— Log 从不写歌词。
        // 用 Write 而不是 WriteDeduped("[歌词条]", …)：那个通道被「来源=… 行=…」那条共用，
        // 两边交替写会互相冲掉去重状态。
        var basis = ChorusResolver.Describe(resolution.Basis) + (resolution.Augmented ? "+补强" : string.Empty);
        _log($"[歌词条] 副歌 指纹={Short(fingerprint)} 行数={lineCount} " +
             $"块={map.BlockLength}行(实行{map.FixedCount}) 出现={map.Occurrences} 段={map.Sections} " +
             $"标记={map.MarkedCount} 截前缀={map.TrimmedPrefix} 原因={map.Reason} " +
             $"耗时={clock.Elapsed.TotalMilliseconds:F1}ms 来源={source} 依据={basis}");

        return map;
    }

    /// <summary>这一份现在是按什么定的（没缓存时为 null）。测试用。</summary>
    public ChorusBasis? BasisOf(string fingerprint, int lineCount)
    {
        foreach (var entry in _entries)
        {
            if (entry.LineCount == lineCount && string.Equals(entry.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                return entry.Basis;
            }
        }

        return null;
    }

    public void Clear() => _entries.Clear();

    private static string Short(string fingerprint) =>
        fingerprint.Length <= 8 ? fingerprint : fingerprint[..8];
}
