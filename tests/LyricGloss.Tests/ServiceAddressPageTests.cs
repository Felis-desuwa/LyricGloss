using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using LyricGloss.Core.Translation;
using LyricGloss.Settings;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 「自定义」服务的地址什么时候生效、Key 会发给谁。
///
/// 原来地址每敲一个字就写回配置，停手 0.9 秒就带着 Key 去拉模型列表：打到 <c>https://api.exam</c> 停一下想想，
/// Key 就发给了一个不相干的域名；这时换一首歌，连整首歌词也一起发过去。
/// </summary>
public class ServiceAddressPageTests
{
    private const string OldAddress = "https://old.example/v1";
    private const string NewAddress = "https://new.example/v1";

    private static readonly ModelList Models = new([new ModelInfo("m1")]) { AllIds = ["m1"] };

    [Fact]
    public void 打字途中不写回也不去问()
    {
        var settings = Custom(OldAddress, "key-old");
        Run(settings, (window, asked) =>
        {
            asked.Clear();
            window.OnlineAddressBox.Text = "https://new.exam";
            Wait();

            // 顺手动了别的开关：那一次写回也不能把半截地址带进去。
            window.OutlineCheck.IsChecked = window.OutlineCheck.IsChecked != true;
            window.MouseHookCheck.IsChecked = window.MouseHookCheck.IsChecked != true;

            Assert.Empty(asked);
            Assert.Equal(OldAddress, settings.GetOnlineBaseUrl(TranslationEngine.Custom));
        });
    }

    [Fact]
    public void 主机没变_离开输入框就生效并自动读列表()
    {
        var settings = Custom(OldAddress, "key-old");
        Run(settings, (window, asked) =>
        {
            asked.Clear();
            Type(window, "https://old.example/openai/v1");
            Leave(window);

            Assert.Equal(("https://old.example/openai/v1", "key-old"), Last(asked));
            Assert.Equal("https://old.example/openai/v1", settings.GetOnlineBaseUrl(TranslationEngine.Custom));
        });
    }

    [Fact]
    public void 回车也算改完_而且不会顺带把窗口关掉()
    {
        Run(Custom("", ""), (window, asked) =>
        {
            Type(window, "localhost:1234/v1");
            Assert.True(PressEnter(window.OnlineAddressBox));   // 「完成」是默认按钮，没吃掉回车的话窗口就关了
            Assert.Equal(("http://localhost:1234/v1", ""), Last(asked));
        });
    }

    [Theory]
    [InlineData(NewAddress)]
    [InlineData("http://old.example/v1")]        // 同一个域名，但 Key 会改成明文发
    [InlineData("https://old.example:8443/v1")]
    [InlineData("https://old.example.evil.com/v1")]
    public void 换了主机_旧Key不自动发过去(string address)
    {
        var settings = Custom(OldAddress, "key-old");
        Run(settings, (window, asked) =>
        {
            asked.Clear();
            Type(window, address);
            Leave(window);
            Wait();

            Assert.Empty(asked);
            Assert.Equal(OldAddress, settings.GetOnlineBaseUrl(TranslationEngine.Custom));   // 翻译也还用原来那一对
            Assert.Equal(Visibility.Visible, window.OnlineAddressNote.Visibility);
            Assert.Contains("「刷新」", window.OnlineAddressNote.Text);
            Assert.Contains("old.example", window.OnlineAddressNote.Text);

            // 来回切页、切引擎都不会把它带出去。
            window.NavGeneral.IsChecked = true;
            window.NavEngine.IsChecked = true;
            window.EngineOllama.IsChecked = true;
            window.EngineOnline.IsChecked = true;
            Assert.DoesNotContain(asked, r => r.BaseUrl == address);

            Click(window.OnlineModelRefresh);
            Assert.Equal((address, "key-old"), Last(asked));
            Assert.Equal(address, settings.GetOnlineBaseUrl(TranslationEngine.Custom));
            Assert.DoesNotContain("「刷新」", window.OnlineAddressNote.Text);
        });
    }

    [Fact]
    public void 没有Key就不用确认()
    {
        // 本机的 LM Studio 之类：没有东西可泄露，换个地址还要多点一下就是白添麻烦。
        Run(Custom("http://localhost:1234/v1", ""), (window, asked) =>
        {
            Type(window, "http://localhost:8080/v1");
            Leave(window);
            Assert.Equal(("http://localhost:8080/v1", ""), Last(asked));
        });
    }

    [Fact]
    public void 点测试也算确认()
    {
        var settings = Custom(OldAddress, "key-old");
        Run(settings, (window, asked) =>
        {
            asked.Clear();
            Type(window, NewAddress);
            Click(window.TestConnectionButton);   // 没有选模型，读完列表就停，不会真去生成
            Assert.Equal((NewAddress, "key-old"), Last(asked));
            Assert.Equal(NewAddress, settings.GetOnlineBaseUrl(TranslationEngine.Custom));
        });
    }

    [Fact]
    public void 粘贴地址再粘贴Key_不用点任何按钮()
    {
        // 全新配置，和从另一个主机换过来，两种都要顺。
        foreach (var settings in new[] { Custom("", ""), Custom(OldAddress, "key-old") })
        {
            Run(settings, (window, asked) =>
            {
                asked.Clear();
                Type(window, NewAddress);
                Leave(window);
                window.ApiKeyBox.Password = "key-new";
                Assert.DoesNotContain(asked, r => r.ApiKey == "key-new");   // Key 还没停手
                Wait();

                Assert.Equal((NewAddress, "key-new"), Last(asked));
                Assert.DoesNotContain(asked, r => r.BaseUrl == NewAddress && r.ApiKey == "key-old");
                Assert.Equal(NewAddress, settings.GetOnlineBaseUrl(TranslationEngine.Custom));
                Assert.Equal("key-new", settings.GetOnlineApiKey(TranslationEngine.Custom));
                Assert.Equal(["m1"], window.OnlineModelCombo.Items.Cast<ModelInfo>().Select(m => m.Id));
            });
        }
    }

    [Fact]
    public void 先填Key再填地址也不用点按钮()
    {
        // 这把 Key 还没有发给过谁，第一个填完整的地址就是它的主人。
        Run(Custom("", ""), (window, asked) =>
        {
            window.ApiKeyBox.Password = "key-new";
            Wait();
            Type(window, NewAddress);
            Leave(window);
            Assert.Equal((NewAddress, "key-new"), Last(asked));
        });
    }

    [Fact]
    public void 中间清空过或打错过_旧Key还是认得原来的主机()
    {
        // 分几步改过去也不能绕过那道确认：清空时手上没有主机可比，再填新的就会被当成「第一个地址」。
        Run(Custom(OldAddress, "key-old"), (window, asked) =>
        {
            foreach (var step in new[] { "", "ftp://x", NewAddress })
            {
                Type(window, step);
                Leave(window);

                // 换到别家、在那边改了 Key 再换回来，也不能忘。
                window.ServiceCombo.SelectedItem = OnlineServiceCatalog.Claude;
                window.ApiKeyBox.Password = "key-c" + step.Length;
                window.ServiceCombo.SelectedItem = OnlineServiceCatalog.Custom;
            }

            Wait();
            Assert.DoesNotContain(asked, r => r.BaseUrl == NewAddress);
        });
    }

    [Fact]
    public void 改回原来的地址就当没改过()
    {
        Run(Custom(OldAddress, "key-old"), (window, asked) =>
        {
            Type(window, NewAddress);
            Leave(window);
            asked.Clear();
            Type(window, OldAddress);
            Leave(window);

            Assert.Empty(asked);   // 参数和上次一样，不重复去问
            Assert.Equal(Visibility.Collapsed, window.OnlineAddressNote.Visibility);
        });
    }

    [Fact]
    public void 关窗时按界面上的地址存()
    {
        // 地址和 Key 都摆在眼前、用户关了窗：这就是他要的那一对。悄悄丢掉的话，下次打开会以为没存上。
        foreach (var leave in new[] { true, false })
        {
            var settings = Custom(OldAddress, "key-old");
            Run(settings, (window, _) =>
            {
                Type(window, NewAddress);
                if (leave) Leave(window);
            });
            Assert.Equal(NewAddress, settings.GetOnlineBaseUrl(TranslationEngine.Custom));
        }
    }

    [Fact]
    public void 没确认的地址_换一家再换回来还在_也仍然没确认()
    {
        var settings = Custom(OldAddress, "key-old");
        settings.SetOnlineApiKey(TranslationEngine.Claude, "key-c");
        Run(settings, (window, asked) =>
        {
            Type(window, NewAddress);   // 没离开输入框就换：滚轮、快捷键都能做到
            window.ServiceCombo.SelectedItem = OnlineServiceCatalog.Claude;
            window.ServiceCombo.SelectedItem = OnlineServiceCatalog.Custom;

            Assert.Equal(NewAddress, window.OnlineAddressBox.Text);
            Assert.Contains("「刷新」", window.OnlineAddressNote.Text);
            Assert.DoesNotContain(asked, r => r.BaseUrl == NewAddress);

            // 停在别家关窗，也一样存下来。
            window.ServiceCombo.SelectedItem = OnlineServiceCatalog.Claude;
        });
        Assert.Equal(NewAddress, settings.GetOnlineBaseUrl(TranslationEngine.Custom));
        Assert.Equal("key-old", settings.GetOnlineApiKey(TranslationEngine.Custom));
    }

    /// <summary>
    /// 等着确认新主机时去动 Key：只删了几个字、粘在了旧 Key 后面，框里还是旧 Key 的大半截，不能当成「换了 Key」。
    /// 原来停手 0.9 秒就把它发给了新地址。
    /// </summary>
    [Theory]
    [InlineData("key-old-123456789")]              // 退格一个字
    [InlineData("key-o567890")]                    // 从中间删
    [InlineData("key-old-1234567890key-new-777")]  // 没全选就粘贴
    [InlineData("old-1234567890key-new-777")]      // 粘完再从前面删
    public void 换了主机_旧Key删几个字不算换Key(string edited)
    {
        var settings = Custom(OldAddress, "key-old-1234567890");
        Run(settings, (window, asked) =>
        {
            Type(window, NewAddress);
            Leave(window);
            asked.Clear();

            window.ApiKeyBox.Password = edited;
            Wait();
            Assert.DoesNotContain(asked, r => r.BaseUrl == NewAddress);
            // 提示里说「翻译也先用原来的」：正用着的那一对一样都不能动。
            Assert.Equal(OldAddress, settings.GetOnlineBaseUrl(TranslationEngine.Custom));
            Assert.Equal("key-old-1234567890", settings.GetOnlineApiKey(TranslationEngine.Custom));
            Assert.Contains("「刷新」", window.OnlineAddressNote.Text);

            // 这时动了别的设置，也不许顺手把改了一半的 Key 写回去。
            window.MouseHookCheck.IsChecked = window.MouseHookCheck.IsChecked != true;
            Assert.Equal("key-old-1234567890", settings.GetOnlineApiKey(TranslationEngine.Custom));

            // 切页会重新去读列表：问的是旧主机，带的也是它自己的 Key。
            window.NavGeneral.IsChecked = true;
            window.NavEngine.IsChecked = true;
            Assert.All(asked, r => Assert.Equal((OldAddress, "key-old-1234567890"), (r.BaseUrl, r.ApiKey)));

            // 整个换掉：照旧不用点任何按钮。
            window.ApiKeyBox.Password = "key-new-777";
            Wait();
            Assert.Equal((NewAddress, "key-new-777"), Last(asked));
            Assert.Equal(NewAddress, settings.GetOnlineBaseUrl(TranslationEngine.Custom));
            Assert.Equal("key-new-777", settings.GetOnlineApiKey(TranslationEngine.Custom));
        });
    }

    [Fact]
    public void 确认之后地址与Key一起生效_主人换成新主机()
    {
        var settings = Custom(OldAddress, "key-old-1234567890");
        Run(settings, (window, asked) =>
        {
            Type(window, NewAddress);
            Leave(window);
            window.ApiKeyBox.Password = "key-old-123456789";
            Click(window.OnlineModelRefresh);
            Assert.Equal((NewAddress, "key-old-123456789"),
                (settings.GetOnlineBaseUrl(TranslationEngine.Custom), settings.GetOnlineApiKey(TranslationEngine.Custom)));

            // 已经是新主机的了：再改几个字照常自动读，不许又停下来问一遍。
            window.ApiKeyBox.Password = "key-old-12345678";
            Wait();
            Assert.Equal((NewAddress, "key-old-12345678"), Last(asked));
            Assert.Equal(Visibility.Collapsed, window.OnlineAddressNote.Visibility);
        });
    }

    [Fact]
    public void 清空地址又整个换了Key_第一个填的主机就是它的主人()
    {
        Run(Custom(OldAddress, "key-old-1234567890"), (window, asked) =>
        {
            Type(window, "");
            Leave(window);
            window.ApiKeyBox.Password = "sk-777-abc";
            Wait();
            Type(window, NewAddress);
            Leave(window);
            Assert.Equal((NewAddress, "sk-777-abc"), Last(asked));
        });
    }

    /// <summary>先清空地址、动一下 Key、再填新主机：绕了一步，旧 Key 还是有主人的。</summary>
    [Theory]
    [InlineData("key-old-123456789")]
    [InlineData("key-old-1234567890key-new-777")]
    public void 清空地址之后动过Key_再填新主机照样要确认(string edited)
    {
        Run(Custom(OldAddress, "key-old-1234567890"), (window, asked) =>
        {
            Type(window, "");
            Leave(window);
            window.ApiKeyBox.Password = edited;
            Wait();
            Type(window, NewAddress);
            Leave(window);
            Wait();
            Assert.DoesNotContain(asked, r => r.BaseUrl == NewAddress);
            Assert.Contains("「刷新」", window.OnlineAddressNote.Text);

            // 确认了就按框里这个用，两样一起存。
            Click(window.OnlineModelRefresh);
            Assert.Equal((NewAddress, edited), Last(asked));
        });
    }

    /// <summary>
    /// 旧 Key 只是给本机服务占位的短串：它那几个字在哪个新 Key 里都找得到，整个换掉就是换掉了，不能还停在等确认。
    /// </summary>
    [Theory]
    [InlineData("x", "sk-proj-Ab3xK9")]
    [InlineData("sk-1234", "sk-proj-1a2b3c4d")]
    [InlineData("test", "sk-proj-tAe9sQt")]
    [InlineData("key-old-1234567890", "old")]   // 反过来：换成一个占位的短串，那几个字恰好旧 Key 里也有
    public void 旧Key很短_整个换掉照旧不用点按钮(string old, string fresh)
    {
        var settings = Custom("http://localhost:1234/v1", old);
        Run(settings, (window, asked) =>
        {
            Type(window, NewAddress);
            Leave(window);
            window.ApiKeyBox.Password = fresh;
            Wait();
            Assert.Equal((NewAddress, fresh), Last(asked));
            Assert.Equal(fresh, settings.GetOnlineApiKey(TranslationEngine.Custom));
        });
    }

    [Fact]
    public void 短Key后面接着粘贴_仍算旧的()
    {
        Run(Custom(OldAddress, "pass12"), (window, asked) =>
        {
            Type(window, NewAddress);
            Leave(window);
            asked.Clear();
            window.ApiKeyBox.Password = "pass12key-new-777";
            Wait();
            Assert.DoesNotContain(asked, r => r.BaseUrl == NewAddress);
        });
    }

    [Theory]
    [InlineData("sk-ant-abcxyz-777")]
    [InlineData("key-old-1234567890")]   // 碰巧和「自定义」那个一样
    public void 自定义在等确认时_给别家填Key照常读列表(string key)
    {
        var settings = Custom(OldAddress, "key-old-1234567890");
        Run(settings, (window, asked) =>
        {
            Type(window, NewAddress);
            Leave(window);
            window.ServiceCombo.SelectedItem = OnlineServiceCatalog.Claude;
            asked.Clear();
            window.ApiKeyBox.Password = key;
            Wait();
            Assert.Equal(key, Last(asked).Item2);
            Assert.Equal(key, settings.GetOnlineApiKey(TranslationEngine.Claude));
        });
    }

    [Fact]
    public void 等确认时改了一半的Key_关窗按眼前的存()
    {
        var settings = Custom(OldAddress, "key-old-1234567890");
        Run(settings, (window, _) =>
        {
            Type(window, NewAddress);
            Leave(window);
            window.ApiKeyBox.Password = "key-old-123456789";
        });
        Assert.Equal((NewAddress, "key-old-123456789"),
            (settings.GetOnlineBaseUrl(TranslationEngine.Custom), settings.GetOnlineApiKey(TranslationEngine.Custom)));
    }

    [Fact]
    public void 上次清空了地址就关窗_这次填新主机_旧Key不自动发过去()
    {
        var settings = Custom(OldAddress, "key-old");
        Run(settings, (window, _) =>
        {
            Type(window, "");
            Leave(window);
        });
        Assert.Equal("key-old", settings.GetOnlineApiKey(TranslationEngine.Custom));

        // 开窗时停在别家、再换到「自定义」，也一样记得。
        foreach (var start in new[] { TranslationEngine.Custom, TranslationEngine.Claude })
        {
            settings.Engine = settings.LastOnlineEngine = start;
            settings.SetOnlineAddress(TranslationEngine.Custom, "");
            Run(settings, (window, asked) =>
            {
                window.ServiceCombo.SelectedItem = OnlineServiceCatalog.Custom;
                Type(window, NewAddress);
                Leave(window);
                Wait();

                Assert.DoesNotContain(asked, r => r.BaseUrl == NewAddress);
                Assert.Contains("以前那个地址", window.OnlineAddressNote.Text);

                Click(window.OnlineModelRefresh);
                Assert.Equal((NewAddress, "key-old"), Last(asked));
            });
        }
    }

    [Fact]
    public void 只改Key照旧自动读()
    {
        Run(Custom(OldAddress, "key-old"), (window, asked) =>
        {
            asked.Clear();
            window.ApiKeyBox.Password = "key-2";
            Assert.Empty(asked);
            Wait();
            Assert.Equal((OldAddress, "key-2"), Last(asked));
        });
    }

    private static AppSettings Custom(string address, string key)
    {
        var settings = new AppSettings { Engine = TranslationEngine.Custom, LastOnlineEngine = TranslationEngine.Custom };
        settings.SetOnlineAddress(TranslationEngine.Custom, address);
        settings.SetOnlineApiKey(TranslationEngine.Custom, key);
        return settings;
    }

    private static (string, string) Last(List<ModelListRequest> asked) => (asked[^1].BaseUrl, asked[^1].ApiKey);

    /// <summary>光标进地址框，改成这个。</summary>
    private static void Type(SettingsWindow window, string text)
    {
        FocusManager.SetFocusedElement(window, window.OnlineAddressBox);
        window.OnlineAddressBox.Text = text;
    }

    /// <summary>光标挪到 Key 框。窗口没 Show，没有键盘焦点，走逻辑焦点 —— 产品里听的也是它。</summary>
    private static void Leave(SettingsWindow window) => FocusManager.SetFocusedElement(window, window.ApiKeyBox);

    /// <summary>按一下回车，返回这一下有没有被吃掉。</summary>
    private static bool PressEnter(UIElement target)
    {
        using var source = new HwndSource(0, 0, 0, 0, 0, "test", IntPtr.Zero);
        var args = new System.Windows.Input.KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Enter)
        {
            RoutedEvent = Keyboard.KeyDownEvent,
        };
        target.RaiseEvent(args);
        return args.Handled;
    }

    private static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    /// <summary>等过「停手之后去拉列表」那个间隔。</summary>
    private static void Wait()
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SettingsWindow.ModelReloadDelayMs + 200) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void Run(AppSettings settings, Action<SettingsWindow, List<ModelListRequest>> body)
    {
        var error = StaThread.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            var asked = new List<ModelListRequest>();
            SettingsWindow.FetchModels = (request, _) =>
            {
                asked.Add(request);
                return Task.FromResult(Models);
            };

            try
            {
                var window = new SettingsWindow(settings);
                window.NavEngine.IsChecked = true;
                var root = (FrameworkElement)window.Content;
                root.Measure(new Size(804, 681));
                root.Arrange(new Rect(0, 0, 804, 681));
                root.UpdateLayout();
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
}
