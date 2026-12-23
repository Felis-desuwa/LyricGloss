using System.Diagnostics;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;

namespace LyricGloss.Overlay;

/// <summary>
/// 歌词条的罗马音表（「逐词对齐」，设计稿「歌词条 · 罗马音」C），按 (指纹, 行数) 缓存，与 <see cref="BarChorusCache"/> 同一个用法：
/// 控制器每出一帧问一次「这一行的罗马音」。
///
/// 和副歌表不同的一点：**算是在后台线程上算的**。整首几十行、每行调一次系统的分词器（几毫秒），
/// 放在 UI 线程上就是切歌那一拍卡一下。所以没命中时只排一件活（排到分词器自己那条 STA 线程上 ——
/// 它在 MTA 线程上激活不了，见 <see cref="JapanesePhonetics"/>）、这一拍返回 null（这一句先不标），
/// 算完之后下一拍（实时 50–200ms、推算 250ms）自然就有了 —— 不需要额外通知谁。
///
/// 一首歌要么整首标、要么整首不标（<see cref="RubySong.For"/>）：标的时候连英文那几句也给一个不带读音的 <see cref="RubyLine"/>，
/// 歌词条按「这首在标」留出头上那一条，不会一句有一句没有地跳。
///
/// 读音先用 Apple 的罗马音（<see cref="AppleRomaji"/>：歌词页开着时快照里带着，关着时从 Apple 的本机缓存来），Apple 没给的句子用词典。
/// Apple 的罗马音常常晚到（缓存是后台读的），所以同一个 (指纹, 行数) 会**升级**一次：先按词典算出来的照用，
/// 拿到 Apple 的之后在后台重算，算完之前继续显示旧的（不让头上那一条空一拍）。**只升不降**：之后哪一拍没带罗马音
/// （实时 ↔ 推算来回切、缓存那边没有这首）照样用 Apple 的那份 —— 否则歌词条会在两种读音之间来回跳、每跳一次重算一遍。
/// 换成「有罗马音的行更多」的那份才再升一次（歌词页刚打开那一拍可能只渲染了一部分）。
///
/// 命中时不分配（取文本的回调带状态参数，调用方写 <c>static</c> lambda）。读写都在一把锁里：
/// 查在 UI 线程、填在线程池。清空只从 UI 线程上的路径调（与副歌表同几处），后台那件活回来发现代号变了就不填。
/// </summary>
internal sealed class BarRubyCache
{
    /// <summary>与副歌表同一个理由：主窗口 + 迷你播放器 + 档案，再留一格给切歌那一瞬的上一首。</summary>
    public const int Capacity = 4;

    private readonly Func<string, IReadOnlyList<PhoneticWord>?> _analyze;
    private readonly Action<Action> _schedule;
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private readonly List<Entry> _entries = new(Capacity);
    private long _generation;

    /// <summary>没有在算。</summary>
    private const long NotComputing = long.MinValue;

    /// <summary><see cref="Lines"/> 为 null 表示第一遍还在算。</summary>
    private sealed class Entry(string fingerprint, int lineCount)
    {
        public string Fingerprint { get; } = fingerprint;

        public int LineCount { get; } = lineCount;

        public RubyLine?[]? Lines { get; set; }

        /// <summary><see cref="Lines"/> 用的那份 Apple 罗马音（<see cref="AppleRomaji.Stamp"/>），0 = 没用 Apple 的。</summary>
        public long Stamp { get; set; }

        /// <summary><see cref="Lines"/> 用的那份 Apple 罗马音有几行。升级只往更多的方向走。</summary>
        public int Present { get; set; }

        /// <summary>正在后台算的那一份的 Stamp；<see cref="NotComputing"/> = 没有。</summary>
        public long Computing { get; set; } = NotComputing;

        public int ComputingPresent { get; set; }
    }

    /// <param name="analyze">测试用：换成假的分词器。默认 <see cref="JapanesePhonetics.Analyze"/>。</param>
    /// <param name="schedule">测试用：换成当场执行。默认排到分词器那条 STA 线程上。</param>
    /// <param name="log">测试用。默认写诊断日志（只有数字）。</param>
    public BarRubyCache(
        Func<string, IReadOnlyList<PhoneticWord>?>? analyze = null, Action<Action>? schedule = null, Action<string>? log = null)
    {
        _analyze = analyze ?? JapanesePhonetics.Analyze;
        _schedule = schedule ?? JapanesePhonetics.Post;
        _log = log ?? Log.Write;
    }

    /// <summary>现在缓存着几条（算完的和还在算的都算）。测试用。</summary>
    public int Count
    {
        get
        {
            lock (_gate) return _entries.Count;
        }
    }

    /// <summary>
    /// 第 <paramref name="index"/> 行的罗马音。这首不标（不是日文歌、分词器不可用）、还没算完、越界都返回 null。
    /// 没命中、或者带来了更好的一份 Apple 罗马音时，才通过 <paramref name="lines"/> 取整首原文、排一件后台的活。
    /// </summary>
    /// <param name="apple">这份歌词的 Apple 罗马音（行数必须等于 <paramref name="lineCount"/>）；没有就是 null。</param>
    public RubyLine? Lookup<TState>(
        string fingerprint, int lineCount, TState state, Func<TState, IReadOnlyList<string>> lines, int index,
        AppleRomaji? apple = null)
    {
        if (index < 0 || index >= lineCount || fingerprint.Length == 0) return null;
        if (apple is not null && apple.Count != lineCount) apple = null;

        Entry? target = null;
        RubyLine? current = null;
        lock (_gate)
        {
            for (var i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                if (entry.LineCount != lineCount
                    || !string.Equals(entry.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    continue;
                }

                if (i > 0)
                {
                    _entries.RemoveAt(i);
                    _entries.Insert(0, entry);
                }

                current = entry.Lines?[index];
                if (!Upgrades(entry, apple)) return current;

                target = entry;
                break;
            }
        }

        var text = lines(state);

        // 取回来的行数与键对不上（调用方的数与文本不是同一份）：不认，也不缓存。
        if (text.Count != lineCount) return current;

        var copy = text.ToArray();
        long generation;
        long stamp = apple?.Stamp ?? 0;
        lock (_gate)
        {
            if (target is null)
            {
                target = new Entry(fingerprint, lineCount);
                if (_entries.Count >= Capacity) _entries.RemoveAt(_entries.Count - 1);
                _entries.Insert(0, target);
            }
            else if (!Upgrades(target, apple))
            {
                // 取文本那一会儿别处已经排上了同一份。
                return current;
            }

            target.Computing = stamp;
            target.ComputingPresent = apple?.Present ?? 0;
            generation = _generation;
        }

        var entryToFill = target;
        _schedule(() => Compute(entryToFill, copy, apple, stamp, generation));
        return current;
    }

    /// <summary>
    /// 这份 Apple 罗马音值不值得重算一遍：手上（与正在算的）那份没用 Apple 的、或者行数比它少。没带罗马音的一拍永远不值得 —— 只升不降。
    /// </summary>
    private static bool Upgrades(Entry entry, AppleRomaji? apple)
    {
        if (apple is null) return false;

        var best = entry.Computing != NotComputing ? Math.Max(entry.Present, entry.ComputingPresent) : entry.Present;
        return apple.Present > best;
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _generation++;
        }
    }

    private void Compute(Entry entry, string[] text, AppleRomaji? apple, long stamp, long generation)
    {
        RubySong song;
        var clock = Stopwatch.StartNew();
        try
        {
            song = RubySong.For(text, _analyze, apple);
        }
        catch (Exception ex)
        {
            // 纯附加功能：后台这件活抛出去没人接（线程池上未观察的异常），这一首就当不标。
            song = RubySong.None(text.Length);
            _log($"[歌词条] 罗马音 算失败：{ex.GetType().Name}");
        }

        clock.Stop();

        lock (_gate)
        {
            if (generation != _generation) return;

            // 排着的时候又来了一份更好的：这一份作废，等那一份（第一遍例外 —— 手上什么都没有时先用着）。
            if (entry.Computing != stamp && entry.Lines is not null) return;

            entry.Lines = song.Lines;
            entry.Stamp = stamp;
            entry.Present = apple?.Present ?? 0;
            if (entry.Computing == stamp) entry.Computing = NotComputing;
        }

        // 每个指纹（每升级一次）记一次。**只写数字** —— Log 从不写歌词，也不写罗马音。
        _log($"[歌词条] 罗马音 指纹={Short(entry.Fingerprint)} 行数={entry.LineCount} 日文={(song.IsJapanese ? 1 : 0)} "
             + $"标了={song.WithReading} 苹果={song.FromApple} 整句={song.WholeLine} "
             + $"切不回原文={song.Failed} 耗时={clock.ElapsedMilliseconds}ms");
    }

    private static string Short(string fingerprint) => fingerprint.Length <= 8 ? fingerprint : fingerprint[..8];
}
