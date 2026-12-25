using LyricGloss.Core.Diagnostics;

namespace LyricGloss.Core.Lyrics;

/// <summary>
/// 旁路的时间轴学习器：在正常播放过程中记录"第几行大约从第几毫秒开始唱"，
/// 供导出 LRC、以及预判下次切换时刻（临时提高采集频率）使用。
///
/// 这个类是**只写的**：它没有、也不会有"给定时间推算此刻该显示第几行"的方法。
/// 显示内容的切换永远只能发生在实际观测到高亮行移动之后 —— 一旦允许按时间推算，
/// 译文就会比歌词早跳一行。学到的数据只能经 <see cref="Translation.TranslationCache.PutTimeline"/>
/// 落库，再由导出与采集调度去读，渲染路径够不着它。
///
/// 精度：学到的时间戳**系统性偏晚**，最多晚一个采集周期（常规 200ms，跳转后加密到 50ms）。
/// 其中"读播放位置比快照那一刻更晚"的部分由调用方以 observationLag 传入并被扣除；
/// 剩下的轮询间隔部分无法从任何可观测量还原，所以这里刻意不做常数补偿 ——
/// 拍一个魔数减掉，只是把一个可解释的系统偏差换成一个没人能解释的偏差。
/// </summary>
public sealed class TimelineLearner
{
    /// <summary>
    /// observationLag 的容忍上限。超过它说明采集线程在快照与取位置之间被卡住了很久，
    /// 那期间高亮行完全可能已经又走了一行，位置和下标根本不是同一时刻的东西，
    /// 硬扣掉这个 lag 只会得到一个看起来合理、实则错行的时间戳，不如整条丢掉。
    /// </summary>
    private static readonly TimeSpan MaxObservationLag = TimeSpan.FromSeconds(1);

    /// <summary>少于这么多条有效记录就不值得落库：一张几乎全是 -1 的表对导出毫无用处。</summary>
    private const int MinUsableEntries = 2;

    /// <summary>
    /// Observe 来自采集循环，BuildSnapshot 可能在切歌或导出时由别的线程调用，
    /// 两者都很轻，直接用一把锁最省心。
    /// </summary>
    private readonly object _gate = new();

    /// <summary>每行的起始毫秒，-1 表示尚未观测到。<see cref="Reset"/> 之前为空数组。</summary>
    private long[] _offsets = [];

    /// <summary>上一次观测到的高亮下标（-1 表示当时无高亮）。仅用于识别"高亮行发生了移动"。</summary>
    private int _lastIndex = -1;

    /// <summary>
    /// 本轮是否已经有过一次观测。<see cref="Reset"/> 后的第一次观测只用来播种 <see cref="_lastIndex"/>：
    /// 程序可能是在歌曲唱到一半时才接上的，那一行早就唱了好几秒，把当前位置记成它的起始点纯属编造。
    /// </summary>
    private bool _seeded;

    /// <summary>最近一次记下起始时刻的那一行（-1 = 没有）。只用来在「走早了又退回去」时把它抹掉。</summary>
    private int _lastRecorded = -1;

    /// <summary>已记录起始时刻的行数。</summary>
    private int _observedCount;

    /// <summary>当前学习目标的文档指纹。空串表示未初始化，此时 <see cref="Observe"/> 不做任何事。</summary>
    public string DocFingerprint { get; private set; } = string.Empty;

    /// <summary>
    /// 这一轮观测的编号。换了一份歌词（<see cref="Reset"/> 真的重置时）或 <see cref="Forget"/> 之后换一个新的。
    ///
    /// 落库时随偏移表一起交出去（<see cref="BuildObservation"/>）：库里的纠错要求「两次**独立**观测一致」才改旧值，
    /// 而这一轮的同一份观测会被反复落库（20 秒兜底、宿主消失、切歌、导出、退出），没有编号就分不清
    /// 「又听了一遍、又看到了同一个时刻」与「同一遍又交了一次」—— 一遍错的就能自己给自己作证。
    /// 永远不是 0：0 留给不参与纠错的来源（lrclib 种子）。
    /// </summary>
    public long Session { get; private set; } = NewSession();

    /// <summary>已记录起始时刻的行数（不是调用 <see cref="Observe"/> 的次数）。</summary>
    public int ObservedCount
    {
        get
        {
            lock (_gate) return _observedCount;
        }
    }

    /// <summary>
    /// 与一份已经落库的偏移表合并之后，会有多少行是有锚点的。
    ///
    /// **这不是给它开反查的口子。** 类文档里那句"没有、也不会有『给定时间推算此刻该显示第几行』
    /// 的方法"继续成立：这里返回的是一个计数，拿不到任何一行的时刻，也换不出行号来。
    /// 它存在只为回答用户那个问题 ——「还差多少」。
    ///
    /// 要跟库里那份合并，是因为时间轴跨会话累积：这一遍没学到的行，上一遍可能已经学到了。
    /// 只报本次会话的观测数会让"听了两遍"看起来像"白听了一遍"。
    /// </summary>
    /// <param name="existing">库里已有的偏移表。长度对不上时按"没有"处理。</param>
    public int CountMergedAnchors(IReadOnlyList<long>? existing)
    {
        lock (_gate)
        {
            if (_offsets.Length == 0) return 0;

            var usable = existing is not null && existing.Count == _offsets.Length ? existing : null;

            var count = 0;
            for (var i = 0; i < _offsets.Length; i++)
            {
                if (_offsets[i] >= 0 || (usable is not null && usable[i] >= 0)) count++;
            }

            return count;
        }
    }

    /// <summary>
    /// 切换到另一份歌词文档时调用。
    ///
    /// 指纹与行数都没变时**整个调用是空操作**：调用方在同一首歌里重复调用（重新抓到快照、
    /// 主窗口与迷你播放器之间切换）不该把辛苦学到的时间轴抹掉，更不该把观测状态打回未播种，
    /// 否则每次重复调用都会白白丢掉一次行切换。
    /// </summary>
    /// <param name="lineCount">这份歌词的总行数。小于等于 0 时学习器进入停用状态。</param>
    public void Reset(string docFingerprint, int lineCount)
    {
        lock (_gate)
        {
            if (string.Equals(DocFingerprint, docFingerprint, StringComparison.Ordinal)
                && _offsets.Length == lineCount)
            {
                return;
            }

            DocFingerprint = docFingerprint;
            _lastIndex = -1;
            _lastRecorded = -1;
            _seeded = false;
            _observedCount = 0;
            Session = NewSession();

            if (string.IsNullOrEmpty(docFingerprint) || lineCount <= 0)
            {
                _offsets = [];
                return;
            }

            _offsets = new long[lineCount];
            Array.Fill(_offsets, -1L);
        }

        Log.Write($"[时间轴] 重置 行数={lineCount} 指纹={Fingerprint8(docFingerprint)}");
    }

    /// <summary>
    /// 回到「未播种」：下一次观测只用来记下标，不记时刻。学到的偏移一个不丢。
    ///
    /// 给「这段时间没看着」用的 —— 歌词页关掉、宿主没了、托管刚替用户点开歌词页那 1.2 秒（页面还在往当前行滚）。
    /// 原来这几种情形都不回到未播种：<see cref="Reset"/> 在同一份指纹上是空操作，于是重新看见时，
    /// 拿关掉之前那个旧下标当比较基准，「移动了」成立，把**此刻**记成那一行的起点 ——
    /// 那一行早在看不见的时候就开唱了，记下来的值晚了几秒到几十秒；歌词页刚打开时滚动中判错的行同理。
    /// 这些值不倒挂，旧值优先又让它们永远留在库里（实测本机 20 首有偏差超过 3 秒的锚点）。
    /// </summary>
    public void Unseed()
    {
        lock (_gate)
        {
            _seeded = false;
            _lastIndex = -1;
        }
    }

    /// <summary>
    /// 忘掉这一轮学到的一切（用户在托盘里点了「忘掉这首的时间轴」）：偏移全回 -1、回到未播种、换一个观测编号。
    /// 指纹与行数不变，接着听就接着学。
    ///
    /// 只删库不忘这里不行：手上这一轮里多半正攥着那个错值，下一次落库（最多 20 秒）就原样写回去了。
    /// </summary>
    public void Forget()
    {
        lock (_gate)
        {
            if (_offsets.Length > 0) Array.Fill(_offsets, -1L);
            _lastRecorded = -1;
            _observedCount = 0;
            _seeded = false;
            _lastIndex = -1;
            Session = NewSession();
        }
    }

    /// <summary>
    /// 每采集一拍调用一次。内部自行判断这一拍是否构成一条有效观测，调用方不必预筛。
    /// </summary>
    /// <param name="currentIndex">此刻高亮的行下标，小于 0 表示当前没有高亮行（间奏、滚出视区等）。</param>
    /// <param name="position">与该快照配对的播放位置（<c>SmtcWatcher.GetPosition()</c>）。</param>
    /// <param name="observationLag">
    /// 取位置那一刻相对快照 <c>CapturedAt</c> 的延迟，通常是 <c>DateTimeOffset.Now - snapshot.CapturedAt</c>。
    /// 这部分延迟会从位置里扣掉。
    /// </param>
    /// <param name="afterJump">
    /// 这一拍是否紧跟着一次跳转（点歌词跳转、拖进度条、切歌）。跳转后位置与高亮行会各自变化、
    /// 短时间内彼此不同步，配出来的观测是错的，直接丢弃。
    /// </param>
    public void Observe(int currentIndex, TimeSpan position, TimeSpan observationLag, bool afterJump)
    {
        lock (_gate)
        {
            if (_offsets.Length == 0) return;

            // 跳转期间连"高亮行有没有真的移动"都不可信，所以连 _lastIndex 都不更新：
            // 拿跳转中的下标当作下一次比较的基准，会把跳转结束后的第一次真实切换吞掉。
            if (afterJump) return;

            var index = currentIndex >= 0 && currentIndex < _offsets.Length ? currentIndex : -1;

            if (!_seeded)
            {
                _seeded = true;
                _lastIndex = index;
                return;
            }

            var moved = index != _lastIndex;
            _lastIndex = index;

            // 只在"看见高亮行移动到了 index"这一拍上取值。同一行会被连续观测几十次，
            // 中间那些拍距离该行真正的起点越来越远，一律不能用。
            if (!moved || index < 0) return;

            // 刚记下下一行、马上又退回上一行：那一下是认早了（见 HighlightContinuity.StepBackMs），记的时刻不算。
            // 留着的话，等它真的开唱时「已经有值就不覆盖」，关着歌词页时整段间奏都会提前显示它。
            if (_lastRecorded == index + 1
                && position.TotalMilliseconds - _offsets[_lastRecorded] is >= 0 and <= Interop.HighlightContinuity.StepBackMs + 500)
            {
                _offsets[_lastRecorded] = -1;
                _observedCount--;
                _lastRecorded = -1;
            }

            // 已经有值就不覆盖：重播整首、或跳走再跳回来时会再次观测到同一行，
            // 那些时刻要么等价、要么更差（跳回来的那一下未必落在行首），保留最早那次最稳。
            if (_offsets[index] >= 0) return;

            if (observationLag > MaxObservationLag) return;

            // 时钟回拨或调用方传了个负值时按 0 处理，宁可少扣也不能倒着加。
            var lag = observationLag > TimeSpan.Zero ? observationLag : TimeSpan.Zero;

            // SMTC 在会话未就绪或刚切歌时会返回 TimeSpan.Zero。第 0 行是 0 秒完全正常，
            // 但第 30 行报 0 秒只能是坏数据。
            if (position <= TimeSpan.Zero && index > 0) return;

            var ms = (long)(position - lag).TotalMilliseconds;
            if (ms < 0) ms = 0;

            _offsets[index] = ms;
            _lastRecorded = index;
            _observedCount++;
        }
    }

    /// <summary>
    /// 产出可落库的偏移表（毫秒），长度等于歌词行数，未观测到的位置为 -1。
    /// 有效条目少于 <see cref="MinUsableEntries"/> 时返回 null。
    ///
    /// 结果保证按行序单调不减：违反单调的条目会被**剔除**（置回 -1）而不是掰成单调 ——
    /// 掰出来的是凭空捏造的时间点，导出后比缺一行更难发现。
    /// </summary>
    public IReadOnlyList<long>? BuildSnapshot() => BuildObservation()?.Offsets;

    /// <summary>
    /// 与 <see cref="BuildSnapshot"/> 同一份表，外加这一轮的观测编号（<see cref="Session"/>）。
    /// 两样在同一把锁里取，切歌恰好落在两次读之间也不会把上一首的表配上这一首的编号。
    /// </summary>
    public TimelineObservation? BuildObservation()
    {
        lock (_gate)
        {
            if (_offsets.Length == 0 || _observedCount < MinUsableEntries) return null;

            var result = TimelineOffsets.KeepLongestNonDecreasing(_offsets);
            var kept = 0;
            foreach (var value in result)
            {
                if (value >= 0) kept++;
            }

            if (kept < MinUsableEntries) return null;

            Log.Write(
                $"[时间轴] 产出 行数={_offsets.Length} 观测={_observedCount} 保留={kept} " +
                $"指纹={Fingerprint8(DocFingerprint)}");

            return new TimelineObservation(result, Session);
        }
    }

    private static long NewSession() => Random.Shared.NextInt64(1, long.MaxValue);

    /// <summary>日志里只放指纹前 8 位：够区分不同歌词文档，又不至于让每行日志被 64 个十六进制字符占满。</summary>
    private static string Fingerprint8(string fingerprint) =>
        fingerprint.Length <= 8 ? fingerprint : fingerprint[..8];
}
