namespace LyricGloss.Core.Interop;

/// <summary>
/// SMTC 时间轴在本进程里的那份状态：上一次采样的位置与时刻、曲目时长、跳转判定，
/// 以及换歌那一瞬**还是上一首的时间轴**时的处理。
///
/// 从 <see cref="SmtcWatcher"/> 里拆出来是为了能测（和 <see cref="PlaybackExpectation"/> 一样）：
/// 这里错了都不报错，只会让歌词条闪出一句不该出现的歌词，或者整首卡在「不知道唱到哪」上。
/// 这里不碰 WinRT，读数由 <see cref="SmtcWatcher"/> 读好了传进来；多条线程写、UI 线程读，见 <see cref="_gate"/>。
/// </summary>
public sealed class SmtcTimelineState
{
    /// <summary>
    /// 写的一方有好几条线程（WinRT 回调、每秒一次的轮询、换歌后的补采、按播放键之后的续体），读的一方在 UI 线程上。
    /// 原来这几个字段是各写各的；拆出来之后加一把锁 —— 换歌那一下（记下上一首、作废锚点）与另一条线程上恰好到的一次采样
    /// 交错的话，上一首的位置能从缝里溜进来当锚点，这一节要防的就是它。锁里只有算术，不调任何东西。
    /// </summary>
    private readonly object _gate = new();

    /// <summary>实际位置与线性外推值偏差超过它即判定为跳转。</summary>
    public static readonly TimeSpan JumpThreshold = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 换歌后补一次采样的时机。到这时候时间轴必然已经跟上了，读到什么就是什么。
    ///
    /// **非有不可**：「连读两次相同」只靠 <c>TimelinePropertiesChanged</c> 推进，
    /// 而那个事件只在**播放时**才来。程序启动时歌恰好是暂停的，就一次采样都等不到，
    /// Duration 永远停在 0，那一刻落盘的档案永久丢掉版本判据。实测撞上过。
    ///
    /// 位置那一半（<see cref="PositionSuspect"/>）也以它为限：过了这么久还和上一首接得上的读数照样采信 ——
    /// 否则「时间轴其实早就换过来了」的那种换歌（见 <see cref="BeginTrackChange"/>）会整首卡在「不知道」上。
    /// </summary>
    public static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(1500);

    /// <summary>上一次采信的位置。存疑期间为 Zero。</summary>
    public TimeSpan Position { get; private set; }

    /// <summary>上一次采信的采样时刻；<c>default</c> 表示此刻没有可信的位置（没采样过、会话没了、换歌后存疑）。</summary>
    public DateTimeOffset SampledAt { get; private set; }

    /// <summary>当前曲目时长。拿不到、或换歌后还没定下来时为 Zero。</summary>
    public TimeSpan Duration { get; private set; }

    /// <summary>
    /// 换歌之后还没收到属于新曲目的时间轴。此时 <see cref="Duration"/> 恒为 Zero。
    ///
    /// **Apple Music 把「曲目」与「时长」放在两个独立事件里推送**
    /// （<c>MediaPropertiesChanged</c> / <c>TimelinePropertiesChanged</c>），
    /// 到达顺序不保证。换歌那一刻立刻去读 <c>TimelineProperties</c>，读回来的
    /// 常常还是上一首的 EndTime —— 把它当成新曲目的时长，离线挑档案时就会拿
    /// "上一首的秒数"去对"这一首的档案"，把一份完全正确的档案判成另一个版本。
    ///
    /// 实测 2026-08-30：一首 203s 的歌，档案 42/42 个锚点全满，却被判为不可用，
    /// 因为当时 Duration 还停在上一首的 328s 上。
    /// </summary>
    public bool DurationSuspect { get; private set; }

    /// <summary>
    /// 换歌那一刻读到的位置还是上一首的，这一首的位置此刻**不知道**。
    ///
    /// 与时长同一个原因（两个事件不同步），只是原来只处理了时长、没处理位置：读回来的上一首曲末位置被当成新基线，
    /// 歌词条拿它去新歌的档案里定位，出了一帧新歌靠后的一句（还触发一次换行消散、副歌开始点灯），
    /// 15–20ms 后真正的位置（约 0）到了才退回。违反「只滞后、不抢跑」。
    /// 实测 2026-10-17（lyricgloss.log.1，约 15 次换歌里 3 次）：13:58:09.205「Archive 行=40 副歌=1」→ .225「None」，
    /// 14:02:27.838 行=15 → .854，14:05:24.503 行=24 → .518；三首上一首的归档时长 216s / 263s / 168s
    /// 放进新歌的时间轴，落点正好是第 40 / 15 / 24 行。
    ///
    /// 存疑期间 <see cref="SampledAt"/> 为 default、<see cref="Position"/> 为 Zero：推算出来的位置是 0（只可能比真实的晚），
    /// 播放时钟没有锚点（和声轮廓记录器不开新的一段）。读到一个和上一首接不上的位置、或者过了 <see cref="SettleDelay"/>，才采信。
    /// </summary>
    public bool PositionSuspect { get; private set; }

    /// <summary>
    /// 位置、采样时刻、时长一次读齐（<see cref="DateTimeOffset"/> 不是原子读写的，逐个读可能读到另一条线程写了一半的）。
    /// 播放时钟快照（<c>SmtcWatcher.Clock</c>）用它拼。
    /// </summary>
    public (TimeSpan Position, DateTimeOffset SampledAt, TimeSpan Duration) Snapshot()
    {
        lock (_gate) return (Position, SampledAt, Duration);
    }

    /// <summary>换歌之后还有一样没定下来，要补那一次采样。</summary>
    public bool NeedsSettle => DurationSuspect || PositionSuspect;

    /// <summary>
    /// 存疑期间读到的上一个时长。要连着两次读到同一个值才采信。
    ///
    /// **不能拿"是不是等于换歌前那个值"当判据** —— 曲目变化常常是被晚发现的：
    /// 等 <c>MediaPropertiesChanged</c> 送到时，时间轴早就切到新曲目了，
    /// 于是"换歌前那个值"其实就是新曲目的时长，两者永远相等、永远不采信。
    /// 实测表现是归档时 `时长=0s`，版本判据就此永久丢失。
    ///
    /// 连读两次相同则不依赖任何"之前"的状态：两个事件谁先到都会在一两秒内收敛。
    /// </summary>
    private TimeSpan _pendingDuration;

    /// <summary>上一次读到的原始时长（EndTime − StartTime），不管采没采信。认「还是上一首的时间轴」用。</summary>
    private TimeSpan _lastSpan;

    /// <summary>换歌那一刻上一首的时间轴（存疑期间拿它认读数是不是还是上一首的）。</summary>
    private StaleTimeline _stale;

    private readonly record struct StaleTimeline(
        TimeSpan Position, DateTimeOffset SampledAt, TimeSpan Span, bool Playing, double Rate, DateTimeOffset Since)
    {
        /// <summary>
        /// 这个读数是不是还是上一首那条时间轴。三条任一成立就算（宁可多疑：疑错了只是晚一会儿换行）：
        /// <list type="bullet">
        ///   <item>位置一个 tick 都没变 —— SMTC 的 Position 是 Apple Music 上一次上报的值，不会自己走，没推新的就原样读回来；</item>
        ///   <item>时长还是上一首的；</item>
        ///   <item>和上一首按它当时的状态外推到此刻的位置接得上（差不到 <see cref="JumpThreshold"/>）。</item>
        /// </list>
        /// </summary>
        public bool Matches(TimeSpan position, TimeSpan span, DateTimeOffset now)
        {
            if (position == Position) return true;
            if (Span > TimeSpan.Zero && span == Span) return true;

            var expected = Position + (Playing ? (now - SampledAt) * Rate : TimeSpan.Zero);
            return (position - expected).Duration() <= JumpThreshold;
        }
    }

    /// <summary>
    /// 换歌了（在采换歌那一次样之前调）。时长作废；位置那一半：手上有上一首的锚点就把它记下来、此刻的位置当「不知道」，
    /// 之后读到和它接得上的一律不采信。
    ///
    /// 上一首是空的（程序刚启动、Apple Music 刚挂上、会话重挂）就不疑 —— 那时手上的锚点就是刚挂上时读的这条时间轴，
    /// 没有「上一首」可以混淆。已经在疑（A → 空 → B 这种中间闪过一下空曲目的换歌）就沿用 A 的那条、从现在重新计时。
    ///
    /// 代价：时间轴先于曲目事件换过来的那种换歌（「曲目变化常常是被晚发现的」），读到的其实就是新歌的位置，
    /// 也会被这条疑上，最多晚 <see cref="SettleDelay"/> 才采信 —— 那是歌的开头，晚的那一侧。
    /// </summary>
    /// <param name="previousTrackKnown">换歌之前的曲目非空。</param>
    /// <param name="playing">此刻在不在放（上一首那条时间轴按它往前推）。</param>
    /// <param name="rate">此刻的播放速率（原样，与跳转判定同一个口径）。</param>
    public void BeginTrackChange(bool previousTrackKnown, bool playing, double rate, DateTimeOffset now)
    {
        lock (_gate)
        {
            // 时长先作废：这次采样很可能读回上一首的 EndTime（两个事件不同步）。
            DurationSuspect = true;
            _pendingDuration = TimeSpan.Zero;
            Duration = TimeSpan.Zero;

            if (PositionSuspect)
            {
                _stale = _stale with { Since = now };
            }
            else if (previousTrackKnown && SampledAt != default)
            {
                _stale = new StaleTimeline(Position, SampledAt, _lastSpan, playing, rate, now);
                PositionSuspect = true;
            }
            else
            {
                return;
            }

            // 上一首的锚点立刻作废：会话恰好不在、这次换歌采不了样时，发出去的时钟也不能带着它。
            Position = TimeSpan.Zero;
            SampledAt = default;
        }
    }

    /// <summary>
    /// 采了一次样。返回这一次是不是跳转（拖进度条、上一首 / 下一首、快捷键）。
    /// 正常播放时实际位置与线性外推值只差几十毫秒；用户跳转时会出现秒级跳变。
    /// </summary>
    /// <param name="span">EndTime − StartTime，原样传进来（可能为负或为零）。</param>
    /// <param name="playing">此刻在不在放（外推用）。</param>
    /// <param name="rate">播放速率，原样（跳转判定一直用的是不夹的那个值）。</param>
    /// <param name="resetBaseline">暂停 / 恢复、换歌：线性外推失效，这一次不判跳转。</param>
    /// <param name="fromTrackChange">
    /// 这次采样是换歌**当场**触发的。此时时间轴大概率还没跟着切过来，
    /// 读到的时长不可采信 —— 交给随后的 <c>TimelinePropertiesChanged</c> 去定。
    /// </param>
    /// <param name="settle">
    /// 这是换歌之后那次**补采**。此时直接采信读到的时长与位置，不再要求连读两次相同 ——
    /// 暂停时根本等不到第二次。
    /// </param>
    public bool Apply(
        TimeSpan position, TimeSpan span, DateTimeOffset now, bool playing, double rate,
        bool resetBaseline, bool fromTrackChange = false, bool settle = false)
    {
        lock (_gate)
        {
            var stale = false;
            if (PositionSuspect)
            {
                stale = !settle && now - _stale.Since < SettleDelay && _stale.Matches(position, span, now);
                if (!stale)
                {
                    // 新歌的时间轴到了。基线是从「不知道」接过来的（存疑期间 SampledAt 一直是 default），下面不会判跳转 ——
                    // 原来「上一首曲末 → 0」会被报成一次跳转，和声轮廓记录器把新歌开头当成一次跳转（或单曲循环）截掉。
                    PositionSuspect = false;
                    _stale = default;
                }
            }

            _lastSpan = span;

            if (stale)
            {
                // 还是上一首的时间轴：位置不采信，时长也不拿它去凑「连读两次相同」——
                // 两次读到的都是上一首那条的话，原来会把上一首的时长认成这一首的。
                Position = TimeSpan.Zero;
                SampledAt = default;
                return false;
            }

            var jumped = false;
            if (!resetBaseline && SampledAt != default)
            {
                var wallClockElapsed = now - SampledAt;
                var expected = Position + (playing ? wallClockElapsed * rate : TimeSpan.Zero);
                jumped = (position - expected).Duration() > JumpThreshold;
            }

            Position = position;
            SampledAt = now;

            var value = span > TimeSpan.Zero ? span : TimeSpan.Zero;

            if (!DurationSuspect)
            {
                Duration = value;
            }
            else if (settle)
            {
                // 换歌已经过去 1.5 秒，时间轴没有理由还停在上一首。读到什么算什么。
                if (value > TimeSpan.Zero)
                {
                    Duration = value;
                    DurationSuspect = false;
                }
            }
            else if (!fromTrackChange)
            {
                // 换歌之后连着两次读到同一个时长才采信（约 1–2 秒）。
                // 期间 Duration 停在 Zero —— 那是安全的一侧：DurationMatches 对 0 一律放过，
                // 最多少一道版本判据；而误信上一首的时长会让好档案整个用不了。
                if (value > TimeSpan.Zero && value == _pendingDuration)
                {
                    Duration = value;
                    DurationSuspect = false;
                }
                else
                {
                    _pendingDuration = value;
                }
            }

            return jumped;
        }
    }

    /// <summary>
    /// 按上一次采样 + 墙钟流逝本地外推出此刻的位置。暂停时不外推；没有可信的锚点时返回 <see cref="Position"/>
    /// （换歌后存疑期间是 Zero —— 只可能比真实的晚）。
    /// </summary>
    public TimeSpan Estimate(DateTimeOffset now, bool playing, double rate)
    {
        lock (_gate)
        {
            if (SampledAt == default) return Position;
            if (!playing) return Position;

            var elapsed = now - SampledAt;
            if (elapsed <= TimeSpan.Zero) return Position;

            var r = rate > 0 ? rate : 1.0;
            var estimated = Position + (elapsed * r);

            // 别外推过曲尾。时长拿不到时（Duration 为 Zero）不设上界。
            if (Duration > TimeSpan.Zero && estimated > Duration) return Duration;

            return estimated;
        }
    }

    /// <summary>
    /// 会话没了（Apple Music 被关掉）。位置会永久冻结在最后一次采样上，
    /// 歌词条如果不知道这件事就会一直显示最后一行 —— 所以锚点作废、时长清零、不再等补采。
    /// </summary>
    public void Detach()
    {
        lock (_gate)
        {
            Duration = TimeSpan.Zero;
            DurationSuspect = false;
            _pendingDuration = TimeSpan.Zero;
            PositionSuspect = false;
            _stale = default;
            SampledAt = default;
        }
    }
}
