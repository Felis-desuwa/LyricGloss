namespace LyricGloss.Core.Audio;

/// <summary>
/// 按进程捕获的样本悄悄丢了多少 —— 按每一包的 QPC 时刻量（<c>IAudioCaptureClient.GetBuffer</c> 的最后一个参数，100 纳秒单位）。
///
/// 为什么要自己量：按进程捕获**只留四五十毫秒的样本，不管 Initialize 要多大的缓冲**（实测 2026-11-21，要 200ms，
/// <c>GetBufferSize</c> 回 480 帧 = 10ms），捕获线程被拖住更久，旧样本就被悄悄扔掉，**而且不打 DATA_DISCONTINUITY 标记**：
/// 每轮人为睡 80ms，3 秒只收到 37% 的样本，断流标记 0 次。<c>devicePosition</c> 也帮不上（一直是 0）。
/// QPC 是准的：同一组实测里「收到的帧数折成时长 + 按 QPC 量出的跳空」与 QPC 的总跨度逐毫秒对得上
/// （睡 80ms：1.140 s + 1.870 s = 3.010 s，跨度 3.000 s；不睡：跳空 0 次、最大偏差 0.0ms）。
///
/// 丢一点不报：和声轮廓按「第几个样本」推曲目位置，丢 10ms 只让后面的帧错开 0.1 帧，而报一次断流就要断开一段、重新对时
/// （段越碎每段的 SMTC 锚点越少，对得越不准）。所以攒到 <see cref="FlagMs"/> 才报一次 —— 比和声轮廓自己那道
/// 「到达时刻持续晚 80ms」（<c>TrackFeatureRecorder.GapLateMs</c>）早一步，错位不超过半帧。
/// 端点环回（系统混音）有 200ms 缓冲和自己的断流标记，不走这里。
/// </summary>
internal sealed class LoopbackDropTracker
{
    /// <summary>这一包比上一包的末尾晚这么多才算丢了样本。正常是 0（实测 3 秒、近 300 包的最大偏差 0.0ms）。</summary>
    public const double GapMs = 2;

    /// <summary>没报过的丢失攒到这么多就报一次断流。</summary>
    public const double FlagMs = 50;

    private long _expected;
    private double _unflagged;

    /// <summary>这一路一共丢了几次（给日志）。</summary>
    public int Gaps { get; private set; }

    /// <summary>这一路一共丢了多少毫秒（给日志）。</summary>
    public double LostMs { get; private set; }

    /// <summary>每一包调一次。返回 true = 该报一次断流（消费方据此断开重来）。</summary>
    public bool OnPacket(long qpc100ns, uint frames, int sampleRate)
    {
        var flag = false;
        if (_expected != 0 && qpc100ns != 0)
        {
            var gapMs = (qpc100ns - _expected) / 10_000.0;
            if (gapMs > GapMs)
            {
                Gaps++;
                LostMs += gapMs;
                _unflagged += gapMs;
                if (_unflagged >= FlagMs)
                {
                    flag = true;
                    _unflagged = 0;
                }
            }
        }

        _expected = qpc100ns == 0 || sampleRate <= 0 ? 0 : qpc100ns + frames * 10_000_000L / sampleRate;
        return flag;
    }
}

/// <summary>
/// 按进程捕获时，对准的进程「报着在放、却连续几秒全是 0」—— 记一行，恢复出声时再记一行。
///
/// 起因：有一次放了几秒钟就没声了，按了几次暂停 / 播放之后好了。日志里只有播放状态的翻转，
/// 分不出是 Apple Music 自己停了出声（卡住、缓冲、被调成静音），还是它照常在出声、声音去了别的输出设备
/// （那台机器上挂着十几个：串流的虚拟扬声器、VB-Cable、两块显示器……）。捕获只在 SMTC 报着在放时开，
/// 而按进程捕获拿到的是 Apple Music 自己吐出来的样本，所以这里的「全是 0」就是前一种；没有这一行而用户说没声，就是后一种。
/// 只有数字，不碰样本内容。
/// </summary>
internal sealed class LoopbackSilenceLog
{
    /// <summary>连续这么久全是 0 才记：曲间、乐句之间的数字静音很短，不该进日志。</summary>
    public const long ReportAfterMs = 3000;

    private long _silentSince = -1;
    private bool _reported;

    /// <summary>从哪一刻起连续全是 0（毫秒，与 <see cref="OnBatch"/> 传进来的同一个钟）；-1 = 最近一批在出声 / 还没有过一批。</summary>
    public long SilentSince => _silentSince;

    /// <summary>每一批调一次。返回非 null 就把它记进日志。</summary>
    public string? OnBatch(bool sound, long nowMs)
    {
        if (sound)
        {
            var resumed = _reported ? $"Apple Music 又出声了（之前静了 {(nowMs - _silentSince) / 1000.0:F1} 秒）" : null;
            _silentSince = -1;
            _reported = false;
            return resumed;
        }

        if (_silentSince < 0) _silentSince = nowMs;
        if (_reported || nowMs - _silentSince < ReportAfterMs) return null;

        _reported = true;
        return $"Apple Music 报着在放，但它出声的进程已经 {(nowMs - _silentSince) / 1000.0:F1} 秒全是 0"
               + "（是它自己没出声：卡住、缓冲、静音段或被调成静音；不是声音去了别的设备）";
    }
}

/// <summary>
/// 捕获跑着的时候，要不要换一个对象重开（捕获线程每秒问一次）。
///
/// 三种情形：
/// <list type="bullet">
///   <item>对准的进程退出了（Apple Music 关掉重开，AMPLibraryAgent 换了 PID）—— 按进程捕获对一个死掉的 PID 只会一直给 0；</item>
///   <item>对准的进程已经 <see cref="SilentRecheckMs"/> 全是 0，而包里此刻在出声的是另一个进程（哪天 Apple 把播放挪了地方）；</item>
///   <item>开始时没找到 Apple Music 出声的进程、只好读了系统混音：每 <see cref="SystemRecheckMs"/> 找一次，找到就换过去。</item>
/// </list>
/// 「全是 0、但包里也没有别人在出声」不换：那是曲间、静音段，或者 Apple Music 自己在缓冲。
/// **绝不从按进程捕获退回系统混音** —— 退回去就是把 Discord 们重新混进来，正是这一层要挡的。
/// </summary>
internal sealed class LoopbackTargetWatch
{
    public const long CheckEveryMs = 1000;
    public const long SilentRecheckMs = 3000;
    public const long SystemRecheckMs = 5000;

    private readonly LoopbackTarget _target;
    private readonly bool _canRetarget;
    private long _nextCheck;
    private long _lastSound;
    private long _lastFind;

    /// <param name="canRetarget">
    /// 读系统混音时，按进程捕获还能不能试（这一次就是因为它起不来才退回来的，或者已经判成这台机器上用不了，就是 false ——
    /// 否则每 5 秒重开一次、再失败一次）。按进程捕获时不看它。
    /// </param>
    public LoopbackTargetWatch(LoopbackTarget target, bool canRetarget, long nowMs)
    {
        _target = target;
        _canRetarget = canRetarget;
        _nextCheck = nowMs + CheckEveryMs;
        _lastSound = nowMs;
        _lastFind = nowMs;
    }

    /// <summary>这一批里有不是 0 的样本。</summary>
    public void Heard(long nowMs) => _lastSound = nowMs;

    /// <summary>到点了就判一次。返回非 null = 该换对象重开，内容是给日志的理由。</summary>
    public string? Check(long nowMs, Func<bool> targetExited, Func<LoopbackTarget> find)
    {
        if (nowMs < _nextCheck) return null;
        _nextCheck = nowMs + CheckEveryMs;

        if (_target.IsProcess)
        {
            if (targetExited()) return $"{_target.Name} pid={_target.Pid} 退出了";
            if (nowMs - _lastSound < SilentRecheckMs || nowMs - _lastFind < SilentRecheckMs) return null;

            _lastFind = nowMs;
            var found = find();
            return found.IsProcess && found.Pid != _target.Pid
                ? $"{_target.Name} 已经 {(nowMs - _lastSound) / 1000} 秒全是 0，改听 {found}"
                : null;
        }

        if (!_canRetarget || nowMs - _lastFind < SystemRecheckMs) return null;

        _lastFind = nowMs;
        var candidate = find();
        return candidate.IsProcess ? $"找到了 Apple Music 出声的进程（{candidate}）" : null;
    }
}
