using System.Windows;
// 解决方案同时开了 UseWPF 与 UseWindowsForms，这个名字在两边都有，锁到 WPF 侧。
using Application = System.Windows.Application;

namespace LyricGloss.Settings;

/// <summary>
/// 导出前的确认窗口。夹在托盘菜单与系统保存对话框之间：说清楚文件里有什么（只有译文）、只供个人使用。
/// </summary>
public partial class ExportDialog : Window
{
    public ExportDialog(string summary)
    {
        InitializeComponent();
        ApplyOwner();
        SummaryText.Text = summary;
    }

    /// <summary>
    /// 挑一个可用的 Owner。
    ///
    /// 这是个托盘程序，多数时候一个可见窗口都没有；而叠加层虽然也是 Window，
    /// 却是点击穿透、贴着歌词面板浮动的，认它当 Owner 会把对话框甩到歌词旁边，
    /// 还会跟着它一起被隐藏。用"进任务栏"把它筛掉。
    /// 一个都挑不出来时必须退回 CenterScreen —— CenterOwner 在没有 Owner 时会退化成
    /// 屏幕左上角，看起来像窗口跑飞了。
    /// </summary>
    private void ApplyOwner()
    {
        var owner = Application.Current?.Windows
            .OfType<Window>()
            .FirstOrDefault(w => !ReferenceEquals(w, this) && w.IsVisible && w.ShowInTaskbar);

        if (owner is not null)
        {
            Owner = owner;
            return;
        }

        WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }

    private void OnExport(object sender, RoutedEventArgs e) => DialogResult = true;
}
