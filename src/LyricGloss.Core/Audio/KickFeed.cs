using System.Diagnostics;

namespace LyricGloss.Core.Audio;

/// <summary>认出的一下底鼓：起音时刻（<see cref="Stopwatch.GetTimestamp"/> 的刻度）与强度（0–1）。</summary>
public readonly record struct KickEvent(long Timestamp, double Strength);

/// <summary>
/// 环回样本 → 底鼓（<see cref="KickDetector"/>）→ UI 线程的那一路。捕获线程上调 <see cref="OnSamples"/>，
/// UI 线程上调 <see cref="Drain"/>；中间一把锁、一个很短的队列。
///
/// 时刻按「这一批到达的时刻 − 起音之后又过了多少个样本」倒推。到达时刻取处理这一批的那一刻：
/// 捕获线程拿到一包就处理，中间没有排队。所以画面上那一下的起点跟着起音走，不跟着「什么时候认出来」走。
///
/// 只留时刻与强度，不留任何样本（只算有没有底鼓、多强，不存声音、不写日志）。
/// </summary>
public sealed class KickFeed
{
    /// <summary>UI 线程几百毫秒没来取（被拖住了）时，更早的那几下已经没有意义，只留最近这么多。</summary>
    private const int Capacity = 16;

    private readonly KickDetector _detector;
    private readonly List<KickHit> _found = [];
    private readonly object _gate = new();
    private readonly Queue<KickEvent> _queue = new();
    private volatile bool _resetRequested;

    public KickFeed(KickTuning? tuning = null) => _detector = new KickDetector(tuning);

    /// <summary>
    /// **在捕获线程上**触发：这一批里认出了至少一下。处理器里只许排活（比如往 UI 线程投一帧），不许阻塞 ——
    /// 捕获线程被拖住就是丢样本。
    /// </summary>
    public event Action? Kicked;

    /// <summary>**跑在捕获线程上。**</summary>
    public void OnSamples(ReadOnlySpan<float> mono, int sampleRate, bool discontinuity) =>
        OnSamples(mono, sampleRate, discontinuity, Stopwatch.GetTimestamp());

    /// <summary>同上，到达时刻由调用方给（测试用）。</summary>
    public void OnSamples(ReadOnlySpan<float> mono, int sampleRate, bool discontinuity, long arrivedAt)
    {
        if (sampleRate <= 0) return;

        // 断过、或者这一路刚被重新接上（中间那段没听）：不拿断之前的电平去比断之后的。
        if (discontinuity || _resetRequested)
        {
            _resetRequested = false;
            _detector.Reset();
        }

        _found.Clear();
        if (_detector.Process(mono, sampleRate, _found) == 0) return;

        lock (_gate)
        {
            foreach (var hit in _found)
            {
                var back = (mono.Length - hit.Offset) / (double)sampleRate;
                _queue.Enqueue(new KickEvent(arrivedAt - (long)Math.Round(back * Stopwatch.Frequency), hit.Strength));
                while (_queue.Count > Capacity) _queue.Dequeue();
            }
        }

        Kicked?.Invoke();
    }

    /// <summary>UI 线程：把攒下的全部取走（按时间先后）。</summary>
    public void Drain(List<KickEvent> output)
    {
        lock (_gate)
        {
            while (_queue.Count > 0) output.Add(_queue.Dequeue());
        }
    }

    /// <summary>
    /// UI 线程：清掉还没取的，并让检测器在下一批从头来。检测器只在捕获线程上碰，所以这里只置标志。
    /// 这一路从 hub 上摘下又接回（暂停、关开关又打开）而捕获一直没停时要调：那段时间的样本它没听见。
    /// </summary>
    public void Reset()
    {
        _resetRequested = true;
        lock (_gate)
        {
            _queue.Clear();
        }
    }
}
