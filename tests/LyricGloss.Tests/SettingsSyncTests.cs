using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows;
using LyricGloss.Settings;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 设置窗口开着时，托盘、快捷键、歌词条上的按钮照样能改设置。
///
/// 原来窗口里动任何一项都会把**整页**控件的值写回去，关窗时再写一次：托盘里刚关掉的「显示译文」、
/// 刚锁上的歌词条，被开窗那一刻的旧值盖回去，用户只看到开关自己弹了回来。
/// </summary>
public class SettingsSyncTests
{
    [Fact]
    public void 外面改过的_在窗口里动别的项时不被盖回去()
    {
        Run(Opened(), (window, settings) =>
        {
            ChangeOutside(settings);
            window.PrewarmCheck.IsChecked = true;
            AssertOutside(settings, window);
            Assert.True(settings.PrewarmFromLrcLib);
        });
    }

    [Fact]
    public void 外面改过的_直接关窗也不被盖回去()
    {
        var settings = Opened();
        Run(settings, (_, _) => ChangeOutside(settings));
        AssertOutside(settings, null);
    }

    [Fact]
    public void 叠加层页那条写回路径也一样()
    {
        // 外观那几个控件走的是另一条（OnLookChanged），恢复默认又是一条。
        Run(Opened(), (window, settings) =>
        {
            ChangeOutside(settings);
            window.OutlineCheck.IsChecked = window.OutlineCheck.IsChecked != true;
            AssertOutside(settings, window);
        });
        Run(Opened(), (window, settings) =>
        {
            ChangeOutside(settings);
            window.RestoreBarButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            AssertOutside(settings, window);
        });
    }

    [Fact]
    public void 叫一声窗口就跟上_而且不反过来再触发一遍动作()
    {
        var rebuilt = 0;
        var refreshed = 0;
        Run(Opened(), (window, settings) =>
        {
            ChangeOutside(settings);
            window.SyncFromSettings();

            AssertOutside(settings, window);
            Assert.Equal(Visibility.Visible, window.LookModeBanner.Visibility);   // 「使用中」与提示条也跟着换
            Assert.Equal(Visibility.Collapsed, window.BarModeBanner.Visibility);

            // 外面已经把窗口换好了；这里再回调一次等于重建两遍。
            Assert.Equal(0, rebuilt);
            Assert.Equal(0, refreshed);

            // 改回去也跟：外面可以来回改任意多次。
            settings.Enabled = true;
            window.SyncFromSettings();
            Assert.True(window.EnabledCheck.IsChecked);
        }, () => rebuilt++, () => refreshed++);
    }

    [Fact]
    public void 外面没通知时_窗口回到前面也会跟上()
    {
        Run(Opened(), (window, settings) =>
        {
            ChangeOutside(settings);
            typeof(Window).GetMethod("OnActivated", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(window, [EventArgs.Empty]);
            AssertOutside(settings, window);
        });
    }

    [Fact]
    public void 在窗口里拨的照样算数()
    {
        var rebuilt = 0;
        Run(Opened(), (window, settings) =>
        {
            window.EnabledCheck.IsChecked = false;
            Assert.False(settings.Enabled);
            window.BarLockCheck.IsChecked = true;
            Assert.True(settings.BarLocked);
            window.ModeBar.IsChecked = true;
            Assert.Equal(DisplayMode.Bar, settings.DisplayMode);
            Assert.Equal(1, rebuilt);

            // 外面改过一次之后，用户再在窗口里拨回来，听用户的。
            settings.Enabled = true;
            window.SyncFromSettings();
            window.EnabledCheck.IsChecked = false;
            Assert.False(settings.Enabled);

            // 外面没通知、用户紧接着拨的正好是同一项：也听用户的，另外两项不受影响。
            settings.BarLocked = false;
            settings.DisplayMode = DisplayMode.Overlay;
            window.BarLockCheck.IsChecked = false;
            Assert.False(settings.BarLocked);
            Assert.Equal(DisplayMode.Overlay, settings.DisplayMode);
        }, () => rebuilt++);
    }

    [Fact]
    public void 窗口里刚拨过又在外面改回去_听外面的()
    {
        Run(Opened(), (window, settings) =>
        {
            window.EnabledCheck.IsChecked = false;
            settings.Enabled = true;   // 紧接着按了快捷键
            window.PrewarmCheck.IsChecked = true;

            Assert.True(settings.Enabled);
            Assert.True(window.EnabledCheck.IsChecked);
        });
    }

    [Fact]
    public void 里外都会写的设置项都在同步的那几项里()
    {
        // 按源码扫：以后谁在托盘、快捷键、歌词条上加一个会改设置的入口，而那一项设置窗里也有，
        // 却忘了加进同步的表 —— 不会报错，只会偶尔「自己弹回去」。
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..", "src", "LyricGloss"));
        var write = new Regex(@"\b_?settings\.(\w+)\s*(?:[+\-*/|&?]{0,2})=(?![=>])");
        HashSet<string> Written(Func<string, bool> pick) =>
        [
            .. Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains(@"\obj\") && !f.Contains(@"\bin\") && pick(Path.GetFileName(f)))
                .SelectMany(f => write.Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value)),
        ];

        var inside = Written(name => name.StartsWith("SettingsWindow", StringComparison.Ordinal));
        var outside = Written(name => !name.StartsWith("SettingsWindow", StringComparison.Ordinal) && name != "AppSettings.cs");

        // 扫得到东西，这条测试才算数。窗口里那几项经同步表写回，扫源码也看得见赋值。
        Assert.Contains("PrewarmFromLrcLib", inside);
        Assert.Contains("AppleMusicHidden", outside);
        IReadOnlyList<string> synced = [];
        Run(Opened(), (window, _) => synced = window.SharedSettingNames);
        Assert.Equal(synced.Order(), inside.Intersect(outside).Order());
    }

    private static AppSettings Opened() => new() { Enabled = true, DisplayMode = DisplayMode.Overlay, BarLocked = false };

    /// <summary>托盘、快捷键、歌词条上的锁做的事：直接改共享的那份配置。</summary>
    private static void ChangeOutside(AppSettings settings)
    {
        settings.Enabled = false;
        settings.DisplayMode = DisplayMode.Bar;
        settings.BarLocked = true;
    }

    private static void AssertOutside(AppSettings settings, SettingsWindow? window)
    {
        Assert.False(settings.Enabled);
        Assert.Equal(DisplayMode.Bar, settings.DisplayMode);
        Assert.True(settings.BarLocked);
        if (window is null) return;

        Assert.False(window.EnabledCheck.IsChecked);
        Assert.True(window.ModeBar.IsChecked);
        Assert.False(window.ModeOverlay.IsChecked);
        Assert.True(window.BarLockCheck.IsChecked);
    }

    private static void Run(
        AppSettings settings, Action<SettingsWindow, AppSettings> body,
        Action? applyDisplayMode = null, Action? refreshBarStyle = null) =>
        Assert.Null(StaThread.Run(() =>
        {
            var window = new SettingsWindow(settings, applyDisplayMode: applyDisplayMode, refreshBarStyle: refreshBarStyle);
            var root = (FrameworkElement)window.Content;
            root.Measure(new Size(804, 681));
            root.Arrange(new Rect(0, 0, 804, 681));
            root.UpdateLayout();
            body(window, settings);
            window.Close();
        }));

    private static string ThisFile([CallerFilePath] string path = "") => path;
}
