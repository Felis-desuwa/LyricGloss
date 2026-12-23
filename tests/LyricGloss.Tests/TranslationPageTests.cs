using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using LyricGloss.Core.Translation;
using LyricGloss.Settings;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 「翻译」页：换服务商、自动拉模型列表、从列表里选。
///
/// 一套输入框给六家服务共用，最怕的是串：把 DeepSeek 的 Key 存到 Claude 名下，
/// 等于把一家的密钥发给另一家。列表是异步回来的，第二怕的是迟到的那份盖在新选的那家上面。
/// </summary>
public class TranslationPageTests
{
    private static readonly ModelList Two =
        new([new ModelInfo("new-model", "New", DateTimeOffset.UnixEpoch.AddYears(56)), new ModelInfo("old-model")])
        {
            AllIds = ["new-model", "old-model"],
        };

    [Fact]
    public void 打开翻译页就去拉列表_选中之后写进设置()
    {
        var settings = Online(TranslationEngine.Claude, key: "key-c");
        Run(settings, Answer(Two), (window, asked) =>
        {
            Assert.Empty(asked);   // 停在「常规」页时不去问
            Open(window);

            var request = Assert.Single(asked);
            Assert.Equal(OnlineServiceCatalog.Claude, request.Service);
            Assert.Equal("key-c", request.ApiKey);
            Assert.Equal(["new-model", "old-model"], Ids(window));
            Assert.Contains("读到 2 个模型", window.OnlineModelNote.Text);
            Assert.Contains("选一个才能翻译", window.OnlineModelNote.Text);

            window.OnlineModelCombo.SelectedIndex = 0;
            Assert.Equal("new-model", settings.GetOnlineModel(TranslationEngine.Claude));
            Assert.DoesNotContain("选一个", window.OnlineModelNote.Text);
            Assert.Contains("Claude · new-model", window.StatusDetail.Text);

            // 参数没变，来回切页不重复去问；点「刷新」照问。
            window.NavGeneral.IsChecked = true;
            Open(window);
            Assert.Single(asked);
            Click(window.OnlineModelRefresh);
            Assert.Equal(2, asked.Count);
            Assert.Equal("new-model", window.OnlineModelCombo.Text);
        });
    }

    [Fact]
    public void 没填Key不去问_公开列表的那家照问()
    {
        Run(Online(TranslationEngine.OpenAI), Answer(Two), (window, asked) =>
        {
            Open(window);
            Assert.Empty(asked);
            Assert.Contains("填好 API Key", window.OnlineModelNote.Text);

            window.ServiceCombo.SelectedItem = OnlineServiceCatalog.OpenRouter;
            Assert.Equal(OnlineServiceCatalog.OpenRouter, Assert.Single(asked).Service);

            window.ServiceCombo.SelectedItem = OnlineServiceCatalog.Custom;
            Assert.Single(asked);
            Assert.Contains("填好服务地址", window.OnlineModelNote.Text);
        });
    }

    [Fact]
    public void 换服务商时Key与模型不串()
    {
        var settings = Online(TranslationEngine.DeepSeek, key: "key-d", model: "deepseek-chat");
        settings.SetOnlineApiKey(TranslationEngine.Claude, "key-c");
        settings.SetOnlineModel(TranslationEngine.Claude, "old-model");

        Run(settings, Answer(Two), (window, asked) =>
        {
            Open(window);
            window.ServiceCombo.SelectedItem = OnlineServiceCatalog.Claude;

            Assert.Equal(TranslationEngine.Claude, settings.Engine);
            Assert.Equal("key-c", window.ApiKeyBox.Password);
            Assert.Equal("old-model", window.OnlineModelCombo.Text);

            window.ServiceCombo.SelectedItem = OnlineServiceCatalog.Gemini;
            Assert.Equal("", window.ApiKeyBox.Password);
            Assert.Equal("", window.OnlineModelCombo.Text);

            window.ServiceCombo.SelectedItem = OnlineServiceCatalog.DeepSeek;
            Assert.Equal("key-d", window.ApiKeyBox.Password);
            Assert.Equal("deepseek-chat", window.OnlineModelCombo.Text);

            Assert.Equal("key-d", settings.GetOnlineApiKey(TranslationEngine.DeepSeek));
            Assert.Equal("key-c", settings.GetOnlineApiKey(TranslationEngine.Claude));
            Assert.Equal("", settings.GetOnlineApiKey(TranslationEngine.Gemini));
            Assert.Equal("old-model", settings.GetOnlineModel(TranslationEngine.Claude));

            // 每次带出去的 Key 都是那一家自己的。
            Assert.All(asked, r => Assert.Equal(r.Service == OnlineServiceCatalog.Claude ? "key-c" : "key-d", r.ApiKey));
        });
    }

    [Fact]
    public void 服务商下拉框显示的是名字()
    {
        // 离屏目检抓到的：下拉框的模板不认 DisplayMemberPath，收起时显示成「OnlineService { Key = DeepSeek, …」。
        // 别的测试都只看 SelectedItem，一条都没红。所以这里量画出来的字。
        Run(Online(TranslationEngine.Claude), Answer(Two), (window, _) =>
        {
            Open(window);
            Assert.Equal("Claude", Texts(window.ServiceCombo).Single(t => t.Length > 0));
            Assert.All(OnlineServiceCatalog.All, s => Assert.Equal(s.Name, s.ToString()));
        });
    }

    [Fact]
    public void 切去Ollama再切回来还是上次那家()
    {
        var settings = Online(TranslationEngine.Claude, key: "key-c", model: "old-model");
        Run(settings, Answer(Two), (window, _) =>
        {
            Open(window);
            window.EngineOllama.IsChecked = true;
            Assert.Equal(TranslationEngine.Ollama, settings.Engine);
            Assert.Equal(TranslationEngine.Claude, settings.LastOnlineEngine);

            window.EngineOnline.IsChecked = true;
            Assert.Equal(TranslationEngine.Claude, settings.Engine);
            Assert.Equal("key-c", settings.GetOnlineApiKey(TranslationEngine.Claude));
        });
    }

    [Fact]
    public void 迟到的列表不盖在新选的那家上()
    {
        var slow = new TaskCompletionSource<ModelList>();
        var settings = Online(TranslationEngine.Claude, key: "key-c");
        Run(settings, (request, _) => request.Service == OnlineServiceCatalog.Claude ? slow.Task : Task.FromResult(Two),
            (window, _) =>
            {
                Open(window);
                Assert.Contains("正在读取 Claude", window.OnlineModelNote.Text);
                Assert.False(window.OnlineModelRefresh.IsEnabled);

                window.ServiceCombo.SelectedItem = OnlineServiceCatalog.OpenRouter;
                Assert.Equal(["new-model", "old-model"], Ids(window));

                slow.SetResult(new ModelList([new ModelInfo("claude-late")]) { AllIds = ["claude-late"] });
                Pump();
                Assert.Equal(["new-model", "old-model"], Ids(window));
                Assert.True(window.OnlineModelRefresh.IsEnabled);
            });
    }

    [Fact]
    public void 用着的模型不在列表里就提醒_但不替用户改()
    {
        // 2026-12-23 的真实情形：老配置里存着 deepseek-chat，官方列表里已经没有它，但还应答。
        var settings = Online(TranslationEngine.DeepSeek, key: "key-d", model: "deepseek-chat");
        Run(settings, Answer(Two), (window, _) =>
        {
            Open(window);
            Assert.Contains("「deepseek-chat」不在里面", window.OnlineModelNote.Text);
            Assert.Equal(window.FindResource("Amber"), window.OnlineModelNote.Foreground);
            Assert.Equal("deepseek-chat", window.OnlineModelCombo.Text);
            Assert.Equal("deepseek-chat", settings.DeepSeekModel);
        });
    }

    [Fact]
    public void 读不到列表时照样能自己填_已经有的列表不变没()
    {
        var settings = Online(TranslationEngine.OpenAI, key: "k");
        var answers = new Queue<ModelList>([Two, ModelList.Failed("OpenAI 限流或额度用完了（HTTP 429）")]);
        Run(settings, (_, _) => Task.FromResult(answers.Dequeue()), (window, _) =>
        {
            Open(window);
            Click(window.OnlineModelRefresh);
            Assert.Contains("429", window.OnlineModelNote.Text);
            Assert.Equal(["new-model", "old-model"], Ids(window));

            window.OnlineModelCombo.Text = "my-own-model";
            Assert.Equal("my-own-model", settings.GetOnlineModel(TranslationEngine.OpenAI));
        });
    }

    [Fact]
    public void 用着的模型从列表里消失时不把模型写成空的()
    {
        // 选中的那一条不在新列表里时，ComboBox 会连文字一起清掉，我们再放回去。中间那一下要是写进了设置，
        // 恰好在这时起翻译就会报「还没选模型」。
        var settings = Online(TranslationEngine.Claude, key: "k", model: "new-model");
        var seen = new List<string>();

        // 第二份里不能有选中的那一条：有的话选中项会留着，ComboBox 什么都不清，这条就成了空测试。
        var answers = new Queue<ModelList>([Two, new ModelList([new ModelInfo("newest")]) { AllIds = ["newest"] }]);
        Run(settings, (_, _) => Task.FromResult(answers.Dequeue()), (window, _) =>
        {
            Open(window);
            window.OnlineModelCombo.SelectedIndex = 0;
            seen.Clear();
            Click(window.OnlineModelRefresh);
            Assert.Equal(["newest"], Ids(window));
            Assert.DoesNotContain("", seen);
            Assert.Equal("new-model", window.OnlineModelCombo.Text);
            Assert.Equal("new-model", settings.GetOnlineModel(TranslationEngine.Claude));
            Assert.Contains("「new-model」不在里面", window.OnlineModelNote.Text);
        }, onApply: () => seen.Add(settings.GetOnlineModel(TranslationEngine.Claude)));
    }

    [Fact]
    public void 点开列表打字就筛选()
    {
        ModelInfo[] models =
        [
            new("anthropic/claude-opus-5.6", "Anthropic: Claude Opus 5.6"),
            new("openai/gpt-6.3-astra", "OpenAI: GPT-6.3 Astra"),
            new("deepseek/deepseek-v4.1-flash", "DeepSeek: V4.1 Flash"),
        ];
        Assert.Equal(3, ModelPicker.Filter(models, "  ").Count);
        Assert.Equal("anthropic/claude-opus-5.6", Assert.Single(ModelPicker.Filter(models, "OPUS claude")).Id);
        Assert.Equal("openai/gpt-6.3-astra", Assert.Single(ModelPicker.Filter(models, "gpt astra")).Id);
        Assert.Empty(ModelPicker.Filter(models, "llama"));
    }

    [Fact]
    public void 歌词发给谁每家各说一次()
    {
        var settings = Online(TranslationEngine.DeepSeek, key: "k", model: "m");
        settings.DeepSeekNoticeAcknowledged = true;
        Run(settings, Answer(Two), (window, _) =>
        {
            Open(window);
            Assert.Equal(Visibility.Collapsed, window.OnlineNotice.Visibility);
            Assert.Equal(Visibility.Visible, window.OnlineQuietHint.Visibility);
            Assert.Contains("DeepSeek", window.OnlineQuietHint.Text);

            window.ServiceCombo.SelectedItem = OnlineServiceCatalog.Claude;
            Assert.Equal(Visibility.Visible, window.OnlineNotice.Visibility);
            Assert.Contains("Claude", window.OnlineNoticeTail.Text);

            Click(window.OnlineNoticeButton);
            Assert.Equal(Visibility.Collapsed, window.OnlineNotice.Visibility);
            Assert.True(settings.IsOnlineNoticeAcknowledged(TranslationEngine.Claude));
            Assert.False(settings.IsOnlineNoticeAcknowledged(TranslationEngine.OpenAI));
        });
    }

    [Fact]
    public void 自定义地址有问题当场说()
    {
        Run(Online(TranslationEngine.Custom), Answer(Two), (window, _) =>
        {
            Open(window);
            Assert.Equal(Visibility.Visible, window.OnlineAddressRow.Visibility);

            window.OnlineAddressBox.Text = "ftp://x";
            Assert.Contains("不是有效的网址", window.OnlineAddressNote.Text);
            window.OnlineAddressBox.Text = "http://example.com/v1";
            Assert.Contains("明文", window.OnlineAddressNote.Text);
            window.OnlineAddressBox.Text = "localhost:1234/v1";
            Assert.Equal(Visibility.Collapsed, window.OnlineAddressNote.Visibility);

            window.ServiceCombo.SelectedItem = OnlineServiceCatalog.OpenAi;
            Assert.Equal(Visibility.Collapsed, window.OnlineAddressRow.Visibility);
        });
    }

    [Fact]
    public void Ollama的列表也自动读_留空不算问题()
    {
        var settings = new AppSettings { Engine = TranslationEngine.Ollama };
        Run(settings, Answer(Two), (window, asked) =>
        {
            Open(window);
            Assert.Null(Assert.Single(asked).Service);
            Assert.Equal(2, window.OllamaModelCombo.Items.Count);
            Assert.NotEqual(window.FindResource("Amber"), window.OllamaModelNote.Foreground);

            window.OllamaModelCombo.SelectedIndex = 1;
            Assert.Equal("old-model", settings.OllamaModel);
        });
    }

    private static AppSettings Online(TranslationEngine engine, string key = "", string model = "")
    {
        var settings = new AppSettings { Engine = engine, LastOnlineEngine = engine };
        settings.SetOnlineApiKey(engine, key);
        settings.SetOnlineModel(engine, model);
        return settings;
    }

    private static Func<ModelListRequest, CancellationToken, Task<ModelList>> Answer(ModelList list) =>
        (_, _) => Task.FromResult(list);

    private static string[] Ids(SettingsWindow window) =>
        [.. window.OnlineModelCombo.Items.Cast<ModelInfo>().Select(m => m.Id)];

    /// <summary>
    /// 在 STA 线程上开一个设置窗，读列表换成 <paramref name="fetch"/>。FetchModels 是静态的，
    /// 但所有窗口测试都排在 StaThread 那一把锁后面，用完还回去就不会串到别的测试。
    /// </summary>
    private static void Run(
        AppSettings settings, Func<ModelListRequest, CancellationToken, Task<ModelList>> fetch,
        Action<SettingsWindow, List<ModelListRequest>> body, Action? onApply = null)
    {
        var error = StaThread.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
            var asked = new List<ModelListRequest>();
            SettingsWindow.FetchModels = (request, token) =>
            {
                asked.Add(request);
                return fetch(request, token);
            };

            try
            {
                var window = new SettingsWindow(settings, refreshBarStyle: onApply);
                body(window, asked);
                window.Close();
            }
            finally
            {
                SettingsWindow.FetchModels = TestSetup.NoModels;
            }
        });
        Assert.Null(error);
    }

    private static void Open(SettingsWindow window)
    {
        window.NavEngine.IsChecked = true;
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(804, 681));
        root.Arrange(new Rect(0, 0, 804, 681));
        root.UpdateLayout();
    }

    /// <summary>这个元素底下实际画出来的文字。</summary>
    private static IEnumerable<string> Texts(DependencyObject root)
    {
        if (root is TextBlock { Visibility: Visibility.Visible } block) yield return block.Text;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            foreach (var text in Texts(VisualTreeHelper.GetChild(root, i))) yield return text;
        }
    }

    private static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static void Pump() => System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
        () => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
}
