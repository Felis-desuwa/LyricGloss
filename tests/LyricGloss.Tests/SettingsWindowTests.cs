using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LyricGloss;
using LyricGloss.Core.Audio;
using LyricGloss.Core.Discord;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Translation;
using LyricGloss.Settings;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 设置界面的冒烟测试与几条行为守卫。
///
/// XAML 是运行时才解析的 —— 打错一个 StaticResource 键、模板里少一个 PART，
/// 编译一路绿灯，直到用户点开设置才炸。这里把那一刻提前到测试。
/// 构造窗口会开一次库读用量 —— **开库就是一次写**（建表、加列、必要时整张表重建）。所以 TestSetup 把
/// TranslationCache.DefaultPath 指到了每个测试进程一份的临时库；实测 2026-09-22 之前没有这道重定向，
/// 跑一遍测试，用户真实的 cache.db 里就多出了 song_structure / audio_features 两张空表。
/// 真的弹出来的确认框会把这条没有消息泵的 STA 线程挂住，所以要点确认的那条用 ConfirmForTests 代替。
/// </summary>
public class SettingsWindowTests
{
    private static readonly string[] Navs = ["NavGeneral", "NavEngine", "NavLook", "NavBar", "NavBehavior", "NavDiag"];

    [Fact]
    public void 构造设置窗口不抛异常()
    {
        var error = RunOnStaThread(() =>
        {
            var window = new SettingsWindow(new AppSettings());

            // 不 Show，只强制走一遍模板展开 —— 触发器与资源引用都在这一步解析。
            Layout(window, 820, 720);
            window.Close();
        });

        Assert.Null(error);
    }

    [Fact]
    public void 每一页都能展开()
    {
        // 上一条只展开了默认那一页。其余几页是 Collapsed 的，模板不会解析 ——
        // 也就是说往新页里打错一个 StaticResource 键，上一条测试照样绿。
        // 这一条把每一页都点开一次，把"用户切到那一页才炸"提前到这里。
        // 反着点（从最后一页往回）：默认页是「常规」，按顺序点的话第一下不会触发 Checked。
        var error = RunOnStaThread(() =>
        {
            var window = new SettingsWindow(new AppSettings());
            Layout(window, 820, 720);

            foreach (var name in Navs.Reverse())
            {
                var nav = (RadioButton)window.FindName(name)!;
                nav.IsChecked = true;
                Layout(window, 820, 720);
            }

            window.Close();
        });

        Assert.Null(error);
    }

    [Fact]
    public void 每一个折叠区和详细说明都能展开()
    {
        // 「高级」「单价」这些 Expander 折叠着的时候，里面那些只在折叠区里用到的模板
        // （Stepper、磁贴的缩略图、琥珀提示条……）要等 Measure 才展开 —— 折叠着就测不到。
        // 「详细」同理：WellBox 模板、字符串的 DataTemplate 只在展开后才实例化。
        // 两份配置各走一遍：DeepSeek + 自定义提示词 + 歌词条模式会点亮另一批条件显示的块。
        foreach (var settings in new[] { new AppSettings(), Alternate() })
        {
            var error = RunOnStaThread(() =>
            {
                var window = new SettingsWindow(settings);
                Layout(window, 820, 720);

                foreach (var name in Navs.Reverse())
                {
                    ((RadioButton)window.FindName(name)!).IsChecked = true;
                    Layout(window, 820, 720);

                    var root = (FrameworkElement)window.Content;
                    var expanders = Descendants<Expander>(root).Where(Shown).ToList();
                    foreach (var expander in expanders) expander.IsExpanded = true;
                    Layout(window, 820, 720);

                    foreach (var row in Descendants<SettingRow>(root).Where(Shown).ToList())
                    {
                        row.IsDetailsOpen = true;
                    }

                    Layout(window, 820, 720);
                    Assert.All(expanders, e => Assert.True(e.IsExpanded));
                }

                window.Close();
            });

            Assert.Null(error);
        }
    }

    [Fact]
    public void 所有页面共用同一条内容右缘()
    {
        // 原来五个页面有三条右缘（716 / 709 / 699）：各页 ScrollViewer 的右 Padding 是 14 / 4 两种，
        // 系统滚动条出现时再吃掉 17px；「外观」页同一页里预览和下面的控件差 17px。
        // 现在滚动条叠在内容上面、页边距统一由 PageBody 给，这条量的是**排出来的**实际边界，
        // 不是 XAML 里写的数 —— 哪天有人给某一页单独加了 Padding，或者换回占列的滚动条，这里会红。
        var error = RunOnStaThread(() =>
        {
            // 客户区尺寸，不是窗口外框：默认 820×720 / 最小 720×560 的窗口，window.Content 实际拿到的是
            // 804×681 / 704×521（左右边框各 8、标题栏 31、底边 8 DIP，Win11 100% DPI 实测）。
            foreach (var (width, height) in new[] { (804.0, 681.0), (704.0, 521.0) })
            {
                var window = new SettingsWindow(Alternate());
                var root = (FrameworkElement)window.Content;
                var pageBody = window.FindResource("PageBody");
                var card = window.FindResource("Card");
                var edges = new List<(string Where, double Left, double Right)>();

                foreach (var name in Navs.Reverse())
                {
                    ((RadioButton)window.FindName(name)!).IsChecked = true;
                    Layout(window, width, height);
                    foreach (var expander in Descendants<Expander>(root).Where(Shown).ToList()) expander.IsExpanded = true;
                    Layout(window, width, height);

                    var bodies = Descendants<StackPanel>(root).Where(p => ReferenceEquals(p.Style, pageBody) && Shown(p)).ToList();
                    Assert.Single(bodies);
                    edges.Add(Edge(name + " 页面", bodies[0], root));

                    // 每一张卡都顶到同一条边上（没有哪张被额外缩进或撑出去）。
                    foreach (var border in Descendants<Border>(bodies[0]).Where(b => ReferenceEquals(b.Style, card) && Shown(b)))
                    {
                        edges.Add(Edge(name + " 卡片", border, root));
                    }
                }

                // 叠加层页钉住不滚的预览，与下面滚动区里的卡片同一条边。
                edges.Add(Edge("叠加层预览", (FrameworkElement)window.FindName("PreviewPlate")!, root));

                var expectedRight = width - 32;
                var expectedLeft = 212 + 32;
                Assert.All(edges, e =>
                {
                    Assert.True(Math.Abs(e.Right - expectedRight) < 0.6, $"{e.Where} 右缘 {e.Right}，应为 {expectedRight}");
                    Assert.True(Math.Abs(e.Left - expectedLeft) < 0.6, $"{e.Where} 左缘 {e.Left}，应为 {expectedLeft}");
                });

                window.Close();
            }
        });

        Assert.Null(error);
    }

    [Fact]
    public void 副歌发光与lrclib时间戳拨一下就写回配置()
    {
        // 「改动即时生效」靠每次改动都写回同一个 AppSettings 实例（控制器与渲染层每帧读它）。
        // lrclib 时间戳那个开关原来漏在即时生效的列表外面：拨了不写回，要等别的控件触发或关窗 ——
        // 看上去一切正常，只是在设置窗开着的这段时间里它不生效，没人会为此专门去测。
        var error = RunOnStaThread(() =>
        {
            var settings = new AppSettings { BarChorusGlow = false, SeedTimelineFromLrcLib = false };
            var window = new SettingsWindow(settings);
            Layout(window, 820, 720);

            Assert.False(window.BarChorusGlowCheck.IsChecked);
            window.BarChorusGlowCheck.IsChecked = true;
            Assert.True(settings.BarChorusGlow);

            window.BarSeedTimelineCheck.IsChecked = true;
            Assert.True(settings.SeedTimelineFromLrcLib);

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 「读取 Apple Music 的段落标注」：开窗时照配置显示，拨一下立刻写回（控制器每拍读同一个 AppSettings 实例）。
    /// 漏在即时生效的表外面的话，设置窗开着的这段时间里拨了不生效 —— 用户关掉它就是不想让我们碰 Apple 的缓存。
    /// </summary>
    [Fact]
    public void 读取Apple段落标注拨一下就写回配置()
    {
        var error = RunOnStaThread(() =>
        {
            var settings = new AppSettings { ReadAppleLyricCache = false };
            var window = new SettingsWindow(settings);
            Layout(window, 820, 720);

            Assert.False(window.ReadAppleCacheCheck.IsChecked);
            window.ReadAppleCacheCheck.IsChecked = true;
            Assert.True(settings.ReadAppleLyricCache);
            window.ReadAppleCacheCheck.IsChecked = false;
            Assert.False(settings.ReadAppleLyricCache);

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 「用段落标注里的时刻补时间轴」：拨一下立刻写回；它依赖「读取 Apple Music 的段落标注」——
    /// 那一项关着时这一行整行禁用（值保留），重新打开那一项就回来。
    /// 不禁用的话，用户看到的是一个开着、却什么都不做的开关（控制器只在两项都开着时才用 TTML 的时刻）。
    /// 恢复默认不动它：它不是「看起来什么样」，是要不要拿 Apple 的时刻去定位。
    /// </summary>
    [Fact]
    public void 用段落标注补时间轴拨一下就写回且依赖读取段落标注()
    {
        var error = RunOnStaThread(() =>
        {
            var settings = new AppSettings { ReadAppleLyricCache = true, BarAppleLineTiming = false };
            var refreshed = 0;
            var window = new SettingsWindow(settings, refreshBarStyle: () => refreshed++);
            Layout(window, 820, 720);

            Assert.False(window.AppleTimingCheck.IsChecked);
            Assert.True(window.AppleTimingRow.IsEnabled);

            window.AppleTimingCheck.IsChecked = true;
            Assert.True(settings.BarAppleLineTiming);
            Assert.True(refreshed >= 1);

            window.ReadAppleCacheCheck.IsChecked = false;
            Assert.False(window.AppleTimingRow.IsEnabled);
            Assert.True(window.AppleTimingCheck.IsChecked);   // 值留着，只是不生效
            Assert.True(settings.BarAppleLineTiming);

            window.ReadAppleCacheCheck.IsChecked = true;
            Assert.True(window.AppleTimingRow.IsEnabled);

            window.AppleTimingCheck.IsChecked = false;
            Click(window.RestoreBarButton);
            Assert.False(settings.BarAppleLineTiming);
            Assert.False(window.AppleTimingCheck.IsChecked);

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>开窗时「读取 Apple Music 的段落标注」就是关着的：那一行一打开就该是禁用的，不是等拨过一次才禁用。</summary>
    [Fact]
    public void 读取段落标注关着时开窗那一刻补时间轴那一行就是禁用的()
    {
        var error = RunOnStaThread(() =>
        {
            var window = new SettingsWindow(new AppSettings { ReadAppleLyricCache = false });
            Layout(window, 820, 720);

            Assert.False(window.AppleTimingRow.IsEnabled);

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 「边听边记住歌曲结构」：开窗时照配置显示，拨一下立刻写回。它管着「读不读系统音频」——
    /// 漏在即时生效的表外面的话，用户关掉了、设置窗还开着的这段时间里捕获照样在跑。
    /// </summary>
    [Fact]
    public void 边听边记住歌曲结构拨一下就写回配置()
    {
        var error = RunOnStaThread(() =>
        {
            var settings = new AppSettings { LearnSongStructure = false };
            var refreshed = 0;
            var window = new SettingsWindow(settings, refreshBarStyle: () => refreshed++);
            Layout(window, 820, 720);

            Assert.False(window.LearnStructureCheck.IsChecked);
            window.LearnStructureCheck.IsChecked = true;
            Assert.True(settings.LearnSongStructure);
            window.LearnStructureCheck.IsChecked = false;
            Assert.False(settings.LearnSongStructure);

            // 控制器靠这个回调立刻开 / 停捕获，不等下一拍。
            Assert.True(refreshed >= 2);

            window.Close();
        });

        Assert.Null(error);
    }

    [Fact]
    public void 叠加层恢复默认连数值项也写回配置()
    {
        // 原来的「恢复默认」靠控件赋值顺带触发事件来写回 —— 可 Stepper 的程序赋值不触发 ValueChanged。
        // 于是只有数值项与默认不同时，界面上数字回到了默认，配置和预览却纹丝不动。
        // 这里故意只改数值项（开关、颜色、字体都保持默认），正是原来那个会漏的情形。
        var error = RunOnStaThread(() =>
        {
            var settings = new AppSettings { FontSize = 30, Gap = 12, MaxLines = 4, OverflowLimit = 40, CornerRadius = 20 };
            var window = new SettingsWindow(settings);
            Layout(window, 820, 720);

            Click(window.RestoreLookButton);

            var defaults = new AppSettings();
            Assert.Equal(defaults.FontSize, settings.FontSize);
            Assert.Equal(defaults.Gap, settings.Gap);
            Assert.Equal(defaults.MaxLines, settings.MaxLines);
            Assert.Equal(defaults.OverflowLimit, settings.OverflowLimit);
            Assert.Equal(defaults.CornerRadius, settings.CornerRadius);

            window.Close();
        });

        Assert.Null(error);
    }

    [Fact]
    public void 歌词条恢复默认只动外观不动位置锁定离线与托管()
    {
        // 「恢复默认」恢复的是「看起来什么样」。锁定、离线歌词、时间轴微调、后台托管是用户对这台机器的安排 ——
        // 点一下恢复默认就把人家的锁解开、把托管关掉，那是在替用户做决定。
        var error = RunOnStaThread(() =>
        {
            var settings = new AppSettings
            {
                BarBackdrop = BarBackdrop.Solid,
                BarFontSize = 30,
                BarCornerRadius = 4,
                BarOpacity = 0.5,
                BarSpectrum = false,
                BarSpectrumStyle = BarSpectrumStyle.Legacy,
                BarChorusGlow = false,
                ReadAppleLyricCache = false,
                LearnSongStructure = false,
                BarLocked = true,
                BarOfflineLyrics = false,
                AppleMusicCustody = true,
                BarTimelineOffsetMs = 300,
                BarHoverControls = false,
            };
            var window = new SettingsWindow(settings);
            Layout(window, 820, 720);

            Click(window.RestoreBarButton);

            var defaults = new AppSettings();
            Assert.Equal(defaults.BarBackdrop, settings.BarBackdrop);
            Assert.Equal(defaults.BarFontSize, settings.BarFontSize);
            Assert.Equal(defaults.BarCornerRadius, settings.BarCornerRadius);
            Assert.Equal(defaults.BarOpacity, settings.BarOpacity);
            Assert.Equal(defaults.BarSpectrum, settings.BarSpectrum);
            Assert.Equal(defaults.BarSpectrumStyle, settings.BarSpectrumStyle);
            Assert.Equal(defaults.BarChorusGlow, settings.BarChorusGlow);

            Assert.True(settings.BarLocked);
            Assert.False(settings.BarOfflineLyrics);

            // 读 Apple 缓存不是「外观」：恢复默认不替用户把它打开（默认值是开）。
            Assert.False(settings.ReadAppleLyricCache);
            Assert.False(window.ReadAppleCacheCheck.IsChecked);

            // 边听边记住歌曲结构同理：它关系到读不读系统音频，一个外观按钮不许替用户打开。
            Assert.False(settings.LearnSongStructure);
            Assert.False(window.LearnStructureCheck.IsChecked);
            Assert.True(settings.AppleMusicCustody);
            Assert.Equal(300, settings.BarTimelineOffsetMs);
            Assert.False(settings.BarHoverControls);

            window.Close();
        });

        Assert.Null(error);
    }

    [Fact]
    public void 深链接直接落在要去的那一页()
    {
        // 歌词条上的齿轮传的是「歌词条」页。原来三个入口一律落在「翻译」页 ——
        // 从歌词条点齿轮，第一眼看到的是 Ollama 地址。
        var error = RunOnStaThread(() =>
        {
            var window = new SettingsWindow(new AppSettings());
            Assert.Equal(SettingsPage.General, window.CurrentPage);

            window.Navigate(SettingsPage.Bar);
            Layout(window, 820, 720);

            Assert.Equal(SettingsPage.Bar, window.CurrentPage);
            Assert.True(window.NavBar.IsChecked);
            Assert.Equal(Visibility.Visible, window.PageBar.Visibility);
            Assert.Equal(Visibility.Collapsed, window.PageGeneral.Visibility);
            Assert.Equal("歌词条", window.PageTitleText.Text);

            // 已经在那一页时再导航一次也不抛（宿主在窗口开着时还会被托盘 / 热键叫到）。
            window.Navigate(SettingsPage.Bar);
            Assert.Equal(SettingsPage.Bar, window.CurrentPage);

            window.Close();
        });

        Assert.Null(error);
    }

    [Fact]
    public void 当前生效的形态挂使用中不生效的那页给提示条()
    {
        // 叠加层页只管叠加层、歌词条页只管歌词条。原来两页都不说自己此刻生不生效，
        // 歌词条模式的用户会在「外观」里调字体，然后看不到任何变化。
        var error = RunOnStaThread(() =>
        {
            var settings = new AppSettings { DisplayMode = DisplayMode.Bar };
            var applied = 0;
            var window = new SettingsWindow(settings, applyDisplayMode: () => applied++);
            Layout(window, 820, 720);

            Assert.Equal("使用中", NavBadge.GetText(window.NavBar));
            Assert.Null(NavBadge.GetText(window.NavLook));
            Assert.Equal(Visibility.Visible, window.LookModeBanner.Visibility);
            Assert.Equal(Visibility.Collapsed, window.BarModeBanner.Visibility);
            Assert.Equal(0, applied);   // 载入时不惊动宿主

            // 从提示条上切过去：走的是同一条模式切换路径 —— 配置跟着变、宿主被叫去重建窗口、徽标跟着挪。
            // 配置与回调都要断言：徽标和提示条是按单选按钮算的，不读配置，只看它们的话
            // OnDisplayModeChanged 丢了写回或回调，界面照样「挪过去了」，实际还是歌词条模式。
            window.NavLook.IsChecked = true;
            Click(window.SwitchToOverlayButton);

            Assert.Equal(DisplayMode.Overlay, settings.DisplayMode);
            Assert.Equal(1, applied);
            Assert.Equal("使用中", NavBadge.GetText(window.NavLook));
            Assert.Null(NavBadge.GetText(window.NavBar));
            Assert.Equal(Visibility.Collapsed, window.LookModeBanner.Visibility);

            // 反方向也一样。
            window.NavBar.IsChecked = true;
            Click(window.SwitchToBarButton);
            Assert.Equal(DisplayMode.Bar, settings.DisplayMode);
            Assert.Equal(2, applied);
            Assert.Equal("使用中", NavBadge.GetText(window.NavBar));

            window.Close();
        });

        Assert.Null(error);
    }

    [Fact]
    public void 数值框的上下限与配置的钳制一致()
    {
        // AppSettings 那几个常量上面写着「Stepper 的 Minimum/Maximum 必须和这里一致」，但原来没有测试守着。
        // 单价就是这么错的：界面 0–1000、配置允许到 10000，配置里的 5000 一经窗口载入就被夹成 1000，
        // 关窗时写回 —— 用户的值被悄悄改掉，而且不会有任何提示。
        var error = RunOnStaThread(() =>
        {
            var window = new SettingsWindow(new AppSettings { PriceInputPerMillion = 5000 });

            Assert.Equal((AppSettings.MinFontSize, AppSettings.MaxFontSize), (window.FontSizeStep.Minimum, window.FontSizeStep.Maximum));
            Assert.Equal(AppSettings.MaxCornerRadius, window.RadiusStep.Maximum);
            Assert.Equal(AppSettings.MaxGap, window.GapStep.Maximum);
            Assert.Equal(AppSettings.MaxOverflowLimit, window.OverflowStep.Maximum);
            Assert.Equal((AppSettings.MinLines, AppSettings.MaxLines_), ((int)window.MaxLinesStep.Minimum, (int)window.MaxLinesStep.Maximum));
            Assert.Equal((AppSettings.MinBarFontSize, AppSettings.MaxBarFontSize), (window.BarFontStep.Minimum, window.BarFontStep.Maximum));
            Assert.Equal(AppSettings.MaxBarCornerRadius, window.BarRadiusStep.Maximum);
            Assert.Equal(AppSettings.MaxBarTimelineOffsetMs, window.BarOffsetStep.Maximum);
            Assert.Equal(-AppSettings.MaxBarTimelineOffsetMs, window.BarOffsetStep.Minimum);
            Assert.Equal(10_000, window.PriceInStep.Maximum);
            Assert.Equal(10_000, window.PriceOutStep.Maximum);

            // 载入时没被夹小。
            Assert.Equal(5000, window.PriceInStep.Value);

            window.Close();
        });

        Assert.Null(error);
    }

    [Fact]
    public void 分隔线跟着隐藏的行一起收起()
    {
        // 条件显示的行（只对 DeepSeek 出现的字段、没测过就不出现的结果）折叠时，
        // 它旁边那条线要一起消失 —— 按位置算的话，第一行一收，第二行顶上会多出一道
        // 贴着卡片上沿的线，这种错不会报错，只会让卡片看起来"哪里不对"。
        var error = RunOnStaThread(() =>
        {
            var stack = new RowStack();
            var first = new SettingRow { Title = "一" };
            var second = new SettingRow { Title = "二" };
            var third = new SettingRow { Title = "三" };
            stack.Children.Add(first);
            stack.Children.Add(second);
            stack.Children.Add(third);

            stack.Measure(new Size(400, double.PositiveInfinity));
            Assert.False(RowStack.GetShowDivider(first));
            Assert.True(RowStack.GetShowDivider(second));
            Assert.True(RowStack.GetShowDivider(third));

            first.Visibility = Visibility.Collapsed;
            stack.Measure(new Size(400, double.PositiveInfinity));
            Assert.False(RowStack.GetShowDivider(second));
            Assert.True(RowStack.GetShowDivider(third));
        });

        Assert.Null(error);
    }

    [Fact]
    public void 自适应接管时配色与字号的值仍然读得清()
    {
        // 这一块说好了「压暗而不是藏起来，值仍然看得见」。原来整块设了 Opacity 0.45，而 IsEnabled=false
        // 继承到每一个 SettingRow，行模板禁用时又压一次 0.45 —— 实际 0.20，离屏量出来「15 px」对白底 1.31:1。
        // 输入框禁用时还换成 Faint，Stepper 里的数字框还有 Aero2 模板的 0.56，一层一层往下乘。
        // 这里沿可视树把每一层的 Opacity 乘起来、混上字色，折成对白底的对比度：只许压一次（Ink × 0.45 ≈ 2.88）。
        var error = RunOnStaThread(() =>
        {
            var window = new SettingsWindow(new AppSettings { Adaptive = true });
            window.NavLook.IsChecked = true;
            Layout(window, 804, 681);
            Assert.False(window.ManualBlock.IsEnabled);

            var root = (FrameworkElement)window.Content;
            var fontRow = (SettingRow)LogicalTreeHelper.GetParent(window.FontSizeStep);
            var title = (TextBlock)fontRow.Template.FindName("TitleText", fontRow);
            var valueBox = window.FontSizeStep.ValueBox;
            var valueHost = (FrameworkElement)valueBox.Template.FindName("PART_ContentHost", valueBox);
            var colorHost = (FrameworkElement)window.TextColorBox.Template.FindName("PART_ContentHost", window.TextColorBox);

            foreach (var (what, element, foreground) in new (string, DependencyObject, System.Windows.Media.Brush)[]
                     {
                         ("行标题「字号」", title, title.Foreground),
                         ("字号的值", valueHost, valueBox.Foreground),
                         ("文字颜色的值", colorHost, window.TextColorBox.Foreground),
                     })
            {
                var contrast = ContrastOnWhite(foreground, OpacityChain(element, root));
                Assert.True(contrast >= 2.8, $"{what} 对白底只有 {contrast:F2}:1");
            }

            window.Close();
        });

        Assert.Null(error);
    }

    [Fact]
    public void 关窗时开机自启走可替换的写入口()
    {
        // 关窗写注册表必须经过 AutoStartWriter —— 测试在模块初始化里把它换成空操作，
        // 否则每条构造再关闭设置窗口的测试都会删掉开发者真实的开机自启项。这条钉住「真的走了这个入口」，
        // 免得哪天有人直接调回 ApplyAutoStart，隔离就悄悄失效了。
        var original = SettingsWindow.AutoStartWriter;
        var seen = new List<bool>();
        SettingsWindow.AutoStartWriter = value =>
        {
            lock (seen) seen.Add(value);
        };

        try
        {
            var error = RunOnStaThread(() =>
            {
                var window = new SettingsWindow(new AppSettings { StartWithWindows = true });
                window.Close();
            });

            Assert.Null(error);

            // 别的测试类同时关窗也会记进来（都是 false），所以断言「有 true」而不是「只有一条」。
            lock (seen) Assert.Contains(true, seen);
        }
        finally
        {
            SettingsWindow.AutoStartWriter = original;
        }
    }

    [Fact]
    public void 点说明文字也能拨开关点详细链接不拨()
    {
        // 点在说明文字上时命中测试返回的是说明里的 Run（FrameworkContentElement）。原来那道
        // 「OriginalSource 是 FrameworkContentElement 就跳过」本意是跳过「详细」链接，
        // 拦下的却是每一次点在说明上的点击 —— 点同一行文字右边的空白反而能拨。
        var error = RunOnStaThread(() =>
        {
            var window = new SettingsWindow(new AppSettings());
            window.NavBar.IsChecked = true;
            Layout(window, 820, 720);

            var toggle = window.BarSpectrumCheck;
            var row = (SettingRow)LogicalTreeHelper.GetParent(toggle);
            var textPart = (UIElement)row.Template.FindName("PART_TextPart", row);
            var description = (TextBlock)row.Template.FindName("PART_Description", row);
            var run = description.Inlines.OfType<Run>().First(r => r.Text.Length > 1);
            var link = description.Inlines.OfType<InlineUIContainer>().Single().Child;

            var before = toggle.IsChecked == true;
            Press(textPart, run);
            Assert.Equal(!before, toggle.IsChecked == true);

            Press(textPart, title: row, part: "TitleText");
            Assert.Equal(before, toggle.IsChecked == true);

            Press(textPart, link);
            Assert.Equal(before, toggle.IsChecked == true);   // 落在「详细」上：只展开说明，不改设置

            window.Close();
        });

        Assert.Null(error);
    }

    [Fact]
    public void 测试连接途中换引擎旧结果不冒出来()
    {
        // 结果胶囊只有一个、两个引擎共用。Ollama 地址不通时请求要等满 15 秒，这期间切到在线服务，
        // 原来「Ollama 未响应」会在十几秒后冒在别家的面板下面。这里让读列表一直挂着；
        // 换引擎之后等那次测试跑完，胶囊必须仍是收起的。
        var error = RunOnStaThread(() =>
        {
            // await 回来要落回这条线程（真程序里是 WPF 的同步上下文），否则续体跑在线程池上碰不了控件。
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            SettingsWindow.FetchModels = async (request, token) =>
            {
                if (request.Service is null) await Task.Delay(Timeout.Infinite, token);
                return ModelList.Failed("测试里不联网");
            };

            try
            {
                var window = new SettingsWindow(new AppSettings { Engine = TranslationEngine.Ollama });
                window.NavEngine.IsChecked = true;
                Layout(window, 820, 720);

                Click(window.TestConnectionButton);
                var test = window.LastConnectionTest!;
                Assert.Equal(Visibility.Visible, window.ConnectionPill.Visibility);   // 正在测试…
                Assert.False(window.TestConnectionButton.IsEnabled);

                window.EngineOnline.IsChecked = true;
                Assert.Equal(Visibility.Collapsed, window.ConnectionPill.Visibility);
                Assert.True(window.TestConnectionButton.IsEnabled);   // 新引擎可以马上测

                // 等旧的那次跑完（换引擎时已经取消，很快；没取消的话要等 15 秒超时）。
                var frame = new DispatcherFrame();
                test.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
                var guard = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
                guard.Tick += (_, _) =>
                {
                    guard.Stop();
                    frame.Continue = false;
                };
                guard.Start();
                Dispatcher.PushFrame(frame);
                guard.Stop();

                Assert.True(test.IsCompleted, "20 秒内旧的那次测试没跑完");
                Assert.Equal(Visibility.Collapsed, window.ConnectionPill.Visibility);
                Assert.Equal(Visibility.Visible, window.ConnectionHint.Visibility);
                Assert.True(window.TestConnectionButton.IsEnabled);
                window.Close();
            }
            finally
            {
                SettingsWindow.FetchModels = TestSetup.NoModels;
            }
        });

        Assert.Null(error);
    }

    [Fact]
    public void 代码按名字取的主题资源都在()
    {
        // 这些键是 code-behind 按名字 FindResource 取的（清单写在 Theme.xaml 头上与 docs/DEVELOPMENT.md 里）：
        // 改了名编译照过，要等运行到那条路径才抛。Stepper 的 LineStrong 只在悬停时取、Vermilion 只在拿到焦点时取，
        // 别的测试一条都走不到 —— 所以在这里逐个取一遍。
        var error = RunOnStaThread(() =>
        {
            var window = new SettingsWindow(new AppSettings());
            foreach (var key in new[] { "Ink", "Vermilion", "Tertiary", "Muted", "Green", "Amber" })
            {
                Assert.IsAssignableFrom<System.Windows.Media.Brush>(window.FindResource(key));
            }

            Assert.IsType<Style>(window.FindResource("Keycap"));

            var stepper = new Stepper();
            foreach (var key in new[] { "Paper", "HoverFill", "Line", "LineStrong", "Vermilion" })
            {
                Assert.IsAssignableFrom<System.Windows.Media.Brush>(stepper.FindResource(key));
            }

            window.Close();
        });

        Assert.Null(error);
    }

    [Theory]
    [InlineData("Ctrl+Alt+L", new[] { "Ctrl", "Alt", "L" })]
    [InlineData("Win+Shift+B", new[] { "Win", "Shift", "B" })]
    [InlineData("Ctrl++", new[] { "Ctrl", "+" })]
    [InlineData("F9", new[] { "F9" })]
    public void 快捷键按加号切成keycap时加号本身也能是键(string text, string[] expected)
    {
        // 切法必须与 HotkeyManager.Tokenize 一致：「Ctrl++」直接 Split('+') 会切出一个空串、丢掉那个加号键，
        // 界面上就画成只有一个 Ctrl —— 看着像没绑上，其实绑的是 Ctrl + 加号。
        Assert.Equal(expected, SettingsWindow.SplitHotkey(text));
    }

    private static AppSettings Alternate() => new()
    {
        Engine = TranslationEngine.DeepSeek,
        SystemPrompt = "自定义\n【译文语言】",
        DisplayMode = DisplayMode.Bar,
        Adaptive = false,
        BarBackdrop = BarBackdrop.Acrylic,
        BarSpectrum = false,
        HotkeyToggleOverlay = "Ctrl+Alt+T",
    };

    /// <summary>
    /// 强制排一遍版。**必须对 window.Content 做**，不能只对 Window 本身：没 Show 过的 Window
    /// 没有 HwndSource，它的 Measure 不会往下排内容 —— 原来那条「每一页都能展开」就是只对
    /// Window 调 Measure，实测各页 ScrollViewer 里的内容一个都没进可视树，那条测试其实什么也没展开。
    /// </summary>
    [Fact]
    public void 测试进程里的库不是用户真实那份()
    {
        // 上面那段注释的守卫：谁把 TestSetup 里那行重定向删掉，这条会红，而不是等用户发现自己的库被测试改过。
        var real = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LyricGloss", "cache.db");
        Assert.NotEqual(real, TranslationCache.DefaultPath);
    }

    /// <summary>
    /// 本机没有歌词档案、只有段落结构与和声轮廓时，「清空歌词档案」照样要把它们删掉。
    ///
    /// 这两张表不跟着档案走：关掉「歌词页关闭时继续显示歌词」、或者一直没开歌词页听歌，档案就是 0 而它们照样在长。
    /// 原来的判空只数档案，是 0 就写一句「本机本来就没有档案」然后返回 —— 一行都没删，而确认框、这一页的提示、
    /// README、AppSettings 的注释全都写着这个按钮会删掉它们。用户点完看到「本来就没有」，东西还在盘上。
    /// 「清除译文缓存」那条路判空的写法一样（也一并改了），只是它清完会去探一次宿主（UIA），不适合在测试里点。
    /// </summary>
    [Fact]
    public void 没有档案时清空也会删掉段落结构与和声轮廓()
    {
        var error = RunOnStaThread(() =>
        {
            var features = new ChromaFeatures(ChromaFeatures.FrameAt(180_000) + 1);
            var chroma = new byte[12];
            chroma[0] = 200;
            for (var k = 0; k < features.FrameCount; k++) features.SetFrame(k, chroma, 180);

            using (var cache = new TranslationCache(TranslationCache.DefaultPath))
            {
                cache.ClearArchives();       // 这份临时库是整个测试进程共用的：先回到「什么都没有」
                cache.PutStructure(new SongStructure(
                    "FP-CLEAR-TEST", [SongPart.Verse, SongPart.Chorus], [0, 1], [0, 1000], [1000, 2000],
                    TtmlTiming.Line, SongStructure.AppleTtmlSource));
                cache.PutAudioFeatures("track-clear-test", 180_000, features, 1.0, []);
                Assert.Equal(0, cache.CountArchives());
                Assert.Equal(1, cache.CountStructures());
                Assert.Equal(1, cache.CountAudioFeatures());
            }

            var window = new SettingsWindow(new AppSettings()) { ConfirmForTests = _ => true };
            Layout(window, 820, 720);
            var button = (Button)window.FindName("ClearArchiveButton")!;
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            window.Close();

            using var after = new TranslationCache(TranslationCache.DefaultPath);
            Assert.Equal(0, after.CountStructures());
            Assert.Equal(0, after.CountAudioFeatures());
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 缓存库坏过一次，旧文件会改名留在原地，里面照样是歌词原文。库里已经空了的时候按「清空」原来会说「本来就没有」然后返回，
    /// 用户以为删干净了，那份还在盘上。被占着删不掉时也要说出来，不能报成功。
    /// </summary>
    [Fact]
    public void 清空档案会连坏掉的旧缓存文件一起删_删不掉要说()
    {
        var leftover = TranslationCache.DefaultPath + ".corrupt-20260101-000000";
        var error = RunOnStaThread(() =>
        {
            using (var cache = new TranslationCache(TranslationCache.DefaultPath)) cache.ClearArchives();
            System.IO.File.WriteAllText(leftover, "旧库");

            string? asked = null;
            var window = new SettingsWindow(new AppSettings())
            {
                ConfirmForTests = text =>
                {
                    asked = text;
                    return true;
                },
            };
            Layout(window, 820, 720);
            var button = (Button)window.FindName("ClearArchiveButton")!;
            var footnote = (TextBlock)window.FindName("FootText")!;

            using (new System.IO.FileStream(leftover, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Read))
            {
                Click(button);
            }

            Assert.Contains("坏掉", asked);
            Assert.True(System.IO.File.Exists(leftover));
            Assert.Contains("没删掉", footnote.Text);

            Click(button);
            Assert.False(System.IO.File.Exists(leftover));
            Assert.Contains("删掉了 1 份", footnote.Text);
            window.Close();
        });

        System.IO.File.Delete(leftover);
        Assert.Null(error);
    }

    /// <summary>
    /// 「清除译文缓存」走的是另一条路，同样要删坏掉的旧文件。那里面有歌词原文与译文；
    /// 库本来就是空的、只剩旧文件时也不能一句「本来就没有」就返回。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 清除译文缓存也连坏掉的旧文件一起删(bool withTranslation)
    {
        var leftover = TranslationCache.DefaultPath + ".corrupt-20260101-000001";
        var error = RunOnStaThread(() =>
        {
            using (var cache = new TranslationCache(TranslationCache.DefaultPath))
            {
                cache.Clear();
                if (withTranslation)
                {
                    cache.Put(new TranslationResult("FP-CLEAR", ["走回家"], "Ollama"), "简体中文", "t", "a", "m");
                }
            }

            System.IO.File.WriteAllText(leftover, "旧库");

            var asked = string.Empty;
            var window = new SettingsWindow(new AppSettings())
            {
                ConfirmForTests = text =>
                {
                    asked = text;
                    return true;
                },
            };
            Layout(window, 820, 720);
            Click((Button)window.FindName("ClearCacheButton")!);

            Assert.Contains("坏掉", asked);
            Assert.False(System.IO.File.Exists(leftover));
            Assert.Contains("删掉了 1 份", ((TextBlock)window.FindName("FootText")!).Text);
            window.Close();
        });

        System.IO.File.Delete(leftover);
        Assert.Null(error);
    }

    /// <summary>
    /// 启动时库被别的程序占着，控制器这次运行用的是内存里的一份。清空时只叫它清的话，盘上的歌词原文一行没删，
    /// 页脚却报「已清除」。
    /// </summary>
    [Fact]
    public void 控制器用的是内存里那份时_清空档案也要清掉盘上的()
    {
        var error = RunOnStaThread(() =>
        {
            using (var disk = new TranslationCache(TranslationCache.DefaultPath))
            {
                disk.ClearArchives();
                disk.PutArchive(new LyricArchive("k", "FP-DISK", "t", "a", "", ["one"], [], 1000, LyricOrigin.Observed, DateTimeOffset.UtcNow));
            }

            using var memory = TranslationCache.InMemory();
            var told = 0;
            var window = new SettingsWindow(new AppSettings(), clearArchives: () =>
            {
                told++;
                var count = memory.CountArchives();
                memory.ClearArchives();
                return count;
            })
            {
                ConfirmForTests = _ => true,
            };
            Layout(window, 820, 720);
            Click((Button)window.FindName("ClearArchiveButton")!);

            Assert.Equal(1, told);
            using (var disk = new TranslationCache(TranslationCache.DefaultPath)) Assert.Equal(0, disk.CountArchives());
            Assert.Contains("已清除 1 首歌", ((TextBlock)window.FindName("FootText")!).Text);
            window.Close();
        });
        Assert.Null(error);
    }

    /// <summary>表里是空的、文件里还留着老版本清空时没擦掉的原文：点清除不能只说一句「本来就没有」。</summary>
    [Theory]
    [InlineData("ClearArchiveButton", "没有档案")]
    [InlineData("ClearCacheButton", "没有译文缓存")]
    public void 本来就没有的时候点清除_也把老版本的残留擦掉(string button, string says)
    {
        var error = RunOnStaThread(() =>
        {
            using (var cache = new TranslationCache(TranslationCache.DefaultPath)) cache.Clear();
            using (var raw = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={TranslationCache.DefaultPath};Pooling=False"))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = "PRAGMA user_version = 0";
                command.ExecuteNonQuery();
            }

            var window = new SettingsWindow(new AppSettings()) { ConfirmForTests = _ => throw new InvalidOperationException("没有东西可删，不该问") };
            Layout(window, 820, 720);
            Click((Button)window.FindName(button)!);
            Assert.Contains(says, ((TextBlock)window.FindName("FootText")!).Text);
            window.Close();

            // 2 = 重写过、擦干净了（CacheEraseTests 守着真的擦没擦）。
            using var after = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={TranslationCache.DefaultPath};Pooling=False");
            after.Open();
            using var read = after.CreateCommand();
            read.CommandText = "PRAGMA user_version";
            Assert.Equal(2L, read.ExecuteScalar());
        });
        Assert.Null(error);
    }

    private static void Layout(Window window, double width, double height)
    {
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));

        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
    }

    private static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    /// <summary>
    /// 在 <paramref name="target"/> 上按下再松开左键，事件的 OriginalSource 是 <paramref name="source"/>
    /// （命中测试落在它上面的样子）。先设 RoutedEvent 再设 Source，OriginalSource 才会跟着定下来。
    /// </summary>
    private static void Press(UIElement target, object source)
    {
        foreach (var routed in new[] { UIElement.MouseLeftButtonDownEvent, UIElement.MouseLeftButtonUpEvent })
        {
            target.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = routed,
                Source = source,
            });
        }
    }

    private static void Press(UIElement target, Control title, string part) =>
        Press(target, title.Template.FindName(part, title));

    /// <summary>从 <paramref name="element"/> 往上到 <paramref name="root"/>，每一层的 Opacity 乘起来。</summary>
    private static double OpacityChain(DependencyObject element, DependencyObject root)
    {
        var product = 1.0;
        for (var node = element; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is UIElement ui) product *= ui.Opacity;
            if (ReferenceEquals(node, root)) break;
        }

        return product;
    }

    /// <summary>字色按 <paramref name="opacity"/> 混到白底上之后，对白底的 WCAG 对比度。</summary>
    private static double ContrastOnWhite(System.Windows.Media.Brush foreground, double opacity)
    {
        var color = ((SolidColorBrush)foreground).Color;
        static double Linear(double channel)
        {
            var c = channel / 255;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        double Blend(byte channel) => 255 - (opacity * (color.A / 255.0) * (255 - channel));
        var luminance = (0.2126 * Linear(Blend(color.R))) + (0.7152 * Linear(Blend(color.G))) + (0.0722 * Linear(Blend(color.B)));
        return 1.05 / (luminance + 0.05);
    }

    private static (string, double, double) Edge(string where, FrameworkElement element, FrameworkElement root)
    {
        var topLeft = element.TranslatePoint(new Point(0, 0), root);
        var right = element.TranslatePoint(new Point(element.ActualWidth, 0), root);
        return (where, topLeft.X, right.X);
    }

    /// <summary>窗口没 Show 时 IsVisible 一律是 false，只能沿着祖先自己查 Visibility。</summary>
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

    /// <summary>WPF 控件只能在 STA 线程上建。xunit 默认是 MTA，所以自己开一条。超时算失败而不是悄悄通过：见 StaThread。</summary>
    /// <summary>
    /// 「Discord」那一组：开关拨一下立刻写回并通知宿主（控制器靠这个回调连 / 断，不等关窗）；
    /// 关着时下面三行整组禁用、不写状态说明；应用 ID 敲字时不生效（每敲一个数字就拿半截 ID 去握手一次没有意义），
    /// 离开输入框才生效，留空退回默认那个公开的应用。
    ///
    /// 两处排版（代码审查查出来的）：三行子项原来套在一层 RowStack 里，总开关与第一行之间不画分隔线；
    /// 关着时状态说明只是收起来、Note 还挂着，模板照样给它留 8 DIP，这一行比别的开关高一截。
    /// </summary>
    [Fact]
    public void Discord开关拨一下就写回_关着时整组禁用_应用ID离开输入框才生效()
    {
        var error = RunOnStaThread(() =>
        {
            var settings = new AppSettings();
            var refreshed = 0;
            var window = new SettingsWindow(
                settings, refreshBarStyle: () => refreshed++, discordState: () => DiscordLinkState.NoDiscord);
            Layout(window, 820, 720);

            Assert.False(window.DiscordCheck.IsChecked);
            Assert.False(window.DiscordLyricRow.IsEnabled);
            Assert.False(window.DiscordCoverRow.IsEnabled);
            Assert.False(window.DiscordIdRow.IsEnabled);
            Assert.Equal(Visibility.Collapsed, window.DiscordStatusText.Visibility);
            Assert.Null(window.DiscordRow.Note);

            // 总开关与第一行子项之间有分隔线：它们挂在同一叠里，第一行子项不是那一叠的第一行。
            Assert.True(RowStack.GetShowDivider(window.DiscordLyricRow));
            Assert.False(RowStack.GetShowDivider(window.DiscordRow));

            // 关着时总开关那一行与同一页上别的开关行一样高（没有 Note 的那 8 DIP）。
            Assert.Equal(((SettingRow)LogicalTreeHelper.GetParent(window.AutoStartCheck)).ActualHeight, window.DiscordRow.ActualHeight, 1);

            window.DiscordCheck.IsChecked = true;
            Assert.True(settings.DiscordPresence);
            Assert.True(window.DiscordLyricRow.IsEnabled);
            Assert.True(window.DiscordCoverRow.IsEnabled);
            Assert.True(window.DiscordIdRow.IsEnabled);
            Assert.True(refreshed >= 1);
            Assert.Equal(SettingsWindow.DiscordStatusLine(DiscordLinkState.NoDiscord), window.DiscordStatusText.Text);
            Assert.Equal(Visibility.Visible, window.DiscordStatusText.Visibility);
            Assert.Same(window.DiscordStatusText, window.DiscordRow.Note);

            // 关回去：Note 摘掉、再打开挂回来。
            window.DiscordCheck.IsChecked = false;
            Assert.Null(window.DiscordRow.Note);
            window.DiscordCheck.IsChecked = true;
            Assert.Same(window.DiscordStatusText, window.DiscordRow.Note);

            window.DiscordCoverCheck.IsChecked = false;
            Assert.False(settings.DiscordShowCover);
            window.DiscordLyricCheck.IsChecked = false;
            Assert.False(settings.DiscordShowLyric);

            var before = refreshed;
            window.DiscordIdBox.Text = "987";
            Assert.Equal(before, refreshed);
            Assert.Equal(string.Empty, settings.DiscordClientId);

            LoseFocus(window.DiscordIdBox);
            Assert.Equal("987", settings.DiscordClientId);
            Assert.True(refreshed > before);

            window.DiscordIdBox.Text = "   ";
            LoseFocus(window.DiscordIdBox);
            Assert.Equal(string.Empty, settings.DiscordClientId);

            window.Close();
        });

        Assert.Null(error);
    }

    private static void LoseFocus(UIElement element) =>
        element.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, element, null)
        {
            RoutedEvent = Keyboard.LostKeyboardFocusEvent,
        });

    private static Exception? RunOnStaThread(Action action) => StaThread.Run(action);
}
