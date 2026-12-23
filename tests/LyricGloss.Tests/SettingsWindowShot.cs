using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LyricGloss.Core.Translation;
using LyricGloss.Settings;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 离屏目检用：把设置窗口的每一页渲成 PNG 写到 <c>%TEMP%\lyricgloss-settings-new</c>，人眼看一眼。
///
/// 只在设了环境变量 <c>LYRICGLOSS_SHOT=1</c> 时才画 —— 平时跑测试不该往盘上写文件。
/// 渲染的是 <c>window.Content</c> 而不是未 Show 的 Window 本身（后者 ActualWidth 是 0）。
/// 页面是 ScrollViewer 的话只拍得到第一屏，所以另外按内容全高再拍一张（文件名带 -full）。
///
/// 拍三个维度：两种窗口尺寸（默认 820×720 与最小 720×560）× 折叠区收起 / 全部展开 ×
/// 两份配置（默认配置；「另一面」：DeepSeek + 自定义提示词 + 歌词条模式 + 手动配色 + 绑了快捷键）。
///
/// **拍的是客户区，不是窗口外框。** XAML 里的 Width/Height（以及 MinWidth/MinHeight）含系统边框：
/// 左右各 8 DIP（4 边框 + 4 padded border）、上 31（标题栏）、下 8 —— Win11 100% DPI 下起一个同样的
/// 可缩放 WPF 窗口实测：820×720 的 Content 是 804×681，720×560 的是 704×521。原来按外框尺寸画，
/// 标着「720 最小尺寸」的图比用户真能缩到的窗口宽 16、高 39，那几处恰好一行放得下的字真机上会折行。
/// 文件名仍按窗口尺寸叫（820 / 720）。别从 SystemParameters.WindowResizeBorderThickness /
/// WindowNonClientFrameThickness 推：它们不含 padded border，回来的是 4 / 27，每个方向少算一半。
/// </summary>
public class SettingsWindowShot
{
    private static readonly string[] Pages = ["NavGeneral", "NavEngine", "NavLook", "NavBar", "NavBehavior", "NavDiag"];

    private static readonly (string Name, double Width, double Height)[] Sizes =
    [
        ("820", 804, 681),
        ("720", 704, 521),
    ];

    [Fact]
    public void 画设置窗口每一页()
    {
        if (Environment.GetEnvironmentVariable("LYRICGLOSS_SHOT") != "1") return;

        var directory = Path.Combine(Path.GetTempPath(), "lyricgloss-settings-new");
        Directory.CreateDirectory(directory);

        var error = RunOnStaThread(() =>
        {
            foreach (var (variant, settings) in new[] { ("default", new AppSettings()), ("alt", AltSettings()) })
            {
                foreach (var (sizeName, width, height) in Sizes)
                {
                    foreach (var expanded in new[] { false, true })
                    {
                        // 「另一面」只拍默认尺寸，够看状态差异了。
                        if (variant == "alt" && sizeName != "820") continue;

                        var window = new SettingsWindow(settings);
                        var root = (FrameworkElement)window.Content;

                        foreach (var name in Pages)
                        {
                            if (window.FindName(name) is not RadioButton nav) continue;
                            nav.IsChecked = true;

                            if (expanded)
                            {
                                root.Measure(new Size(width, height));
                                root.Arrange(new Rect(0, 0, width, height));
                                // 不 UpdateLayout 的话，刚切过去那一页的 ScrollViewer 内容还没排进可视树，找不到里面的折叠区。
                                root.UpdateLayout();
                                foreach (var expander in Descendants<Expander>(root).ToList()) expander.IsExpanded = true;
                            }

                            var tag = $"{sizeName}-{variant}{(expanded ? "-open" : "")}-{name}";
                            Shoot(root, width, height, Path.Combine(directory, tag + ".png"));

                            var full = FullHeight(root, width, height);
                            if (full > height + 1)
                            {
                                Shoot(root, width, full, Path.Combine(directory, tag + "-full.png"));
                            }
                        }

                        window.Close();
                    }
                }
            }

            // 「详细」展开的样子：歌词条页，把每一行的详细说明都打开。
            {
                var window = new SettingsWindow(new AppSettings());
                var root = (FrameworkElement)window.Content;
                ((RadioButton)window.FindName("NavBar")!).IsChecked = true;
                root.Measure(new Size(804, 681));
                root.Arrange(new Rect(0, 0, 804, 681));
                root.UpdateLayout();
                foreach (var expander in Descendants<Expander>(root).ToList()) expander.IsExpanded = true;
                root.UpdateLayout();
                foreach (var row in Descendants<SettingRow>(root)) row.IsDetailsOpen = row.Details is not null;
                var full = FullHeight(root, 804, 681);
                Shoot(root, 804, Math.Max(681, full), Path.Combine(directory, "820-details-NavBar-full.png"));
                window.Close();
            }
        });

        Assert.Null(error);
    }

    /// <summary>「翻译」页的几种样子，外加模型下拉框点开的样子（弹层单独排版，没有真的弹出来）。</summary>
    [Fact]
    public void 画翻译页各家()
    {
        if (Environment.GetEnvironmentVariable("LYRICGLOSS_SHOT") != "1") return;

        var directory = Path.Combine(Path.GetTempPath(), "lyricgloss-settings-new");
        Directory.CreateDirectory(directory);

        static ModelInfo Model(string id, string name, string day, bool retiring = false) =>
            new(id, name, DateTimeOffset.Parse(day + "T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture), retiring);
        ModelInfo[] claude =
        [
            Model("claude-opus-5-6", "Claude Opus 5.6", "2026-12-21"), Model("claude-sonnet-5-6", "Claude Sonnet 5.6", "2026-12-21"),
            Model("claude-haiku-5-5", "Claude Haiku 5.5", "2026-11-02"), Model("claude-haiku-4-5-20251001", "Claude Haiku 4.5", "2025-10-01", true),
        ];
        ModelInfo[] deepSeek = [new("deepseek-flash", "DeepSeek-V4.1-Flash"), new("deepseek-v4-pro", "DeepSeek-V4-Pro")];

        var error = RunOnStaThread(() =>
        {
            SettingsWindow.FetchModels = (request, _) =>
            {
                var models = request.Service == Core.Translation.OnlineServiceCatalog.DeepSeek ? deepSeek : claude;
                return Task.FromResult(new ModelList(models) { AllIds = [.. models.Select(m => m.Id)] });
            };
            try
            {
                foreach (var (name, engine, key, model, seen) in new[]
                         {
                             ("deepseek-old", TranslationEngine.DeepSeek, "k", "deepseek-chat", true),
                             ("claude-new", TranslationEngine.Claude, "k", "", false),
                             ("claude-ready", TranslationEngine.Claude, "k", "claude-sonnet-5-6", true),
                             ("openai-nokey", TranslationEngine.OpenAI, "", "", true),
                             ("custom", TranslationEngine.Custom, "", "", true),
                             ("ollama", TranslationEngine.Ollama, "", "", true),
                         })
                {
                    var settings = new AppSettings { Engine = engine };
                    if (engine != TranslationEngine.Ollama)
                    {
                        settings.SetOnlineApiKey(engine, key);
                        settings.SetOnlineModel(engine, model);
                        settings.SetOnlineAddress(engine, "http://example.com/v1");
                        if (seen) settings.AcknowledgeOnlineNotice(engine);
                    }

                    foreach (var (size, width, height) in Sizes)
                    {
                        var window = new SettingsWindow(settings);
                        var root = (FrameworkElement)window.Content;
                        window.NavEngine.IsChecked = true;
                        Shoot(root, width, height, Path.Combine(directory, $"engine-{name}-{size}.png"));

                        if (name == "claude-ready" && size == "820")
                        {
                            var popup = (System.Windows.Controls.Primitives.Popup)window.OnlineModelCombo.Template
                                .FindName("PART_Popup", window.OnlineModelCombo);
                            Shoot((FrameworkElement)popup.Child, 460, 190, Path.Combine(directory, "engine-dropdown.png"));
                        }

                        window.Close();
                    }
                }
            }
            finally
            {
                SettingsWindow.FetchModels = TestSetup.NoModels;
            }
        });

        Assert.Null(error);
    }

    private static AppSettings AltSettings()
    {
        var settings = new AppSettings
        {
            Engine = TranslationEngine.DeepSeek,
            // 比编辑框高：看一眼多行框里那条细滚动条（隐式 ScrollBar 样式也作用在这里）。
            SystemPrompt = Core.Translation.Prompts.DefaultTemplate + "\n\n（补一行自定义说明）",
            DisplayMode = DisplayMode.Bar,
            Adaptive = false,
            BarBackdrop = BarBackdrop.Acrylic,
            BarSpectrumStyle = BarSpectrumStyle.Matrix,
            BarFontSize = 24,
            HotkeyToggleOverlay = "Ctrl+Alt+T",
            HotkeyToggleBar = "Win+Shift+B",
            DeepSeekNoticeAcknowledged = false,
        };
        return settings;
    }

    private static double FullHeight(FrameworkElement root, double width, double height)
    {
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();

        // 窗口没 Show，IsVisible 一律是 false —— 只能自己沿着祖先查 Visibility。
        var extra = 0.0;
        foreach (var viewer in Descendants<ScrollViewer>(root))
        {
            if (Shown(viewer) && viewer.ScrollableHeight > extra) extra = viewer.ScrollableHeight;
        }

        return height + extra;
    }

    private static bool Shown(DependencyObject element)
    {
        for (var node = element; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is UIElement { Visibility: not Visibility.Visible }) return false;
        }

        return true;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var inner in Descendants<T>(child)) yield return inner;
        }
    }

    private static void Shoot(FrameworkElement root, double width, double height, string path)
    {
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();

        const double Dpi = 192;
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(width * Dpi / 96), (int)Math.Ceiling(height * Dpi / 96), Dpi, Dpi, PixelFormats.Pbgra32);

        // 窗口背景是白的，但 window.Content 自己没有背景 —— 不垫一层白，透明处会被看图软件画成黑或棋盘格。
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
        }

        bitmap.Render(visual);
        bitmap.Render(root);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    /// <summary>
    /// 走 <see cref="StaThread"/>：它那把全进程的锁让这里与别的窗口测试不会同时读 BAML（见那边的注释）。
    /// 截图一次要画好几张，超时给宽一些；原来这里是不带超时的 <c>Join()</c>，卡住就永远等下去。
    /// </summary>
    private static Exception? RunOnStaThread(Action action) => StaThread.Run(action, timeoutSeconds: 300);
}
