namespace LyricGloss.Core.Lyrics;

/// <summary>
/// 决定这一拍的高亮观测能不能喂给 <see cref="TimelineLearner"/>。不能喂的时候顺手让它回到「未播种」。
///
/// <para>
/// 堵的是两个**确定**会产出错锚点的入口（2026-10-31 核实）：
/// <list type="bullet">
/// <item><b>歌词页关掉再打开。</b>同一份指纹上 <see cref="TimelineLearner.Reset"/> 是空操作，学习器还记着关掉之前的下标；
///       重新看见时「高亮移动了」成立，此刻被记成那一行的起点 —— 而那一行在看不见的时候早就开唱了。</item>
/// <item><b>歌词页刚出现的那 1.2 秒。</b>页面还在往当前行滚，像素判高亮会认错行（实测把第 8 行当成当前行，真实是 17）。
///       托管替用户点开歌词页、用户自己打开、主窗口与迷你播放器之间换宿主，都是这一种。</item>
/// </list>
/// 这些值大多不倒挂，旧值优先又让它们一直留在库里；纠错的出路在 <see cref="TimelineOffsets.MergeObservation"/>，
/// 这里是先不让它们进来。
/// </para>
/// <para>
/// 1.2 秒与歌词条那边「托管点开歌词页之后不采信实时结果」是同一个数（<c>LyricsPageSettleMs</c>，实测得来）。
/// 显示那边只拦托管点开那一种；学习这边连「宿主重新出现 / 换了宿主」一起拦 —— 学错一个值是永久的，显示错一拍不是。
/// </para>
/// </summary>
public sealed class TimelineFeedGate
{
    /// <summary>宿主出现 / 换宿主 / 托管点开歌词页之后，这么久之内的观测一律不采信。</summary>
    public const long SettleMs = 1200;

    private readonly TimelineLearner _learner;
    private nint _owner;
    private long _settleUntilMs = long.MinValue;

    public TimelineFeedGate(TimelineLearner learner) => _learner = learner;

    /// <summary>
    /// 这一拍没有可用的宿主（歌词页关着、窗口最小化 / 销毁）。学习器回到未播种，下次看见时先等它稳定。
    /// </summary>
    public void Absent()
    {
        _owner = 0;
        _learner.Unseed();
    }

    /// <summary>
    /// 这一拍有宿主、有歌词。返回 true 时调用方照常 <see cref="TimelineLearner.Observe"/>；
    /// 返回 false 时学习器已经回到未播种，这一拍不要喂 —— 稳定期一过，第一拍只用来播种。
    /// </summary>
    /// <param name="owner">宿主窗口句柄。</param>
    /// <param name="nowMs"><c>Environment.TickCount64</c>。</param>
    /// <param name="lyricsPageOpenedMs">托管上一次去点歌词按钮的时刻（<c>LyricsPageKeeper.LastAttemptMs</c>）。</param>
    public bool Admit(nint owner, long nowMs, long lyricsPageOpenedMs)
    {
        if (owner != _owner)
        {
            _owner = owner;
            _settleUntilMs = nowMs + SettleMs;
        }

        if (nowMs < _settleUntilMs || nowMs - lyricsPageOpenedMs < SettleMs)
        {
            _learner.Unseed();
            return false;
        }

        return true;
    }
}
