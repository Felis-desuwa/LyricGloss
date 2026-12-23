using LyricGloss.Core.Lyrics;

namespace LyricGloss.Overlay;

/// <summary>
/// 决定这一帧要不要真的画到歌词条上。
///
/// 出帧每 250ms 就来一次，内容没变时必须跳过（一次 Render 是一次完整排版）。
/// 但"没变"要跟**窗口上此刻画着的那一帧**比，而不是跟上一次算出来的那一帧比 ——
/// 两者在窗口藏着的时候会分叉：藏着时照样出帧（切歌、SMTC 定位、看门狗都会调），
/// 只是不画。
///
/// 实测 2026-09-18：用户用托盘关掉「显示译文」过了一夜，期间切了好几首歌，
/// 算出来的帧一直在记、一直没画；早上重新打开时第一帧恰好等于藏着时记下的最后一帧，
/// 于是被判重跳过 —— 窗口上挂着的是关掉之前那首歌的第 0 句（还带着它的「时间轴 1/23」），
/// 配着新歌的封面，直到下一次换歌才刷掉。日志里一条都没有，因为藏着时不记帧日志。
/// </summary>
internal sealed class BarFrameGate
{
    /// <summary>窗口上此刻画着的就是 <see cref="Last"/>。</summary>
    private bool _painted;

    /// <summary>最近一次算出来的帧，不管画没画。</summary>
    public LyricFrame Last { get; private set; } = LyricFrame.Idle;

    /// <summary>换窗口或切歌：下一帧无论如何都要画。</summary>
    public void Reset()
    {
        Last = LyricFrame.Idle;
        _painted = false;
    }

    /// <returns>要画返回 true。</returns>
    public bool Admit(LyricFrame frame, bool visible)
    {
        if (!visible)
        {
            Last = frame;
            _painted = false;
            return false;
        }

        if (_painted && frame == Last) return false;

        Last = frame;
        _painted = true;
        return true;
    }
}
