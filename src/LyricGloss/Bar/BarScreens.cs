using System.Runtime.InteropServices;
using System.Windows;
using LyricGloss.Core.Interop;

namespace LyricGloss.Bar;

/// <summary>
/// 此刻接着的屏幕：物理矩形、工作区、各自的缩放（<see cref="BarGeometry.Place"/> 的输入）。
///
/// 不用 <c>Forms.Screen</c>：它不报缩放，而缩放正是这里最要紧的一项；另外它的列表是缓存的。
/// 本程序是 PerMonitorV2（app.manifest），所以这里拿到的矩形都是真实的物理像素、缩放是每块屏幕自己的。
/// </summary>
internal static class BarScreens
{
    /// <summary>枚举不到（远程会话切换、显卡驱动重启时会短暂出现）返回空表，由 <see cref="BarGeometry"/> 兜底。</summary>
    public static IReadOnlyList<BarScreen> Current()
    {
        List<BarScreen> screens = [];

        EnumDisplayMonitors(nint.Zero, nint.Zero, (monitor, _, _, _) =>
        {
            var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(monitor, ref info)) return true;

            var scale = GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 && dpiX > 0 ? dpiX / 96.0 : 1.0;
            screens.Add(new BarScreen(ToRect(info.Monitor), ToRect(info.Work), scale, (info.Flags & MONITORINFOF_PRIMARY) != 0));
            return true;
        }, nint.Zero);

        return screens;
    }

    private static Rect ToRect(Win32.RECT rect) => new(rect.Left, rect.Top, Math.Max(0, rect.Width), Math.Max(0, rect.Height));

    private const uint MONITORINFOF_PRIMARY = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int Size;
        public Win32.RECT Monitor;
        public Win32.RECT Work;
        public uint Flags;
    }

    private delegate bool MonitorEnumProc(nint monitor, nint hdc, nint rect, nint data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(nint hdc, nint clip, MonitorEnumProc callback, nint data);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(nint monitor, ref MONITORINFO info);

    /// <param name="type">0 = MDT_EFFECTIVE_DPI。</param>
    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint monitor, int type, out uint dpiX, out uint dpiY);
}
