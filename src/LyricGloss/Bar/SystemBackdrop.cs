using System.Windows.Interop;
using System.Windows.Media;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Interop;
using Microsoft.Win32;

namespace LyricGloss.Bar;

/// <summary>
/// 给歌词条挂上 Windows 的系统亚克力。
///
/// 亚克力是 **DWM 合成**出来的，WPF 画不出来 —— 它需要背后那一整片桌面画面做高斯模糊，
/// 而应用进程根本拿不到那些像素。所以只能把窗口交给 DWM，代价有三条：
///
/// 1. 窗口**不能**开 <c>AllowsTransparency</c>（那是 WPF 自己的分层窗口透明，两者互斥），
///    而那个属性在句柄创建之后就改不了 —— 于是「封面渐变」与「亚克力」是两套窗口壳，
///    换背景等于重建窗口。
/// 2. 圆角半径由系统定（<c>DWMWCP_ROUND</c>），用户设的那个数在这个模式下不生效。
/// 3. 需要 Windows 11 22H2 以上。更早的系统上 <see cref="Apply"/> 返回 false，
///    调用方降级成纯色 —— **不能**留一个什么都不画的空窗口。
/// </summary>
internal static class SystemBackdrop
{
    /// <summary>
    /// 系统当前是不是深色主题。
    ///
    /// 亚克力的底色跟着系统主题走，而不是跟着专辑封面走，所以文字明暗也必须按它定。
    /// 读不到（键不存在、被策略挡住）时按深色处理：深色玻璃上放白字，
    /// 比在未知底色上放黑字安全。
    /// </summary>
    public static bool IsSystemDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");

            return key?.GetValue("AppsUseLightTheme") is not int light || light == 0;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException
                                       or UnauthorizedAccessException
                                       or System.IO.IOException)
        {
            return true;
        }
    }

    /// <summary>
    /// 挂上亚克力。成功返回 true；失败（系统太老）返回 false，调用方要降级。
    /// </summary>
    public static bool Apply(HwndSource source, bool dark)
    {
        var hwnd = source.Handle;
        if (hwnd == nint.Zero) return false;

        try
        {
            // WPF 默认会往客户区刷一层不透明底色，那会把 DWM 的玻璃整个盖住。
            source.CompositionTarget.BackgroundColor = Colors.Transparent;

            // 四边 -1 = 「整张玻璃」：整个客户区都交给 DWM 合成。
            var margins = new Win32.MARGINS
            {
                cxLeftWidth = -1,
                cxRightWidth = -1,
                cyTopHeight = -1,
                cyBottomHeight = -1,
            };

            Win32.DwmExtendFrameIntoClientArea(hwnd, ref margins);

            // 这两个失败了不影响主体效果，只是观感差一点，所以不参与成败判定。
            var darkValue = dark ? 1 : 0;
            Win32.DwmSetWindowAttribute(
                hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkValue, sizeof(int));

            var corner = Win32.DWMWCP_ROUND;
            Win32.DwmSetWindowAttribute(
                hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

            // 成败只看这一个：它就是亚克力本身。
            var backdrop = Win32.DWMSBT_TRANSIENTWINDOW;
            var hr = Win32.DwmSetWindowAttribute(
                hwnd, Win32.DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));

            if (hr != 0)
            {
                Log.Write($"[歌词条] 系统不支持亚克力（DwmSetWindowAttribute 返回 0x{hr:X8}），降级成纯色");
                return false;
            }

            Log.Write($"[歌词条] 已挂上系统亚克力，主题={(dark ? "深色" : "浅色")}");
            return true;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            // dwmapi.dll 不在或者没有这个导出 —— 不该让歌词条起不来。
            Log.Write($"[歌词条] 亚克力不可用：{ex.GetType().Name}，降级成纯色");
            return false;
        }
    }
}
