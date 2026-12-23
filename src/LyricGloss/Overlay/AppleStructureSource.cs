using System.Collections.Concurrent;
using System.IO;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Translation;

namespace LyricGloss.Overlay;

/// <summary>查一个指纹的段落结构的结果。<see cref="Revision"/> 进副歌表的缓存键：结构晚到几秒，同一个指纹也要重算。</summary>
internal readonly record struct StructureLookup(SongStructure? Structure, long Revision)
{
    public static readonly StructureLookup None = new(null, 0);
}

/// <summary>
/// 从 Apple Music 本机歌词缓存（<see cref="AppleLyricsCache"/>）里给歌词条找段落结构，找到就落库（<c>song_structure</c>）。
///
/// <para>
/// **纯文件 IO，全在一个后台工作者上。** 不在 UI 线程上读文件，也不占采集线程 —— 那条线程上的每一毫秒
/// 都是 UIA 在用。与 Apple Music 之间没有任何 UIA 调用或窗口消息：这是比读歌词页更安全的一条路，
/// 不能让它因为「顺手」变成另一处会拖住 Apple Music 的地方。
/// </para>
///
/// <para>
/// **采信闸：指纹逐字节相等，而且行数相等 —— 全有或全无，和 lrclib 那道闸一样严，不许放宽。**
/// 实测 2026-09-22：缓存里能对上档案的 58 份文档里 57 份逐字节相同（98.3%）；剩下那份两边都是 59 行、
/// 只差一行（多半是 Apple 后来改过词），这道闸把它拒掉是对的 —— 差一行就意味着段落与行对不齐。
/// </para>
///
/// 顺序：先查自己的库（以前存过的，Apple 那边可能已经清掉了），再查 Apple 的缓存。没命中就等：
/// <see cref="FileSystemWatcher"/> 盯着新出现的 <c>ttmlLyrics*</c> / <c>syllable-lyrics*</c>（Apple Music 打开歌词页时才去取），
/// 另有按 0.5→8 秒退避的重扫兜底，<see cref="GiveUpAfter"/> 之后记一条「未命中」。
///
/// 顺带给歌词条一份 Apple 的逐行罗马音（<see cref="LookupRomaji"/>，同一道采信闸：指纹逐字节相等 + 行数相等）。
/// **罗马音只在内存里**：不落库（<c>song_structure</c> 不存一个字），所以结构从库里来的那首要再到缓存里找一次罗马音
/// （找不到不等，歌词页开着时 UIA 那边本来也读得到）；缓存被清掉了就没有，歌词条退回 Windows 词典的读音。
/// 逐词计时的歌还顺带给一份逐字时刻（<see cref="LookupWordTiming"/>，副歌灯管跟着逐字走），
/// 规矩与罗马音一模一样：同一道闸、只在内存里、库里来的那首到缓存里再找（缓存里还没有这一份就等）、设置关着时一律不给。
///
/// 日志只有数字（A1：每个指纹一条命中 / 未命中与等了多久；A4：每天一条缓存文件数与最早修改时间）。
/// </summary>
internal sealed class AppleStructureSource : IDisposable
{
    /// <summary>
    /// 等 Apple 写文件最多等多久。综合报告的 A1 门槛是「换歌 10 秒内出现对应的文件」，给 3 倍余量；
    /// 过了这个时间还没有，多半是这首根本不会有（歌词页没开、Apple 没去取、或者这首压根没段落数据）。
    /// </summary>
    internal static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(30);

    /// <summary>放弃之后多久允许同一个指纹再查一次（单曲循环、隔一会儿再放同一首）。</summary>
    internal static readonly TimeSpan RetryMissAfter = TimeSpan.FromMinutes(2);

    /// <summary>没命中时重扫的间隔（毫秒），用完了停在最后一档。</summary>
    private static readonly int[] BackoffMs = [500, 1000, 2000, 4000, 8000];

    private readonly TranslationCache? _store;
    private readonly Func<bool> _enabled;
    private readonly Action<string> _log;
    private readonly Func<IReadOnlyList<string>> _roots;
    private readonly Func<long> _clock;
    private readonly Func<DateTime> _now;
    private readonly bool _watch;

    private readonly ConcurrentDictionary<string, Published> _resolved = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _missedAt = new(StringComparer.Ordinal);

    /// <summary>Apple 的罗马音，按指纹。只在内存里，见类注释。</summary>
    private readonly ConcurrentDictionary<string, AppleRomaji> _romaji = new(StringComparer.Ordinal);

    /// <summary>Apple 的逐字时刻，按指纹。只在内存里，同罗马音。</summary>
    private readonly ConcurrentDictionary<string, AppleWordTiming> _words = new(StringComparer.Ordinal);

    /// <summary>
    /// 结构从库里来、还要到缓存里找罗马音与逐字时刻的（指纹 → 行数与请求时刻）。（名字沿用：先有罗马音、后有逐字时刻，
    /// 两样都只活在内存里，都要这一趟。）
    ///
    /// 缓存里**还没有这一份**时等着，与结构那一路一样（目录报变化、退避到点了再看，<see cref="GiveUpAfter"/> 之后算了）。
    /// 原来只找一次、没有就算了：罗马音还有退路（歌词页开着时 UIA 上读得到），逐字时刻没有第二个来源 —— 而换歌那一刻
    /// 控制器按档案就来要，Apple 的缓存要是被清过、它要过一会儿才重新下载写回去，这一首这次运行就一直整句亮
    /// （代码审查查出来的）。缓存里有这一份、只是没有罗马音 / 逐字时刻（不是日文、逐行计时），那就是没有，不等。
    /// </summary>
    private readonly ConcurrentDictionary<string, Pending> _romajiPending = new(StringComparer.Ordinal);

    /// <summary>
    /// 上面那一趟等满了还没等到的（指纹 → 放弃的时刻）。之后目录又报过变化、控制器又来要，就再等一轮 ——
    /// 典型情形：歌词页关着时按档案推算，过了半分钟用户打开歌词页，Apple 这才去取 TTML（结构那一路的冷却也是这么放开的）。
    /// </summary>
    private readonly ConcurrentDictionary<string, long> _extrasMissedAt = new(StringComparer.Ordinal);

    /// <summary>发布与清空互斥：清空之后还在路上的那次落库不能再写回去。</summary>
    private readonly Lock _publishGate = new();
    private long _generation;
    private long _revision;

    // ---- 以下只在工作者上碰 ----
    private AppleLyricsCache? _index;
    private IReadOnlyList<string> _indexRoots = [];
    private List<FileSystemWatcher>? _watchers;
    private long _lastScanAt = long.MinValue;
    private long _nextScanAt;
    private int _backoffStep;
    private DateOnly _dailyLoggedOn;
    private bool _backfilled;
    private bool _noRootLogged;

    private volatile bool _dirty;
    private volatile bool _disposed;

    /// <summary>
    /// 手上有索引（多半还盯着目录）。只在工作者上写；UI 线程上的 <see cref="Request"/> / <see cref="SettingsChanged"/>
    /// 读它来决定设置关掉之后要不要叫醒工作者去拆 —— 拆只在工作者上做（<see cref="Pump"/> 的「关着」那一支）。
    /// </summary>
    private volatile bool _watching;

    /// <summary>目录最近一次报变化的时刻（<see cref="_clock"/>）。晚于某个指纹放弃的时刻，那个指纹就不必等满冷却。</summary>
    private long _lastCacheChangeAt = long.MinValue;
    private readonly SemaphoreSlim _wake = new(0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task? _worker;

    private sealed record Published(SongStructure Structure, long Revision);

    private sealed record Pending(int LineCount, long RequestedAt);

    /// <param name="store">落库用。测试可以给一个临时库；null 表示不落库也不查库。</param>
    /// <param name="enabled">设置「读取 Apple Music 的段落标注」。关着时不扫描、不查库、存着的结构也不给。</param>
    /// <param name="log">测试用。默认写诊断日志（只有数字）。</param>
    /// <param name="roots">测试用：INetCache 目录。默认 <see cref="AppleLyricsCache.FindCacheRoots"/>。</param>
    /// <param name="startWorker">测试用：false 时不起后台工作者，由测试自己调 <see cref="Pump"/>。</param>
    /// <param name="clock">测试用：毫秒时钟。</param>
    /// <param name="now">测试用：本地时间（A4 按天记一次）。</param>
    /// <param name="watch">测试用：要不要真的起 <see cref="FileSystemWatcher"/>。默认跟着 <paramref name="startWorker"/>。</param>
    public AppleStructureSource(
        TranslationCache? store,
        Func<bool> enabled,
        Action<string>? log = null,
        Func<IReadOnlyList<string>>? roots = null,
        bool startWorker = true,
        Func<long>? clock = null,
        Func<DateTime>? now = null,
        bool? watch = null)
    {
        _store = store;
        _enabled = enabled;
        _log = log ?? Log.Write;
        _roots = roots ?? (() => AppleLyricsCache.FindCacheRoots());
        _clock = clock ?? (() => Environment.TickCount64);
        _now = now ?? (() => DateTime.Now);
        _watch = watch ?? startWorker;

        if (startWorker)
        {
            _worker = Task.Run(RunAsync);

            // 启动后先跑一轮：补录档案里见过的歌（见 Backfill）。设置关着时这一轮什么都不做。
            Kick();
        }
    }

    /// <summary>发布过的结构总数的版本号（任何一次发布或清空都会变）。测试用。</summary>
    public long Revision => Interlocked.Read(ref _revision);

    /// <summary>手上有没有索引 / 目录监视。测试用。</summary>
    internal bool IsWatching => _watching;

    /// <summary>目录报过变化、还没重扫。测试用。</summary>
    internal bool IsDirty => _dirty;

    /// <summary>测试用：当成目录报了一次变化（不依赖真实的文件事件时序）。</summary>
    internal void NotifyCacheChanged() => OnCacheChanged(null, null);

    /// <summary>测试用：有没有人叫醒过工作者（取走这一次）。不起工作者时没有人取，叫醒了就一直挂着。</summary>
    internal bool TakeWake() => _wake.Wait(0);

    /// <summary>测试用：工作者下一次自己醒来要等多久（无限 = 只等人叫醒）。</summary>
    internal TimeSpan NextWakeForTest => NextDelay();

    /// <summary>
    /// 设置改了（控制器从 <c>RefreshBarStyle</c> 调，UI 线程）。关掉「读取 Apple Music 的段落标注」时手上还盯着目录的话，
    /// 叫醒工作者去拆（<see cref="Pump"/> 的「关着」那一支）—— 不叫的话没有任何东西会让它再跑一轮：
    /// 没有等着的请求时工作者无限期睡着，目录监视与整份索引一直留到进程退出，而设置里写的是「关着时不盯目录」。
    /// </summary>
    public void SettingsChanged()
    {
        if (_disposed || !_watching || _enabled()) return;
        Kick();
    }

    /// <summary>
    /// 控制器看到一份歌词（实时快照或挑中的档案）时调，**UI 线程上、每拍都可能调**：
    /// 已经有结果、正在等、或刚放弃的，都只是一次字典查找就返回。
    /// </summary>
    public void Request(string fingerprint, int lineCount)
    {
        if (_disposed || fingerprint.Length == 0 || lineCount <= 0) return;
        if (!_enabled())
        {
            // 关掉之后第一次来：叫醒工作者拆掉目录监视（见 SettingsChanged）。之后 _watching 为 false，只是一次读。
            if (_watching) Kick();
            return;
        }

        if (_resolved.ContainsKey(fingerprint))
        {
            // 结构从库里来、缓存里一直没等到罗马音与逐字时刻的：目录后来变过就再等一轮（见 _extrasMissedAt）。
            if (_extrasMissedAt.TryGetValue(fingerprint, out var gaveUp) && Interlocked.Read(ref _lastCacheChangeAt) > gaveUp
                && _extrasMissedAt.TryRemove(fingerprint, out _))
            {
                _romajiPending.TryAdd(fingerprint, new Pending(lineCount, _clock()));
                Kick();
            }

            return;
        }

        if (_pending.ContainsKey(fingerprint)) return;

        // 放弃过的指纹冷却一阵再查 —— 但放弃之后目录又报过变化就不等：典型情形是歌词页关着时按档案推算，
        // 30 秒后记了「未命中」，随后用户打开歌词页、Apple 这才去取 TTML。不放开的话要再等两分钟才用得上。
        var now = _clock();
        if (_missedAt.TryGetValue(fingerprint, out var missed) && now - missed < (long)RetryMissAfter.TotalMilliseconds
            && Interlocked.Read(ref _lastCacheChangeAt) <= missed)
        {
            return;
        }

        if (!_pending.TryAdd(fingerprint, new Pending(lineCount, now))) return;
        _missedAt.TryRemove(fingerprint, out _);
        Kick();
    }

    /// <summary>
    /// 取一个指纹的结构，UI 线程上每帧调。行数对不上就当没有（采信闸的后一半）。设置关着时一律没有。零分配。
    /// </summary>
    public StructureLookup Lookup(string fingerprint, int lineCount)
    {
        if (fingerprint.Length == 0 || !_enabled()) return StructureLookup.None;

        return _resolved.TryGetValue(fingerprint, out var published) && published.Structure.LineCount == lineCount
            ? new StructureLookup(published.Structure, published.Revision)
            : StructureLookup.None;
    }

    /// <summary>
    /// 取一个指纹的 Apple 罗马音，UI 线程上每帧调。行数对不上就当没有（同一道采信闸）。设置关着时一律没有。零分配。
    /// **返回的是歌词派生的文字：只许拿去显示，不许落库、进日志。**
    /// </summary>
    public AppleRomaji? LookupRomaji(string fingerprint, int lineCount)
    {
        if (fingerprint.Length == 0 || !_enabled()) return null;
        return _romaji.TryGetValue(fingerprint, out var romaji) && romaji.Count == lineCount ? romaji : null;
    }

    /// <summary>
    /// 取一个指纹的逐字时刻，UI 线程上每帧调。行数对不上就当没有（同一道采信闸）。设置关着时一律没有。零分配。
    /// **只许拿去让副歌灯管跟着逐字走，不许落库、进日志。**
    /// </summary>
    public AppleWordTiming? LookupWordTiming(string fingerprint, int lineCount)
    {
        if (fingerprint.Length == 0 || !_enabled()) return null;
        return _words.TryGetValue(fingerprint, out var words) && words.Count == lineCount ? words : null;
    }

    /// <summary>
    /// 忘掉内存里的一切（清空档案 / 清除缓存时，由控制器在删库**之前**调）。
    /// 先于删库是为了让还在路上的那次落库作废：发布与这里共用一把锁、按代号判，
    /// 于是删库之后不会再有一行被写回去。
    /// </summary>
    public void ForgetAll()
    {
        lock (_publishGate)
        {
            _generation++;
            _resolved.Clear();
            _pending.Clear();
            _missedAt.Clear();
            _romaji.Clear();
            _words.Clear();
            _romajiPending.Clear();
            _extrasMissedAt.Clear();
            Interlocked.Increment(ref _revision);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _cts.Cancel();
        try
        {
            // 最多等一秒：工作者手上可能正在读一个几 KB 的文件或写一行库。
            // 控制器随后就要关库，别让它在关掉的连接上写。
            _worker?.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
        }

        StopWatching();
        _cts.Dispose();
    }

    private void Kick()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    private async Task RunAsync()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(NextDelay(), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                Pump();
            }
            catch (Exception ex)
            {
                // 这是纯附加功能：出什么错都不许让工作者死掉、更不许冒到别处去。只记类型名。
                _log($"[副歌] Apple 段落标注 工作者出错：{ex.GetType().Name}");
            }
        }
    }

    private TimeSpan NextDelay()
    {
        if (_pending.IsEmpty && _romajiPending.IsEmpty) return Timeout.InfiniteTimeSpan;
        var wait = _nextScanAt - _clock();
        return TimeSpan.FromMilliseconds(Math.Clamp(wait, 50, BackoffMs[^1]));
    }

    /// <summary>处理一轮。后台工作者上跑；测试里直接调（构造时传 <c>startWorker: false</c>）。</summary>
    internal void Pump()
    {
        if (_disposed) return;

        if (!_enabled())
        {
            // 关掉之后不再扫、不再盯目录。等结构的那些作废 —— 重新打开时下一拍会再要。
            // 已经拿到的罗马音、逐字时刻与已经发布的结构一样留在内存里（Lookup… 关着时一律不给）：清掉的话重新打开之后
            // Request 见结构已发布就直接返回，这首的罗马音 / 逐字时刻要等到下次启动才回来。
            //
            // 等罗马音与逐字时刻的那些（结构从库里来、缓存里还没有这一份）同样是这个道理：结构已经发布，重新打开之后 Request
            // 不会再把它们放回 _romajiPending —— 原来直接清掉，这首这次运行就一直整句亮（代码审查查出来的）。记成「刚放弃」，
            // 并把「目录变过」推到此刻：关着的这段时间没人盯目录，Apple 写没写过新文件不知道，当它写过。重新打开之后第一次
            // Request 就把它们放回去再等一轮；早就放弃了的那些（_extrasMissedAt 里原有的）与等结构没等到的（_missedAt）也借这一下再找一轮。
            var offAt = _clock();
            foreach (var fingerprint in _romajiPending.Keys) _extrasMissedAt[fingerprint] = offAt - 1;
            _pending.Clear();
            _romajiPending.Clear();
            Interlocked.Exchange(ref _lastCacheChangeAt, offAt);
            StopWatching();
            return;
        }

        if (!_backfilled)
        {
            _backfilled = true;
            Backfill();
        }

        if (_pending.IsEmpty && _romajiPending.IsEmpty)
        {
            _backoffStep = 0;
            return;
        }

        var generation = Interlocked.Read(ref _generation);
        var now = _clock();

        // 1. 自己的库：以前存过的，Apple 那边可能早就清掉了。
        if (_store is not null)
        {
            foreach (var (fingerprint, pending) in _pending)
            {
                SongStructure? stored;
                try
                {
                    stored = _store.GetStructure(fingerprint);
                }
                catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException
                                               or Microsoft.Data.Sqlite.SqliteException)
                {
                    stored = null;
                }

                if (stored is null) continue;

                if (stored.LineCount != pending.LineCount)
                {
                    GiveUp(fingerprint, pending, now, "库里行数不符");
                    continue;
                }

                Publish(fingerprint, stored, pending, now, "库", store: false, generation, romaji: null, words: null);

                // 库里不存罗马音与逐字时刻：到缓存里找（下面第 2 步，缓存里还没有就等）。
                _romajiPending.TryAdd(fingerprint, pending);
            }
        }

        if (_pending.IsEmpty && _romajiPending.IsEmpty) return;

        // 2. Apple 的缓存。有新请求、目录报了变化、或退避到点了才重扫。
        var index = EnsureIndex();
        if (index is null)
        {
            if (!_noRootLogged)
            {
                _noRootLogged = true;
                _log("[副歌] Apple 段落标注 找不到 Apple Music 的缓存目录（没装商店版，或目录不让读）");
            }

            // 找不到缓存目录：库里来的那几首就没有罗马音与逐字时刻可找了。
            _romajiPending.Clear();
        }
        else
        {
            var newest = _pending.Values.Concat(_romajiPending.Values).Max(p => p.RequestedAt);
            if (_dirty || newest > _lastScanAt || now >= _nextScanAt)
            {
                _dirty = false;
                var scan = index.Rescan();
                _lastScanAt = _clock();
                _nextScanAt = _lastScanAt + BackoffMs[Math.Min(_backoffStep, BackoffMs.Length - 1)];
                _backoffStep++;
                LogDaily(scan);
            }

            foreach (var (fingerprint, pending) in _pending)
            {
                var found = index.Find(fingerprint);
                if (found is null) continue;

                if (found.LineCount != pending.LineCount)
                {
                    // 指纹相同而行数不同只可能是碰撞或调用方的数与文本不是同一份。宁可不用。
                    GiveUp(fingerprint, pending, now, "行数不符");
                    continue;
                }

                Publish(fingerprint, found, pending, now, "缓存", store: true, generation,
                    RomajiOf(index, fingerprint, found.LineCount), WordsOf(index, fingerprint, found.LineCount));
            }

            // 结构是从库里来的那几首：缓存里有这一份就取（取到什么算什么），还没有就等，等满了算了。
            foreach (var (fingerprint, pending) in _romajiPending)
            {
                if (index.Find(fingerprint) is null)
                {
                    if (now - pending.RequestedAt >= (long)GiveUpAfter.TotalMilliseconds && _romajiPending.TryRemove(fingerprint, out _))
                    {
                        _extrasMissedAt[fingerprint] = now;
                        _log($"[副歌] Apple 罗马音与逐字时刻 指纹={Short(fingerprint)} 未命中 等了 {Math.Max(0, now - pending.RequestedAt)}ms（结构来自库，缓存里没有这一份）");
                    }

                    continue;
                }

                if (!_romajiPending.TryRemove(fingerprint, out _)) continue;
                var romaji = RomajiOf(index, fingerprint, pending.LineCount);
                var words = WordsOf(index, fingerprint, pending.LineCount);
                if (romaji is null && words is null) continue;

                lock (_publishGate)
                {
                    if (generation != _generation) continue;
                    if (romaji is not null) _romaji[fingerprint] = romaji;
                    if (words is not null) _words[fingerprint] = words;
                    Interlocked.Increment(ref _revision);
                }

                if (romaji is not null)
                {
                    _log($"[副歌] Apple 罗马音 指纹={Short(fingerprint)} 行={romaji.Present}/{romaji.Count} 来源=缓存（结构来自库） 等了 {Math.Max(0, now - pending.RequestedAt)}ms");
                }

                if (words is not null)
                {
                    _log($"[副歌] Apple 逐字时刻 指纹={Short(fingerprint)} 行={words.Present}/{words.Count} 来源=缓存（结构来自库） 等了 {Math.Max(0, now - pending.RequestedAt)}ms");
                }
            }
        }

        // 3. 等太久的放弃。
        foreach (var (fingerprint, pending) in _pending)
        {
            if (now - pending.RequestedAt >= (long)GiveUpAfter.TotalMilliseconds)
            {
                GiveUp(fingerprint, pending, now, index is null ? "没有缓存目录" : "缓存里没有");
            }
        }

        if (_pending.IsEmpty && _romajiPending.IsEmpty) _backoffStep = 0;
    }

    /// <summary>
    /// 启动后第一次工作时，把档案里已经见过、库里还没有结构的歌从 Apple 的缓存里补录一遍。
    ///
    /// Apple 的缓存会被清：探查时 09-12 与 09-17 听过的 18 首已经找不到了。这些歌本程序亲眼见过
    /// （档案里的指纹就是那时候算的），趁缓存还在把派生结构存下来 —— 只存标签与时刻，不存一个字。
    /// 只扫一遍、不等、不重试，一条汇总日志。
    /// </summary>
    private void Backfill()
    {
        if (_store is null) return;

        // **代号要在列出档案之前读。** 清空（ForgetAll + 删库）落在「列出档案 → 扫完缓存」之间的话，
        // 在后面读就会读到清空之后的新代号，锁里那道比对永远成立，于是按清空之前的列表把结构写回刚清空的库。
        var generation = Interlocked.Read(ref _generation);

        IReadOnlyList<(string Fingerprint, int LineCount)> archived;
        try
        {
            archived = _store.ListArchiveFingerprints();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException
                                       or Microsoft.Data.Sqlite.SqliteException)
        {
            return;
        }

        if (archived.Count == 0) return;

        var index = EnsureIndex();
        if (index is null) return;

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var scan = index.Rescan();
        _lastScanAt = _clock();
        _nextScanAt = _lastScanAt + BackoffMs[0];
        LogDaily(scan);

        int stored = 0, already = 0, rejected = 0;
        foreach (var (fingerprint, lineCount) in archived)
        {
            var found = index.Find(fingerprint);
            if (found is null) continue;
            if (found.LineCount != lineCount)
            {
                rejected++;
                continue;
            }

            try
            {
                if (_store.GetStructure(fingerprint) is not null)
                {
                    already++;
                    continue;
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException
                                           or Microsoft.Data.Sqlite.SqliteException)
            {
                return;
            }

            lock (_publishGate)
            {
                if (generation != Interlocked.Read(ref _generation)) return;
                if (TryStore(found)) stored++;
            }
        }

        clock.Stop();
        _log($"[副歌] Apple 段落标注 补录 档案指纹={archived.Count} 新存={stored} 已有={already} " +
             $"行数不符={rejected} 耗时={clock.Elapsed.TotalMilliseconds:F0}ms");
    }

    private void Publish(
        string fingerprint, SongStructure structure, Pending pending, long now, string from, bool store, long generation,
        AppleRomaji? romaji, AppleWordTiming? words)
    {
        lock (_publishGate)
        {
            // 清空之后还在路上的这一次：不写库、不发布。
            if (generation != _generation) return;

            // 只落结构。罗马音（歌词派生的文字）与逐字时刻只进内存。
            if (store) TryStore(structure);

            var revision = Interlocked.Increment(ref _revision);
            _resolved[fingerprint] = new Published(structure, revision);
            if (romaji is not null) _romaji[fingerprint] = romaji;
            if (words is not null) _words[fingerprint] = words;
            _pending.TryRemove(fingerprint, out _);
        }

        // **只写数字。** 指纹只取前 8 位，与其它日志一致。罗马音只记几行有。
        _log($"[副歌] Apple 段落标注 指纹={Short(fingerprint)} 命中 等了 {Math.Max(0, now - pending.RequestedAt)}ms " +
             $"段={structure.SectionCount} 副歌行={structure.ChorusLineCount} 来源={from}" +
             (romaji is null ? string.Empty : $" 罗马音={romaji.Present}/{romaji.Count}") +
             (words is null ? string.Empty : $" 逐字={words.Present}/{words.Count}"));
    }

    /// <summary>缓存里这个指纹的罗马音，行数对得上才给（采信闸的后一半）。</summary>
    private static AppleRomaji? RomajiOf(AppleLyricsCache index, string fingerprint, int lineCount) =>
        index.FindRomaji(fingerprint) is { } romaji && romaji.Count == lineCount ? romaji : null;

    /// <summary>缓存里这个指纹的逐字时刻，行数对得上才给。</summary>
    private static AppleWordTiming? WordsOf(AppleLyricsCache index, string fingerprint, int lineCount) =>
        index.FindWordTiming(fingerprint) is { } words && words.Count == lineCount ? words : null;

    private bool TryStore(SongStructure structure)
    {
        if (_store is null) return false;
        try
        {
            _store.PutStructure(structure);
            return true;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException
                                       or Microsoft.Data.Sqlite.SqliteException)
        {
            Log.WriteDeduped("[副歌]", $"段落结构落库失败：{ex.GetType().Name}");
            return false;
        }
    }

    private void GiveUp(string fingerprint, Pending pending, long now, string reason)
    {
        if (!_pending.TryRemove(fingerprint, out _)) return;
        _missedAt[fingerprint] = now;
        _log($"[副歌] Apple 段落标注 指纹={Short(fingerprint)} 未命中 等了 {Math.Max(0, now - pending.RequestedAt)}ms 原因={reason}");
    }

    /// <summary>A4：每天记一次缓存里有多少个歌词文件、最早的是哪天 —— 用来看 Apple 多久清一次。</summary>
    private void LogDaily(AppleCacheScan scan)
    {
        var today = DateOnly.FromDateTime(_now());
        if (today == _dailyLoggedOn) return;
        _dailyLoggedOn = today;

        var oldest = scan.OldestWriteUtc is { } utc ? utc.ToLocalTime().ToString("yyyy-MM-dd") : "无";
        _log($"[副歌] Apple 歌词缓存 目录={scan.Roots} 文件={scan.Files} 有词={scan.Documents} 有罗马音={scan.WithRomaji} 逐字={scan.WithWords} " +
             $"最早={oldest} 扫描={scan.ElapsedMs:F0}ms 解析={scan.Parsed} 失败={scan.Failed}");
    }

    private AppleLyricsCache? EnsureIndex()
    {
        if (_index is not null) return _index;

        var roots = _roots();
        if (roots.Count == 0) return null;

        _indexRoots = roots;
        _index = new AppleLyricsCache(roots);
        _watching = true;
        StartWatching();
        return _index;
    }

    /// <summary>
    /// 盯着 INetCache 下新出现 / 被改写的歌词文件（白名单里的每个前缀一个过滤器）。事件里只置一个标志并唤醒工作者 ——
    /// 不在事件线程上读文件。起不来（权限、目录没了）就只靠退避重扫。
    /// </summary>
    private void StartWatching()
    {
        if (!_watch || _watchers is not null) return;

        _watchers = [];
        foreach (var root in _indexRoots)
        {
            try
            {
                var watcher = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                };

                // 只认白名单里的前缀：1.1792 之后 Apple 写的是 syllable-lyrics，只盯 ttmlLyrics 的话新歌永远不报变化。
                foreach (var prefix in AppleLyricsCache.FilePrefixes) watcher.Filters.Add(prefix + "*");
                watcher.Created += OnCacheChanged;
                watcher.Changed += OnCacheChanged;
                watcher.Renamed += OnCacheChanged;

                // 缓冲区溢出时丢了哪些事件不知道，当成「变过了」重扫一遍。
                watcher.Error += (_, _) => OnCacheChanged(null, null);
                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException
                                           or PlatformNotSupportedException)
            {
                Log.WriteDeduped("[副歌]", $"盯不住 Apple Music 的缓存目录（{ex.GetType().Name}），只靠定时重扫");
            }
        }
    }

    private void OnCacheChanged(object? sender, FileSystemEventArgs? e)
    {
        if (_disposed) return;
        _dirty = true;
        Interlocked.Exchange(ref _lastCacheChangeAt, _clock());

        // 设置已经关了也叫醒：让工作者把监视拆掉（没显示歌词、Request 一直不来时只有这里能发现）。
        if (!_pending.IsEmpty || !_romajiPending.IsEmpty || !_enabled()) Kick();
    }

    private void StopWatching()
    {
        // 下次重新打开时从头建索引：关着的这段时间里目录变成什么样都不知道。
        _index = null;
        _watching = false;

        var watchers = _watchers;
        _watchers = null;
        if (watchers is null) return;

        foreach (var watcher in watchers)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            catch (Exception ex) when (ex is ObjectDisposedException or IOException)
            {
            }
        }
    }

    private static string Short(string fingerprint) =>
        fingerprint.Length <= 8 ? fingerprint : fingerprint[..8];
}
