using LyricGloss.Core.Diagnostics;
using LyricGloss.Settings;

namespace LyricGloss.Bar;

/// <summary>点「×」的结果。</summary>
internal enum BarHideResult
{
    /// <summary>本来就收着，什么都没变。</summary>
    AlreadyHidden,

    Hidden,

    /// <summary>收起了，而且这是第一次：调用方要弹「去哪叫回来」的气泡（「已提示过」已经落盘）。</summary>
    HiddenFirstTime,
}

/// <summary>
/// 歌词条右上角的「×」：**只在本次运行里**收起歌词条。只在内存里，不落盘，下次启动照常显示。
///
/// <para>
/// 原来「×」走的是托盘那一项「显示译文」（理由是勾选状态与落盘保持一致），于是提示写着「隐藏歌词条」，
/// 实际做的是三件用户没想到的事：<c>Enabled=false</c> 立刻落盘、重启之后歌词条仍是关的、而且没有任何提示；
/// 托管器看到总开关关了，把藏在屏幕外的 Apple Music 还成最小化；环回捕获以总开关为前提，
/// 「边听边记住歌曲结构」跟着一起停。开关切换又不记日志，事后连是谁关的都查不出来
/// （用户的 settings.json 里 enabled=false，日志里找不到原因）。
/// </para>
///
/// <para>
/// 现在「×」只翻这个标志：总开关不动，环回与结构学习照常；歌词条那几样只给歌词条用的（频谱、认底鼓）随之停。
/// 收起期间 Apple Music 不待在屏幕外 —— 歌词条看不见、Apple Music 也看不见，用户手上就一个窗口都没有了：
/// 托管藏着的还成最小化（用户最后一次对它的操作就是最小化），手动藏的挪回原位；托管在这段时间里不拦最小化、
/// 不替用户点歌词页（见 <c>AppleMusicCustodian.Sync</c>）。叫回来的入口：托盘「显示歌词条」、
/// 托盘「显示形态 → 独立歌词条」、把「显示译文」重新勾上；离开歌词条模式也会清掉这个标志。
/// </para>
/// </summary>
internal sealed class BarSession
{
    private readonly AppSettings _settings;

    public BarSession(AppSettings settings) => _settings = settings;

    /// <summary>歌词条此刻是不是被「×」收着。</summary>
    public bool Hidden { get; private set; }

    /// <summary>收起。<paramref name="source"/> 写进日志（歌词条× / 托盘 / 热键 …）。</summary>
    public BarHideResult Hide(string source)
    {
        if (Hidden) return BarHideResult.AlreadyHidden;

        Hidden = true;
        Log.Write($"[歌词条] 收起，只在本次运行里（来源：{source}）");

        if (_settings.BarCloseNoticeAcknowledged) return BarHideResult.Hidden;

        _settings.BarCloseNoticeAcknowledged = true;
        _settings.Save();
        return BarHideResult.HiddenFirstTime;
    }

    /// <summary>叫回来。本来就没收着返回 false。</summary>
    public bool Show(string source)
    {
        if (!Hidden) return false;

        Hidden = false;
        Log.Write($"[歌词条] 叫回（来源：{source}）");
        return true;
    }
}
