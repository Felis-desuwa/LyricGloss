using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Effects;
using System.Windows.Media;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Discord;
using LyricGloss.Interop;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Translation;
using LyricGloss.Overlay;
using LyricGloss.Settings;
using Microsoft.Win32;
// WinForms 的隐式 using 会把 System.Drawing.Color / FontFamily 一并带进来，这里全部锁到 WPF 侧。
using Color = System.Windows.Media.Color;
using Colors = System.Windows.Media.Colors;
using FontFamily = System.Windows.Media.FontFamily;
using Brush = System.Windows.Media.Brush;
using RadioButton = System.Windows.Controls.RadioButton;
using TextBoxBase = System.Windows.Controls.Primitives.TextBoxBase;
// 快捷键录制用到的这几个类型 WinForms 侧也有同名货（KeyEventArgs 尤其），一并锁死。
using TextBox = System.Windows.Controls.TextBox;
using TextBlock = System.Windows.Controls.TextBlock;
using Border = System.Windows.Controls.Border;
using Button = System.Windows.Controls.Button;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MessageBox = System.Windows.MessageBox;

namespace LyricGloss;

public partial class SettingsWindow : Window
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "LyricGloss";

    // RegisterHotKey 的修饰位。HotkeyManager.NativeMethods 是 private，
    // 而 HotkeyManager.Format 要的正是这套位 —— 这里照抄一份，值由 Win32 定死，不会变。
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;

    /// <summary>必须与 XAML 里 HotkeyNote 的静态文字逐字相同（开窗时显示的是 XAML 那一份）。</summary>
    private const string HotkeyIdleNote =
        "点输入框然后按下想用的组合键；Esc 清除。默认一个都不绑定 —— "
        + "全局热键会抢占其它程序的键位，所以由你自己决定用哪个。";

    /// <summary>预览用的合成快照：完全照实测的歌词排版搭出来（行高 28，行间空档 32）。</summary>
    private static readonly LyricSnapshot PreviewSnapshot = new(
        [
            new LyricLine(0, "current", new Rect(0, 0, 320, 28), IsCurrent: true),
            new LyricLine(1, "next", new Rect(0, 60, 320, 28), IsCurrent: false),
        ],
        new Rect(0, 0, 320, 200),
        DateTimeOffset.Now,
        detectedCurrentIndex: 0);

    /// <summary>歌词页背景的实测亮度约 248，预览按它取色，才和真机上看到的一致。</summary>
    private static readonly Color PreviewBackdrop = Color.FromRgb(248, 248, 248);

    private readonly AppSettings _settings;

    /// <summary>
    /// 重新注册全局快捷键并返回失败情况。由宿主（App）提供 ——
    /// 设置窗口不持有 HotkeyManager，注册权始终在应用那一侧。
    /// </summary>
    private readonly Func<IReadOnlyDictionary<HotkeyAction, string>>? _reapplyHotkeys;

    private bool _loading = true;

    /// <summary>
    /// 正处于「等你按键」状态的那个录制框，没有就是 null。
    ///
    /// 不能直接拿"有没有焦点"当录制态：录完之后框还留着焦点，若仍按焦点判断，
    /// 提示层就会一直盖住刚刚录进去的值，用户看不见自己绑了什么。
    /// </summary>
    private TextBox? _hotkeyRecording;

    /// <summary>
    /// 按当前的 <c>DisplayMode</c> 创建或销毁歌词条窗口。同样由宿主提供 ——
    /// 样式类的改动靠"共享同一个 AppSettings + 每帧重读"就即时生效了，
    /// 但"换一个窗口"重读做不到，而设置窗不该自己去 new 一个窗口。
    /// </summary>
    private readonly Action? _applyDisplayMode;

    /// <summary>
    /// 把外观改动直接推给歌词条，不必等控制器的下一拍。
    ///
    /// 叠加层那边靠"共享同一个 AppSettings + 每帧重读"就够了（它 200ms 一帧），
    /// 但歌词条在没在放歌时最长一秒才走一拍，拖滑块的迟滞很明显。
    /// </summary>
    private readonly Action? _refreshBarStyle;

    /// <summary>
    /// 清空歌词原文档案，返回清除**前**的条数。同样由宿主提供。
    ///
    /// 不能在这里另开一个 TranslationCache 自己清：控制器手上那份实例带着
    /// <c>ArchiveRevision</c> 计数器，离线歌词来源就靠它判断"库变过没有、要不要重查"。
    /// 另开连接把表删了，控制器那份的 revision 纹丝不动 —— 于是歌词条抱着内存里
    /// 那份已经删掉的档案继续出词，而且本会话内重新听也存不回去。
    ///
    /// 「清除译文缓存」也要走它一次：<see cref="TranslationCache.Clear"/> 连 archives 一起删，
    /// 而那条路径另开连接，控制器同样不知道（见 <see cref="ClearCache"/>）。
    /// </summary>
    private readonly Func<int>? _clearArchives;

    /// <summary>此刻和 Discord 的连接状况（宿主给；没给就当没开）。设置页「Discord」那一行说明每秒按它刷一次。</summary>
    private readonly Func<DiscordLinkState>? _discordState;

    private System.Windows.Threading.DispatcherTimer? _discordStatusTimer;

    /// <summary>五个快捷键录制器的零件，按同一个顺序排。录制逻辑对五个框一视同仁。</summary>
    private readonly HotkeyRecorder[] _recorders;

    /// <summary>状态卡第二行的「缓存 N 首」。-1 = 还没读到（或读失败），那一行就只写引擎。</summary>
    private int _cachedCount = -1;

    /// <summary>上次从库里读出来的用量。改单价时只重新算钱，不必再开一次数据库。</summary>
    private IReadOnlyList<UsageEntry> _usage = [];
    private int _incompleteCount;
    private string? _usageError;

    public SettingsWindow(
        AppSettings settings,
        Func<IReadOnlyDictionary<HotkeyAction, string>>? reapplyHotkeys = null,
        Action? applyDisplayMode = null,
        Action? refreshBarStyle = null,
        Func<int>? clearArchives = null,
        Func<DiscordLinkState>? discordState = null)
    {
        _settings = settings;
        _reapplyHotkeys = reapplyHotkeys;
        _applyDisplayMode = applyDisplayMode;
        _refreshBarStyle = refreshBarStyle;
        _clearArchives = clearArchives;
        _discordState = discordState;
        InitializeComponent();

        // 720 高在 1920×1080 @150%（工作区约 688）、1366×768 @100%（约 728）上都放不下：
        // 原来固定 770 高、不可缩放，「完成」直接落到屏幕外。现在可缩放，开窗时再按工作区收一次。
        var workArea = SystemParameters.WorkArea.Height;
        if (workArea > 0 && Height > workArea - 16)
        {
            MinHeight = Math.Min(MinHeight, workArea - 16);
            Height = workArea - 16;
        }

        _recorders =
        [
            new(HotkeyToggleBox, HotkeyToggleOverlay, HotkeyToggleOverlayText, HotkeyToggleKeys, HotkeyToggleClear),
            new(HotkeyRetranslateBox, HotkeyRetranslateOverlay, HotkeyRetranslateOverlayText, HotkeyRetranslateKeys, HotkeyRetranslateClear),
            new(HotkeySettingsBox, HotkeySettingsOverlay, HotkeySettingsOverlayText, HotkeySettingsKeys, HotkeySettingsClear),
            new(HotkeyBarBox, HotkeyBarOverlay, HotkeyBarOverlayText, HotkeyBarKeys, HotkeyBarClear),
            new(HotkeyLockBox, HotkeyLockOverlay, HotkeyLockOverlayText, HotkeyLockKeys, HotkeyLockClear),
        ];

        LoadFromSettings();
        _loading = false;

        // 导航
        foreach (var nav in NavItems())
        {
            var target = nav;
            nav.Checked += (_, _) => ShowPage(target);
        }

        // 引擎二选一
        EngineOllama.Checked += (_, _) => UpdateEnginePanels();
        EngineDeepSeek.Checked += (_, _) => UpdateEnginePanels();

        // 外观：所有会影响观感的输入都即时重画预览
        AdaptiveCheck.Checked += (_, _) => OnLookChanged();
        AdaptiveCheck.Unchecked += (_, _) => OnLookChanged();
        OutlineCheck.Checked += (_, _) => OnLookChanged();
        OutlineCheck.Unchecked += (_, _) => OnLookChanged();

        foreach (var step in new[]
                 {
                     GapStep, OverflowStep, MaxLinesStep, RadiusStep, FontSizeStep, OpacityStep,
                 })
        {
            step.ValueChanged += (_, _) => OnLookChanged();
        }

        foreach (var box in new[] { TextColorBox, BackColorBox })
        {
            box.TextChanged += (_, _) => OnLookChanged();
        }

        foreach (var weight in new[] { WeightNormal, WeightMedium, WeightSemiBold, WeightBold })
        {
            weight.Checked += (_, _) => OnLookChanged();
        }

        // ComboBox 没有 TextChanged，但它编辑框里的那个 TextBox 会把事件冒泡上来。
        // 光听 SelectionChanged 会漏掉手输的字体名。
        FontCombo.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => OnLookChanged()));
        FontCombo.SelectionChanged += (_, _) => OnLookChanged();

        WireLiveApply();

        OkButton.Click += (_, _) => Close();

        // 开机自启要写注册表，不能每敲一个字符写一次 —— 只在关窗时落一次。
        // 挂在 Closed 而不是「完成」按钮上：现在改动是即时生效的，
        // 用户点右上角 X 关窗同样算数，注册表也得跟着走。
        Closed += (_, _) =>
        {
            ApplyToSettings();
            AutoStartWriter(_settings.StartWithWindows);
        };

        // 页面动作都在它们作用的那一处（原来挤在页脚一个随页面换字的按钮上）。
        TestConnectionButton.Click += async (_, _) => await (LastConnectionTest = TestConnectionAsync());
        RestoreLookButton.Click += (_, _) => RestoreLookDefaults();
        RestoreBarButton.Click += (_, _) => RestoreBarDefaults();
        OpenLogFolderButton.Click += (_, _) => OpenLogFolder();
        ClearCacheButton.Click += (_, _) => ClearCache();
        DiagnoseButton.Click += (_, _) => RunDiagnostics();

        // 模式提示条上的「切换到…」：直接拨常规页那两张卡，走的是同一条 OnDisplayModeChanged。
        SwitchToOverlayButton.Click += (_, _) => ModeOverlay.IsChecked = true;
        SwitchToBarButton.Click += (_, _) => ModeBar.IsChecked = true;
        ManageArchiveButton.Click += (_, _) => Navigate(SettingsPage.Diagnostics);

        // 只列本机真的装了的字体：列一个装不上的名字，选了之后会静默回退，
        // 看上去像是设置没生效。
        FontCombo.ItemsSource = FontCatalog.Installed;

        // 五个框都是录制器：按键由 PreviewKeyDown 接管，录完当场重新注册。
        // LostFocus 那一条留着兜底 —— 万一有哪条路径改了文本却没走到录制逻辑，失焦时仍会补注册一次。
        foreach (var recorder in _recorders)
        {
            var box = recorder.Box;
            box.PreviewKeyDown += OnHotkeyPreviewKeyDown;
            // 用 IsKeyboardFocusWithinChanged 而不是 Got/LostKeyboardFocus：
            // 这个通知一定带着已经生效的新值，不必去猜焦点属性此刻更新到哪一步了。
            box.IsKeyboardFocusWithinChanged += OnHotkeyFocusChanged;
            box.LostFocus += (_, _) => RefreshHotkeys();
            box.MouseEnter += (_, _) => UpdateHotkeyAffordance();
            box.MouseLeave += (_, _) => UpdateHotkeyAffordance();
            // × 与 Esc 走同一条路：清空 = 明确表示不要这个绑定（空值是合法状态，不注册）。
            recorder.Clear.Click += (_, _) => CommitHotkey(box, string.Empty);
        }

        DeepSeekNoticeButton.Click += (_, _) =>
        {
            _settings.DeepSeekNoticeAcknowledged = true;
            UpdateDeepSeekNotice();
        };

        // 两个按钮都只改 TextBox 的文本，写回配置仍旧由 TextChanged → OnAnyChanged 那条
        // 统一路径完成。另起一条保存逻辑迟早会和主路径走岔。
        ResetPromptButton.Click += (_, _) =>
        {
            SystemPromptBox.Text = Prompts.DefaultTemplate;
            SystemPromptBox.CaretIndex = 0;
            SystemPromptBox.Focus();
            SetFootnote("已还原内置提示词", true);
        };

        InsertPlaceholderButton.Click += (_, _) => InsertLanguagePlaceholder();

        ClearUsageButton.Click += (_, _) => ClearUsage();

        LogPathText.Text = Log.Path;
        RefreshUsage();
        Loaded += (_, _) => RefreshStatusCardAsync();

        // Discord 连没连上是后台循环里的事，开着窗时每秒看一眼（只读一个枚举）。没 Show 过的窗口不会走到 Loaded。
        Loaded += (_, _) =>
        {
            _discordStatusTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _discordStatusTimer.Tick += (_, _) => UpdateDiscordStatus();
            _discordStatusTimer.Start();
        };
        Closed += (_, _) => _discordStatusTimer?.Stop();

        // 开窗时的页由代码定，不再依赖 XAML 默认值与 ShowPage 里那张表「恰好逐字一致」。
        ShowPage(NavGeneral);
    }

    /// <summary>当前停在哪一页。宿主关窗后读它，下次从托盘 / 热键打开时回到这里。</summary>
    public SettingsPage CurrentPage { get; private set; } = SettingsPage.General;

    /// <summary>切到某一页（深链接）。已经在那一页时也重走一遍 ShowPage，让计数之类刷新。</summary>
    public void Navigate(SettingsPage page)
    {
        var nav = NavFor(page);
        if (nav.IsChecked == true) ShowPage(nav);
        else nav.IsChecked = true;
    }

    // ==================== 载入 / 保存 ====================

    private void LoadFromSettings()
    {
        if (_settings.Engine == TranslationEngine.DeepSeek) EngineDeepSeek.IsChecked = true;
        else EngineOllama.IsChecked = true;

        OllamaUrlBox.Text = _settings.OllamaBaseUrl;
        OllamaModelCombo.Text = _settings.OllamaModel;
        DeepSeekModelBox.Text = _settings.DeepSeekModel;
        ApiKeyBox.Password = _settings.GetDeepSeekApiKey();

        if (_settings.TargetLanguage.Contains('繁')) LangTraditional.IsChecked = true;
        else LangSimplified.IsChecked = true;

        // 开关关着时框里也预填内置模板：用户打开开关时该看到一份可以直接改的底稿，
        // 而不是一片空白 —— 从空白起手多半会漏掉「铁律」那几条，
        // 而漏掉的后果（整首错位）不会当场暴露。
        var prompt = _settings.SystemPrompt;
        SystemPromptCustomCheck.IsChecked = prompt.Length > 0;
        SystemPromptBox.Text = prompt.Length > 0 ? prompt : Prompts.DefaultTemplate;

        AdaptiveCheck.IsChecked = _settings.Adaptive;
        LoadLookFields(_settings);

        EnabledCheck.IsChecked = _settings.Enabled;
        MouseHookCheck.IsChecked = _settings.UseMouseHook;
        AutoStartCheck.IsChecked = _settings.StartWithWindows;
        PrewarmCheck.IsChecked = _settings.PrewarmFromLrcLib;

        DiscordCheck.IsChecked = _settings.DiscordPresence;
        DiscordLyricCheck.IsChecked = _settings.DiscordShowLyric;
        DiscordCoverCheck.IsChecked = _settings.DiscordShowCover;
        DiscordIdBox.Text = _settings.DiscordClientId;
        UpdateDiscordRows();

        HotkeyToggleBox.Text = _settings.HotkeyToggleOverlay;
        HotkeyRetranslateBox.Text = _settings.HotkeyRetranslate;
        HotkeySettingsBox.Text = _settings.HotkeyOpenSettings;
        HotkeyBarBox.Text = _settings.HotkeyToggleBar;
        HotkeyLockBox.Text = _settings.HotkeyLockBar;

        LoadBarFields();

        LogEnabledCheck.IsChecked = _settings.LogEnabled;
        PriceInStep.Value = _settings.PriceInputPerMillion;
        PriceOutStep.Value = _settings.PriceOutputPerMillion;

        UpdateEnginePanels();
        UpdateSystemPromptPanel();
        UpdateHotkeyAffordance();
        UpdateManualState();
        UpdatePreview();
        UpdateModeAwareness();
    }

    /// <summary>只填外观那一组字段 —— 「恢复默认」也走这里，传一份全新的 AppSettings 即可。</summary>
    private void LoadLookFields(AppSettings source)
    {
        FontSizeStep.Value = source.FontSize;
        OpacityStep.Value = source.BackgroundOpacity;
        RadiusStep.Value = source.CornerRadius;
        GapStep.Value = source.Gap;
        OverflowStep.Value = source.OverflowLimit;
        MaxLinesStep.Value = source.MaxLines;

        TextColorBox.Text = source.TextColor;
        BackColorBox.Text = source.BackgroundColor;

        // 配置里存的是字体族名（KaiTi），界面上给中文名（楷体）。
        FontCombo.Text = FontCatalog.ToDisplay(source.FontFamily);
        SelectWeight(source.FontWeight);
        OutlineCheck.IsChecked = source.TextOutline;
    }

    private void SelectWeight(string weight)
    {
        switch (weight)
        {
            case "Bold": WeightBold.IsChecked = true; break;
            case "SemiBold": WeightSemiBold.IsChecked = true; break;
            case "Medium": WeightMedium.IsChecked = true; break;
            default: WeightNormal.IsChecked = true; break;
        }
    }

    private string CurrentWeight()
    {
        if (WeightBold.IsChecked == true) return "Bold";
        if (WeightSemiBold.IsChecked == true) return "SemiBold";
        if (WeightMedium.IsChecked == true) return "Medium";
        return "Normal";
    }

    /// <summary>
    /// 把界面上的提示词折算成要存的值。空串是一个明确的取值：表示"用内置模板"。
    ///
    /// 有意**不 Trim**：提示词的首尾空白与缩进是内容的一部分，替用户抹掉等于改了他写的东西。
    ///
    /// 两种情形折回空串：
    /// · 开着但通篇空白 —— 真送一条空 system 消息出去，模型不会按 JSON 协议回话，
    ///   表现成"翻译永远失败"，而用户只会觉得是程序坏了，不会联想到这个框。
    /// · 开着但和内置模板一字不差 —— "打开开关看了一眼又没改"不该平白产生一份自定义提示词；
    ///   Core 侧据此算缓存键，多出这一份等于把已有译文全部作废。
    /// </summary>
    private string CurrentSystemPrompt()
    {
        if (SystemPromptCustomCheck.IsChecked != true) return string.Empty;

        var text = SystemPromptBox.Text;
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        if (string.Equals(text, Prompts.DefaultTemplate, StringComparison.Ordinal)) return string.Empty;

        return text;
    }

    /// <summary>
    /// 把界面上的值写回配置对象。**只动内存**，不碰注册表也不落盘 ——
    /// 所以它可以在每一次改动时都调一遍，这正是"改动即时生效"的实现方式：
    /// 控制器持有的是同一个 AppSettings 实例，渲染层每帧读它。
    /// </summary>
    private void ApplyToSettings()
    {
        _settings.Engine = EngineDeepSeek.IsChecked == true
            ? TranslationEngine.DeepSeek
            : TranslationEngine.Ollama;

        _settings.TargetLanguage = LangTraditional.IsChecked == true ? "繁體中文" : "简体中文";
        _settings.OllamaBaseUrl = OllamaUrlBox.Text.Trim();
        _settings.OllamaModel = OllamaModelCombo.Text.Trim();
        _settings.DeepSeekModel = DeepSeekModelBox.Text.Trim();
        _settings.SetDeepSeekApiKey(ApiKeyBox.Password);
        _settings.SystemPrompt = CurrentSystemPrompt();

        _settings.Adaptive = AdaptiveCheck.IsChecked == true;
        _settings.FontSize = FontSizeStep.Value;
        _settings.TextColor = TextColorBox.Text.Trim();
        _settings.BackgroundColor = BackColorBox.Text.Trim();
        _settings.BackgroundOpacity = OpacityStep.Value;
        _settings.CornerRadius = RadiusStep.Value;
        _settings.FontFamily = FontCatalog.ToFamily(FontCombo.Text);
        _settings.FontWeight = CurrentWeight();
        _settings.TextOutline = OutlineCheck.IsChecked == true;
        _settings.Gap = GapStep.Value;
        _settings.OverflowLimit = OverflowStep.Value;
        _settings.MaxLines = (int)MaxLinesStep.Value;

        _settings.Enabled = EnabledCheck.IsChecked == true;
        _settings.UseMouseHook = MouseHookCheck.IsChecked == true;
        _settings.StartWithWindows = AutoStartCheck.IsChecked == true;
        _settings.PrewarmFromLrcLib = PrewarmCheck.IsChecked == true;

        _settings.DiscordPresence = DiscordCheck.IsChecked == true;
        _settings.DiscordShowLyric = DiscordLyricCheck.IsChecked == true;
        _settings.DiscordShowCover = DiscordCoverCheck.IsChecked == true;
        _settings.DiscordClientId = DiscordIdBox.Text.Trim();

        _settings.HotkeyToggleOverlay = HotkeyToggleBox.Text.Trim();
        _settings.HotkeyRetranslate = HotkeyRetranslateBox.Text.Trim();
        _settings.HotkeyOpenSettings = HotkeySettingsBox.Text.Trim();
        _settings.HotkeyToggleBar = HotkeyBarBox.Text.Trim();
        _settings.HotkeyLockBar = HotkeyLockBox.Text.Trim();

        ApplyBarFields();

        _settings.LogEnabled = LogEnabledCheck.IsChecked == true;
        _settings.PriceInputPerMillion = PriceInStep.Value;
        _settings.PriceOutputPerMillion = PriceOutStep.Value;

        // 日志开关即时生效：等到关窗才应用的话，用户刚关掉日志、
        // 却看着日志文件继续在长，会以为开关是坏的。
        Log.SetEnabled(_settings.LogEnabled);
    }

    /// <summary>
    /// 每次改动都调。<see cref="_loading"/> 期间不调 —— 那时界面正在被配置填充，
    /// 反过来写回去只会把刚读出来的值原样写一遍，白费而且容易掩盖真正的变更。
    /// </summary>
    private void OnAnyChanged()
    {
        if (_loading) return;

        ApplyToSettings();
        _refreshBarStyle?.Invoke();
    }

    /// <summary>
    /// 把所有输入控件的变更都接到 <see cref="OnAnyChanged"/> 上。
    ///
    /// 叠加层页那几个控件另有 OnLookChanged（还要重画预览），在那条路径里再调一次即可，
    /// 这里只补上其余页面的。
    /// </summary>
    private void WireLiveApply()
    {
        foreach (var toggle in new[]
                 {
                     EnabledCheck, MouseHookCheck, AutoStartCheck, PrewarmCheck, LogEnabledCheck,
                     DiscordCheck, DiscordLyricCheck, DiscordCoverCheck,
                 })
        {
            toggle.Checked += (_, _) => OnAnyChanged();
            toggle.Unchecked += (_, _) => OnAnyChanged();
        }

        // 总开关关着时下面三行整组禁用（只设 IsEnabled，行自己会压暗一次）。
        DiscordCheck.Checked += (_, _) => UpdateDiscordRows();
        DiscordCheck.Unchecked += (_, _) => UpdateDiscordRows();

        // 应用 ID 改完离开输入框才生效：每敲一个数字就拿半截 ID 去握手一次（被拒、记一行日志），没有意义。
        DiscordIdBox.LostKeyboardFocus += (_, _) => OnAnyChanged();
        DiscordIdBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) OnAnyChanged();
        };

        foreach (var radio in new[] { EngineOllama, EngineDeepSeek, LangSimplified, LangTraditional })
        {
            radio.Checked += (_, _) => OnAnyChanged();
        }

        foreach (var box in new[]
                 {
                     OllamaUrlBox, DeepSeekModelBox, SystemPromptBox,
                     HotkeyToggleBox, HotkeyRetranslateBox, HotkeySettingsBox,
                     HotkeyBarBox, HotkeyLockBox,
                 })
        {
            box.TextChanged += (_, _) => OnAnyChanged();
        }

        // 状态卡上「引擎 · 模型」那一行是同步就知道的，跟着改（不探 Apple Music，那一半只在开窗时做）。
        foreach (var box in new[] { OllamaUrlBox, DeepSeekModelBox })
        {
            box.TextChanged += (_, _) => UpdateStatusDetail();
        }

        // 歌词条：模式二选一要重建窗口，走单独的处理器；其余都是普通的即时生效。
        ModeOverlay.Checked += (_, _) => OnDisplayModeChanged();
        ModeBar.Checked += (_, _) => OnDisplayModeChanged();

        // BarSeedTimelineCheck 原来漏在这张表外面：单独拨它不会写回，要等别的控件触发或关窗。
        foreach (var toggle in new[]
                 {
                     BarOfflineCheck, BarLockCheck, BarAutoHideCheck, BarHoverCheck,
                     BarSpectrumCheck, BarCustodyCheck, BarSeedTimelineCheck, BarChorusGlowCheck,
                     BarRomajiCheck, BarInstrumentalCheck, ReadAppleCacheCheck, AppleTimingCheck, LearnStructureCheck,
                 })
        {
            toggle.Checked += (_, _) => OnAnyChanged();
            toggle.Unchecked += (_, _) => OnAnyChanged();
        }

        // 「用段落标注里的时刻补时间轴」依赖「读取 Apple Music 的段落标注」：后者关着时前者不生效，整行禁用。
        ReadAppleCacheCheck.Checked += (_, _) => UpdateAppleTimingRow();
        ReadAppleCacheCheck.Unchecked += (_, _) => UpdateAppleTimingRow();

        // 频谱样式：即时生效（窗口每拍按签名重应用），这里只多一件事 —— 刷新说明文字与预览。
        BarSpectrumCheck.Checked += (_, _) => UpdateSpectrumStylePanel();
        BarSpectrumCheck.Unchecked += (_, _) => UpdateSpectrumStylePanel();
        foreach (var segment in SpectrumStyleSegments())
        {
            segment.Checked += (_, _) =>
            {
                UpdateSpectrumStylePanel();
                OnAnyChanged();
            };
        }

        // 背景档位要单独走：换到/换离亚克力得重建窗口壳，跟模式二选一是一回事。
        foreach (var segment in new[] { BackdropCover, BackdropAcrylic, BackdropSolid })
        {
            segment.Checked += (_, _) => OnBackdropChanged();
        }

        foreach (var step in new[] { BarFontStep, BarRadiusStep, BarOpacityStep, BarOffsetStep })
        {
            step.ValueChanged += (_, _) => OnAnyChanged();
        }

        foreach (var step in new[] { BarFontStep, BarRadiusStep, BarOpacityStep })
        {
            step.ValueChanged += (_, _) => UpdateBarPreview();
        }

        ClearArchiveButton.Click += (_, _) => ClearArchive();

        // 提示词开关不能混进上面那组：它除了写回配置，还要切编辑区的显隐。
        SystemPromptCustomCheck.Checked += (_, _) => OnSystemPromptToggled();
        SystemPromptCustomCheck.Unchecked += (_, _) => OnSystemPromptToggled();

        foreach (var step in new[] { PriceInStep, PriceOutStep })
        {
            step.ValueChanged += (_, _) =>
            {
                OnAnyChanged();
                // 原来改了单价不会重算金额，要等清零或下次开窗。用量已经在内存里，只重算一遍文字。
                RenderUsage();
            };
        }

        OllamaModelCombo.AddHandler(
            TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) =>
            {
                OnAnyChanged();
                UpdateStatusDetail();
            }));
        ApiKeyBox.PasswordChanged += (_, _) => OnAnyChanged();
    }

    // ==================== 导航 ====================

    private RadioButton[] NavItems() => [NavGeneral, NavEngine, NavLook, NavBar, NavBehavior, NavDiag];

    private RadioButton NavFor(SettingsPage page) => page switch
    {
        SettingsPage.Translation => NavEngine,
        SettingsPage.Overlay => NavLook,
        SettingsPage.Bar => NavBar,
        SettingsPage.Hotkeys => NavBehavior,
        SettingsPage.Diagnostics => NavDiag,
        _ => NavGeneral,
    };

    private void ShowPage(RadioButton nav)
    {
        PageGeneral.Visibility = Collapse(nav == NavGeneral);
        PageEngine.Visibility = Collapse(nav == NavEngine);
        PageLook.Visibility = Collapse(nav == NavLook);
        PageBar.Visibility = Collapse(nav == NavBar);
        PageBehavior.Visibility = Collapse(nav == NavBehavior);
        PageDiag.Visibility = Collapse(nav == NavDiag);

        (PageTitleText.Text, PageSubtitleText.Text, CurrentPage) = nav switch
        {
            _ when nav == NavEngine =>
                ("翻译", "整首歌一次送翻，逐行严格对应，结果永久缓存", SettingsPage.Translation),
            _ when nav == NavLook =>
                ("叠加层", "译文贴在 Apple Music 歌词下方时的样子", SettingsPage.Overlay),
            _ when nav == NavBar =>
                ("歌词条", "常驻置顶的独立小窗，Apple Music 收起来之后也能接着看词", SettingsPage.Bar),
            _ when nav == NavBehavior =>
                ("快捷键", "给常用操作绑一组全局组合键，挑不和别的程序冲突的", SettingsPage.Hotkeys),
            _ when nav == NavDiag =>
                ("诊断与数据", "Apple Music 更新之后先来这里；缓存、档案、用量与日志也在这里管", SettingsPage.Diagnostics),
            _ =>
                ("常规", "先选译文怎么出现，细节在各自的页里调", SettingsPage.General),
        };

        RestoreLookButton.Visibility = Collapse(nav == NavLook);
        RestoreBarButton.Visibility = Collapse(nav == NavBar);

        // 两页上都有「已存档 N 首」。只在切过去时读一次库，不是每次开窗都读。
        if (nav == NavBar || nav == NavDiag) RefreshStorageCounts();

        SetFootnote("改动即时生效", null);
    }

    private static Visibility Collapse(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 叠加层 / 歌词条两页只有一页此刻生效：生效的那一页在导航上挂「使用中」，
    /// 不生效的那一页顶上给一条说明和一个切换按钮。**不把整页压灰** ——
    /// 用户可能就是想先调好再切过去。
    /// </summary>
    private void UpdateModeAwareness()
    {
        var bar = ModeBar.IsChecked == true;
        NavBadge.SetText(NavLook, bar ? null : "使用中");
        NavBadge.SetText(NavBar, bar ? "使用中" : null);
        LookModeBanner.Visibility = Collapse(bar);
        BarModeBanner.Visibility = Collapse(!bar);
    }

    // ==================== 翻译页 ====================

    private void UpdateEnginePanels()
    {
        if (OllamaPanel is null || DeepSeekPanel is null || DeepSeekNotice is null) return;

        var isDeepSeek = EngineDeepSeek.IsChecked == true;
        OllamaPanel.Visibility = Collapse(!isDeepSeek);
        DeepSeekPanel.Visibility = Collapse(isDeepSeek);

        // 提示块就挂在 DeepSeekPanel 里面，"当前不是 DeepSeek"这一维由父面板折叠掉，
        // 这里只管"确认过就永久收起"。两边各管一维，互不覆盖。
        UpdateDeepSeekNotice();

        // 上一次测试的结果说的是另一个引擎，换了就收起来，免得「连接正常」挂在一个没测过的引擎下面。
        ResetConnectionResult();
        UpdateStatusDetail();
    }

    /// <summary>
    /// 数据外流提示只在用户点过「知道了」之前出现。
    /// 收起之后由 API Key 下面那行说明接手说同一件事 —— 不再打扰，但也没抹掉。
    /// 两者互斥：同时摆着是在用两种语气重复同一句话，读起来像没写完。
    /// </summary>
    private void UpdateDeepSeekNotice()
    {
        var acknowledged = _settings.DeepSeekNoticeAcknowledged;
        DeepSeekNotice.Visibility = Collapse(!acknowledged);
        DeepSeekQuietHint.Visibility = Collapse(acknowledged);
    }

    /// <summary>
    /// 开关切换要做两件事：切编辑区的显隐，以及把新取值写回配置。
    /// <see cref="CurrentSystemPrompt"/> 读的是开关本身，和面板可见性无关，
    /// 所以两者先后无所谓 —— 要紧的是别只做一件。
    /// </summary>
    private void OnSystemPromptToggled()
    {
        UpdateSystemPromptPanel();
        OnAnyChanged();
    }

    private void UpdateSystemPromptPanel()
    {
        if (SystemPromptPanel is null) return;

        var custom = SystemPromptCustomCheck.IsChecked == true;
        SystemPromptPanel.Visibility = Collapse(custom);

        // 面板一折叠这两个按钮就点不到了，下面两行眼下是冗余的。留着是因为
        // 叠加层页那块"自适应接管"用的是压暗而非隐藏，将来这里若照那个样子改，
        // 少了这两行按钮就会变成可点却无处生效。
        ResetPromptButton.IsEnabled = custom;
        InsertPlaceholderButton.IsEnabled = custom;
    }

    /// <summary>
    /// 在光标处插入译文语言占位符。
    ///
    /// 用 SelectedText 赋值而不是自己拼字符串：它会连带替换掉当前选区，
    /// 行为和用户自己敲字完全一致，也省掉一次全文重写（那会把撤销栈冲干净）。
    /// 插完把光标落到插入内容之后 —— 留在原处的话，连按两次会得到反着的顺序。
    /// </summary>
    private void InsertLanguagePlaceholder()
    {
        var at = SystemPromptBox.SelectionStart;
        SystemPromptBox.SelectedText = Prompts.LanguagePlaceholder;
        SystemPromptBox.CaretIndex = at + Prompts.LanguagePlaceholder.Length;
        SystemPromptBox.Focus();
    }

    /// <summary>
    /// 第几次测试连接。换引擎时自增（<see cref="ResetConnectionResult"/>），正在跑的那次回来时发现
    /// 代号对不上就丢掉结果 —— 胶囊只有一个、两个引擎共用：Ollama 地址不通要等满 15 秒，
    /// 这期间切到 DeepSeek 的话，「Ollama 未响应」会冒在 DeepSeek 面板下面。
    /// </summary>
    private int _connectionTestGen;

    /// <summary>正在跑的那次测试。换引擎时顺手取消，不让一个已经没人看的请求再挂 15 秒。</summary>
    private CancellationTokenSource? _connectionTestCts;

    /// <summary>测试后端连通性。Ollama 顺便把已安装的模型拉进下拉框。结果以胶囊显示在按钮那一行。</summary>
    /// <summary>「测试连接」等 DeepSeek 首字的时限。正常几秒内就到；比翻译时的 45 秒短，是因为用户在盯着这个按钮。</summary>
    private const int DeepSeekProbeSeconds = 20;

    private async Task TestConnectionAsync()
    {
        var gen = ++_connectionTestGen;
        TestConnectionButton.IsEnabled = false;
        ShowConnectionResult("正在测试…", null);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _connectionTestCts = cts;

        try
        {

            if (EngineDeepSeek.IsChecked == true)
            {
                var key = ApiKeyBox.Password;
                if (string.IsNullOrWhiteSpace(key))
                {
                    ShowConnectionResult("请先填写 API Key", false);
                    return;
                }

                using var deepSeek = new DeepSeekTranslator(
                    key, DeepSeekModelBox.Text.Trim(), _settings.DeepSeekBaseUrl);

                var ok = await deepSeek.IsAvailableAsync(cts.Token);
                if (gen != _connectionTestGen) return;   // 测的是换掉之前那个引擎，结果不显示
                if (!ok)
                {
                    ShowConnectionResult("DeepSeek 连接失败，检查 Key 与网络", false);
                    return;
                }

                // 模型列表通了只说明 Key 与网络没问题。2026-10-01 DeepSeek 一个字都不生成的那段时间，
                // 这里原来照样报「连接正常」，用户据此以为是本程序坏了。再让它真生成一个字（个位数 token）。
                ShowConnectionResult("Key 有效，正在让模型生成一个字…", null);
                cts.CancelAfter(TimeSpan.FromSeconds(DeepSeekProbeSeconds + 10));
                var probe = await deepSeek.ProbeGenerationAsync(TimeSpan.FromSeconds(DeepSeekProbeSeconds), cts.Token);
                if (gen != _connectionTestGen) return;
                switch (probe.Outcome)
                {
                    case GenerationProbeOutcome.Generated:
                        ShowConnectionResult($"DeepSeek 连接正常（首字 {probe.ElapsedMs / 1000.0:0.0} 秒）", true);
                        break;
                    case GenerationProbeOutcome.NoGeneration:
                        ShowConnectionResult(
                            $"DeepSeek 接受了请求，但 {DeepSeekProbeSeconds} 秒内没有开始生成 —— 服务端可能繁忙，可先换回本机 Ollama",
                            false);
                        break;
                    default:
                        ShowConnectionResult($"DeepSeek 拒绝了请求（HTTP {probe.StatusCode?.ToString() ?? "?"}），检查余额与 Key", false);
                        break;
                }
            }
            else
            {
                using var ollama = new OllamaTranslator(OllamaUrlBox.Text.Trim(), OllamaModelCombo.Text.Trim());
                var available = await ollama.IsAvailableAsync(cts.Token);
                if (gen != _connectionTestGen) return;
                if (!available)
                {
                    ShowConnectionResult("Ollama 未响应，确认它正在运行", false);
                    return;
                }

                var models = await ollama.ListModelsAsync(cts.Token);
                if (gen != _connectionTestGen) return;

                // 拉列表不该顺手改掉用户填的值 —— 先记下再还原。
                var typed = OllamaModelCombo.Text;
                OllamaModelCombo.ItemsSource = models;
                OllamaModelCombo.Text = typed;

                ShowConnectionResult($"连接正常，发现 {models.Count} 个模型", true);
            }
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

    /// <summary>最近一次测试连接的任务。测试用：换引擎之后等它跑完，再看胶囊有没有冒出来。</summary>
    internal Task? LastConnectionTest { get; private set; }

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
        ConnectionHint.Text = EngineDeepSeek.IsChecked == true
            ? "用上面的 Key 与模型发一次试探请求，确认 Key 与网络可用。"
            : "确认 Ollama 正在运行；连上之后会顺便读出已装的模型。";
    }

    // ==================== 叠加层页 ====================

    private void OnLookChanged()
    {
        if (_loading) return;
        UpdateManualState();
        UpdatePreview();
        ApplyToSettings();
    }

    private void UpdateManualState()
    {
        var adaptive = AdaptiveCheck.IsChecked == true;

        // 自适应接管时整块禁用、压暗而不是藏起来 —— 值仍然看得见，只是不归你管了。
        // **只设 IsEnabled，不要再给这块设 Opacity**：IsEnabled 会继承给里面每一个 SettingRow，
        // 而 SettingRow 模板禁用时自己就压到 0.45（Theme.xaml）。原来这里再乘一个 0.45，
        // 实际只剩约 0.20，离屏量出来「15 px」对白底 1.31:1、「#FFFFFFFF」1.19:1 —— 值根本读不出来。
        ManualBlock.IsEnabled = !adaptive;
        ManualNote.Visibility = Collapse(adaptive);
    }

    /// <summary>
    /// 预览走的是渲染层同一个 <see cref="AdaptiveStyle.Compute"/>，只是喂了一份合成快照。
    /// 自己另写一套推算逻辑，预览迟早会和真机对不上。
    /// </summary>
    private void UpdatePreview()
    {
        var probe = SnapshotCurrentLook();
        var style = AdaptiveStyle.Compute(probe, PreviewSnapshot, PreviewBackdrop);

        PreviewText.FontSize = style.FontSize;
        PreviewText.FontFamily = ResolveFontFamily(probe.FontFamily);
        PreviewText.FontWeight = ResolveFontWeight(probe.FontWeight);
        PreviewText.Foreground = new SolidColorBrush(style.TextColor);
        PreviewText.LineHeight = style.FontSize * 1.45;

        // 和渲染层同一套描边实现（反色柔光），预览才不会骗人。
        PreviewText.Effect = style.NeedsStroke
            ? new DropShadowEffect
            {
                Color = style.TextColor.R > 128 ? Colors.Black : Colors.White,
                ShadowDepth = 0,
                BlurRadius = 4,
                Opacity = 0.9,
            }
            : null;

        PreviewBack.Background = new SolidColorBrush(style.BackgroundColor)
        {
            Opacity = style.BackgroundOpacity,
        };
        PreviewBack.CornerRadius = new CornerRadius(Math.Max(0, style.CornerRadius));
        PreviewGap.Height = Math.Clamp(probe.Gap, 0, 24);

        TextColorChip.Background = new SolidColorBrush(
            AdaptiveStyle.ParseColor(TextColorBox.Text.Trim(), Colors.White));
        BackColorChip.Background = new SolidColorBrush(
            AdaptiveStyle.ParseColor(BackColorBox.Text.Trim(), Colors.Black));

        PreviewNote.Text = probe.Adaptive
            ? $"当前排版下自适应算出：字号 {style.FontSize:0.#}px，底色浓度 {style.BackgroundOpacity:0.00}"
              + (style.NeedsStroke ? "，对比度不足已加描边" : string.Empty)
            : $"手动：字号 {style.FontSize:0.#}px，底色浓度 {style.BackgroundOpacity:0.00}";
    }

    /// <summary>把界面上当前填的值凑成一份临时设置，专供预览计算，不碰真正的 _settings。</summary>
    private AppSettings SnapshotCurrentLook() => new()
    {
        Adaptive = AdaptiveCheck.IsChecked == true,
        FontSize = FontSizeStep.Value,
        TextColor = TextColorBox.Text.Trim(),
        BackgroundColor = BackColorBox.Text.Trim(),
        BackgroundOpacity = OpacityStep.Value,
        CornerRadius = RadiusStep.Value,
        FontFamily = FontCatalog.ToFamily(FontCombo.Text),
        FontWeight = CurrentWeight(),
        TextOutline = OutlineCheck.IsChecked == true,
        Gap = GapStep.Value,
        OverflowLimit = OverflowStep.Value,
        MaxLines = (int)MaxLinesStep.Value,
    };

    /// <summary>
    /// 叠加层恢复默认。
    ///
    /// 原来靠「控件赋值顺带触发的事件」写回配置和刷新预览 —— 可 Stepper 的程序赋值
    /// 不触发 ValueChanged，于是只有数值项与默认不同时，界面上数字回到了默认，
    /// 配置和预览却纹丝不动，要等下一次改动或关窗。现在批量填完后显式写回一次。
    /// </summary>
    private void RestoreLookDefaults()
    {
        var defaults = new AppSettings();

        _loading = true;
        try
        {
            AdaptiveCheck.IsChecked = defaults.Adaptive;
            LoadLookFields(defaults);
        }
        finally
        {
            _loading = false;
        }

        UpdateManualState();
        UpdatePreview();
        ApplyToSettings();
        SetFootnote("叠加层外观已恢复默认", true);
    }

    private static FontWeight ResolveFontWeight(string name) => name switch
    {
        "Bold" => FontWeights.Bold,
        "SemiBold" => FontWeights.SemiBold,
        "Medium" => FontWeights.Medium,
        _ => FontWeights.Normal,
    };

    private static FontFamily ResolveFontFamily(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return new FontFamily("Microsoft YaHei UI");

        try
        {
            return new FontFamily(name);
        }
        catch (ArgumentException)
        {
            return new FontFamily("Microsoft YaHei UI");
        }
    }

    // ==================== 快捷键录制 ====================

    /// <summary>
    /// 录制一个组合键。五个框共用这一个处理器，用 sender 区分。
    /// </summary>
    private void OnHotkeyPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box) return;

        // Tab 放行，交给 WPF 正常切焦点 —— 吞掉的话键盘用户就困在这个框里出不去了。
        if (e.Key == Key.Tab) return;

        // 按住 Alt 时 WPF 把 e.Key 填成 Key.System，真实按键挪进了 SystemKey（F10 同理）。
        // 少了这一行，所有 Alt 组合永远录不进来 —— 看着像"这个键不支持"，其实是取错了地方。
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        // 中文输入法开着时按键会先被 IME 吃掉，e.Key 变成 ImeProcessed，
        // 原始键留在 ImeProcessedKey 里。这是简体中文用户的常态，不能不管。
        if (key == Key.ImeProcessed) key = e.ImeProcessedKey;

        // 到这里为止都算"录制器要处理的按键"，一律不让它继续冒泡去改文本或触发按钮。
        e.Handled = true;

        // Esc / Backspace / Delete = 明确表示不要这个绑定。空值是合法状态（不注册），
        // 不是"取消录制"。
        if (key is Key.Escape or Key.Back or Key.Delete)
        {
            CommitHotkey(box, string.Empty);
            return;
        }

        // 单独按下修饰键不算录完 —— 用户正按住 Ctrl 准备去够那个主键呢。
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
                or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            return;
        }

        uint modifiers = 0;
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) modifiers |= ModControl;
        if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0) modifiers |= ModAlt;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) modifiers |= ModShift;

        // Win 键必须单独问：WPF 的 Keyboard.Modifiers 只统计 Ctrl/Alt/Shift，
        // ModifierKeys.Windows 这一位它从来不置。
        if (Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin)) modifiers |= ModWin;

        // 显示文本必须由 HotkeyManager.Format 生成：它和 TryParse 是一对，
        // 自己拼字符串迟早会拼出一个 TryParse 认不出来的写法，热键就静默失效了。
        var text = HotkeyManager.Format(modifiers, (uint)KeyInterop.VirtualKeyFromKey(key));
        if (text.Length == 0)
        {
            // Format 认不出这个虚拟键。保持原绑定不动，只提示 —— 清空会让用户
            // 以为自己"按坏了"原来那个好好的绑定。
            HotkeyNote.Text = "这个键不支持作为全局快捷键，换一个试试。";
            HotkeyNote.Foreground = Brush("Amber");
            return;
        }

        CommitHotkey(box, text);
    }

    /// <summary>写入录制结果并立刻重新注册。注册失败的原因由 RefreshHotkeys 写到提示行上。</summary>
    private void CommitHotkey(TextBox box, string text)
    {
        // 赋值会触发 TextChanged → OnAnyChanged → ApplyToSettings，
        // 所以下面 RefreshHotkeys 读到的已经是新值。顺序不能反。
        box.Text = text;

        // 录完就退出录制态，让刚绑好的键显出来。框还留着焦点，
        // 想改就直接再按一组 —— PreviewKeyDown 照样收得到。
        _hotkeyRecording = null;

        UpdateHotkeyAffordance();
        RefreshHotkeys();
    }

    private void OnHotkeyFocusChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not TextBox box) return;

        if ((bool)e.NewValue) _hotkeyRecording = box;
        else if (ReferenceEquals(_hotkeyRecording, box)) _hotkeyRecording = null;

        UpdateHotkeyAffordance();
    }

    private void UpdateHotkeyAffordance()
    {
        foreach (var recorder in _recorders) UpdateHotkeyOverlay(recorder);
    }

    /// <summary>
    /// 录制框的三态：录制中（覆盖层盖住旧值，写「按下组合键…」）、未绑定（覆盖层占位）、
    /// 已绑定（覆盖层收起，露出 keycap 与 ×）。
    /// 有意不去改 TextBox.Text 来做提示 —— 那会经 TextChanged 把提示文字当成真值写进配置，
    /// 用户中途点走就留下一个假绑定。
    /// </summary>
    private void UpdateHotkeyOverlay(HotkeyRecorder recorder)
    {
        var box = recorder.Box;
        var recording = ReferenceEquals(_hotkeyRecording, box);
        var bound = box.Text.Length > 0;

        RenderKeycaps(recorder.Keys, bound && !recording ? box.Text : string.Empty);
        recorder.Clear.Visibility = Collapse(bound && !recording);

        if (recording)
        {
            recorder.Label.Text = "按下组合键…（Esc 清除）";
            recorder.Label.Foreground = Brush("Vermilion");
            recorder.Overlay.Visibility = Visibility.Visible;
            return;
        }

        recorder.Label.Text = box.IsMouseOver ? "点击后按下组合键" : "未设置";
        recorder.Label.Foreground = Brush("Tertiary");
        recorder.Overlay.Visibility = Collapse(!bound);
    }

    /// <summary>
    /// 把「Ctrl+Alt+L」画成一串 keycap。切分规则与 HotkeyManager.Tokenize 相同：
    /// 只有攒到内容之后的 '+' 才算分隔符，紧跟在分隔符后面的 '+' 是键本身（「Ctrl++」）。
    /// </summary>
    private void RenderKeycaps(StackPanel host, string text)
    {
        host.Children.Clear();
        if (text.Length == 0) return;

        var style = (Style)FindResource("Keycap");
        foreach (var token in SplitHotkey(text))
        {
            host.Children.Add(new Border
            {
                Style = style,
                Child = new TextBlock
                {
                    Text = token,
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brush("Ink"),
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                },
            });
        }
    }

    internal static IReadOnlyList<string> SplitHotkey(string text)
    {
        List<string> tokens = [];
        var buffer = new System.Text.StringBuilder();

        foreach (var c in text)
        {
            if (c == '+' && buffer.ToString().Trim().Length > 0)
            {
                tokens.Add(buffer.ToString().Trim());
                buffer.Clear();
                continue;
            }

            if (c == '+' || !char.IsWhiteSpace(c) || buffer.Length > 0) buffer.Append(c);
        }

        var tail = buffer.ToString().Trim();
        if (tail.Length > 0) tokens.Add(tail);
        return tokens;
    }

    /// <summary>重新注册快捷键，并把失败情况写到提示行上。</summary>
    private void RefreshHotkeys()
    {
        if (_loading || _reapplyHotkeys is null) return;

        var failures = _reapplyHotkeys();
        if (failures.Count == 0)
        {
            HotkeyNote.Text = HotkeyIdleNote;
            HotkeyNote.Foreground = Brush("Tertiary");
            return;
        }

        var names = failures.Select(f => $"{Describe(f.Key)}：{f.Value}");
        HotkeyNote.Text = "注册失败 —— " + string.Join("；", names);
        HotkeyNote.Foreground = Brush("Amber");
    }

    private static string Describe(HotkeyAction action) => action switch
    {
        HotkeyAction.ToggleOverlay => "切换译文显示",
        HotkeyAction.RetranslateCurrent => "重译当前曲",
        HotkeyAction.OpenSettings => "打开设置",
        HotkeyAction.ToggleBar => "切换歌词条 / 叠加",
        _ => "锁定歌词条",
    };

    // ==================== 歌词条页 ====================

    private void LoadBarFields()
    {
        ModeOverlay.IsChecked = _settings.DisplayMode == DisplayMode.Overlay;
        ModeBar.IsChecked = _settings.DisplayMode == DisplayMode.Bar;

        LoadBarLook(_settings);

        BarOffsetStep.Value = _settings.BarTimelineOffsetMs;
        BarOfflineCheck.IsChecked = _settings.BarOfflineLyrics;
        BarSeedTimelineCheck.IsChecked = _settings.SeedTimelineFromLrcLib;
        BarLockCheck.IsChecked = _settings.BarLocked;
        BarCustodyCheck.IsChecked = _settings.AppleMusicCustody;
        BarAutoHideCheck.IsChecked = _settings.BarAutoHideWhenPaused;
        BarHoverCheck.IsChecked = _settings.BarHoverControls;

        // 不在 LoadBarLook 里：它不是「看起来什么样」，恢复默认不该替用户把它打开或关掉。
        ReadAppleCacheCheck.IsChecked = _settings.ReadAppleLyricCache;

        // 同上。它决定离线时用不用 Apple 的时刻定位，不是外观。
        AppleTimingCheck.IsChecked = _settings.BarAppleLineTiming;
        UpdateAppleTimingRow();

        // 同上。它还关系到「读不读系统音频」，更不能被一个外观按钮顺手改掉。
        LearnStructureCheck.IsChecked = _settings.LearnSongStructure;

        UpdateBackdropPanel();
        UpdateSpectrumStylePanel();
    }

    /// <summary>
    /// 歌词条的「外观」那一组：背景、字号、圆角、不透明度、频谱开关与样式、副歌发光。
    /// 「恢复默认」也走这里 —— 它恢复的就是这一组，**不动**位置 / 锁定 / 离线 / 托管：
    /// 那几样是用户对这台机器的安排，不是「看起来什么样」。
    /// </summary>
    private void LoadBarLook(AppSettings source)
    {
        BackdropCover.IsChecked = source.BarBackdrop == BarBackdrop.CoverGradient;
        BackdropAcrylic.IsChecked = source.BarBackdrop == BarBackdrop.Acrylic;
        BackdropSolid.IsChecked = source.BarBackdrop == BarBackdrop.Solid;

        BarFontStep.Value = source.BarFontSize;
        BarRadiusStep.Value = source.BarCornerRadius;
        BarOpacityStep.Value = source.BarOpacity;

        BarSpectrumCheck.IsChecked = source.BarSpectrum;
        SpectrumSegment(source.BarSpectrumStyle).IsChecked = true;
        BarChorusGlowCheck.IsChecked = source.BarChorusGlow;
        BarRomajiCheck.IsChecked = source.BarRomaji;
        BarInstrumentalCheck.IsChecked = source.BarInstrumentalShow;
    }

    private void RestoreBarDefaults()
    {
        var defaults = new AppSettings();
        var backdropBefore = SelectedBackdrop();

        _loading = true;
        try
        {
            LoadBarLook(defaults);
        }
        finally
        {
            _loading = false;
        }

        ApplyToSettings();
        UpdateBackdropPanel();
        UpdateSpectrumStylePanel();
        _refreshBarStyle?.Invoke();

        // 换到 / 换离亚克力要重建窗口壳（见 OnBackdropChanged）；档位没变就不必惊动宿主。
        if (SelectedBackdrop() != backdropBefore) _applyDisplayMode?.Invoke();

        SetFootnote("歌词条外观已恢复默认", true);
    }

    private RadioButton[] SpectrumStyleSegments() =>
        [SpectrumHorizon, SpectrumMirror, SpectrumMatrix, SpectrumContour, SpectrumLegacy];

    private RadioButton SpectrumSegment(BarSpectrumStyle style) => style switch
    {
        BarSpectrumStyle.Mirror => SpectrumMirror,
        BarSpectrumStyle.Matrix => SpectrumMatrix,
        BarSpectrumStyle.Contour => SpectrumContour,
        BarSpectrumStyle.Legacy => SpectrumLegacy,
        _ => SpectrumHorizon,
    };

    private BarSpectrumStyle SelectedSpectrumStyle() =>
        SpectrumMirror.IsChecked == true ? BarSpectrumStyle.Mirror
        : SpectrumMatrix.IsChecked == true ? BarSpectrumStyle.Matrix
        : SpectrumContour.IsChecked == true ? BarSpectrumStyle.Contour
        : SpectrumLegacy.IsChecked == true ? BarSpectrumStyle.Legacy
        : BarSpectrumStyle.Horizon;

    private BarBackdrop SelectedBackdrop() =>
        BackdropAcrylic.IsChecked == true ? BarBackdrop.Acrylic
        : BackdropSolid.IsChecked == true ? BarBackdrop.Solid
        : BarBackdrop.CoverGradient;

    /// <summary>
    /// 每种样式一句话。说的是「看起来什么样」和「和别的有什么不同」 ——
    /// 缩略图给第一印象，这句话补上缩略图画不出来的（峰值怎么落、占哪一栏、暂停时怎样）。
    /// </summary>
    private void UpdateSpectrumStylePanel()
    {
        var on = BarSpectrumCheck.IsChecked == true;
        SpectrumStyleGroup.IsEnabled = on;
        SpectrumStyleGroup.Opacity = on ? 1.0 : 0.45;

        SpectrumStyleHint.Text = SelectedSpectrumStyle() switch
        {
            BarSpectrumStyle.Mirror =>
                "镜像波形：一排小胶囊从一条中线同时往上下长，像通讯信号。",
            BarSpectrumStyle.Matrix =>
                "点阵：方点拼出来的频谱，没亮的格子也留一层暗影，峰值一格一格往下落。窗口很窄时点会挤在一起。",
            BarSpectrumStyle.Contour =>
                "示波轮廓：不画柱子，只画一条穿过各频段的平滑曲线，下面一层淡出的填充。最安静。",
            BarSpectrumStyle.Legacy =>
                "Legacy：最早那一版 —— 整条卡片宽的圆角柱，正文色压淡，频率轴按八度均分，暂停时整条撤掉。",
            _ =>
                "地平线光栅：细线从一条地平线往上长，顶上挂着峰值点。只占歌词那一栏，换一句歌词时一道光跟着扫过去。",
        };

        UpdateBarPreview();
    }

    /// <summary>
    /// 换背景档位。
    ///
    /// 「封面渐变 ↔ 纯色」本来只是换个颜色，但亚克力是 DWM 合成的、要求
    /// <c>AllowsTransparency=false</c>，而那个属性在句柄创建之后改不了 ——
    /// 所以它和另外两档是两套窗口壳，换过去只能重建窗口。
    /// 与模式二选一走同一个回调，App 那边会判断要不要真的重建。
    /// </summary>
    private void OnBackdropChanged()
    {
        if (_loading) return;

        ApplyToSettings();
        UpdateBackdropPanel();
        _applyDisplayMode?.Invoke();
    }

    /// <summary>
    /// 亚克力那一档的圆角由 DWM 按系统偏好裁，用户设的数不生效 ——
    /// 所以那个 Stepper 要变灰。留一个调了没反应的控件比没有这个控件更糟。
    /// </summary>
    private void UpdateBackdropPanel()
    {
        var acrylic = BackdropAcrylic.IsChecked == true;

        BarRadiusStep.IsEnabled = !acrylic;
        BarRadiusGroup.Opacity = acrylic ? 0.45 : 1.0;

        // 点名是哪一行（「圆角」），不说「下面那一项」：竖排之后紧挨着说明的是「字号」，
        // 照字面读是在说字号不生效。压到两行以内 —— 原来三行，最后一行只剩「条）。」。
        BackdropHint.Text = acrylic
            ? "系统亚克力：玻璃透出桌面，文字明暗跟系统主题；「圆角」一项由系统定、不生效。"
              + "需要 Windows 11 22H2 以上，否则自动降级成纯色。"
            : BackdropSolid.IsChecked == true
                ? "纯色：最省电，任何背景上都读得清，但不再跟着封面变色。"
                : "封面渐变：取封面两个主色做渐变，文字明暗自动翻转、保证对比度。";

        UpdateBarPreview();
    }

    /// <summary>预览跟着「界面上此刻的值」走，不读 _settings —— 载入期间 _settings 还没被写回。</summary>
    private void UpdateBarPreview()
    {
        if (BarPreviewBox is null) return;

        BarPreviewBox.Update(
            BarFontStep.Value, BarRadiusStep.Value, BarOpacityStep.Value, SelectedBackdrop(),
            BarSpectrumCheck.IsChecked == true, SelectedSpectrumStyle());
    }

    /// <summary>
    /// 「读取 Apple Music 的段落标注」关着时，「用段落标注里的时刻补时间轴」整行禁用（开关本身的值保留，重新打开上一项就回来）。
    /// 只设 IsEnabled：SettingRow 禁用时自己压暗一次，外层再设 Opacity 就是叠着压两层（见 docs/DEVELOPMENT.md「设置窗口」）。
    /// </summary>
    private void UpdateAppleTimingRow() => AppleTimingRow.IsEnabled = ReadAppleCacheCheck.IsChecked == true;

    private void UpdateDiscordRows()
    {
        var on = DiscordCheck.IsChecked == true;
        DiscordLyricRow.IsEnabled = on;
        DiscordCoverRow.IsEnabled = on;
        DiscordIdRow.IsEnabled = on;
        UpdateDiscordStatus();
    }

    /// <summary>「在 Discord 上显示正在听的歌」底下那一行：此刻连没连上。开关关着时不写。</summary>
    private void UpdateDiscordStatus()
    {
        if (DiscordCheck.IsChecked != true)
        {
            DiscordStatusText.Text = string.Empty;
            DiscordStatusText.Visibility = Visibility.Collapsed;

            // 摘掉这一行的 Note：只把字收起来的话 Note 还在，模板照样给它留 8 DIP 的上边距，这一行比别的开关高一截。
            DiscordRow.Note = null;
            return;
        }

        var state = _discordState?.Invoke() ?? DiscordLinkState.Off;
        DiscordStatusText.Text = DiscordStatusLine(state);
        DiscordStatusText.Visibility = DiscordStatusText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        DiscordRow.Note = DiscordStatusText.Text.Length > 0 ? DiscordStatusText : null;
        DiscordStatusText.Foreground = Brush(state is DiscordLinkState.Rejected or DiscordLinkState.NeedsClientId ? "Amber" : "Tertiary");
    }

    internal static string DiscordStatusLine(DiscordLinkState state) => state switch
    {
        DiscordLinkState.Connected => "已连上 Discord。",
        DiscordLinkState.Connecting => "正在连 Discord…",
        DiscordLinkState.NoDiscord => "没找到正在运行的 Discord 桌面版；开着它时会自动连上。",
        DiscordLinkState.Rejected => "Discord 不认这个应用 ID，检查一下下面那一栏；改完会立刻重连。",
        DiscordLinkState.NotReady => "Discord 开着，但没回应（可能还在启动）；过一会儿会再连。",
        DiscordLinkState.Idle => "此刻没在放歌，Discord 上不显示。",
        DiscordLinkState.NeedsClientId => "还没填应用 ID，不会连 Discord。填好下面那一栏就会连上。",
        // 刚拨开、后台循环还没转到：下一秒就有结论。
        _ => "正在连 Discord…",
    };

    private void ApplyBarFields()
    {
        _settings.DisplayMode = ModeBar.IsChecked == true ? DisplayMode.Bar : DisplayMode.Overlay;
        _settings.BarBackdrop = SelectedBackdrop();

        _settings.BarFontSize = BarFontStep.Value;
        _settings.BarCornerRadius = BarRadiusStep.Value;
        _settings.BarOpacity = BarOpacityStep.Value;
        _settings.BarTimelineOffsetMs = (int)BarOffsetStep.Value;

        _settings.BarSpectrum = BarSpectrumCheck.IsChecked == true;
        _settings.BarSpectrumStyle = SelectedSpectrumStyle();
        _settings.BarChorusGlow = BarChorusGlowCheck.IsChecked == true;
        _settings.BarRomaji = BarRomajiCheck.IsChecked == true;
        _settings.BarInstrumentalShow = BarInstrumentalCheck.IsChecked == true;
        _settings.ReadAppleLyricCache = ReadAppleCacheCheck.IsChecked == true;
        _settings.BarAppleLineTiming = AppleTimingCheck.IsChecked == true;
        _settings.LearnSongStructure = LearnStructureCheck.IsChecked == true;
        _settings.BarOfflineLyrics = BarOfflineCheck.IsChecked == true;
        _settings.SeedTimelineFromLrcLib = BarSeedTimelineCheck.IsChecked == true;
        _settings.BarLocked = BarLockCheck.IsChecked == true;
        _settings.AppleMusicCustody = BarCustodyCheck.IsChecked == true;
        _settings.BarAutoHideWhenPaused = BarAutoHideCheck.IsChecked == true;
        _settings.BarHoverControls = BarHoverCheck.IsChecked == true;
    }

    /// <summary>
    /// 换模式要重建窗口，纯靠"共享 AppSettings + 每帧重读"做不到，
    /// 所以回调到宿主。设置窗自己不 new 任何窗口。
    /// </summary>
    private void OnDisplayModeChanged()
    {
        if (_loading) return;

        ApplyToSettings();
        UpdateModeAwareness();
        _applyDisplayMode?.Invoke();
    }

    // ==================== 存储（诊断与数据页，歌词条页也显示档案数） ====================

    /// <summary>
    /// 译文缓存与歌词档案现在各存了多少首。
    ///
    /// 这两个数字不是装饰：「我到底存了多少歌词原文在本机」这个问题只有它能回答，
    /// 它也是旁边那两个清除按钮的量级说明。
    /// </summary>
    private void RefreshStorageCounts()
    {
        try
        {
            using var cache = new TranslationCache(TranslationCache.DefaultPath);
            var translations = cache.Count();
            var archives = cache.CountArchives();

            // 段落结构与和声轮廓也报出来：它们不依赖档案（关了离线歌词照样在长），
            // 不显示的话用户从这一页看不出盘上还存着这些东西，而「清空」按钮的文案说会删它们。
            var structures = cache.CountStructures();
            var features = cache.CountAudioFeatures();

            CacheCountText.Text = translations == 0 ? "还没有缓存" : $"共 {translations} 首";
            var archiveText = archives == 0 ? "本机还没有档案" : $"已存档 {archives} 首";
            if (structures + features > 0) archiveText += $"；段落结构 {structures} 份、和声轮廓 {features} 首";
            ArchiveCountText.Text = archiveText;
            BarArchiveCountText.Text = archiveText;
        }
        catch (Exception ex)
        {
            // 这里**必须**兜住所有异常，而不是列举几个类型。
            //
            // 它另开一条连接读同一个库，而控制器那条一直开着（不是 WAL），拿不到锁时
            // 抛的是 SqliteException —— 原本只兜 IOException / InvalidOperationException，
            // 漏的正是最常发生的那一个。而调用点是 ShowPage 里的 RadioButton.Checked，
            // 未处理异常会直接掀掉设置窗乃至整个应用：**为了一行装饰性的计数**。
            // 隔壁 ClearArchive / RefreshUsage / ClearUsage / ClearCache 一直是兜 Exception 的，
            // 收窄它们只会把同一个坑再挖一遍（下一个没列到的类型照样掀窗）。
            CacheCountText.Text = string.Empty;
            ArchiveCountText.Text = string.Empty;
            BarArchiveCountText.Text = string.Empty;
            Log.Write($"设置页读档案计数失败：{ex.GetType().Name} {ex.Message}");
        }
    }

    private void ClearArchive()
    {
        try
        {
            int existing, derived;
            using (var probe = new TranslationCache(TranslationCache.DefaultPath))
            {
                existing = probe.CountArchives();

                // **派生数据也要算进来。** 段落结构与和声轮廓不跟着档案走：关了「歌词页关闭时继续显示歌词」、
                // 或者一直没开歌词页听歌时，档案是 0 而这两张表照样在长。原来只看档案数、是 0 就说「本来就没有」然后返回，
                // 于是这两张表一行都没删 —— 而确认框、这一页的提示、README 都写着这个按钮会删掉它们。
                derived = probe.CountStructures() + probe.CountAudioFeatures();
            }

            if (existing == 0 && derived == 0)
            {
                SetFootnote("本机本来就没有档案", true);
                RefreshStorageCounts();
                return;
            }

            // 确认之前把连接关掉：弹窗期间控制器那条连接可能要写库，别让它等我们。
            if (!Confirm(
                    (existing > 0
                        ? $"清空 {existing} 首歌的歌词档案？\n\n"
                        : "本机没有歌词档案，但还有从听过的歌里记下的段落结构与和声轮廓。清空它们？\n\n")
                    + "只删本机存下的歌词原文（连同从听过的歌里记下的段落结构与和声轮廓），译文缓存不动。清空之后，这些歌在歌词页关闭时不会再有词，"
                    + "要重新开着歌词页听一遍才会再存。不可撤销。"))
            {
                return;
            }

            int count;
            if (_clearArchives is not null)
            {
                // 正常路径：走控制器那份缓存实例，让 ArchiveRevision 跟着 +1。
                count = _clearArchives();
            }
            else
            {
                // 没有宿主回调（测试里直接 new 这个窗口）才退回另开实例。
                // 这条路清得掉库，但清不掉别人内存里的状态 —— 只在没有别人时才成立。
                using var cache = new TranslationCache(TranslationCache.DefaultPath);
                count = cache.CountArchives();
                cache.ClearArchives();
            }

            SetFootnote(
                count == 0
                    ? "已清除段落结构与和声轮廓（本机没有原文档案，译文缓存没动）"
                    : $"已清除 {count} 首歌的原文档案，连同段落结构与和声轮廓（译文缓存没动）",
                true);

            RefreshStorageCounts();
        }
        catch (Exception ex)
        {
            SetFootnote($"清除失败：{ex.Message}", false);
        }
    }

    /// <summary>
    /// 清除译文缓存。<see cref="TranslationCache.Clear"/> 删的是 translations、timelines、archives 三张表 ——
    /// 按钮原来只叫「清除译文缓存」、页脚只报译文的首数，而且没有确认。
    ///
    /// 它另开一个缓存实例去删，控制器那份实例的 <c>ArchiveRevision</c> 不会动、进程内的档案去重表
    /// 与离线来源也还抱着旧档案：这正是 <see cref="_clearArchives"/> 那段注释警告的失败
    /// （歌词条抱着已删的档案继续出词）。所以删完之后再走一次清档案的回调，让控制器丢掉内存状态；
    /// 库里此时已经没有档案，回调里那一次删除是空操作。
    /// </summary>
    private void ClearCache()
    {
        try
        {
            int translations, archives, derived;
            using (var probe = new TranslationCache(TranslationCache.DefaultPath))
            {
                translations = probe.Count();
                archives = probe.CountArchives();

                // 同 ClearArchive：派生数据不跟着译文或档案走，只看那两个数的话这条路同样会白白返回、什么都不删。
                derived = probe.CountStructures() + probe.CountAudioFeatures();
            }

            if (translations == 0 && archives == 0 && derived == 0)
            {
                SetFootnote("本机本来就没有译文缓存", true);
                RefreshStorageCounts();
                return;
            }

            if (!Confirm(
                    (translations > 0
                        ? $"清除 {translations} 首歌的译文缓存？\n\n"
                        : "本机没有译文缓存，但同一个库里还存着别的东西。一起清除？\n\n")
                    + $"已学到的时间轴、{archives} 首歌的歌词档案，以及段落结构与和声轮廓会一起删掉（它们存在同一个库里）。"
                    + "之后播放会重新翻译。不可撤销。"))
            {
                return;
            }

            using (var cache = new TranslationCache(TranslationCache.DefaultPath))
            {
                cache.Clear();
            }

            try
            {
                _clearArchives?.Invoke();
            }
            catch (Exception ex)
            {
                // 库已经清了；控制器那边没丢掉内存状态只会让歌词条多出几句旧词，不值得把整件事报成失败。
                Log.Write($"设置页清缓存后通知控制器失败：{ex.GetType().Name} {ex.Message}");
            }

            var cleared = new List<string>();
            if (translations > 0) cleared.Add($"{translations} 首译文缓存");
            if (archives > 0) cleared.Add($"{archives} 首歌词档案");
            if (derived > 0) cleared.Add("段落结构与和声轮廓");
            SetFootnote($"已清除 {string.Join("、", cleared)}，连同学到的时间轴", true);
            RefreshUsage();
            RefreshStorageCounts();
            RefreshStatusCardAsync();
        }
        catch (Exception ex)
        {
            SetFootnote($"清除失败：{ex.Message}", false);
        }
    }

    /// <summary>
    /// 测试用：代替确认框。没 Show 过的窗口上弹模态 MessageBox 会把那条 STA 线程挂住（外面只看到超时）。
    /// null = 真的弹。
    /// </summary>
    internal Func<string, bool>? ConfirmForTests { get; set; }

    private bool Confirm(string message) =>
        ConfirmForTests is not null
            ? ConfirmForTests(message)
            : MessageBox.Show(this, message, "LyricGloss", MessageBoxButton.OKCancel, MessageBoxImage.Warning,
                MessageBoxResult.Cancel) == MessageBoxResult.OK;

    // ==================== 诊断与数据页 ====================

    /// <summary>从库里读用量，再按当前单价算一遍文字。</summary>
    private void RefreshUsage()
    {
        try
        {
            using var cache = new TranslationCache(TranslationCache.DefaultPath);
            _usage = cache.GetUsage().ByEngine();
            _incompleteCount = cache.CountIncomplete();
            _usageError = null;
        }
        catch (Exception ex)
        {
            _usage = [];
            _incompleteCount = 0;
            _usageError = ex.Message;
        }

        RenderUsage();
    }

    /// <summary>
    /// 把累计用量填进面板。
    /// 本机 Ollama 不计费，只有走 API 的引擎才折算金额 —— 拿本地推理去乘单价是误导。
    /// 单价取界面上此刻的值（改了单价立刻重算），不取 _settings（载入期间还没写回）。
    /// </summary>
    private void RenderUsage()
    {
        if (_usageError is not null)
        {
            UsageText.Text = $"读取失败：{_usageError}";
            return;
        }

        if (_usage.Count == 0)
        {
            UsageText.Text = "尚无记录。";
            return;
        }

        var priceIn = PriceInStep.Value;
        var priceOut = PriceOutStep.Value;

        var lines = _usage.Select(e =>
        {
            var head = $"{e.Engine} · {e.Songs} 首 · 输入 {Tokens(e.PromptTokens)} / 输出 {Tokens(e.CompletionTokens)}";
            if (e.Engine.Contains("Ollama", StringComparison.OrdinalIgnoreCase)) return head + " · 本机不计费";

            var cost = (e.PromptTokens / 1e6 * priceIn) + (e.CompletionTokens / 1e6 * priceOut);
            return head + $" · 约 ¥{cost:0.####}";
        });

        var text = string.Join("\n", lines);
        if (_incompleteCount > 0) text += $"\n有 {_incompleteCount} 首译文不完整，下次播放时会自动补译。";

        UsageText.Text = text;
    }

    /// <summary>token 数按千位缩写，几十万个 token 全写出来没人读得动。</summary>
    private static string Tokens(long value) =>
        value >= 1_000_000 ? $"{value / 1e6:0.##}M"
        : value >= 1_000 ? $"{value / 1e3:0.#}k"
        : value.ToString(CultureInfo.InvariantCulture);

    private void ClearUsage()
    {
        try
        {
            using var cache = new TranslationCache(TranslationCache.DefaultPath);
            cache.ClearUsage();
            RefreshUsage();
            SetFootnote("用量统计已清零", true);
        }
        catch (Exception ex)
        {
            SetFootnote($"清零失败：{ex.Message}", false);
        }
    }

    /// <summary>
    /// 对当前运行中的 Apple Music 跑一次结构诊断。
    /// Apple Music 更新后如果译文不显示，先看这里 —— 能立刻分辨是
    /// "找不到窗口"、"歌词页没开"还是"控件 id 变了"。
    /// </summary>
    private void RunDiagnostics()
    {
        DiagnosticsRow.Visibility = Visibility.Visible;

        try
        {
            var arbiter = new HostArbiter(LoadSelectors());
            arbiter.Tick();

            if (arbiter.Hosts.Count == 0)
            {
                DiagnosticsText.Text = "未找到 Apple Music 窗口。请先启动 Apple Music。";
                return;
            }

            var report = new System.Text.StringBuilder();
            report.Append($"发现 {arbiter.Hosts.Count} 个窗口：");

            foreach (var host in arbiter.Hosts)
            {
                var eligible = host.RefreshEligibility();
                report.Append($"\n· {host.Kind}：");
                if (!host.IsWindowUsable) { report.Append("窗口不可用（已最小化或隐藏）"); continue; }
                if (!eligible) { report.Append("歌词页未打开"); continue; }

                var snapshot = host.Capture();
                report.Append($"歌词页已打开，{snapshot.Lines.Count} 行，");
                report.Append(snapshot.CurrentIndex >= 0
                    ? $"高亮第 {snapshot.CurrentIndex + 1} 行"
                    : "当前无高亮行（间奏或已滚出视区）");
            }

            report.Append($"\n当前显示权：{arbiter.ActiveHost?.Kind.ToString() ?? "无"}");
            DiagnosticsText.Text = report.ToString();
        }
        catch (Exception ex)
        {
            DiagnosticsText.Text = $"诊断失败：{ex.Message}";
        }
    }

    private void OpenLogFolder()
    {
        try
        {
            var folder = System.IO.Path.GetDirectoryName(Log.Path);
            if (string.IsNullOrEmpty(folder)) return;

            System.IO.Directory.CreateDirectory(folder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            SetFootnote($"打不开：{ex.Message}", false);
        }
    }

    private static LyricSelectors LoadSelectors() =>
        LyricSelectors.LoadOrDefault(System.IO.Path.Combine(AppSettings.Directory, "selectors.json"));

    // ==================== 左栏状态卡 ====================

    /// <summary>
    /// 探 Apple Music 要走 UIA，单次几十毫秒，放后台跑，别让设置窗口开起来卡一下。
    /// 有意不 await：调用点只是"顺手刷一下"，结果回到 UI 线程自己填。
    ///
    /// **只在开窗与清缓存后跑，别给它加定时器轮询** —— 对 Apple Music 做 UIA 的代价见 docs/DEVELOPMENT.md。
    /// </summary>
    private async void RefreshStatusCardAsync()
    {
        // 引擎那行是同步就知道的，先填上：否则探测回来之前卡片下半是空的，
        // 填完又撑高一行，开窗瞬间会看到一次跳动。
        UpdateStatusDetail();

        var (connected, cached) = await Task.Run(() =>
        {
            var found = false;
            var count = -1;

            try
            {
                var arbiter = new HostArbiter(LoadSelectors());
                arbiter.Tick();
                found = arbiter.Hosts.Count > 0;
            }
            catch (Exception ex)
            {
                Log.Write($"设置页探测宿主失败：{ex.Message}");
            }

            try
            {
                using var cache = new TranslationCache(TranslationCache.DefaultPath);
                count = cache.Count();
            }
            catch (Exception ex)
            {
                Log.Write($"设置页读缓存计数失败：{ex.Message}");
            }

            return (found, count);
        });

        StatusDot.Fill = Brush(connected ? "Green" : "Amber");
        StatusHeadline.Text = connected ? "已连接 Apple Music" : "未检测到 Apple Music";
        _cachedCount = cached;
        UpdateStatusDetail();
    }

    /// <summary>状态卡第二行：「引擎 · 模型」+（读到了的话）「缓存 N 首」。空的时候整行收起，不留空白。</summary>
    private void UpdateStatusDetail()
    {
        if (StatusDetail is null) return;

        var engineLine = EngineDeepSeek.IsChecked == true
            ? $"DeepSeek · {DeepSeekModelBox.Text.Trim()}"
            : $"{(string.IsNullOrWhiteSpace(OllamaModelCombo.Text) ? "自动挑选" : OllamaModelCombo.Text.Trim())} · 本机";

        StatusDetail.Text = _cachedCount >= 0 ? $"{engineLine}\n缓存 {_cachedCount} 首" : engineLine;
        StatusDetail.Visibility = Collapse(StatusDetail.Text.Length > 0);
    }

    // ==================== 杂项 ====================

    /// <summary>页脚一行字。<paramref name="ok"/> 为 null 时不显示状态点。</summary>
    private void SetFootnote(string text, bool? ok)
    {
        FootText.Text = text;
        FootText.Foreground = ok is null ? Brush("Tertiary") : Brush("Ink");
        FootDot.Visibility = Collapse(ok is not null);
        if (ok is not null) FootDot.Fill = Brush(ok.Value ? "Green" : "Amber");
    }

    private Brush Brush(string key) => (Brush)FindResource(key);

    /// <summary>
    /// 写开机自启注册表的那一步。测试在模块初始化里把它换成空操作（TestSetup）：
    /// 没 Show 过的窗口 Close() 照样触发 Closed（WPF 走 CloseWindowBeforeShow → OnClosed），
    /// 于是每条构造再关闭设置窗口的测试都会对**开发者真实的** HKCU\...\Run 执行一次 DeleteValue ——
    /// 开着「开机自动启动」的人跑一遍 dotnet test，自启就被悄悄删了，settings.json 里却还是 true。
    /// </summary>
    internal static Action<bool> AutoStartWriter { get; set; } = ApplyAutoStart;

    private static void ApplyAutoStart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null) return;

            if (enable)
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exePath)) key.SetValue(RunValueName, $"\"{exePath}\"");
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            // 没有注册表写权限时静默跳过，不影响其他设置保存。
        }
    }

    /// <summary>一个快捷键录制器的全部零件。名字都在 XAML 里，这里只是把五份按同一个形状收拢。</summary>
    private sealed record HotkeyRecorder(TextBox Box, Border Overlay, TextBlock Label, StackPanel Keys, Button Clear);
}
