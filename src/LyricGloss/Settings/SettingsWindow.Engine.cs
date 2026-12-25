using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using LyricGloss.Core.Translation;
using LyricGloss.Settings;

namespace LyricGloss;

/// <summary>「翻译」页上半部分：选引擎、填连接参数、拉模型列表、测试连接。</summary>
public partial class SettingsWindow
{
    /// <summary>向服务商要模型列表。测试里换掉它 —— 测试不联网。</summary>
    internal static Func<ModelListRequest, CancellationToken, Task<ModelList>> FetchModels { get; set; } =
        ModelCatalog.FetchAsync;

    /// <summary>
    /// 改了 Key（或 Ollama 的地址）之后停多久才去拉列表。每敲一个字就拿半截 Key 去问一次没有意义。
    /// 在线服务的地址**不走这个计时**，见 <see cref="CommitAddress"/>。
    /// </summary>
    internal const int ModelReloadDelayMs = 900;

    /// <summary>「测试连接」等首字的时限。正常几秒内就到；比翻译时短，是因为用户在盯着这个按钮。</summary>
    private const int ProbeSeconds = 30;

    private ModelPicker _ollamaModels = null!;
    private ModelPicker _onlineModels = null!;

    /// <summary>在线服务那一套控件此刻显示的是哪一家。选着 Ollama 时它也有值（上次用的那家）。</summary>
    private TranslationEngine _shownEngine = TranslationEngine.DeepSeek;

    private OnlineService ShownService => _shownEngine.Service() ?? OnlineServiceCatalog.DeepSeek;

    private DispatcherTimer? _modelReload;
    private CancellationTokenSource? _modelsCts;

    /// <summary>手上这份列表是照什么参数拉的。没变就不重复去问（来回切页时）。</summary>
    private ModelListRequest? _modelsLoadedFor;

    /// <summary>
    /// 手上这个 Key 是给哪台主机用的（协议 + 主机 + 端口）；null 表示还没有主人 ——
    /// 没填 Key，或者先填了 Key、还没填地址。空串 = 有主人、但不知道是谁（见 <see cref="LoadEnginePage"/>）。
    /// </summary>
    private string? _keyHost;

    /// <summary>
    /// 填好了、但主机和 <see cref="_keyHost"/> 不一样，等用户确认的地址；没有就是 null。
    /// 要填地址的只有「自定义」这一家，所以记一份就够。
    /// </summary>
    private string? _heldAddress;

    /// <summary>属于 <see cref="_keyHost"/> 的那个 Key，用来看出「换了一个 Key」与「只动了旧 Key 几个字」。</summary>
    private string _ownedKey = string.Empty;

    /// <summary>最近一次拉列表的任务（测试用）。</summary>
    internal Task? LastModelLoad { get; private set; }

    private void LoadEnginePage()
    {
        var (quiet, warning) = ((System.Windows.Media.Brush)OnlineModelNote.Foreground, Brush("Amber"));
        _ollamaModels = new ModelPicker(OllamaModelCombo, OllamaModelNote, OllamaModelRefresh, quiet, warning);
        _onlineModels = new ModelPicker(OnlineModelCombo, OnlineModelNote, OnlineModelRefresh, quiet, warning);

        ServiceCombo.ItemsSource = OnlineServiceCatalog.All;
        OllamaUrlBox.Text = _settings.OllamaBaseUrl;
        _ollamaModels.Reset(_settings.OllamaModel, string.Empty);

        _shownEngine = _settings.OnlineEngine;
        ServiceCombo.SelectedItem = ShownService;

        // 存着「自定义」的 Key、地址却是空的（上次清空了地址就关了窗）：这个 Key 有主人，只是不知道是谁。
        // 不记的话，在空的地址框里填一台新主机会被当成「先填 Key、后填地址」，旧 Key 不经确认就发过去。
        // 只在开窗时看这一次：同一个窗口里先填 Key、再填地址的，照旧直接生效。
        _ownedKey = _settings.GetOnlineApiKey(TranslationEngine.Custom);
        if (_ownedKey.Length > 0) _keyHost = string.Empty;
        LoadServiceFields();

        (_settings.Engine == TranslationEngine.Ollama ? EngineOllama : EngineOnline).IsChecked = true;
    }

    /// <summary>把 <see cref="_shownEngine"/> 那家的值放进共用的那套控件，文案也换成它的。</summary>
    private void LoadServiceFields()
    {
        var service = ShownService;

        ApiKeyBox.Password = _settings.GetOnlineApiKey(_shownEngine);
        if (service.NeedsAddress) _keyHost = OnlineService.HostOf(_settings.GetOnlineAddressText(_shownEngine)) ?? _keyHost;
        OnlineAddressBox.Text = (service.NeedsAddress ? _heldAddress : null) ?? _settings.GetOnlineAddressText(_shownEngine);
        _onlineModels.Reset(_settings.GetOnlineModel(_shownEngine), string.Empty);

        OnlineAddressRow.Visibility = Collapse(service.NeedsAddress);
        ApiKeyHint.Text = service.KeyRequired
            ? $"在 {service.KeySite} 创建。以 DPAPI 加密存在本机，不落明文。"
            : "服务不要求的话可以留空。以 DPAPI 加密存在本机，不落明文。";
        AutomationProperties.SetName(ApiKeyBox, $"{service.Name} 的 API Key");
        AutomationProperties.SetName(OnlineModelCombo, $"{service.Name} 的模型");

        var destination = service.NeedsAddress ? "你填的那个地址" : $" {service.Name} 的服务器";
        OnlineNoticeLead.Text = $"使用{(service.NeedsAddress ? "自定义服务" : $" {service.Name} ")}时，整首歌的";
        OnlineNoticeTail.Text = $"会发送到{destination}。介意的话请改用本机 Ollama —— 功能一样，只是慢一些。译文缓存与 API Key 始终留在本机。";
        OnlineQuietHint.Text = $"原文歌词会发送到{destination}；译文缓存与 API Key 留在本机。";

        UpdateAddressNote();
    }

    private void ApplyEnginePage()
    {
        _settings.Engine = EngineOnline.IsChecked == true ? _shownEngine : TranslationEngine.Ollama;
        _settings.LastOnlineEngine = _shownEngine;
        _settings.OllamaBaseUrl = OllamaUrlBox.Text.Trim();
        _settings.OllamaModel = _ollamaModels.Text;

        // 在线服务的地址不在这里写：每次改动都会走到这儿，写的就是打到一半的地址，见 CommitAddress。
        // 地址在等确认时 Key 也不写：配置里那一对正用着，换掉一半的话，翻译会拿着没改完的（或者全新的）Key 去找旧主机。
        if (!IsHeld) _settings.SetOnlineApiKey(_shownEngine, ApiKeyBox.Password.Trim());
        _settings.SetOnlineModel(_shownEngine, _onlineModels.Text);
    }

    private void WireEnginePage()
    {
        // 先写回再刷新界面：刷新时会去拉列表，读的是配置里的值。
        foreach (var radio in new[] { EngineOllama, EngineOnline })
        {
            radio.Checked += (_, _) =>
            {
                OnAnyChanged();
                UpdateEnginePanels();
            };
        }

        ServiceCombo.SelectionChanged += (_, _) => OnServiceChanged();

        foreach (var picker in new[] { _ollamaModels, _onlineModels })
        {
            picker.Changed += () =>
            {
                if (_loading) return;
                OnAnyChanged();
                UpdateStatusDetail();
                if (picker.Count > 0) picker.Describe(blankIsFine: picker == _ollamaModels);
            };
        }

        OllamaUrlBox.TextChanged += (_, _) => OnConnectionFieldChanged();
        ApiKeyBox.PasswordChanged += (_, _) =>
        {
            if (_loading) return;

            if (ShownService.NeedsAddress)
            {
                var key = ApiKeyBox.Password.Trim();
                if (IsStillOwnedKey(key))
                {
                    // 框里还是有主人的那个 Key（退格退到一半、粘在了它后面）：主人不变，换没换主机照旧要确认。
                    // 原来删一个字、停一下，旧 Key 的大半截就发给了新地址。
                    if (!CommitAddress(confirmed: false)) return;
                }
                else
                {
                    // 对着眼前这个地址填的 Key，就是给它用的；还没有地址的话，第一个填完整的就是它的主人。
                    CommitAddress(confirmed: true);
                    _keyHost = OnlineService.HostOf(OnlineAddressBox.Text);
                    _ownedKey = key;
                }
            }

            OnConnectionFieldChanged();
        };

        OnlineAddressBox.TextChanged += (_, _) => UpdateAddressNote();

        // 听 LostFocus 不听 LostKeyboardFocus：切到浏览器去查地址、复制 Key 也会丢键盘焦点，那不是改完了。
        OnlineAddressBox.LostFocus += (_, _) =>
        {
            // 只是路过、没改过就不管：上次没读成的话，每路过一次都会再去问一遍。
            if (_heldAddress is not null || OnlineAddressBox.Text.Trim() != _settings.GetOnlineAddressText(_shownEngine))
            {
                OnAddressEntered();
            }
        };
        OnlineAddressBox.KeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Enter) return;
            OnAddressEntered();
            e.Handled = true;   // 不吃掉的话会按到默认按钮「完成」，窗口就关了
        };

        OllamaModelRefresh.Click += (_, _) => LoadModels();
        OnlineModelRefresh.Click += (_, _) =>
        {
            CommitAddress(confirmed: true);
            LoadModels();
        };

        OnlineNoticeButton.Click += (_, _) =>
        {
            _settings.AcknowledgeOnlineNotice(_shownEngine);
            UpdateOnlineNotice();
        };

        Closed += (_, _) =>
        {
            _modelReload?.Stop();
            _modelsCts?.Cancel();

            // 地址和 Key 都摆在眼前、用户关了窗，就按眼前的存。悄悄丢掉的话，下次打开会以为没存上。
            CommitAddress(confirmed: true);
            if (_heldAddress is not null) _settings.SetOnlineAddress(TranslationEngine.Custom, _heldAddress);
        };
    }

    // ==================== 在线服务的地址 ====================

    /// <summary>地址填完了（离开输入框、按了回车）：生效，参数变了就去拉列表。</summary>
    private void OnAddressEntered()
    {
        if (_loading || !CommitAddress(confirmed: false)) return;
        OnAnyChanged();
        LoadModelsIfNeeded();
    }

    /// <summary>
    /// 让输入框里的地址生效（写回配置）。返回有没有生效。
    ///
    /// 原来每敲一个字就写回，停手 0.9 秒就带着 Key 去拉列表：打到「https://api.exam」停下来想一想，
    /// Key 就发给了一个不相干的域名，这时换歌还会把歌词一起发过去。现在打字途中什么都不做，填完才算数。
    ///
    /// 填完也不一定立刻生效：主机换了、Key 还是给上一台主机用的那个时，先停在「等确认」，
    /// 配置里留着原来那一对（翻译照旧用它），等用户点「刷新」「测试」、换了 Key、或者关窗。
    /// 粘贴地址 → 粘贴 Key 这条最常走的路不受影响：填 Key 就是确认。
    /// </summary>
    private bool CommitAddress(bool confirmed)
    {
        if (!ShownService.NeedsAddress) return true;

        var typed = OnlineAddressBox.Text.Trim();
        var host = OnlineService.HostOf(typed);
        var key = ApiKeyBox.Password.Trim();

        _heldAddress = !confirmed && key.Length > 0 && host is not null && _keyHost is not null && host != _keyHost ? typed : null;
        if (_heldAddress is null)
        {
            // 两样一起写：等确认期间 Key 也没写回去（见 ApplyEnginePage）。
            _settings.SetOnlineAddress(_shownEngine, typed);
            _settings.SetOnlineApiKey(_shownEngine, key);

            // 清空、打错时手上没有主机，但 Key 还是原来那台的：不能忘，否则分两步改就绕过了上面那道确认。
            if (host is not null) _keyHost = host;
        }

        UpdateAddressNote();
        return _heldAddress is null;
    }

    /// <summary>「自定义」的地址正停在等确认，而且现在显示的就是它。</summary>
    private bool IsHeld => ShownService.NeedsAddress && _heldAddress is not null;

    /// <summary>
    /// 框里这个 Key 还是有主人的那个，只是改了几个字，算不上换了一个：
    /// 在它上面删了字（从哪儿删都算），或者它有一半以上连着留在里面（接着粘贴、粘完再删前面的）。
    ///
    /// 短 Key 只认「原样接在头尾」：本机服务常填 <c>x</c>、<c>test</c> 占位，一个字在哪个新 Key 里都找得到。
    /// 删到只剩三个字以内就不算了，那点东西发出去也没用，而从头打一个新 Key 正是从一个字开始的。
    /// </summary>
    private bool IsStillOwnedKey(string key)
    {
        if (key.Length < 4 || _ownedKey.Length == 0) return false;
        if (IsSubsequence(key, _ownedKey)) return true;
        return _ownedKey.Length < 8
            ? key.StartsWith(_ownedKey, StringComparison.Ordinal) || key.EndsWith(_ownedKey, StringComparison.Ordinal)
            : LongestCommonRun(key, _ownedKey) * 2 >= _ownedKey.Length;
    }

    private static int LongestCommonRun(string a, string b)
    {
        var runs = new int[b.Length + 1];
        var longest = 0;
        foreach (var ch in a)
        {
            for (var i = b.Length; i > 0; i--)
            {
                runs[i] = b[i - 1] == ch ? runs[i - 1] + 1 : 0;
                longest = Math.Max(longest, runs[i]);
            }
        }

        return longest;
    }

    private static bool IsSubsequence(string part, string whole)
    {
        var at = 0;
        foreach (var ch in whole)
        {
            if (at < part.Length && part[at] == ch) at++;
        }

        return at == part.Length;
    }

    private void OnServiceChanged()
    {
        if (_loading || ServiceCombo.SelectedItem is not OnlineService service) return;
        if (!Enum.TryParse<TranslationEngine>(service.Key, out var engine) || engine == _shownEngine) return;

        // 上一家的值在每次改动时就写回去了（地址是离开输入框时写，这里补一次），只管换上新的一家。
        // 换的过程中不许写回：控件是一个个换的，换到一半写回会把上一家的 Key 存到这一家名下。
        CommitAddress(confirmed: false);
        _shownEngine = engine;
        _loading = true;
        try
        {
            LoadServiceFields();
        }
        finally
        {
            _loading = false;
        }

        OnAnyChanged();
        UpdateEnginePanels();
    }

    private void OnConnectionFieldChanged()
    {
        if (_loading) return;
        OnAnyChanged();

        _modelReload ??= CreateReloadTimer();
        _modelReload.Stop();
        _modelReload.Start();
    }

    private DispatcherTimer CreateReloadTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ModelReloadDelayMs) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            LoadModelsIfNeeded();
        };
        return timer;
    }

    private void UpdateEnginePanels()
    {
        if (OllamaPanel is null || OnlinePanel is null || OnlineNotice is null) return;

        var online = EngineOnline.IsChecked == true;
        OllamaPanel.Visibility = Collapse(!online);
        OnlinePanel.Visibility = Collapse(online);

        // 提示块就挂在 OnlinePanel 里面，"当前是 Ollama"这一维由父面板折叠掉，
        // 这里只管"这一家确认过就永久收起"。两边各管一维，互不覆盖。
        UpdateOnlineNotice();

        // 上一次测试的结果说的是另一家，换了就收起来，免得「连接正常」挂在一个没测过的引擎下面。
        ResetConnectionResult();
        UpdateStatusDetail();
        LoadModelsIfNeeded();
    }

    /// <summary>
    /// 数据外流提示只在用户点过「知道了」之前出现，每家各记各的。
    /// 收起之后由 API Key 下面那行说明接手说同一件事 —— 不再打扰，但也没抹掉。
    /// 两者互斥：同时摆着是在用两种语气重复同一句话，读起来像没写完。
    /// </summary>
    private void UpdateOnlineNotice()
    {
        var acknowledged = _settings.IsOnlineNoticeAcknowledged(_shownEngine);
        OnlineNotice.Visibility = Collapse(!acknowledged);
        OnlineQuietHint.Visibility = Collapse(acknowledged);
    }

    /// <summary>地址有问题才说话：不是网址，Key 会明文出去，或者换了主机在等确认。</summary>
    private void UpdateAddressNote()
    {
        var text = OnlineAddressBox.Text.Trim();
        var note = string.Empty;
        if (text.Length > 0)
        {
            if (!OnlineService.TryNormalizeAddress(text, out var address)) note = "这不是有效的网址。";
            else if (address.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !new Uri(address).IsLoopback)
            {
                note = "这个地址是 http：Key 和歌词会明文传输。不是自己局域网里的服务就换成 https。";
            }

            if (_heldAddress == text)
            {
                var owner = _keyHost is { Length: > 0 } ? $" {_keyHost} " : "以前那个地址";
                note = $"现在的 Key 是给{owner}用的，还没发给这个新地址，翻译也先用原来的。"
                       + $"还用这个 Key 就点「刷新」（关掉设置窗口也算），换 Key 的话整个换掉。{note}";
            }
        }

        OnlineAddressNote.Text = note;
        OnlineAddressNote.Visibility = Collapse(note.Length > 0);
    }

    // ==================== 模型列表 ====================

    /// <summary>照界面上此刻的值，该向谁要列表。</summary>
    private ModelListRequest CurrentModelRequest() => EngineOnline.IsChecked == true
        ? new ModelListRequest(ShownService, _settings.GetOnlineBaseUrl(_shownEngine),
            IsHeld ? _settings.GetOnlineApiKey(_shownEngine) : ApiKeyBox.Password.Trim())   // 等确认时问的还是旧主机，带它自己的 Key
        : new ModelListRequest(null, OllamaUrlBox.Text.Trim(), string.Empty);

    /// <summary>在「翻译」页上、而且参数和上次拉的时候不一样，才去拉。</summary>
    private void LoadModelsIfNeeded()
    {
        if (PageEngine.Visibility != Visibility.Visible) return;
        if (_modelsLoadedFor == CurrentModelRequest()) return;
        LoadModels();
    }

    private void LoadModels() => LastModelLoad = LoadModelsAsync();

    private async Task LoadModelsAsync()
    {
        _modelsCts?.Cancel();
        var cts = _modelsCts = new CancellationTokenSource();

        var request = CurrentModelRequest();
        var picker = request.Service is null ? _ollamaModels : _onlineModels;
        _modelsLoadedFor = null;

        if (request.BaseUrl.Length == 0)
        {
            picker.ShowIdle("填好服务地址之后，会自动读出能用的模型。");
            return;
        }

        if (request.Service is { KeyRequired: true, PublicModelList: false } && request.ApiKey.Length == 0)
        {
            picker.ShowIdle("填好 API Key 之后，会自动读出能用的模型。");
            return;
        }

        picker.ShowBusy(request.Service?.Name ?? "Ollama");
        ModelList list;
        try
        {
            list = await FetchModels(request, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // 等的时候换了一家、改了 Key：这份是旧的，新的那次会自己写。
        if (cts.IsCancellationRequested) return;

        if (list.Error is null) _modelsLoadedFor = request;
        picker.Show(list, blankIsFine: request.Service is null);
    }

    // ==================== 测试连接 ====================

    /// <summary>
    /// 第几次测试连接。换引擎时自增（<see cref="ResetConnectionResult"/>），正在跑的那次回来时发现
    /// 代号对不上就丢掉结果 —— 胶囊只有一个、几家共用：Ollama 地址不通要等满 15 秒，
    /// 这期间切到在线服务的话，「Ollama 未响应」会冒在别家的面板下面。
    /// </summary>
    private int _connectionTestGen;

    /// <summary>正在跑的那次测试。换引擎时顺手取消，不让一个已经没人看的请求再挂 15 秒。</summary>
    private CancellationTokenSource? _connectionTestCts;

    /// <summary>最近一次测试连接的任务。测试用：换引擎之后等它跑完，再看胶囊有没有冒出来。</summary>
    internal Task? LastConnectionTest { get; private set; }

    /// <summary>测试后端连通性，结果以胶囊显示在按钮那一行；读到的模型列表顺手放进下拉框。</summary>
    private async Task TestConnectionAsync()
    {
        var gen = ++_connectionTestGen;
        TestConnectionButton.IsEnabled = false;
        ShowConnectionResult("正在测试…", null);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _connectionTestCts = cts;

        try
        {
            if (EngineOnline.IsChecked == true) CommitAddress(confirmed: true);
            var request = CurrentModelRequest();
            if (request.Service is { } service) await TestOnlineAsync(service, request, gen, cts);
            else await TestOllamaAsync(request, gen, cts.Token);
        }
        catch (Exception ex)
        {
            if (gen == _connectionTestGen) ShowConnectionResult($"测试失败：{ex.Message}", false);
        }
        finally
        {
            if (ReferenceEquals(_connectionTestCts, cts)) _connectionTestCts = null;

            // 过期的那次不碰按钮：换引擎时按钮已经放开了，新的一次可能正在跑。
            if (gen == _connectionTestGen) TestConnectionButton.IsEnabled = true;
        }
    }

    private async Task TestOnlineAsync(OnlineService service, ModelListRequest request, int gen, CancellationTokenSource cts)
    {
        if (request.BaseUrl.Length == 0)
        {
            ShowConnectionResult("请先填写服务地址", false);
            return;
        }

        if (service.KeyRequired && request.ApiKey.Length == 0)
        {
            ShowConnectionResult("请先填写 API Key", false);
            return;
        }

        var list = await FetchModels(request, cts.Token);
        if (gen != _connectionTestGen) return;   // 测的是换掉之前那一家，结果不显示

        // 自建的服务不一定有模型列表接口，读不到不算失败，接着试能不能生成。
        if (list.Error is not null && !service.NeedsAddress)
        {
            ShowConnectionResult(list.Error, false);
            return;
        }

        if (list.Error is null)
        {
            _modelsLoadedFor = request;
            _onlineModels.Show(list, blankIsFine: false);
        }

        var model = _onlineModels.Text;
        if (model.Length == 0)
        {
            ShowConnectionResult("Key 有效，先在上面选一个模型再测", false);
            return;
        }

        // 模型列表通了只说明 Key 与网络没问题。2026-10-01 DeepSeek 一个字都不生成的那段时间，
        // 这里原来照样报「连接正常」，用户据此以为是本程序坏了。再让它真开口说一个字（十几个 token 以内）。
        ShowConnectionResult($"正在让 {model} 说一个字…", null);
        cts.CancelAfter(TimeSpan.FromSeconds(ProbeSeconds + 10));
        using var translator = service.CreateTranslator(request.ApiKey, model, request.BaseUrl);
        var probe = await translator.ProbeGenerationAsync(TimeSpan.FromSeconds(ProbeSeconds), cts.Token);
        if (gen != _connectionTestGen) return;

        switch (probe.Outcome)
        {
            case GenerationProbeOutcome.Generated:
                ShowConnectionResult($"{service.Name} 连接正常，{model} 可用（{probe.ElapsedMs / 1000.0:0.0} 秒开口）", true);
                break;
            case GenerationProbeOutcome.NoGeneration:
                ShowConnectionResult(
                    $"{service.Name} 接受了请求，但 {ProbeSeconds} 秒内没有开始生成 —— 服务端可能繁忙，换个模型或稍后再试",
                    false);
                break;
            default:
                // 服务商的原话往往最准（「余额不足」「这个模型要先验证组织」），这句测试里没有歌词，可以照抄出来。
                var reason = probe.Reason ?? $"{service.Name} 拒绝了请求";
                ShowConnectionResult(
                    string.IsNullOrEmpty(probe.ServerMessage) ? reason : $"{reason}：{probe.ServerMessage}", false);
                break;
        }
    }

    private async Task TestOllamaAsync(ModelListRequest request, int gen, CancellationToken cancellationToken)
    {
        var list = await FetchModels(request, cancellationToken);
        if (gen != _connectionTestGen) return;

        if (list.Error is not null)
        {
            ShowConnectionResult(list.Error, false);
            return;
        }

        _modelsLoadedFor = request;
        _ollamaModels.Show(list, blankIsFine: true);
        ShowConnectionResult($"连接正常，发现 {list.Models.Count} 个模型", true);
    }

    /// <summary>● 连接正常 · … —— 绿 / 琥珀 / 灰（进行中）。</summary>
    private void ShowConnectionResult(string text, bool? ok)
    {
        ConnectionHint.Visibility = Visibility.Collapsed;
        ConnectionPill.Visibility = Visibility.Visible;
        ConnectionText.Text = text;
        ConnectionDot.Fill = Brush(ok is null ? "Muted" : ok.Value ? "Green" : "Amber");
    }

    private void ResetConnectionResult()
    {
        // 换了引擎：正在跑的那次测试作废（结果不显示、请求取消），按钮放开给新引擎用。
        _connectionTestGen++;
        _connectionTestCts?.Cancel();
        _connectionTestCts = null;
        if (TestConnectionButton is not null) TestConnectionButton.IsEnabled = true;

        if (ConnectionPill is null || ConnectionHint is null) return;
        ConnectionPill.Visibility = Visibility.Collapsed;
        ConnectionHint.Visibility = Visibility.Visible;
        ConnectionHint.Text = EngineOnline.IsChecked == true
            ? "用上面的 Key 与模型真发一次试探请求，花十几个 token 以内。"
            : "确认 Ollama 正在运行。";
    }
}
