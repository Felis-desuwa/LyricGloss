using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LyricGloss.Settings;
using Xunit;
using CheckBox = System.Windows.Controls.CheckBox;
using Size = System.Windows.Size;

namespace LyricGloss.Tests;

/// <summary>
/// 导出确认窗。XAML 是运行时解析的：少一个资源键编译照过，直到使用者点「导出译文」才炸。
/// </summary>
public class ExportDialogTests
{
    [Fact]
    public void 能展开_说清楚只有译文_没有带上原文的开关()
    {
        var error = StaThread.Run(() =>
        {
            var dialog = new ExportDialog("只含译文，共 3 行。");
            var root = (FrameworkElement)dialog.Content;
            root.Measure(new Size(440, 600));
            root.Arrange(new Rect(0, 0, 440, root.DesiredSize.Height));
            root.UpdateLayout();

            Assert.Equal("只含译文，共 3 行。", dialog.SummaryText.Text);
            Assert.Contains("不含原文歌词", dialog.NoticeText.Text);
            Assert.True(dialog.ExportButton.ActualWidth > 0);
            Assert.False(HasCheckBox(root), "导出窗口里不该有任何开关：文件里带不带原文不是一个可选项");
            dialog.Close();
        });

        Assert.Null(error);
    }

    private static bool HasCheckBox(DependencyObject node)
    {
        if (node is CheckBox) return true;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            if (HasCheckBox(VisualTreeHelper.GetChild(node, i))) return true;
        }

        return false;
    }
}
