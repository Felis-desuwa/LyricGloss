using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Shell;
using System.Runtime.InteropServices;
using LyricGloss.Core.Audio;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Rendering;
using LyricGloss.Settings;
// UseWPF 与 UseWindowsForms 同时开着，这几个名字二义
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;
using Size = System.Windows.Size;

namespace LyricGloss.Bar;

/// <summary>
/// 常驻歌词条：置顶、可拖可缩，显示封面 + 曲目 + 当前行原文与译文。
///
/// 与 <c>OverlayWindow</c> 是并列的第二种显示形态，**规则处处相反**，不要照抄那一份：
/// 那边不置顶、点击穿透、每帧跟着宿主窗口跑；这边真置顶、要能交互、位置由用户自己定。
/// 唯一共享的是"该显示哪一行"这个判断，它在控制器里，两边拿到的是同一个
/// <see cref="LyricFrame"/>。
/// </summary>
public partial class LyricBarWindow : Window
{
    /// <summary>边缘多少像素内算作缩放区。太小抓不住，太大会挡住内容上的点击。</summary>
    private const double ResizeBorder = 7;

    private const int FadeMilliseconds = 180;

    /// <summary>切歌时背景换色的时长。慢一点才有 Apple Music 那个从容感。</summary>
    private const int BackdropFadeMilliseconds = 800;

    /// <summary>
    /// 亚克力模式下的圆角。
    ///
    /// 这个数**不是**用户设的那个：亚克力的圆角由 DWM 按 <c>DWMWCP_ROUND</c> 裁，
    /// 窗口外的像素一律被系统切掉。这里只是让那层封面着色的圆角和系统裁的对齐，
    /// 免得角上露出一条没上色的缝。
    /// </summary>
    private const double AcrylicCornerRadius = 8;

    /// <summary>锁定时那颗锁的命中范围往外放宽一点 —— 它是唯一能点的地方，不该难点。</summary>
    private const double UnlockHitPadding = 8;

    /// <summary>锁定时控制条的静息不透明度。要看得见（不然找不到），又不能碍眼。</summary>
    private const double LockedIdleOpacity = 0.32;

    /// <summary>开着的锁 / 合上的锁。</summary>
    private const string UnlockedGlyph = "M3.4 6.3 V4.3 a2.4 2.4 0 0 1 4.8 0 M2.3 6.3 h7.4 v5.2 h-7.4 Z";
    private const string LockedGlyph = "M3.4 6.3 V4.3 a2.4 2.4 0 0 1 4.8 0 V6.3 M2.3 6.3 h7.4 v5.2 h-7.4 Z";

    /// <summary>
    /// 睁着的眼 / 划掉的眼。和那把锁一样：图形画的是**当前状态**，
    /// 要做的动作写在 ToolTip 里 —— 两颗按钮挨着，约定不一致会让人反复点错。
    /// </summary>
    private const string VisibleGlyph =
        "M1.3 7C2.7 4.7 4.7 3.5 7 3.5S11.3 4.7 12.7 7C11.3 9.3 9.3 10.5 7 10.5S2.7 9.3 1.3 7Z "
        + "M7 5.6A1.4 1.4 0 1 1 7 8.4 1.4 1.4 0 0 1 7 5.6Z";

    private const string HiddenGlyph = VisibleGlyph + " M2.5 11.5 11.5 2.5";

    /// <summary>播放 / 暂停两个图形。填充而不是描边 —— 14px 的三角形描出来太细。</summary>
    private const string PlayGlyph = "M4 3 L11 7 L4 11 Z";
    private const string PauseGlyph = "M4.2 3 H6 V11 H4.2 Z M8 3 H9.8 V11 H8 Z";

    private nint _hwnd;

    /// <summary>
    /// 正在系统的模态缩放 / 移动循环里（WM_ENTERSIZEMOVE … WM_EXITSIZEMOVE）。
    /// 见 <see cref="SizingHook"/>。
    /// </summary>
    private bool _sizing;

    /// <summary>
    /// 缩放期间摘下来的投影。可能本来就是 null（亚克力档不画投影），存回去还是 null，
    /// 所以不必判空 —— 但**必须存**，不能靠"再 new 一个一样的"，那会丢掉 XAML 里的参数。
    /// </summary>
    private Effect? _plateEffect;

    /// <summary>缩放期间频谱是不是被我们停掉的。只有我们停的才由我们开回来。</summary>
    private bool _spectrumSuspended;

    /// <summary>暂停后正在往地平线收。收完定时器就停 —— 暂停时没有理由每 30ms 重画一次。</summary>
    private bool _spectrumCollapsing;

    /// <summary>
    /// WM_EXITSIZEMOVE 没到时的兜底（Alt+Tab / ESC 会把循环打断）。
    /// 窗口区域留在窗口上是**看得见**的：四个角抓不到、投影缺角。
    /// 这是本段唯一"忘了收就留下痕迹"的东西，这道保险丝不能省。
    ///
    /// **它是「多久没动静」的计时，不是一个固定闹钟**：循环里的每条 WM_SIZING / WM_SIZE /
    /// WM_MOVING 都给它续命（<see cref="RestartSizingWatchdog"/>）。模态缩放循环里
    /// DispatcherTimer 照样会走（探针在循环期间量到 350 帧渲染），原来只在进入循环时
    /// 启动一次、间隔 700ms，于是任何超过 0.7 秒的拖动都会在**半路**被它收尾：区域卸掉、
    /// 投影与频谱装回、副歌光重新显示，之后每一步缩放都重拍重算一遍辉光（2 倍 DPI 约 5ms）
    /// 并写一行日志。
    /// </summary>
    private DispatcherTimer? _sizingWatchdog;

    /// <summary>当前区域是按哪个尺寸挂的。一次拖动会来一两百拍，同尺寸不必重挂。</summary>
    private int _regionWidth;
    private int _regionHeight;

    /// <summary>噪点图当前是按哪个明度生成的。切歌重算配色时才需要重建。</summary>
    private int _ditherLevel = -1;
    private double _dpiScale = 1.0;
    private bool _locked;
    private bool _shown;
    private CoverColors _colors = CoverColors.Neutral;
    private readonly BarBackdrop _backdrop;

    /// <summary>
    /// **配色**此刻用的是哪一档背景。与 <see cref="_backdrop"/> 是两件事，不能合并：
    /// 那个是窗口壳，构造时就定死（亚克力要求 <c>AllowsTransparency=false</c>，
    /// 而那个属性在句柄创建之后改不了）；「封面渐变 ↔ 纯色」这两档共用同一套壳，
    /// 可以就地换，换完之后配色这一路必须记住新值。
    ///
    /// 曾经两参 <see cref="SetColors(CoverColors, bool)"/> 直接读 <see cref="_backdrop"/>，
    /// 于是设置里换档当场生效、下一首歌的 ArtworkChanged 走两参重载一来又被拽回构造时那一档，
    /// 此后永久停在旧档位。
    /// </summary>
    private BarBackdrop _currentBackdrop;

    private bool _acrylicActive;

    /// <summary>Apple Music 是不是正被藏在屏幕外。见 <see cref="ApplyAppleMusicHidden"/>。</summary>
    private bool _appleMusicHidden;

    /// <summary>
    /// 当前配色的次要色 / 正文色，由 <see cref="SetColors(CoverColors, bool, BarBackdrop)"/> 给。
    /// 那颗眼睛按钮的颜色随状态在两者之间切，而配色本身每换一首歌就重算一次 ——
    /// 不存下来的话，切歌会把状态色刷回常态色。
    /// </summary>
    private Brush? _mutedBrush;

    private Brush? _textBrush;

    private bool _hoverControls = true;
    private bool _showMediaControls = true;
    private bool _hasLyric;
    private bool _fadingOut;

    /// <summary>这次淡出是什么时候开始的（<see cref="Environment.TickCount64"/>）。</summary>
    private long _fadingSinceMs;

    /// <summary>窗口已经销毁。挡住关闭之后还打进来的调用，见 <see cref="OnClosed"/>。</summary>
    private bool _closed;

    /// <summary>上一次应用过的外观设置签名。相同就跳过，避免每拍都去动一堆依赖属性。</summary>
    private int _styleRevision = -1;

    /// <summary>控制器与设置窗共享的那一份配置。<see cref="ApplyLayout()"/> 要用它算字号。</summary>
    private AppSettings? _settings;

    private SpectrumMonitor? _spectrum;
    private DispatcherTimer? _spectrumTimer;
    private long _lastSpectrumFrame = -1;
    private string _lastOriginal = string.Empty;

    /// <summary>上一帧的行号（副歌灯管跟着逐字走时，换了一句才从头计时：同一句原文、行号变了也算换了一句 —— 副歌重复的那几遍）。</summary>
    private int _lastLineIndex = -1;

    /// <summary>当前这一句的罗马音（帧上带来的）。null = 这首不标；不是 null 时 <see cref="BarLayout"/> 在原文头上留一条。</summary>
    private RubyLine? _ruby;
    private string _lastTranslation = string.Empty;
    private string _lastPrevious = string.Empty;

    /// <summary>
    /// 当前是不是三区档。<see cref="SetZoneMode"/> 按它判重 ——
    /// 那个方法要在两个 <c>Children</c> 集合之间搬元素，每拍都搬一遍
    /// 等于每拍重建一次可视树。
    /// </summary>
    private bool _bandMode;

    /// <summary>并排档（超宽但很矮，原文与译文挤在同一行）。同样按它判重。</summary>
    private bool _sideBySide;

    /// <summary>按钮当前的缩放系数。基准是样式里的 24 / 26。</summary>
    private double _windowButtonScale = 1;
    private double _mediaButtonScale = 1;

    /// <summary>副歌那圈红光。见 <see cref="ChorusGlowLayer"/>。</summary>
    private readonly ChorusGlowLayer _glow;

    /// <summary>纯音乐动效（流动封面 + 封面脉动 + 节拍火星）。见 <see cref="InstrumentalStage"/>。</summary>
    private readonly InstrumentalStage _stage;

    /// <summary>
    /// 频谱定时器每一拍的真实间隔。纯音乐动效按秒走，而 DispatcherTimer 的 30ms 只是「至少」——
    /// UI 线程一忙就是 50、80ms，按拍数算的话动画会跟着忽快忽慢。
    /// </summary>
    private readonly System.Diagnostics.Stopwatch _frameClock = System.Diagnostics.Stopwatch.StartNew();
    private double _lastFrameAt;

    /// <summary>认底鼓那一路（控制器按 <c>LoopbackDemand</c> 接上 / 摘下）。见 <see cref="AttachKicks"/>。</summary>
    private KickFeed? _kicks;
    private readonly List<KickEvent> _kickEvents = [];
    private readonly List<KickPulse> _kickPulses = [];

    /// <summary>
    /// 取出来、还没交给纯音乐动效的底鼓。KickFeed 的队列只能取一次，而现在有两方要（封面往下踩、副歌灯管涌亮）：
    /// 统一在 <see cref="DrainKicks"/> 里取，灯管当场拿走，动效等它下一次推一步时拿。动效不要帧的时候这里会攒着，
    /// 和原来攒在 KickFeed 里一样最多留 16 下（太老的那几下动效自己按年龄丢）。
    /// </summary>
    private readonly List<KickEvent> _stageKicks = [];

    /// <summary>捕获线程已经为底鼓往 UI 线程投了一帧、还没跑。几下挤在一起只投一次。</summary>
    private int _kickFramePosted;
    private Action? _kickFrame;

    /// <summary>上一帧的歌词栏是不是空的（有曲目、没有歌词）。改设置时按它重判要不要演。</summary>
    private bool _instrumentalFrame;

    /// <summary>上一帧在不在放。</summary>
    private bool _framePlaying;

    /// <summary>当前的卡片内边距（歌词栏上沿）。火星的速度按歌词栏高度换算。</summary>
    private double _layoutPadding = 18;

    /// <param name="backdrop">
    /// **构造时就要定死。** 亚克力要求 <c>AllowsTransparency=false</c>，
    /// 而那个属性在窗口句柄创建之后就改不了了 —— 所以它和另外两档是两套窗口壳，
    /// 换背景等于重建窗口（由 App 负责）。
    /// </param>
    public LyricBarWindow(BarBackdrop backdrop = BarBackdrop.CoverGradient)
    {
        _backdrop = backdrop;
        _currentBackdrop = backdrop;
        InitializeComponent();

        // 高度的上限写死在窗口上，不只是读配置时夹一下：系统贴靠、Win+方向键、别的窗口管理工具都是直接改 HWND 的
        // 大小，配置那道夹不住。WPF 按它回 WM_GETMINMAXINFO，谁来改都越不过去。
        MaxHeight = AppSettings.MaxBarHeight;

        // 圆角从 Plate 上读回来 —— 亚克力档与用户设置两种来源，这里不再各算一遍。
        _glow = new ChorusGlowLayer(ChorusGlow, Root, OriginalText, TranslationText, () => Plate.CornerRadius.TopLeft, OriginalRuby);

        // 放不下时滚动的那两行：告诉它们管的是哪个 TextBlock（单行 / 折行由它们切）。
        OriginalLane.Text = OriginalText;
        TranslationLane.Text = TranslationText;
        _stage = new InstrumentalStage(Instrumental, Halo, Sparks, CoverPlate, CoverImage, CoverPlaceholder);
        Root.LayoutUpdated += OnRootLayoutUpdated;

        if (backdrop == BarBackdrop.Acrylic) PrepareAcrylicShell();

        HideAppleMusicButton.Click += (_, _) => HideAppleMusicToggled?.Invoke();
        HideAppleMusicButton.Tag = VisibleGlyph;

        LockButton.Click += (_, _) => LockToggled?.Invoke();
        SettingsButton.Click += (_, _) => SettingsRequested?.Invoke();
        CloseButton.Click += (_, _) => CloseRequested?.Invoke();

        LockButton.Tag = UnlockedGlyph;

        PrevButton.Click += (_, _) => PreviousRequested?.Invoke();
        PlayPauseButton.Click += (_, _) => PlayPauseRequested?.Invoke();
        NextButton.Click += (_, _) => NextRequested?.Invoke();
        FavoriteButton.Click += (_, _) => FavoriteRequested?.Invoke();

        MouseLeftButtonDown += OnDragStart;
        MouseMove += OnDragMove;
        MouseLeftButtonUp += (_, _) => EndDrag();
        LostMouseCapture += (_, _) => EndDrag();
        MouseEnter += (_, _) =>
        {
            FadeControls(show: true);
            HoverStarted?.Invoke();
        };
        MouseLeave += (_, _) => FadeControls(show: false);
        SizeChanged += (_, _) => ApplyLayout();

        // 不挂 LocationChanged：拖动每挪一步它就响一次，而那头是整份配置写盘（拖一下写了两百多次）。
        // 位置与尺寸什么时候算「变了」见 GeometryChanged。
    }

    /// <summary>
    /// 把窗口壳换成 DWM 那一套。必须在句柄创建之前调。
    ///
    /// AllowsTransparency 是 WPF 自己的分层窗口透明，和 DWM 的系统背景互斥：
    /// 开着它，DWM 合成出来的玻璃根本到不了屏幕上。
    /// </summary>
    private void PrepareAcrylicShell()
    {
        AllowsTransparency = false;

        // **必须留一个真实的窗口框。**
        //
        // 实测：WindowStyle=None 的窗口根本没有框，DwmExtendFrameIntoClientArea
        // 与 DwmSetWindowAttribute 都会返回 S_OK，日志上一切正常、窗口位置与可见性也正常，
        // 但屏幕上是**一块纯黑** —— 透明的 WPF 表面既没有玻璃可以透出来，
        // 也没有分层窗口的 alpha 兜底。这个坑不跑一遍看不出来。
        //
        // WindowChrome 让系统仍认为这是一个有 caption / thickframe 的窗口（于是 DWM 有东西可扩展），
        // 同时把整块交给 WPF 画。CaptionHeight=0 去掉标题栏的高度，
        // GlassFrameThickness=-1 就是「整张玻璃」。
        WindowStyle = WindowStyle.SingleBorderWindow;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            GlassFrameThickness = new Thickness(-1),
            ResizeBorderThickness = new Thickness(ResizeBorder),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        });

        // 分层窗口那套没了，阴影改由系统画（DWM 给这类窗口自带一圈）。
        // 留着 WPF 的 DropShadowEffect 只会在一块全透明的 Border 上画出个什么都没有。
        Plate.Effect = null;

        // 那 6px 是留给 WPF 缩放带的。这套里缩放由 WindowChrome 的 ResizeBorderThickness 负责，
        // 留白只会让玻璃缩进去一圈、露出底下的桌面。
        Root.Margin = new Thickness(0);
    }

    /// <summary>
    /// 用户点了那只眼睛 —— 要藏起 / 拿回 Apple Music 的窗口。
    ///
    /// 窗口自己**不动**别的进程：挪窗口那套（先落盘再动、退出时还原、启动时补还原）
    /// 全在 <c>AppleMusicParker</c> 里，由 App 那层调。这里只报一声"用户点了"。
    /// </summary>
    public event Action? HideAppleMusicToggled;

    /// <summary>用户点了锁。</summary>
    public event Action? LockToggled;

    /// <summary>用户点了齿轮。</summary>
    public event Action? SettingsRequested;

    /// <summary>
    /// 用户点了叉：只在本次运行里收起歌词条（App 那层的 <c>BarSession</c>），不是退出，也不碰「显示译文」总开关。
    /// </summary>
    public event Action? CloseRequested;

    /// <summary>
    /// **用户**把位置或尺寸改完了（松手、缩放结束、摆回默认位置），宿主该把它存进配置。
    ///
    /// 只在改完时响一次，途中不响；拖到一半被打断（丢了鼠标捕获、窗口被藏、关窗、看门狗收尾）也会响，见 <see cref="FlushGeometry"/>。
    /// 系统替它挪的（换屏幕缩放、拔掉显示器）不响：那不是用户选的位置，存下来的话显示器接回来也回不到原处。
    /// </summary>
    public event Action? GeometryChanged;

    /// <summary>上一曲。窗口自己不碰播放器，交给持有 SMTC 会话的那一层。</summary>
    public event Action? PreviousRequested;

    /// <summary>播放 / 暂停。</summary>
    public event Action? PlayPauseRequested;

    /// <summary>下一曲。</summary>
    public event Action? NextRequested;

    /// <summary>用户点了「喜爱」星。窗口自己不碰 Apple Music，交给控制器（它把点击交给采集线程）。</summary>
    public event Action? FavoriteRequested;

    /// <summary>鼠标进了歌词条。控制器借这一下读一次「喜爱」状态 —— 用户多半是要去点它了。</summary>
    public event Action? HoverStarted;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var source = (HwndSource)PresentationSource.FromVisual(this)!;
        _hwnd = source.Handle;
        _dpiScale = source.CompositionTarget.TransformToDevice.M11;

        // 不进 Alt+Tab、不进任务栏、点它不抢焦点。
        // **刻意不加 WS_EX_TRANSPARENT** —— 那是点击穿透，只有锁定时才临时加上。
        var exStyle = Win32.GetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE);
        exStyle |= Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE;
        Win32.SetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE, exStyle);

        source.AddHook(HitTestHook);
        source.AddHook(SizingHook);

        ApplyPlacement();

        if (_backdrop == BarBackdrop.Acrylic)
        {
            // WindowChrome 给了我们一个真实的窗口框（DWM 需要它），代价是随之而来的
            // 系统菜单与最小化/最大化按钮 —— 系统会把它们画在右上角。
            // 框要留（否则玻璃出不来），按钮要剥。
            var style = Win32.GetWindowLongPtr(_hwnd, Win32.GWL_STYLE);
            style &= ~(nint)(Win32.WS_SYSMENU | Win32.WS_MINIMIZEBOX | Win32.WS_MAXIMIZEBOX);
            Win32.SetWindowLongPtr(_hwnd, Win32.GWL_STYLE, style);

            _acrylicActive = SystemBackdrop.Apply(source, SystemBackdrop.IsSystemDark());

            // 挂不上（Win10、或 22H2 之前的 Win11）就当纯色画，**不能**留一片空白。
            // 这时候窗口是不透明的，正好也不需要 WPF 那套圆角。
            SetColors(_colors, animate: false, _backdrop);
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _dpiScale = newDpi.DpiScaleX;

        // 噪点的平铺单元是按 DPI 换算成绝对尺寸的，换屏之后要重铺一遍，
        // 否则它会被插值抹平，抖动等于没有。
        _ditherLevel = -1;
        SetColors(_colors, animate: false, _currentBackdrop);

        // 辉光位图是按设备像素算的，换了 DPI 就对不上字了。
        _glow.Invalidate();
    }

    /// <summary>
    /// 每轮排版之后：副歌光跟着字走（换字之后第一帧就在位，三区档每句居中位置不同）。
    /// 任何一处排版都会触发它，所以里面只在「要显示的东西」变了时才重算。
    /// </summary>
    private void OnRootLayoutUpdated(object? sender, EventArgs e)
    {
        if (_closed) return;
        _glow.OnLayoutUpdated();

        // 一行放不下是排完版才知道的（宽度、字号、换了一句都可能）：这时候要帧就把那条 30ms 定时器开起来。
        // 缩放中不开：EndSizing 会接回来。
        if (MarqueeMoving && !_sizing && _spectrumTimer is not { IsEnabled: true }) StartFrameTimer();
    }

    /// <summary>
    /// 原文或译文那一行还在滚（句首停着也算）。走到句尾就不再要帧 —— 「读完停住」，停住之后什么都不动。
    /// </summary>
    internal bool MarqueeMoving => OriginalLane.Moving || TranslationLane.Moving;

    /// <summary>测试用：强制开 / 关滚动（null = 跟系统「动画效果」走）。</summary>
    internal bool? MarqueeAnimationsOverride { get; set; }

    /// <summary>允不允许滚：系统关了「动画效果」时不滚，照旧省略号（与粒子消散同一个开关）。</summary>
    private bool MarqueeAllowed => MarqueeAnimationsOverride ?? SystemParameters.ClientAreaAnimation;

    /// <summary>
    /// 两行各往前走一步；动了就让副歌光跟上（平移不引起排版，光层等不到 LayoutUpdated）。返回还要不要帧。
    /// </summary>
    private bool AdvanceMarquee(double seconds)
    {
        var moved = OriginalLane.Advance(seconds);
        moved |= TranslationLane.Advance(seconds);
        if (moved) _glow.Follow();
        return MarqueeMoving;
    }

    /// <summary>测试 / 目检用：不靠定时器，按 0.1 秒一步把两行往前推 <paramref name="seconds"/> 秒。</summary>
    internal void AdvanceMarqueeForTest(double seconds)
    {
        for (var left = seconds; left > 0; left -= 0.1) AdvanceMarquee(Math.Min(0.1, left));
    }

    /// <summary>副歌光。测试用。</summary>
    internal ChorusGlowLayer GlowLayer => _glow;

    /// <summary>纯音乐动效。测试用。</summary>
    internal InstrumentalStage Stage => _stage;

    /// <summary>
    /// 窗口销毁时把频谱那条定时器停掉。
    ///
    /// **必须由窗口自己收尾，不能指望控制器。** 销毁路径是
    /// <c>App.ApplyDisplayMode</c> → <c>_controller.AttachBar(null)</c> → <c>DestroyBar()</c> →
    /// <c>_bar.Close()</c>：<c>AttachBar(null)</c> 里只停了环回捕获，而控制器上那句
    /// <c>_bar?.AttachSpectrum(null)</c> 只从 <c>PresentBar</c> 走 —— 那时 <c>_bar</c> 已经是 null，
    /// 方法开头就早退了，永远到不了这里。
    ///
    /// <see cref="DispatcherTimer"/> 挂在 <see cref="Dispatcher"/> 上，不是挂在窗口上，
    /// <c>Close()</c> 不会停它。漏掉这一步，每切一次显示形态、每在「封面渐变 ↔ 亚克力」
    /// 之间换一次档（那会重建窗口），就留下一个已关闭的窗口 + 一条 33fps 的 tick 永远跑下去，
    /// 而且它还从 Tick 闭包里攥着这个窗口不放，连内存都回收不了。
    /// </summary>
    protected override void OnClosed(EventArgs e)
    {
        _closed = true;

        // CompositionTarget.Rendering 是静态事件：消散效果播到一半关窗的话，
        // 不退订它会一直攥着整个窗口不放。
        Dissolve.Cancel();
        Root.LayoutUpdated -= OnRootLayoutUpdated;

        // 万一是在缩放途中被关掉的：把兜底定时器停了、把摘下来的东西还回去。
        // 窗口都要没了，区域已经无所谓，但那条定时器和 _spectrumTimer 一样挂在
        // Dispatcher 上而不是窗口上，不停就会永远跑下去。拖到一半被关掉的位置也在这里补存。
        EndDrag();
        EndSizing();

        // Stop() 才是关键：它把定时器从 Dispatcher 的队列里摘掉。
        // 只置 null 不停，那条 tick 照跑不误 —— Dispatcher 攥着它，不需要我们这个字段。
        _spectrumTimer?.Stop();
        _spectrumTimer = null;

        // 切歌后让星露 3 秒的那条一次性定时器，同理。
        _favoritePeekTimer?.Stop();
        _favoritePeekTimer = null;

        // 来源是控制器持有并负责启停的，这里只解绑、不去 Stop 它：
        // 换窗口壳时新窗口马上要接着用同一个 SpectrumMonitor。
        _spectrum = null;

        // 认底鼓那一路同理，但它的事件是捕获线程在发：不退订的话捕获线程每一下底鼓都往一个死窗口投一帧，
        // 而且攥着这个窗口不放。
        AttachKicks(null);

        // 静音探针是控制器那份 hub 的方法：不摘的话这个死窗口攥着 hub 不放（hub 本身活得比窗口长，主要是别留引用）。
        AttachSilence(null);

        base.OnClosed(e);
    }

    // ==================== 拖动与缩放 ====================

    /// <summary>
    /// 无边框窗口自己回答"鼠标在哪儿"。
    ///
    /// <c>WindowStyle=None</c> 配 <c>AllowsTransparency=True</c> 的窗口没有非客户区，
    /// <c>ResizeMode=CanResize</c> 也就无处生效 —— 不接这个钩子，歌词条根本拉不动大小。
    ///
    /// 中间区域回 <c>HTCLIENT</c> 而不是 <c>HTCAPTION</c>：后者会把"双击标题栏最大化"
    /// 一起带进来，而一个最大化的歌词条毫无意义。移动交给 <see cref="OnDragStart"/>。
    /// </summary>
    private nint HitTestHook(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg != Win32.WM_NCHITTEST) return nint.Zero;

        // 锁定：除了那颗锁，其余全部让给下面的窗口。
        // 这一段要排在最前面 —— 包括排在亚克力那条让路之前，否则锁定在亚克力壳里就失效了。
        if (_locked)
        {
            handled = true;
            return IsOverUnlock(lParam) ? Win32.HTCLIENT : Win32.HTTRANSPARENT;
        }

        // 亚克力壳里缩放交给 WindowChrome（它需要自己处理 NCHITTEST 才能给出系统的
        // 缩放光标与吸附行为）。这里抢着回答只会把那一套弄坏。
        if (_backdrop == BarBackdrop.Acrylic) return nint.Zero;

        // lParam 低 16 位是 x、高 16 位是 y，都是**有符号**的屏幕坐标：
        // 窗口挪到主屏左边或上边的副屏时会是负数，当成无符号会瞬间变成六万多。
        var screenX = (short)(lParam & 0xFFFF);
        var screenY = (short)((lParam >> 16) & 0xFFFF);

        var local = PointFromScreen(new Point(screenX, screenY));

        // **只给左右两条边。** 上下与四个角一律当客户区（也就是"拖着走"）。
        //
        // 这是真机上定的：纵向拉高之后字号、封面、行数都不跟着长，
        // 多出来的高度就是一片空 —— 用户反馈「纵向放大之后太丑了」。
        // 高度改由 AppSettings 钳在一个能看的区间里，不再让用户去调。
        //
        // 高度轴那两档（SideBySide / ShowPrevious）没有作废：它们照旧按当前高度生效，
        // 只是这个高度现在来自设置与钳制，而不是来自拖动。
        var left = local.X <= ResizeBorder;
        var right = local.X >= ActualWidth - ResizeBorder;

        var hit = (left, right) switch
        {
            (true, _) => Win32.HTLEFT,
            (_, true) => Win32.HTRIGHT,
            _ => Win32.HTCLIENT,
        };

        handled = true;
        return hit;
    }

    /// <summary>
    /// 系统模态缩放循环期间的两件事：把裁刀换成圆的，以及把每帧的渲染成本压下去。
    ///
    /// **为什么需要这个。** 这个窗口壳是 per-pixel-alpha 的分层窗口
    /// （<c>AllowsTransparency=True</c> → <c>UpdateLayeredWindow</c>），圆角完全由内容画
    /// （<c>Plate</c> / <c>Glow</c> 的 <c>CornerRadius</c>，距窗口边 6px =
    /// <see cref="BarLayout.PlateInset"/>）。拖边时 HWND 矩形由 DefWindowProc 的循环**当帧**改掉，
    /// 而那张分层表面要晚若干帧才推上去 —— 往里收的那几帧，滞后的旧表面被新的窗口矩形
    /// **直着**裁掉，圆弧被切成直角，下一帧追上又变回来。肉眼看到的就是
    /// 「一下子有圆角一下子回到方形」，频率跟着鼠标移动，停手那一帧必定追上，
    /// 所以拖完之后怎么看都是对的。
    ///
    /// 几何上可以算出这个症状的门槛：滞后 ≤ 6px 时裁刀落在透明留白里，肉眼看不出来；
    /// 滞后 ≥ 6 + 圆角半径 时那一角完全变成直角。**所以慢拖不该闪、快拖才闪**——
    /// 这条是可证伪的预言，症状对不上就说明这个机制不成立。
    ///
    /// 亚克力档整段跳过挂区域：那一档的圆角是 DWM 裁的，装窗口区域会让它**整个失效**。
    /// 减负那半边对它无害（它本来就没有投影）。
    /// </summary>
    private nint SizingHook(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        switch (msg)
        {
            case Win32.WM_ENTERSIZEMOVE:
                BeginSizing();
                break;

            // **区域要挂在这里，不能挂在 WM_SIZE 上。**
            // WM_SIZING 带着"将要"变成的矩形、在窗口真的改之前发；
            // WM_SIZE 是改完之后才发的，那时候挂等于永远晚一步 ——
            // 往外拉时区域比窗口小（它在裁，没问题），
            // **往里收时区域比窗口大，实际裁刀退化成窗口矩形本身，也就是直角**。
            // 而这恰好就是"拖右边、右边冒方角"的那个症状。
            //
            // 实测数据（探针）：1750ms 里窗口改了 150 次、渲染出了 350 帧、
            // 单步最大 135px。渲染并没有落后，落后的是我挂区域的时机。
            case Win32.WM_SIZING:
            {
                MarkGeometryTouched();

                // WM_SIZING 只在模态缩放循环里发，所以收到它就说明**还在循环里**：
                // 看门狗先前若已收过尾（用户按着鼠标停住超过 700ms 时它会先收尾），
                // 这里重新进入缩放状态，区域、减负、藏光一起挂回去。BeginSizing 也负责给看门狗续命。
                BeginSizing();

                var proposed = Marshal.PtrToStructure<Win32.RECT>(lParam);
                ApplySizingRegion(proposed.Width, proposed.Height);

                // 副歌光在这里藏，**不在 BeginSizing 里藏**：拖着窗口移动走的也是
                // WM_ENTERSIZEMOVE，在那里藏的话每拖一下光就闪没一次。
                // 只有真的改尺寸（才会发 WM_SIZING）时折行才会变、旧位图才对不上字。
                _glow.Suspend();
                break;
            }

            case Win32.WM_SIZE:
                if (_sizing)
                {
                    RestartSizingWatchdog();

                    // 兜底：WM_SIZING 只在模态循环里发，别的路径（还原几何、
                    // 热键改尺寸）走不到那儿。
                    if (Win32.GetWindowRect(_hwnd, out var now))
                    {
                        ApplySizingRegion(now.Width, now.Height);
                    }
                }

                break;

            case Win32.WM_MOVING:
                MarkGeometryTouched();

                // 拖着移动超过 0.7 秒时，投影与频谱不该被看门狗提前装回。
                if (_sizing) RestartSizingWatchdog();
                break;

            case Win32.WM_EXITSIZEMOVE:
                EndSizing();
                break;
        }

        // 一律不置 handled：这几条消息正常的处理还得照走。
        return nint.Zero;
    }

    private void BeginSizing()
    {
        // 每次都续命，不只是进入循环那一次：见 _sizingWatchdog 上的说明。
        RestartSizingWatchdog();
        if (_sizing) return;
        _sizing = true;

        // 投影是每帧一次全图模糊加一层中间表面，而分层窗口每帧还要把结果整张交给 ULW。
        // 摘掉它，滞后的帧数直接下降 —— 这半边既是修复也是判据：
        // 只减负就明显变好，说明机制确实是"表面追不上窗口"。
        _plateEffect = Plate.Effect;
        Plate.Effect = null;

        // 33fps 的 Render 优先级定时器在拖动期间纯属和缩放抢渲染。
        if (_spectrumTimer is { IsEnabled: true })
        {
            _spectrumTimer.Stop();
            _spectrumSuspended = true;
        }
    }

    /// <summary>从现在起再等 700ms 没动静才收尾。</summary>
    private void RestartSizingWatchdog()
    {
        if (_sizingWatchdog is null)
        {
            _sizingWatchdog = new DispatcherTimer(DispatcherPriority.Input, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(SizingWatchdogMs),
            };
            _sizingWatchdog.Tick += OnSizingWatchdog;
        }

        _sizingWatchdog.Stop();
        _sizingWatchdog.Start();
    }

    /// <summary>缩放 / 移动循环里多久没有任何消息就当循环已被打断。</summary>
    internal const int SizingWatchdogMs = 700;

    private void OnSizingWatchdog(object? sender, EventArgs e) => EndSizing();

    private void EndSizing()
    {
        _sizingWatchdog?.Stop();
        if (!_sizing) return;
        _sizing = false;

        // 先卸区域：它是这里唯一一个"忘了收就留下痕迹"的东西。
        _regionWidth = 0;
        _regionHeight = 0;
        if (_hwnd != nint.Zero) Win32.SetWindowRgn(_hwnd, nint.Zero, true);

        Plate.Effect = _plateEffect;
        _plateEffect = null;

        // 尺寸定了：按新的折行重拍重算（下一轮排版之后）。
        _glow.Resume();

        if (_spectrumSuspended)
        {
            _spectrumSuspended = false;
            if ((_spectrum is not null || _spectrumCollapsing || _stage.NeedsFrames || MarqueeMoving) && !_closed) StartFrameTimer();
        }

        // 副歌灯管单独看：缩放前定时器可能是停着的（灯稳稳亮着），缩放中途换到副歌、开始通电时 Render 不开定时器。
        // 它按自己的钟现算，晚接上的那几拍会直接追到此刻。
        EnsureGlowFrames();

        // 只改宽度的那条路就在这里存：缩放没有别的「松手」可等。
        FlushGeometry();
    }

    private void ApplySizingRegion(int width, int height)
    {
        // 亚克力档的圆角归 DWM 裁，挂区域会把 DWMWCP_ROUND 整个废掉。这道闸不能省。
        if (_backdrop == BarBackdrop.Acrylic) return;
        if (_hwnd == nint.Zero) return;
        if (width <= 0 || height <= 0) return;

        // 同一个尺寸不必重挂：一次拖动会来一两百拍，每拍建一个 GDI 区域没必要。
        if (width == _regionWidth && height == _regionHeight) return;

        var radius = SizingRegionRadius(Plate.CornerRadius.TopLeft, _dpiScale, width, height);

        // 右 / 下是开区间，要 +1 才盖满；椭圆宽高是半径的两倍。
        var region = Win32.CreateRoundRectRgn(
            0, 0, width + 1, height + 1, radius * 2, radius * 2);

        if (region == nint.Zero) return;

        // bRedraw=false：循环里每帧本来就会重画，再逼一次纯属浪费。
        // **成功之后区域归系统所有，失败才由我们回收** —— 反过来写就是每帧漏一个 GDI 对象。
        if (Win32.SetWindowRgn(_hwnd, region, false) == 0)
        {
            Win32.DeleteObject(region);
            return;
        }

        _regionWidth = width;
        _regionHeight = height;
    }

    /// <summary>
    /// 缩放期间那个圆角区域的半径（设备像素）。
    ///
    /// = 内容画的圆角 + 那圈透明留白，于是区域整个落在 <c>Plate</c> 之外：
    /// 稳态下它什么都不裁（只轻微啃到投影的四个角），只在表面滞后的那几帧里当那把圆刀。
    /// 圆角值从 <c>Plate</c> 上读回来而不是再算一遍 —— 两处各算一遍迟早会不一致。
    /// </summary>
    internal static int SizingRegionRadius(double cornerRadius, double dpiScale, int width, int height)
    {
        var scale = dpiScale > 0 && double.IsFinite(dpiScale) ? dpiScale : 1.0;
        var radius = (int)Math.Round((cornerRadius + BarLayout.PlateInset) * scale);

        // 半径超过短边一半时 CreateRoundRectRgn 会给出一个意外的形状（角互相咬到一起）。
        // 歌词条的最小尺寸是 260x96，正常情况下够不着这条，但 DPI 很高时算出来会逼近。
        return Math.Clamp(radius, 0, Math.Max(0, Math.Min(width, height) / 2));
    }

    /// <summary>鼠标在不在那颗解锁按钮上（范围放宽了一圈）。</summary>
    private bool IsOverUnlock(nint lParam)
    {
        try
        {
            var screenX = (short)(lParam & 0xFFFF);
            var screenY = (short)((lParam >> 16) & 0xFFFF);
            var local = PointFromScreen(new Point(screenX, screenY));

            var origin = LockButton.TransformToAncestor(this).Transform(new Point(0, 0));
            var rect = new Rect(origin, new Size(LockButton.ActualWidth, LockButton.ActualHeight));
            rect.Inflate(UnlockHitPadding, UnlockHitPadding);

            return rect.Contains(local);
        }
        catch (InvalidOperationException)
        {
            // 还没走完第一轮布局，问不出按钮在哪。这时候整条都当穿透 ——
            // 至少还能从托盘解锁，而不是把一块点不动的东西钉在屏幕上。
            return false;
        }
    }

    /// <summary>正在拖着歌词条走。</summary>
    private bool _dragging;

    /// <summary>抓住的那一点离窗口左上角多远（DIP）。</summary>
    private Vector _dragGrab;

    /// <summary>
    /// 拖动自己跟着鼠标挪，**不用 <c>DragMove</c>**。
    ///
    /// DragMove 走的是系统的移动循环，而 Windows 贴靠就长在那个循环里：拖到屏幕边角，歌词条会被撑成半屏
    /// 或四分之一屏，排版却只按最高 <see cref="AppSettings.MaxBarHeight"/> 设计，多出来的全是空白
    /// （用户 2026-12-23 的截图：990x555，封面和字还是原来那么大）。不进那个循环就没有贴靠，也没有贴靠预览框。
    /// </summary>
    private void OnDragStart(object sender, MouseButtonEventArgs e)
    {
        if (_locked || e.ButtonState != MouseButtonState.Pressed) return;

        // 点在按钮上时不拖 —— 否则轻微的手抖会让点击变成拖动，按钮永远点不中。
        if (e.OriginalSource is DependencyObject source && IsWithinControls(source)) return;

        if (!Win32.GetCursorPos(out var cursor) || !CaptureMouse()) return;
        BeginDrag(cursor.X, cursor.Y);
    }

    private void OnDragMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_dragging) return;

        // 抬起那一下没收到（锁屏、UAC 盖上来）：鼠标早松了，别让窗口接着粘在光标上。
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndDrag();
            return;
        }

        if (Win32.GetCursorPos(out var cursor)) DragTo(cursor.X, cursor.Y);
    }

    /// <summary>坐标是屏幕物理像素（下同）。</summary>
    internal void BeginDrag(int cursorX, int cursorY)
    {
        if (!Win32.GetWindowRect(_hwnd, out var rect)) return;

        _dragGrab = new Vector(cursorX - rect.Left, cursorY - rect.Top) / _dpiScale;
        _dragging = true;
    }

    internal void DragTo(int cursorX, int cursorY)
    {
        if (!_dragging || !Win32.GetWindowRect(_hwnd, out var rect)) return;

        var (x, y) = BarGeometry.DragTarget(cursorX, cursorY, _dragGrab, _dpiScale);
        if (x == rect.Left && y == rect.Top) return;

        // 与系统的移动循环同样减负（摘投影、停频谱），真的挪动了才减：只点一下不该闪。
        // 每一步都续命，停住 700ms 看门狗会先装回来。
        BeginSizing();
        MarkGeometryTouched();
        Win32.SetWindowPos(_hwnd, nint.Zero, x, y, 0, 0,
            Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOOWNERZORDER | Win32.SWP_NOACTIVATE);
    }

    internal void EndDrag()
    {
        if (!_dragging) return;
        _dragging = false;

        if (IsMouseCaptured) ReleaseMouseCapture();
        EndSizing();

        // 中途停住超过 700ms 时看门狗先收过尾，EndSizing 就什么都不做：这里补一次。已经报过的不会再报。
        FlushGeometry();
    }

    /// <summary>用户动过位置或尺寸、还没报出去。</summary>
    private bool _geometryDirty;

    /// <summary>用户亲手挪了 / 拉了一步：等收尾时报；程序自己还没落实的落点（<see cref="_placement"/>）就此作废。</summary>
    private void MarkGeometryTouched()
    {
        _geometryDirty = true;
        _placement = null;
    }

    /// <summary>
    /// 用户动过就报一次 <see cref="GeometryChanged"/>。拖动与缩放的每条收尾路径都调它，动过一次只报一次；
    /// 只点一下没挪的不报。看门狗在拖动途中收尾时也报（之后真的再也收不到松手的话，至少停住时的位置存下来了）。
    /// </summary>
    private void FlushGeometry()
    {
        if (!_geometryDirty) return;
        _geometryDirty = false;
        GeometryChanged?.Invoke();
    }

    private bool IsWithinControls(DependencyObject source)
    {
        for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, ControlsScrim) || ReferenceEquals(node, MediaScrim)) return true;
            if (ReferenceEquals(node, FavoriteButton)) return true;
        }

        return false;
    }

    // ==================== 锁定 ====================

    /// <summary>
    /// 锁定 = 除了右上角那颗锁，其余全部点击穿透。
    ///
    /// **刻意不用 <c>WS_EX_TRANSPARENT</c>。** 那个扩展样式是整窗生效的：加上之后窗口
    /// 收不到任何鼠标消息，解锁就只剩托盘和热键两条路，而热键默认一个都不绑 ——
    /// 用户锁上之后基本找不回来。改成在 <see cref="HitTestHook"/> 里逐点回
    /// <c>HTTRANSPARENT</c>，就能一边穿透一边留一个解锁入口。
    /// </summary>
    public void ApplyLock(bool locked)
    {
        _locked = locked;

        LockButton.Tag = locked ? LockedGlyph : UnlockedGlyph;
        LockButton.ToolTip = locked ? "已锁定，点这里解锁" : "锁定（锁定后除了这颗锁，点击都会穿透过去）";

        // 锁定时只留这一颗按钮：另外几个点不到（它们在穿透区里），
        // 留着只会让人以为"按钮坏了"。
        var others = locked ? Visibility.Collapsed : Visibility.Visible;
        SettingsButton.Visibility = others;
        CloseButton.Visibility = others;
        SyncHideButton();

        FadeControls(show: IsMouseOver);
    }

    // ==================== 藏 Apple Music ====================

    /// <summary>
    /// Apple Music 此刻藏没藏起来。**由 App 那层推进来**，因为真正的状态在
    /// <c>AppSettings.AppleMusicHidden</c> 上，而托盘那一项也在改它 ——
    /// 窗口自己记一份就迟早会和托盘对不上。
    /// </summary>
    public void ApplyAppleMusicHidden(bool hidden)
    {
        _appleMusicHidden = hidden;

        HideAppleMusicButton.Tag = hidden ? HiddenGlyph : VisibleGlyph;
        HideAppleMusicButton.ToolTip = hidden
            ? "Apple Music 已藏到屏幕外，点这里拿回来"
            : "把 Apple Music 藏到屏幕外（歌词照常走）";

        // 藏起来之后这颗按钮就是拿回窗口的第二个入口（第一个是托盘），
        // 所以非常态要看得出来：从那一排次要色里提到正文色。
        //
        // **刻意不用朱红。** 这个窗口上朱红（#C8402C）只归「≈」那一个标记，
        // 多一个红点就等于多一件"要注意的事"，而藏起来是用户自己刚点的，
        // 他知道自己干了什么，只需要认得出入口。（副歌光的红 #F0504F 是另一个、另定的语义，
        // 只贴在字上，不是按钮的状态色 —— 也不要拿它给按钮用。）
        HideAppleMusicButton.Foreground =
            (hidden ? _textBrush : _mutedBrush) ?? HideAppleMusicButton.Foreground;
    }

    /// <summary>
    /// 这颗按钮该不该露出来。
    ///
    /// 锁定时整条穿透，只留那把锁；窄到连传输控制都放不下时右上角已经很挤，
    /// 再挤一颗会盖掉大半句译文 —— 而托盘里那一项永远在，不会因此丢掉入口。
    /// </summary>
    private void SyncHideButton() =>
        HideAppleMusicButton.Visibility = !_locked && _showMediaControls
            ? Visibility.Visible
            : Visibility.Collapsed;

    // ==================== 几何 ====================

    /// <summary>
    /// 按配置摆放，并校验它还落在某块屏幕上。
    /// 副屏拔掉、分辨率改小、配置被手改，都会让歌词条跑到永远看不见的地方。
    /// </summary>
    public void RestoreGeometry(AppSettings settings) =>
        // 配置里存 null 表示"还没摆过"；BarGeometry 那边用 NaN 表达同一件事，
        // 它是纯函数、不该知道配置的序列化形状。
        MoveTo(BarGeometry.Place(
            settings.BarLeft ?? double.NaN,
            settings.BarTop ?? double.NaN,
            settings.BarWidth,
            settings.BarHeight,
            Screens(),
            settings.BarScale ?? double.NaN));

    /// <summary>
    /// 摆回默认位置：主屏右下角，宽度不变（托盘上的入口，歌词条跑到看不见的地方时用）。锁着、藏着都照样挪；会存。
    /// </summary>
    public void ResetPosition()
    {
        if (_closed) return;
        EndDrag();
        MoveTo(BarGeometry.Default(Width, Height, Screens()));
        _geometryDirty = true;
        FlushGeometry();
    }

    /// <summary>屏幕列表从哪来。测试换成固定的几块（本机只有一块 100% 的屏，而且测试窗口不能出现在它上面）。</summary>
    internal Func<IReadOnlyList<BarScreen>> Screens { get; set; } = BarScreens.Current;

    /// <summary>还没落实的落点。建句柄之前只能先记着，见 <see cref="ApplyPlacement"/>。</summary>
    private BarPlacement? _placement;

    private void MoveTo(BarPlacement target)
    {
        _placement = target;
        Width = target.Width;
        Height = target.Height;

        if (_hwnd != nint.Zero)
        {
            ApplyPlacement();
            return;
        }

        // 句柄还没建：给 WPF 一个大致的位置，好让窗口一开始就建在对的那块屏幕上。
        Left = target.Left;
        Top = target.Top;
    }

    /// <summary>
    /// 按物理像素把窗口摆到 <see cref="_placement"/>，不靠 <c>Left / Top</c>。
    ///
    /// <c>Left / Top</c> 用谁的缩放解释前后不一致：建句柄之前，WPF 逐块屏幕拿「物理矩形 ÷ 那块屏自己的缩放」去套这个点，
    /// 第一块套得上的算数，一块都套不上就交给系统随便放；建好之后一律按窗口此刻所在屏幕的缩放。几块屏幕缩放不同时，
    /// 同一个数前后能指到两个地方。物理像素只有一种意思。
    ///
    /// 摆两遍：先只挪位置，挪到缩放不同的屏幕上时系统会通知 WPF 按新缩放改大小；再核对一遍，还差着就连大小一起写。
    /// </summary>
    private void ApplyPlacement()
    {
        if (_placement is not { } target || _hwnd == nint.Zero) return;

        SettleAt(target);

        // 隐藏着的窗口换屏时，缩放变化的通知可能要到显示那一刻才来，来了之后系统会按它自己的建议再摆一次。
        // 露出来之后再核对一遍；期间被用户拖过就不再管。
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_closed || _placement != target) return;
            _placement = null;
            SettleAt(target);
        });
    }

    private void SettleAt(BarPlacement target)
    {
        const uint Flags = Win32.SWP_NOZORDER | Win32.SWP_NOOWNERZORDER | Win32.SWP_NOACTIVATE;

        for (var pass = 0; pass < 2; pass++)
        {
            if (!Win32.GetWindowRect(_hwnd, out var now)) return;
            if (now.Left == target.X && now.Top == target.Y && now.Width == target.PixelWidth && now.Height == target.PixelHeight) return;

            Win32.SetWindowPos(_hwnd, nint.Zero, target.X, target.Y, target.PixelWidth, target.PixelHeight,
                pass == 0 ? Flags | Win32.SWP_NOSIZE : Flags);
        }
    }

    public void SaveGeometry(AppSettings settings)
    {
        if (!double.IsFinite(Left) || !double.IsFinite(Top)) return;

        settings.BarLeft = Left;
        settings.BarTop = Top;
        settings.BarScale = _dpiScale;
        settings.BarWidth = Width;
        settings.BarHeight = Height;
    }

    // ==================== 渲染 ====================

    /// <summary>切歌时换封面。传 null 显示占位。</summary>
    public void SetArtwork(BitmapSource? image)
    {
        CoverBrush.ImageSource = image;
        CoverImage.Visibility = image is null ? Visibility.Collapsed : Visibility.Visible;
        CoverPlaceholder.Visibility = image is null ? Visibility.Visible : Visibility.Collapsed;

        // 流动封面那张糊掉的小图在这里算好（每首一次），之后每帧只做变换。
        _stage.SetArtwork(image);
    }

    /// <summary>
    /// 接上频谱来源。传 null 表示不显示柱子（设置里关了，或者环回捕获起不来）。
    ///
    /// 刷新用一个 30ms 的定时器拉，而不是让音频线程推 ——
    /// 音频回调每 21ms 来一次且跑在捕获线程上，推过来就要跨线程 marshal，
    /// 一秒四十多次的 BeginInvoke 是白白给 UI 线程添活。
    /// </summary>
    /// <param name="rest">
    /// 只是暂停（设置开着、歌词条开着）。新样式这时柱子收回地平线、留一道压暗的线，
    /// 恢复播放时从线上长出来；Legacy 照最早的规矩整条撤掉。关开关、关歌词条一律整条撤掉。
    /// </param>
    /// <summary>
    /// 这一拍频谱要分析器切多少段。见 <see cref="SpectrumView.BandsFor"/> ——
    /// 控制器每拍把它交给 <c>SpectrumMonitor.Bands</c>，「一根线一个频点」才成立。
    /// </summary>
    internal int DesiredSpectrumBands => Spectrum.DesiredBands;

    public void AttachSpectrum(SpectrumMonitor? monitor, bool rest = false)
    {
        // 关掉之后不再接新的来源：否则一句迟到的 AttachSpectrum 会把定时器重新建起来，
        // 而这个窗口已经没人会再关它了（OnClosed 只跑一次）。
        if (_closed) return;

        _spectrum = monitor;
        _lastSpectrumFrame = -1;

        if (monitor is null)
        {
            // Opacity > 0：此前确实在显示。从没出现过的频谱不该因为一次暂停冒出一道线来。
            if (rest && Spectrum.Appearance != BarSpectrumStyle.Legacy && Spectrum.Opacity > 0)
            {
                Spectrum.Resting = true;
                Spectrum.ClearSweep();
                _spectrumCollapsing = true;
                StartFrameTimer();
                return;
            }

            _spectrumCollapsing = false;

            // 同一条定时器还在推纯音乐动效、副歌灯管与滚动的歌词：那边还要帧就留着它，Tick 里自己会在都不要时停。
            if (!_stage.NeedsFrames && !_glow.NeedsFrames && !MarqueeMoving) _spectrumTimer?.Stop();
            Spectrum.BeginAnimation(OpacityProperty, null);
            Spectrum.Opacity = 0;
            Spectrum.Resting = false;
            Spectrum.ClearSweep();
            Spectrum.Update([]);
            return;
        }

        _spectrumCollapsing = false;
        Spectrum.Resting = false;
        StartFrameTimer();
        Spectrum.BeginAnimation(
            OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(240)));
    }

    private DispatcherTimer CreateSpectrumTimer()
    {
        // 30ms ≈ 33fps。再快肉眼看不出，再慢柱子会开始一顿一顿。
        var timer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(30),
        };

        // 这条定时器现在同时推好几样东西：频谱、纯音乐动效（InstrumentalStage）、副歌灯管（ChorusGlowLayer：
        // 通电、余温、底鼓上的涌亮）、放不下时滚动的歌词。
        // **只能是一条**：两条 30ms 的定时器各自 InvalidateVisual 的话，分层窗口一拍可能推两次
        // UpdateLayeredWindow，整面的代价付两遍。两边都不要帧了才停。
        // 底鼓来了会提前推一拍（KickFrame），推完把这条定时器重新对齐，还是一条。
        timer.Tick += ErrorNet.Steady(() => RunFrame(timer));
        return timer;
    }

    /// <summary>那条 30ms 定时器的一拍：先推频谱，再推滚动、灯管与动效；都不要帧了就停。</summary>
    private void RunFrame(DispatcherTimer timer)
    {
        var now = _frameClock.Elapsed.TotalSeconds;
        var seconds = now - _lastFrameAt;
        _lastFrameAt = now;

        DrainKicks();

        var monitor = _spectrum;
        var spectrumBusy = true;
        if (monitor is null)
        {
            // 暂停：往地平线收，收完就不再为频谱要帧。
            if (!(_spectrumCollapsing && Spectrum.Collapse()))
            {
                _spectrumCollapsing = false;
                spectrumBusy = false;
            }
        }
        else
        {
            // 完全静音时 WASAPI 不投递数据包，分析器收不到任何东西 ——
            // 不主动让它衰减的话柱子会定格，看着像程序卡死了。
            if (monitor.FrameCount == _lastSpectrumFrame) monitor.Fade();
            else _lastSpectrumFrame = monitor.FrameCount;

            // 换行那道光：取粒子消散此刻的扫描线。两层都铺满 Root，坐标原样可用。
            if (Dissolve.CurrentSweep is { } sweep) Spectrum.SetSweep(sweep.X, sweep.Progress);
            else Spectrum.ClearSweep();

            Spectrum.Update(monitor.Values);
        }

        // 放不下的那一行在滚：同一条定时器推（不另开一条，理由见 CreateSpectrumTimer）。走完了就不再要帧。
        var marqueeBusy = AdvanceMarquee(seconds);

        // 副歌灯管：按它自己的钟现算（通电、余温、底鼓涌亮），每一拍都可以调。
        _glow.Tick();
        var glowBusy = _glow.NeedsFrames;

        if (_stage.NeedsFrames) AdvanceStage(seconds, monitor);
        else if (!spectrumBusy && !marqueeBusy && !glowBusy) timer.Stop();
    }

    /// <summary>
    /// 把 KickFeed 里攒下的底鼓取出来：副歌灯管当场拿走（按起音时刻算，换成它那个钟的毫秒），
    /// 纯音乐动效的那一份留到它下一次推一步。只能在这里取 —— 两处各取各的话，谁先取谁拿走，另一边就漏了那一下。
    /// </summary>
    private void DrainKicks()
    {
        if (_kicks is null) return;

        _kickEvents.Clear();
        _kicks.Drain(_kickEvents);
        foreach (var kick in _kickEvents)
        {
            _glow.AddKick(kick.Timestamp * 1000.0 / System.Diagnostics.Stopwatch.Frequency, kick.Strength);
            _stageKicks.Add(kick);
        }

        // 动效一直不要帧时别无限攒（原来攒在 KickFeed 里也是最多 16 下）。
        if (_stageKicks.Count > 16) _stageKicks.RemoveRange(0, _stageKicks.Count - 16);
    }

    /// <summary>
    /// 认底鼓那一路。控制器每次同步环回都调，同一个就什么都不做。
    /// </summary>
    internal void AttachKicks(KickFeed? feed)
    {
        if (_closed) feed = null;
        if (ReferenceEquals(feed, _kicks)) return;

        if (_kicks is not null) _kicks.Kicked -= OnKickFromCapture;
        _kicks = feed;
        _stageKicks.Clear();
        if (feed is not null) feed.Kicked += OnKickFromCapture;
    }

    /// <summary>
    /// **捕获线程上**：认出一下底鼓。不等下一拍定时器（最多 30ms），马上往 UI 线程投一帧 —— 用户要的是「准」。
    /// 只投活，不碰任何 UI。
    /// </summary>
    private void OnKickFromCapture()
    {
        if (_closed || Interlocked.Exchange(ref _kickFramePosted, 1) == 1) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, _kickFrame ??= KickFrame);
    }

    private void KickFrame()
    {
        Volatile.Write(ref _kickFramePosted, 0);

        // 缩放中定时器停着，那时不画（EndSizing 会按要不要帧接回来）；藏着的时候也不画。
        if (_closed || _sizing || _asleep) return;

        // 先取出来：副歌灯管拿到这一下才知道自己要不要帧（灯稳稳亮着、没有底鼓时定时器是停着的）。
        DrainKicks();

        // 动效没在演（暂停、关着）、灯管也不要帧：等定时器自己的节奏（它多半停着）。
        if (!_stage.NeedsFrames && !_glow.NeedsFrames) return;

        _spectrumTimer ??= CreateSpectrumTimer();
        var timer = _spectrumTimer;
        RunFrame(timer);

        // 从这一刻重新数 30ms：否则下一拍可能紧跟着到，一拍推两次 UpdateLayeredWindow。
        // 定时器原来停着（只为灯管要帧）也在这里开起来；RunFrame 里判过都不要帧了就不开。
        if (!_stage.NeedsFrames && !_glow.NeedsFrames && !MarqueeMoving && _spectrum is null && !_spectrumCollapsing) return;
        timer.Stop();
        timer.Start();
    }

    /// <summary>
    /// 把那条 30ms 的定时器开起来（频谱、纯音乐动效、副歌灯管、滚动的歌词共用）。
    /// 除了 <see cref="KickFrame"/> 都从这里开，所以「藏着就不开」只要守这一处：要帧的那几方各有各的入口，
    /// 其中 <see cref="SyncStage"/> 每拍都来，藏着时照样来。
    /// </summary>
    private void StartFrameTimer()
    {
        if (_closed || _asleep) return;
        _spectrumTimer ??= CreateSpectrumTimer();
        _spectrumTimer.Start();
    }

    /// <summary>
    /// 藏好了（淡出走完、窗口已经 Hide）。这期间不出帧、不画流动封面。
    ///
    /// 不能指望「要不要帧」自己变成否：藏着的时候控制器不出帧（<c>BarFrameGate</c>），窗口记着的还是藏起来之前那一刻的
    /// 「在放」，动效、灯管、滚到一半的歌词就一直要帧 —— 实测藏着 3 秒里新建 36 张流动封面、吃 60–125ms CPU。
    /// </summary>
    private bool _asleep;

    /// <summary>那条定时器此刻开着没有。测试用。</summary>
    internal bool FramesRunning => _spectrumTimer is { IsEnabled: true };

    private void Sleep()
    {
        if (_asleep || _closed) return;
        _asleep = true;

        EndSizing();
        FlushGeometry();
        _spectrumTimer?.Stop();
        _stageKicks.Clear();

        // 播到一半的换行消散直接收场：它自己订阅着 CompositionTarget.Rendering，藏起来之后没有人看。
        Dissolve.Cancel();
        _stage.Sleep();
    }

    /// <summary>
    /// 要露出来了：流动封面当场按此刻的封面与配色补一张，谁还要帧就把定时器接上。
    /// 滚到一半的歌词靠这里接着滚 —— 同一句的话随后那次 Render 不引起排版，没有别人会来开定时器。
    /// </summary>
    private void Wake()
    {
        if (!_asleep) return;
        _asleep = false;

        _stage.Wake();
        _lastFrameAt = _frameClock.Elapsed.TotalSeconds;
        if (_spectrum is not null || _spectrumCollapsing || _stage.NeedsFrames || _glow.NeedsFrames || MarqueeMoving) StartFrameTimer();
    }

    /// <summary>
    /// Apple Music 里跳转过（控制器在 SMTC 报位置跳变、歌词面板里点过一下时调）：副歌逐字从这一句开头重新计时。
    /// 跳完还在同一句时帧被判重、不会再画，只能从这里告诉它（见 <see cref="ChorusGlowLayer.RestartWords"/>）。
    /// </summary>
    /// <param name="leadInMs">再多等多久才开始填：点歌词面板那条路传（鼠标钩子比 Apple Music 先知道这一下）。</param>
    public void RestartWords(double leadInMs = 0)
    {
        if (_closed) return;
        _glow.RestartWords(leadInMs);
        EnsureGlowFrames();
    }

    /// <summary>
    /// Apple Music 出声的那个进程连续静了多久（控制器按环回捕获接上 / 摘下；null = 不知道）。副歌逐字靠它在
    /// 「从 Apple Music 外面暂停、SMTC 晚 10 秒才报」时停表（见 <see cref="ChorusGlowLayer.AudioSilentForMs"/>）。
    /// </summary>
    internal void AttachSilence(Func<long>? silentForMs)
    {
        if (_closed) silentForMs = null;
        _glow.AudioSilentForMs = silentForMs;
    }

    /// <summary>副歌灯管要帧（通电、余温、底鼓涌亮还没走完）而定时器停着：开起来。缩放中不开，EndSizing 会接回来。</summary>
    private void EnsureGlowFrames()
    {
        if (_closed || _sizing || _spectrumTimer is { IsEnabled: true }) return;
        if (_glow.NeedsFrames) StartFrameTimer();
    }

    /// <summary>
    /// 按上一帧与当前设置重判纯音乐动效该不该演，要帧就把定时器开起来。
    /// 出帧与改设置都会调：控制器在帧内容没变时不出帧，而拨开关的那一刻帧恰恰是不变的。
    /// </summary>
    private void SyncStage(AppSettings settings)
    {
        _stage.SetTarget(settings.BarInstrumentalShow && _instrumentalFrame, _framePlaying);

        // 缩放中不开：EndSizing 会按 NeedsFrames 接回来。
        if (_stage.NeedsFrames && !_sizing && _spectrumTimer is not { IsEnabled: true }) StartFrameTimer();
    }

    /// <summary>纯音乐动效推一步。封面的位置每拍现取：排版随时会变（换档、换字号）。</summary>
    private void AdvanceStage(double seconds, SpectrumMonitor? monitor)
    {
        var cover = Rect.Empty;
        if (CoverHost.IsVisible && CoverHost.ActualWidth > 0)
        {
            try
            {
                cover = new Rect(CoverHost.TranslatePoint(new Point(0, 0), Root), CoverHost.RenderSize);
            }
            catch (InvalidOperationException)
            {
                // 还没挂上可视树（首帧、关窗途中）：这一拍不画光圈。
            }
        }

        // 底鼓按起音时刻算年龄：这一帧上封面缩到的是「起音之后过了这么久」该在的位置，
        // 不管是哪一拍拿到的。
        _kickPulses.Clear();
        if (_stageKicks.Count > 0)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            foreach (var kick in _stageKicks)
            {
                var age = (now - kick.Timestamp) / (double)System.Diagnostics.Stopwatch.Frequency;
                _kickPulses.Add(new KickPulse(Math.Max(0, age), kick.Strength));
            }

            _stageKicks.Clear();
        }

        _stage.Advance(
            seconds, monitor?.Values, Spectrum, cover,
            CoverPlate.CornerRadius.TopLeft, _layoutPadding, Plate.CornerRadius.TopLeft, _kickPulses);
    }

    /// <summary>
    /// 当前这个**窗口壳**用的是哪一档背景。构造时定死，之后不变 ——
    /// App 靠它判断换档要不要重建窗口（<c>NeedsNewShell</c>），所以这里给的必须是壳。
    /// 配色此刻实际用的那一档在 <see cref="_currentBackdrop"/>，「封面渐变 ↔ 纯色」
    /// 就地换过之后两者会不一样。
    /// </summary>
    public BarBackdrop Backdrop => _backdrop;

    /// <summary>
    /// 换一套配色。渐变用动画过渡 —— 这个从容的换色正是 Apple Music 的观感。
    ///
    /// 用**当前生效**的那一档，不是构造时的那一档：切歌换封面走的就是这个重载，
    /// 读错了会把用户刚改的背景档位在下一首歌弹回去。
    /// </summary>
    public void SetColors(CoverColors colors, bool animate) => SetColors(colors, animate, _currentBackdrop);

    public void SetColors(CoverColors colors, bool animate, BarBackdrop backdrop)
    {
        _colors = colors;

        // 记住这一档，两参重载之后都按它走。**只影响配色**，窗口壳（_backdrop）不动 ——
        // 壳一旦建好就换不了，见 _currentBackdrop 上的说明。
        _currentBackdrop = backdrop;

        // 亚克力模式下文字明暗跟着**系统主题**走，不跟着封面走 ——
        // 那层玻璃背后是什么完全不可控，拿封面亮度去定黑白字是没有依据的。
        var palette = backdrop == BarBackdrop.Acrylic
            ? CoverPalette.ForAcrylic(colors, SystemBackdrop.IsSystemDark())
            : colors;

        Color from, to, glow;

        if (backdrop == BarBackdrop.Acrylic && _acrylicActive)
        {
            // 玻璃自己就是背景，渐变必须让开（全透明），否则会把它整个盖住。
            // 封面只以一层很淡的着色参与，让人认得出这是哪张专辑。
            from = Colors.Transparent;
            to = Colors.Transparent;

            var tint = ToColor(colors.GradientFrom);
            glow = Color.FromArgb((byte)(CoverPalette.AcrylicTintAlpha * 255), tint.R, tint.G, tint.B);
        }
        else if (backdrop == BarBackdrop.CoverGradient)
        {
            from = ToColor(colors.GradientFrom);
            to = ToColor(colors.GradientTo);

            // 柔光取渐变起点本身，压到很低的不透明度，只为了让平面的渐变有一点纵深。
            var g = from;
            glow = Color.FromArgb(colors.IsDark ? (byte)0x3A : (byte)0x28, g.R, g.G, g.B);
        }
        else
        {
            // 纯色，以及亚克力挂不上时的降级。两端同色、柔光关掉。
            from = ToColor(palette.GradientFrom);
            to = from;
            glow = Colors.Transparent;
        }

        AnimateStop(StopFrom, from, animate);
        AnimateStop(StopTo, to, animate);
        AnimateStop(GlowStop, glow, animate);

        ApplyDither(backdrop, from, to);

        // 原文、罗马音、译文的颜色归副歌灯管那一层管（副歌时字本身就是灯管，每一帧改色，见 ChorusGlowLayer）：
        // 这里只把配色交给它，主歌时它给出的就是这两个颜色。**别再直接给那三处赋画刷** —— 那样副歌一换配色就不亮了，
        // 而且那支画刷是和标题、按钮共用的，灯管每一帧改它的颜色会把它们一起染红。墙上的漫光在浅色底上压一档。
        _glow.SetPalette(palette.IsDark, palette.Text, palette.TextSecondary);

        var text = ToBrush(palette.Text);
        var muted = ToBrush(palette.TextSecondary);

        TitleText.Foreground = text;
        MetaText.Foreground = muted;
        NoticeText.Foreground = muted;

        // 上一句比译文还要退一档 —— 不透明度在 XAML 里给（0.55），
        // 这里只负责让它跟着配色走。
        PreviousText.Foreground = muted;
        CoverPlaceholder.Stroke = muted;
        LockButton.Foreground = muted;
        SettingsButton.Foreground = muted;
        CloseButton.Foreground = muted;

        // 那颗眼睛要按状态挑一支，所以先把两支都记下来再让它自己重刷一遍。
        _mutedBrush = muted;
        _textBrush = text;
        ApplyAppleMusicHidden(_appleMusicHidden);
        ApplyFavoriteLook(0);

        // 传输按钮用正文色而不是次要色：它们是要按的，不是要读的。
        PrevButton.Foreground = text;
        PlayPauseButton.Foreground = text;
        NextButton.Foreground = text;

        // 底衬：深色配色上压黑，浅色配色上压白。中性的一层，
        // 在封面渐变、亚克力、纯色三种背景上都成立。
        var scrim = new SolidColorBrush(palette.IsDark
            ? Color.FromArgb(0x5C, 0x00, 0x00, 0x00)
            : Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF));
        scrim.Freeze();

        // 两道分隔线比次要文字再淡一档：它们是分组记号，不是内容。
        // 和文字一样重的话，眼睛会先去读那根竖线。
        var hairline = new SolidColorBrush(Color.FromArgb(
            palette.IsDark ? (byte)0x38 : (byte)0x2E,
            palette.Text.R, palette.Text.G, palette.Text.B));
        hairline.Freeze();
        LyricDivider.Background = hairline;
        BandDivider.Background = hairline;

        ControlsScrim.Background = scrim;
        MediaScrim.Background = scrim;
        ProgressChip.Background = scrim;
        ProgressText.Foreground = muted;

        // 柱子用正文色压淡：它是气氛，不是信息，绝不能盖过歌词。
        // 0x4A 在实机上偏弱到几乎看不出在动，提到 0x6E。
        var bars = new SolidColorBrush(
            Color.FromArgb(0x6E, palette.Text.R, palette.Text.G, palette.Text.B));
        bars.Freeze();
        Spectrum.SetBrush(bars);

        // 新样式用封面的强调色 —— 蓝封面是冰蓝、橙封面是暖橙，见 SpectrumColors。
        // 峰值点与换行亮点仍用正文色：它们是「一下」，要比柱子本身更醒目。
        var accent = ToColor(SpectrumColors.Accent(palette));
        Spectrum.SetColors(ToColor(palette.Text), accent);

        // 纯音乐动效：压暗那层用卡片渐变的终点色（画布上的 pal.to），光圈与火星用同一个强调色。
        // 流动封面只在「封面渐变」这一档画，见 InstrumentalStage.SetColors。
        _stage.SetColors(
            ToColor(colors.GradientTo), accent,
            flowAllowed: backdrop == BarBackdrop.CoverGradient && _backdrop != BarBackdrop.Acrylic);
    }

    /// <summary>
    /// 只应用「外观」那一档设置。**每一拍都会调**，内部按签名判重。
    ///
    /// 必须与 <see cref="Render"/> 分开：控制器在帧内容没变时会早退，
    /// 而用户拖不透明度滑块的时候帧恰恰是不变的 —— 挂在 Render 上就变成
    /// "改了设置要等歌词跳到下一行才生效"。
    /// </summary>
    public void ApplySettings(AppSettings settings)
    {
        _settings = settings;

        // 排在签名判重之前：拨「纯音乐时的动效」开关不改观感签名，也要当场生效。
        SyncStage(settings);

        var revision = StyleRevision(settings);
        if (revision == _styleRevision) return;
        _styleRevision = revision;

        // 淡出途中不要抢那条动画，否则自动隐藏会变成"啪"地跳走。
        if (!_fadingOut)
        {
            BeginAnimation(OpacityProperty, null);
            Opacity = settings.BarOpacity;
        }

        // 亚克力的圆角由 DWM 裁，用户设的那个数在这个模式下不生效 ——
        // 设置界面上那个 Stepper 会相应变灰，不留一个调了没反应的控件。
        var cornerRadius = _backdrop == BarBackdrop.Acrylic ? AcrylicCornerRadius : settings.BarCornerRadius;
        Plate.CornerRadius = new CornerRadius(cornerRadius);
        Glow.CornerRadius = Plate.CornerRadius;
        Dither.CornerRadius = Plate.CornerRadius;

        // 「封面渐变 ↔ 纯色」可以就地换；换到/换离亚克力要重建窗口，那由 App 负责。
        //
        // 左边比的是 _currentBackdrop 而**不是** _backdrop：换过一次之后构造时那个值就过期了，
        // 拿它比会让「纯色 → 封面渐变 → 纯色 → 封面渐变」这种来回切从第三步起判成"没变"而整个跳过。
        // 右边两条仍然比 _backdrop，因为亚克力与否是**壳**的属性，就地换不了。
        if (settings.BarBackdrop != _currentBackdrop
            && settings.BarBackdrop != BarBackdrop.Acrylic
            && _backdrop != BarBackdrop.Acrylic)
        {
            SetColors(_colors, animate: true, settings.BarBackdrop);
        }

        if (settings.BarHoverControls != _hoverControls)
        {
            _hoverControls = settings.BarHoverControls;
            // 关掉"悬停才出"就等于常驻显示 —— 一个存了却不生效的开关比没有这个开关更糟。
            FadeControls(show: !_hoverControls || IsMouseOver);
        }

        // 必须排在 ApplyLayout 之前：频谱画在哪一条上取决于样式。
        if (Spectrum.Appearance != settings.BarSpectrumStyle)
        {
            Spectrum.Appearance = settings.BarSpectrumStyle;

            // 暂停中从新样式切到 Legacy：Legacy 暂停时本来就是整条撤掉的，照它的规矩收。
            if (Spectrum.Resting && settings.BarSpectrumStyle == BarSpectrumStyle.Legacy)
            {
                AttachSpectrum(null);
            }
        }

        ApplyLayout();
    }

    /// <summary>
    /// 会影响观感的那几项。只有它们变了才重新应用一遍 ——
    /// 这个方法每秒会被调好几次，无条件地去动一堆依赖属性是白白触发布局。
    /// </summary>
    private static int StyleRevision(AppSettings settings) => HashCode.Combine(
        settings.BarOpacity,
        settings.BarCornerRadius,
        settings.BarFontSize,
        settings.BarBackdrop,
        settings.BarHoverControls,
        settings.BarSpectrum,
        settings.BarSpectrumStyle);

    /// <summary>画一帧。</summary>
    public void Render(LyricFrame frame, AppSettings settings)
    {
        ApplySettings(settings);

        SetText(TitleText, frame.Track.Title.Length > 0 ? frame.Track.Title : "未在播放");
        if (_hasTrack == frame.Track.IsEmpty)
        {
            _hasTrack = !frame.Track.IsEmpty;
            ApplyFavoriteLook(0);
        }

        PeekFavoriteOnTrackChange(frame.Track);
        SetText(MetaText, BuildMeta(frame, showAlbum: true));

        // 这一句要不要亮副歌光。设置开关已经在控制器里并进 IsChorus 了；
        // 没有字就没有光（那也不会是副歌行 —— 检测器从不标空行）。
        var glowOn = frame.IsChorus && frame.HasLyric;

        // 换行了：**先给旧的一句拍照，再换字** —— 顺序反了拍到的就是新的一句。
        // 副歌光的新旧两份也在这一刻交给消散层，由同一条扫描线揭示 / 擦除。
        var lineChanged = frame.Original != _lastOriginal || frame.Translation != _lastTranslation;

        // 逐字从头计时只看原文与行号：译文晚到一拍也算一次换行（光要重拍），但这一句已经唱了的部分不能因此从头再来一遍。
        var wordsRestart = frame.Original != _lastOriginal || frame.LineIndex != _lastLineIndex;
        _lastLineIndex = frame.LineIndex;
        if (lineChanged)
        {
            var (incoming, outgoing, bleed) = _glow.PrepareLineChange(glowOn);
            StartLyricDissolve(incoming, outgoing, bleed);
        }

        // 文本没变就不赋值：赋值会触发一次完整的排版，而这个方法每一拍都会被调到。
        if (frame.Original != _lastOriginal)
        {
            SetText(OriginalText, frame.Original);
            _lastOriginal = frame.Original;
        }

        // 罗马音与原文同一刻换（换行时消散层已经先拍过旧的一句）。后台算完的那一拍字没变、只有它变：
        // 头上那一条在这首的第一句出来时多出来一次，之后整首都留着（英文句给的是不带音的那种）。
        var rubyChanged = !Equals(frame.Ruby, _ruby);
        if (rubyChanged)
        {
            _ruby = frame.Ruby;
            OriginalRuby.Line = frame.Ruby;
        }

        if (frame.Translation != _lastTranslation)
        {
            SetText(TranslationText, frame.Translation);
            _lastTranslation = frame.Translation;
        }

        // 换了一句：放不下的那两行回到句首、重新停一秒再走（「读完停住」）。旧的一句刚才已经按它**此刻滚到的位置**
        // 拍进了消散层（StartLyricDissolve 在换字之前）。同一句只是罗马音晚到一拍：原文那一行的样子变了，也从句首来。
        if (lineChanged)
        {
            OriginalLane.Restart();
            TranslationLane.Restart();
        }
        else if (rubyChanged)
        {
            OriginalLane.Restart();
        }

        // 上一句照同一个形状判重。少了这一段就会出现「上一句变了但不重画」——
        // 它只在超宽高窗上出现，而那正是最不容易被顺手测到的一档。
        if (frame.Previous != _lastPrevious)
        {
            SetText(PreviousText, frame.Previous);
            _lastPrevious = frame.Previous;
        }

        // 副歌光：**每一帧都按这一帧重算一遍**，不只在换行那一支里 —— 窗口藏着时切歌、
        // 重新露出来时第一帧也要画对（BarFrameGate 那一类坑）。两个方法都是幂等的。
        // 换行时必须排在换字之后：进入的那份要贴的是新的一句。逐字时刻在它们之前交过去（它们当场按字画一遍）。
        _glow.SetWords(frame.Words, wordsRestart, frame.IsPlaying, frame.WordOnsetMs);
        if (lineChanged) _glow.CompleteLineChange(glowOn, Dissolve.IsRunning);
        else _glow.SetTarget(glowOn);
        EnsureGlowFrames();

        InferredMark.Visibility = frame.IsInferred && settings.BarOfflineLyrics
            ? Visibility.Visible
            : Visibility.Collapsed;

        // 空的 TextBlock 仍然占着一整行行高（我们显式设了 LineHeight）。
        // 不收起来的话，没有歌词时曲目信息会被顶到卡片上方，下面空一大片。
        _hasLyric = frame.HasLyric;
        // 提示文案里的 ** 是给代码注释用的强调，界面上不该出现。
        NoticeText.Text = frame.Notice.Replace("**", string.Empty);
        NoticeText.Visibility = frame.HasNotice ? Visibility.Visible : Visibility.Collapsed;

        PlayPauseButton.Tag = frame.IsPlaying ? PauseGlyph : PlayGlyph;

        // 动效：有曲目就演，**有没有歌词都一样**。原来只在歌词栏空着时演（没有歌词的歌、有词歌的前奏），
        // 第一句一出来就退场 —— 用户试过之后的原话（2026-09-23）：「不要有歌词的一个动效没歌词的另一个动效」。
        // 所以这里不再看 HasLyric。它只画在字底下、不决定显示哪一行，不碰硬约束。
        _instrumentalFrame = !frame.Track.IsEmpty;
        _framePlaying = frame.IsPlaying;
        SyncStage(settings);

        ApplyLayout(frame, settings);

        // 必须排在 ApplyLayout 之后：它要读 _showMediaControls 判断右上角还有没有地方。
        ApplyProgress(frame);
    }

    /// <summary>
    /// 旧的一句从左往右化成粒子，同一条扫描线左边揭示出新的一句。
    ///
    /// 三种情况不播：上一句本来就是空的（没东西可化，<see cref="LyricDissolve.Start"/>
    /// 自己会发现快照里一个字都没有）；正在拖着缩放（每一步都在重排，拍到的位置下一帧就不对了）；
    /// 系统设置里关掉了动画效果 —— 那是使用者明确说过不要动的。
    /// </summary>
    /// <param name="glowIn">新的一句的副歌光，随扫描线揭示。</param>
    /// <param name="glowOut">旧的一句的副歌光，随扫描线擦除。</param>
    /// <param name="bleed">扫描线两头外扩多少（新旧任一句带光时才外扩），见 <see cref="LyricDissolve.Start"/>。</param>
    private void StartLyricDissolve(UIElement glowIn, UIElement glowOut, double bleed)
    {
        if (_closed || _sizing || !SystemParameters.ClientAreaAnimation)
        {
            Dissolve.Cancel();
            return;
        }

        Dissolve.Start(LyricZone, LyricContentRight, [glowIn], [glowOut], bleed);
    }

    /// <summary>
    /// 歌词区里文字的右边界（相对 LyricZone）。取的是各行的 <c>DesiredSize</c> 而不是
    /// <c>ActualWidth</c>：堆叠档里这几个 TextBlock 是横向拉满的，ActualWidth 是整列宽，
    /// 拿它当右边界的话扫描线要空跑一大段才走到头。
    /// </summary>
    private double LyricContentRight()
    {
        var right = 0.0;
        foreach (UIElement child in LyricZone.Children)
        {
            if (child.Visibility != Visibility.Visible || child is not FrameworkElement element) continue;

            double x;
            try
            {
                x = LeftBased.TopLeft(element, LyricZone).X;
            }
            catch (InvalidOperationException)
            {
                continue;
            }

            right = Math.Max(right, x + element.DesiredSize.Width);
        }

        return right;
    }

    private void ApplyLayout() => ApplyLayout(null, null);

    /// <summary>
    /// 频谱画在哪一条上（<see cref="Root"/> 坐标，频谱铺满 Root 所以就是它自己的坐标）。
    ///
    /// **必须排在 <c>CenterZone.MaxWidth</c> 算完之后**：三区档的那一条取的就是它。
    /// </summary>
    private void ApplySpectrumLane(BarLayout layout, double width, double height)
    {
        var rootWidth = Math.Max(0, width - (BarLayout.PlateInset * 2));
        var rootHeight = Math.Max(0, height - (BarLayout.PlateInset * 2));

        if (Spectrum.Appearance == BarSpectrumStyle.Legacy)
        {
            // 最早那一版，数字一个不动：整条卡片宽，左右各留出圆角那么宽，免得画到圆角外面去
            // （圆角从 Plate 上读回来，而不是再算一遍 —— 两处各算一遍迟早会不一致）。
            // 只占底部很薄一条。早先给到 24%（上限 30px），最高的几根会顶到译文上 ——
            // 柱子是气氛，译文是内容，抢戏的不该是它。
            var inset = Plate.CornerRadius.TopLeft;
            Spectrum.Lane = new SpectrumLane(
                inset, rootWidth - inset, rootHeight, Math.Min(30, Math.Max(0, height * 0.22)));
            return;
        }

        // 新样式只占歌词那一栏：频谱属于歌词，不该从封面底下穿过去。
        // 地平线放在下内边距约三分之一处。原来放在一半处，换成每根按自己起伏归一化的动态之后
        // 柱子常常顶满，离屏目检里示波轮廓的顶贴到了译文下沿 —— 往下挪三四像素正好让开。
        // 最高 12–22px（134 高时约 18）：比 Legacy 的 30 矮得多，因为它离字更近。
        var baseline = rootHeight - (layout.Padding * 0.38);
        var maxHeight = Math.Clamp(height * 0.135, 12, 22);

        double left, right;
        if (layout.ThreeZone)
        {
            // 三区档跟着歌词进中栏，取中栏的**上限**而不是它此刻的实际宽度：
            // 中栏是 Auto，随每一句的长短伸缩，拿实际宽度的话频谱每换一句就变一次长短。
            var span = double.IsFinite(CenterZone.MaxWidth) ? CenterZone.MaxWidth : rootWidth * 0.5;
            left = (rootWidth - span) / 2;
            right = (rootWidth + span) / 2;
        }
        else
        {
            // 堆叠档：封面右边那一列。判「有没有封面」的门槛与 TextColumn 的边距同一个。
            // 歌词列停住时（宽过 1100、还没分三区）频谱跟着歌词停，不从歌词右边的空白里穿过去。
            left = layout.Padding + (layout.CoverSize >= BarLayout.MinCoverSize ? layout.CoverSize + layout.ColumnGap : 0);
            right = layout.LyricHeld ? left + layout.LyricWidth : rootWidth - layout.Padding;
        }

        Spectrum.Lane = new SpectrumLane(left, right, baseline, maxHeight);
    }

    private void ApplyLayout(LyricFrame? frame, AppSettings? settings)
    {
        // 优先用传进来的那一份；没有就用上一次记下的 —— SizeChanged 触发时没有 frame，
        // 但字号仍然必须跟着当前设置走，否则拉一下窗口就会把刚改的字号弹回去。
        var fontSize = (settings ?? _settings)?.BarFontSize ?? OriginalText.FontSize;

        // 窗口还没走完第一轮布局时 ActualWidth 是 0，那会让分档掉到最窄的一档、
        // 首帧短暂地少显示一行。用设定值兜底，第一帧就是对的。
        var width = ActualWidth > 0 ? ActualWidth : Width;
        var height = ActualHeight > 0 ? ActualHeight : Height;
        var layout = BarLayout.For(width, height, fontSize, _hasLyric, wantsRuby: _ruby is not null);

        // 必须排在所有尺寸赋值之前：它会把 LyricZone 与那两簇按钮搬到别的父节点上，
        // 搬完再设 Margin / Visibility 才是设在最终位置上的。
        SetZoneMode(layout.ThreeZone, layout.SideBySide);

        // 中区左右各留一段。留白比 columnGap 再宽一点：这是**两块内容之间**的距离，
        // 不是一块内容里封面与文字之间的距离。
        var centerMargin = layout.CenterGutter;
        CenterZone.Margin = new Thickness(centerMargin, 0, centerMargin, 0);

        // **中列是 Auto，它会一直吃到 MaxWidth 为止 —— 所以这个上限必须按两侧
        // 真正要占的地方反算，不能拍一个比例。** 第一版拍的是 0.52×宽度，
        // 离屏扫 820→1700 量出来：那个上限远大于余量，星列被挤到 186px 而
        // 右对齐的控制带要 242px，差额朝左溢出，整段压在歌词上（860 处重叠 59px）。
        // 拖动时重叠量随宽度连续变，表现就是右边一直在抽风。
        //
        // 上限现在由 BarLayout.LyricWidth 给（= 可用宽 − 2×SideZoneMin − 2×留白），
        // 原来另有一条「≤ 窗宽 52%」，为了门槛两侧给歌词的宽度接得上去掉了，见那个字段的说明。
        CenterZone.MaxWidth = layout.ThreeZone ? layout.LyricWidth : double.PositiveInfinity;

        // 堆叠档过了 1100 之后歌词列停在门槛那一刻的宽度（LyricHeld），等居中中列追上来再分三区 ——
        // 不停的话分三区那一下歌词宽度又是一次断崖。停住时靠左，不然 Stretch 加上限会让它在列里居中。
        // 1100 以下不设上限：布局取整会让上限比实际列宽差零点几，把恰好放得下的一句挤成省略号。
        LyricZone.MaxWidth = layout.LyricHeld ? layout.LyricWidth : double.PositiveInfinity;
        if (!layout.ThreeZone)
        {
            LyricZone.HorizontalAlignment = layout.LyricHeld
                ? System.Windows.HorizontalAlignment.Left
                : System.Windows.HorizontalAlignment.Stretch;
        }

        // 同一条不变式再让 Grid 自己守一遍。上面的算式与 WPF 的星列分配只要
        // 有一处对不上，这里会把差额顶回去，而不是让控制带溢出到歌词上。
        ColLeft.MinWidth = ColRight.MinWidth = layout.SideZoneMin;

        Body.Margin = new Thickness(layout.Padding);
        _layoutPadding = layout.Padding;
        CoverHost.Width = layout.CoverSize;
        CoverHost.Height = layout.CoverSize;
        CoverHost.Visibility = layout.CoverSize >= 24 ? Visibility.Visible : Visibility.Collapsed;
        CoverPlate.CornerRadius = new CornerRadius(layout.CoverRadius);
        CoverImage.CornerRadius = CoverPlate.CornerRadius;
        TextColumn.Margin = new Thickness(layout.CoverSize >= 24 ? layout.ColumnGap : 0, 0, 0, 0);

        // 字号与行高成对设置。**行高必须显式写**：交给字体自然度量的话，
        // 中日文的行盒比 BarLayout 的估算大，窄档下译文会被切掉半行。
        Apply(TitleText, layout.TitleSize);

        // 「喜爱」星跟在曲名后面；曲名被挤掉时（矮条、字号调大 —— BarLayout 按 译文 → 原文 → 曲名 排，曲名先让位）
        // 搬到原文那一行末尾。原来曲名一收、星就跟着整行没了：歌词条 644×134、字号 20 时，
        // 排完原文与译文只剩约 85px、曲名那一行要 89px，于是一开唱星就消失、前奏和句间又出现 ——
        // 看起来是「有时候有、有时候没有」，与喜没喜爱无关。原文也收了（更矮）就哪儿都不放。
        var starInOriginal = !layout.ShowTitle && layout.ShowOriginal && _hasLyric;
        PlaceFavorite(starInOriginal ? OriginalRow : TitleRow);

        // 星的边长 = 它所在那一行的行高（这一行不会因为它变高），图形约为那一行字号的 0.87（15px 的曲名配 13px 的星，设计稿的比例）。
        var hostSize = starInOriginal ? layout.OriginalSize : layout.TitleSize;
        var hostLine = BarLayout.Line(hostSize);
        var starGlyph = Math.Round(hostSize * 0.87);
        FavoriteButton.Width = hostLine;
        FavoriteButton.Height = hostLine;
        FavoriteButton.Margin = new Thickness(Math.Round(hostSize / 3), 0, 0, 0);
        FavoriteGlyph.Width = starGlyph;
        FavoriteGlyph.Height = starGlyph;
        FavoriteRing.Width = starGlyph;
        FavoriteRing.Height = starGlyph;
        Apply(MetaText, layout.MetaSize);
        Apply(OriginalText, layout.OriginalSize);
        OriginalRuby.BaseSize = layout.OriginalSize;
        Apply(TranslationText, layout.TranslationSize);

        // 行间距也全部由 layout 给，XAML 里不留任何固定 Margin ——
        // 留一个就意味着 BarLayout 算的是一套、画出来的是另一套。
        MetaText.Margin = new Thickness(0, layout.RowGap, 0, 0);

        // 并排档下这两个是**横着**排的，上边距会把它们各自往下推一截，
        // 于是同一行的原文与译文对不齐。横排时行距由 LyricDivider 的左右 Margin 给。
        //
        // **每一栏的第一行上面不留行距**，BarLayout 就是这么算的（「第一行不收行间距」）。原来原文那一行一律留：
        // 曲名被挤掉时（矮条、字号调大）它就是第一行，整栏平白高出一个行距 —— 748×100 字号 17 要 54、只有 50，
        // 布局从上下各裁掉一截，译文的底被切；放得下的时候字也比居中低两三个像素。上一句自己在下面留了行距，同理不再留。
        var lyricGap = layout.SideBySide ? new Thickness(0) : new Thickness(0, layout.RowGap, 0, 0);
        var titleAbove = layout.ShowTitle && !layout.ThreeZone;
        var originalShown = layout.ShowOriginal && OriginalText.Text.Length > 0;
        OriginalRow.Margin = titleAbove ? lyricGap : new Thickness(0);
        TranslationRow.Margin = titleAbove || originalShown ? lyricGap : new Thickness(0);

        // 并排档横着排，给每一行的宽度是无穷，超出歌词区的从右边硬切。从右到左的句子句首就在右边，切掉的正好是开头：
        // 给它封个顶，放不下就照堆叠档那样从句首滚。从左到右的照旧。
        OriginalRow.MaxWidth = layout.SideBySide && LeftBased.IsMirrored(OriginalText) ? layout.LyricWidth : double.PositiveInfinity;

        OriginalText.MaxHeight = LinesCap(layout.OriginalSize, layout.OriginalMaxLines);
        TranslationText.MaxHeight = LinesCap(layout.TranslationSize, layout.TranslationMaxLines);

        // 折成排版给的行数还放不下时，那一行改成单行滚动（不再是省略号）。行数照排版给的：
        // 两行放得下就照旧折两行，一个字都不动。并排档横向 StackPanel 给的宽度是无穷，MarqueeLane 自己会照旧。
        var marquee = MarqueeAllowed;
        OriginalLane.MaxLines = layout.OriginalMaxLines;
        TranslationLane.MaxLines = layout.TranslationMaxLines;
        OriginalLane.Enabled = marquee;
        TranslationLane.Enabled = marquee;

        TitleText.Visibility = layout.ShowTitle ? Visibility.Visible : Visibility.Collapsed;

        // 没有歌词时这两块要真的收起来，而不是留着一行空高度。
        // 原文两种画法只露一种：标罗马音而且排得下头上那一条时露逐词那种，否则照旧（排不下就不标，字照样在）。
        var rubyShown = originalShown && layout.ShowRuby && _ruby is not null;
        OriginalText.Visibility = originalShown && !rubyShown ? Visibility.Visible : Visibility.Collapsed;
        OriginalRuby.Visibility = rubyShown ? Visibility.Visible : Visibility.Collapsed;

        // 外面那一层跟着收：它挂着行距，原文收了它还留着的话，就是平白多出一截空行距。
        OriginalRow.Visibility = originalShown ? Visibility.Visible : Visibility.Collapsed;

        // 星挂在原文后面时对着字居中，跳过头上那一条音。
        OriginalRow.TopInset = rubyShown ? OriginalRuby.RubyBand : 0;

        TranslationRow.Visibility = _hasLyric ? Visibility.Visible : Visibility.Collapsed;

        // 这两行此刻显示的是什么：变了就让它们重新判断要不要滚（字的尺寸被行数上限卡着时，换了内容排版也不会传上去）。
        OriginalLane.Sync((OriginalText.Text, rubyShown ? _ruby : null, layout.OriginalSize));
        TranslationLane.Sync((TranslationText.Text, layout.TranslationSize));

        // 上一句。**只往回看** —— 这里显示的永远是已经唱过的那一行，
        // 绝不是下一行：那是预测性切换，README 第三条硬约束明令禁止的东西。
        // 高度不够时 BarLayout 会把 ShowPrevious 关掉，这里不再自己判一遍。
        var showPrevious = layout.ShowPrevious && _hasLyric && PreviousText.Text.Length > 0;
        if (showPrevious)
        {
            Apply(PreviousText, layout.PreviousSize);
            PreviousText.Margin = new Thickness(0, 0, 0, layout.RowGap);
        }

        PreviousText.Visibility = showPrevious ? Visibility.Visible : Visibility.Collapsed;

        // 并排时那道竖线是原文与译文之间唯一的分隔，竖排时它必须消失 ——
        // 一根横躺在两行之间的 1px 线看起来像是渲染坏了。
        LyricDivider.Visibility = layout.SideBySide && _hasLyric
            ? Visibility.Visible
            : Visibility.Collapsed;

        // 按钮整体缩放，而不是只改 Width/Height：模板里那个 14px 的图形网格
        // 与 1.4 的描边粗细要一起放大，否则超宽档上是"大框里的小图形"。
        ScaleButtons(layout.WindowButtonSize / 24.0, layout.MediaButtonSize / 26.0);
        Apply(NoticeText, layout.MetaSize);
        NoticeText.Margin = new Thickness(0, layout.RowGap, 0, 0);

        // 提示是一句完整的话，会折行。不封顶的话它会溢出到频谱柱子上 ——
        // 排版给它留了几行，就只能画几行。
        NoticeText.MaxHeight = LinesCap(layout.MetaSize, layout.NoticeMaxLines);
        if (!layout.ShowNotice) NoticeText.Visibility = Visibility.Collapsed;

        ApplySpectrumLane(layout, width, height);

        _showMediaControls = layout.ShowMediaControls;
        MediaScrim.Visibility = layout.ShowMediaControls ? Visibility.Visible : Visibility.Collapsed;

        // 竖线只在"两簇真的都在场"时才有分组的意思。传输控制没排进来的时候
        // 留一根线，看起来是右边掉了点东西。
        BandDivider.Visibility = layout.ControlBand && layout.ShowMediaControls && !_locked
            ? Visibility.Visible
            : Visibility.Collapsed;

        SyncHideButton();

        var meta = frame is null ? MetaText.Text : BuildMeta(frame, layout.ShowAlbum);
        SetText(MetaText, meta);
        MetaText.Visibility = layout.ShowMeta && meta.Length > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>
    /// 在「堆叠」与「三区」两套排布之间切换。
    ///
    /// 两者的差别不是几个 Margin，而是**同一批元素挂在不同的父节点上**：
    /// 堆叠档下歌词跟在曲目信息底下、按钮压在歌词右上角；三区档下歌词搬到
    /// 窗口中轴、两簇按钮并成右侧一条带。用两套 XAML 各写一份的话，
    /// 以后任何一处改动都要记得改两遍 —— 所以这里选择搬元素。
    ///
    /// 按 <see cref="_bandMode"/> / <see cref="_sideBySide"/> 判重：这个方法
    /// 每拍都会被调到，无条件搬一遍等于每拍重建一次可视树。
    /// </summary>
    private void SetZoneMode(bool band, bool sideBySide)
    {
        if (band != _bandMode)
        {
            _bandMode = band;

            // 先摘干净再挂，顺序反了会抛 "已经有逻辑父节点"。
            TextColumn.Children.Remove(LyricZone);
            CenterZone.Children.Remove(LyricZone);
            Body.Children.Remove(MediaScrim);
            Body.Children.Remove(BandDivider);
            Body.Children.Remove(ControlsScrim);
            RightZone.Children.Remove(MediaScrim);
            RightZone.Children.Remove(BandDivider);
            RightZone.Children.Remove(ControlsScrim);

            if (band)
            {
                CenterZone.Children.Add(LyricZone);

                // 传输簇 ｜ 竖线 ｜ 窗口簇。左边管播放器、右边管窗口，
                // 中间那道线是这条带上唯一的分组记号。
                RightZone.Children.Add(MediaScrim);
                RightZone.Children.Add(BandDivider);
                RightZone.Children.Add(ControlsScrim);

                // 横排里 Top / Bottom 会把两簇拉到一上一下，
                // 而这一档的全部意义就是让它们落在同一条水平轴上。
                MediaScrim.VerticalAlignment = VerticalAlignment.Center;
                ControlsScrim.VerticalAlignment = VerticalAlignment.Center;

                ColLeft.Width = new GridLength(1, GridUnitType.Star);
                ColCenter.Width = GridLength.Auto;
                ColRight.Width = new GridLength(1, GridUnitType.Star);
            }
            else
            {
                // LyricZone 回到 TextColumn 的**末尾** —— 它本来就排在
                // 歌名 / 艺人 / 提示之后，Add 即可。
                TextColumn.Children.Add(LyricZone);

                // 这三个要排在 LeftZone 之后加：它们是浮在歌词上方的，
                // Grid 里靠添加顺序定 z 序，加在前面就会被歌词盖住。
                Body.Children.Add(ControlsScrim);
                Body.Children.Add(BandDivider);
                Body.Children.Add(MediaScrim);

                ControlsScrim.VerticalAlignment = VerticalAlignment.Top;
                MediaScrim.VerticalAlignment = VerticalAlignment.Bottom;

                // 两侧列宽归零，中区一点地方都不占。
                ColLeft.Width = new GridLength(1, GridUnitType.Star);
                ColCenter.Width = new GridLength(0);
                ColRight.Width = new GridLength(0);
            }

            LyricZone.HorizontalAlignment = band
                ? System.Windows.HorizontalAlignment.Center
                : System.Windows.HorizontalAlignment.Stretch;
        }

        if (sideBySide != _sideBySide)
        {
            _sideBySide = sideBySide;

            LyricZone.Orientation = sideBySide
                ? System.Windows.Controls.Orientation.Horizontal
                : System.Windows.Controls.Orientation.Vertical;

            // 横排时两块字号不同（译文小一档），不居中对齐的话基线会错开。
            var align = sideBySide ? VerticalAlignment.Center : VerticalAlignment.Stretch;
            OriginalRow.VerticalAlignment = align;
            TranslationRow.VerticalAlignment = align;
        }
    }

    /// <summary>
    /// 按档位缩放两簇按钮。用 <c>LayoutTransform</c> 而不是改 Width/Height：
    /// 模板里的图形画在一个固定 14px 的 Canvas 上，只放大外框的话
    /// 超宽档会变成一个大圆角方块里躺着一个没变的小图形。
    /// </summary>
    private void ScaleButtons(double window, double media)
    {
        if (Math.Abs(window - _windowButtonScale) > 0.001)
        {
            _windowButtonScale = window;
            var t = new ScaleTransform(window, window);
            t.Freeze();
            HideAppleMusicButton.LayoutTransform = t;
            LockButton.LayoutTransform = t;
            SettingsButton.LayoutTransform = t;
            CloseButton.LayoutTransform = t;
        }

        if (Math.Abs(media - _mediaButtonScale) > 0.001)
        {
            _mediaButtonScale = media;
            var t = new ScaleTransform(media, media);
            t.Freeze();
            PrevButton.LayoutTransform = t;
            PlayPauseButton.LayoutTransform = t;
            NextButton.LayoutTransform = t;
        }
    }

    /// <summary>
    /// 一个 TextBlock 最多画 <paramref name="lines"/> 行时给它的 MaxHeight：行高 × 行数，**再多给半个 DIP**。
    ///
    /// 正好等于行高 × 行数的话，开着布局取整（窗口上 UseLayoutRounding=True）时 TextBlock 会把最后一行判成放不下：
    /// 实测 748×134、字号 20，排版给译文两行（行高 24.08，上限 48.16），一句 825 宽的译文只画出一行、末尾省略号；
    /// 上限放宽 0.5 就画出两行（2026-11-24，做跑马灯时量出来的 —— 「两行放得下就照旧折行」那条规则全靠它）。
    /// 半个 DIP 放不进下一行（还要整整一行高），画出来的高度仍然是行高 × 行数，BarLayout 的行高等式不受影响。
    /// </summary>
    private static double LinesCap(double fontSize, int lines) => (BarLayout.Line(fontSize) * lines) + 0.5;

    /// <summary>
    /// 写一段字，方向按它自己的内容定（<see cref="TextDirection"/>）：阿拉伯语、希伯来语的句子按从右到左的段落排，
    /// 句末标点在左边、折行从右边起、放不下时省略号在左边。原文与译文各按各的 —— 原文是阿拉伯语、译文是中文是常事。
    ///
    /// **从右到左的那一块照样贴着这一栏的左边**，不推到右边去：封面、曲名、译文、「≈」全从左边那条线起，
    /// 推过去的话宽一点的歌词条上原文与译文隔着几百像素，悬停时的按钮还正好压住句首。块有多宽就占多宽，
    /// 折成两行时两行在块里靠右对齐。撑满一栏在滚的时候没有差别：句首本来就在右端。
    /// </summary>
    private static void SetText(System.Windows.Controls.TextBlock block, string text)
    {
        block.Text = text;
        var rightToLeft = TextDirection.IsRightToLeft(text);
        block.FlowDirection = rightToLeft ? System.Windows.FlowDirection.RightToLeft : System.Windows.FlowDirection.LeftToRight;
        block.HorizontalAlignment = rightToLeft ? System.Windows.HorizontalAlignment.Left : System.Windows.HorizontalAlignment.Stretch;
    }

    private static void Apply(System.Windows.Controls.TextBlock block, double fontSize)
    {
        block.FontSize = fontSize;
        block.LineHeight = BarLayout.Line(fontSize);
    }

    private static string BuildMeta(LyricFrame frame, bool showAlbum)
    {
        var artist = frame.Track.Artist;
        var album = showAlbum ? frame.Track.Album : string.Empty;

        if (artist.Length == 0) return album;
        if (album.Length == 0) return artist;

        return $"{artist} · {album}";
    }

    // ==================== 显隐 ====================

    /// <summary>没在播放时淡出、恢复播放时淡入。整条隐藏而不是留一个空壳。</summary>
    public void SetVisible(bool visible, AppSettings settings)
    {
        // 藏着的时候帧不画，副歌逐字的钟收不到暂停：藏起来就先停表（见 ChorusGlowLayer.PauseWords）。每拍都会来，幂等。
        // 正拖着时被藏起来：松手的消息不一定收得到，当场收尾、存下来。
        if (!visible)
        {
            _glow.PauseWords();
            EndDrag();
        }

        if (visible == _shown && IsVisible == visible) return;

        // 已经在淡出了：别重开。控制器每拍都来一次（急速档 50ms），每次都从此刻的不透明度重开一段 180ms 的话越走越慢，
        // 头一段到点收窗口时还有两三成没褪完，啪地一下没了。超过一秒还没藏好才当它没走完，重来一次。
        if (!visible && _fadingOut && Environment.TickCount64 - _fadingSinceMs < 1000) return;
        _shown = visible;

        if (visible)
        {
            _fadingOut = false;
            Wake();
            Show();
            Animate(OpacityProperty, settings.BarOpacity, FadeMilliseconds);
            return;
        }

        _fadingOut = true;
        _fadingSinceMs = Environment.TickCount64;
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(FadeMilliseconds));
        fade.Completed += (_, _) =>
        {
            _fadingOut = false;
            if (_shown) return;
            Hide();
            Sleep();
        };

        BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>
    /// 进度小标该不该露出来。与 <see cref="_hovering"/> 一起决定它此刻的不透明度：
    /// 悬停时控制条占着同一块地方，它要让开。
    /// </summary>
    private bool _showProgress;

    private bool _hovering;

    /// <summary>上一次显示的进度文案。用来避免每帧重启一次退场动画。</summary>
    private string _progressLabel = string.Empty;

    /// <summary>
    /// 把这一帧的学习进度画到右上角。
    ///
    /// 学满之后停留两秒半再退场：它已经把"还差多少"回答完了，
    /// 继续挂着就只是噪音 —— 而这个窗口是常驻的，任何常驻的噪音都会变成刺激。
    /// </summary>
    private void ApplyProgress(LyricFrame frame)
    {
        // 尺寸太小时右上角本来就挤（控制条同理不出现），别再塞东西进去。
        var room = _showMediaControls;
        var label = frame.ShowsProgress && room && !_locked
            ? frame.Progress.IsComplete
                ? "时间轴 ✓"
                : $"时间轴 {frame.Progress.Learned}/{frame.Progress.Total}"
            : string.Empty;

        // 文案没变就什么都不做。歌词每换一行都会重画一帧，
        // 不判这一下的话那个"停留两秒半再退场"会被每一行重新推迟一次，永远退不掉。
        if (label == _progressLabel) return;
        _progressLabel = label;

        ProgressChip.BeginAnimation(OpacityProperty, null);

        if (label.Length == 0)
        {
            _showProgress = false;
            ProgressChip.Opacity = 0;
            ProgressChip.Visibility = Visibility.Collapsed;
            return;
        }

        ProgressText.Text = label;
        ProgressChip.Visibility = Visibility.Visible;
        _showProgress = true;

        if (!frame.Progress.IsComplete)
        {
            ProgressChip.Opacity = _hovering ? 0 : 1;
            return;
        }

        var fade = new DoubleAnimation(_hovering ? 0 : 1, 0, TimeSpan.FromMilliseconds(600))
        {
            BeginTime = TimeSpan.FromMilliseconds(2500),
        };
        fade.Completed += (_, _) => _showProgress = false;
        ProgressChip.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>控制条浮出 / 退下（鼠标进出歌词条）。internal 是给测试模拟悬停用的。</summary>
    internal void FadeControls(bool show)
    {
        _hovering = show;

        // 锁定态下整条点击穿透，控制条点不到，出来也只是碍事。
        var duration = TimeSpan.FromMilliseconds(120);

        // 锁定时那颗锁必须一直看得见 —— 它是唯一能点的地方，藏起来就等于没有。
        // 淡到 0.32 是个折中：找得到，又不至于一直抢眼。
        var chrome = _locked
            ? (show ? 1.0 : LockedIdleOpacity)
            : (show || !_hoverControls) ? 1.0 : 0.0;

        ControlsScrim.BeginAnimation(OpacityProperty, new DoubleAnimation(chrome, duration));

        // 锁定时传输控制点不到（它们在穿透区里），别浮出来。
        // 尺寸太小时它根本不出现，同理。
        var media = !_locked && _showMediaControls && ((show || !_hoverControls) ? 1.0 : 0.0) > 0
            ? 1.0
            : 0.0;

        MediaScrim.BeginAnimation(OpacityProperty, new DoubleAnimation(media, duration));

        // 竖线跟着两簇里**更淡的**那一个走：只有两簇都在场时它才有分组的意思，
        // 一根孤零零浮在右边的竖线只会让人以为是渲染残留。
        BandDivider.BeginAnimation(
            OpacityProperty, new DoubleAnimation(Math.Min(chrome, media), duration));

        // 进度小标和右上那排按钮共用同一块地方，悬停时它退下去。
        if (_showProgress)
        {
            ProgressChip.BeginAnimation(
                OpacityProperty, new DoubleAnimation(show ? 0 : 1, duration));
        }

        // 没喜爱 / 读不到的那颗星跟控制条一起浮出来、一起退下去。
        ApplyFavoriteLook((int)duration.TotalMilliseconds);
    }

    // ==================== 喜爱 ====================

    private FavoriteState _favorite = FavoriteState.Unknown;
    private bool _hasTrack;

    /// <summary>切歌后星露着的那一下（已喜爱 1 秒、其余 3 秒，见 <see cref="FavoriteLook.PeekFor"/>）；这首是哪一首，好认出下一次换歌。</summary>
    private bool _favoritePeeking;
    private TrackInfo? _favoritePeekTrack;
    private DispatcherTimer? _favoritePeekTimer;

    /// <summary>
    /// 把星挂到 <paramref name="row"/>（曲名那一行或原文那一行）的第二个孩子上。每次排版都调，已经在那儿就什么都不做 ——
    /// 搬家是改可视树，不能每拍都做。搬之前先从原来那一行摘下来：一个元素同时只能有一个逻辑父节点，只加不摘会抛。
    /// </summary>
    private void PlaceFavorite(TitleRowPanel row)
    {
        if (ReferenceEquals(FavoriteButton.Parent, row)) return;

        (FavoriteButton.Parent as System.Windows.Controls.Panel)?.Children.Remove(FavoriteButton);
        row.Children.Add(FavoriteButton);
    }

    /// <summary>
    /// 换了一首就让星露一下（按这首此刻的状态定多久，读到之后在 <see cref="SetFavorite"/> 里按新状态重新计时），之后淡出。
    /// 第一次出帧也算 —— 打开歌词条时同样该让人看见这首喜没喜爱。
    /// </summary>
    private void PeekFavoriteOnTrackChange(TrackInfo track)
    {
        if (track.IsEmpty)
        {
            _favoritePeekTrack = null;
            return;
        }

        if (_favoritePeekTrack is not null && track.SameTrackAs(_favoritePeekTrack)) return;
        _favoritePeekTrack = track;

        _favoritePeeking = true;
        ApplyFavoriteLook(SystemParameters.ClientAreaAnimation ? 150 : 0);
        RestartFavoritePeekTimer(FavoriteLook.PeekFor(_favorite));
    }

    private void RestartFavoritePeekTimer(TimeSpan duration)
    {
        _favoritePeekTimer ??= CreateFavoritePeekTimer();
        _favoritePeekTimer.Stop();
        _favoritePeekTimer.Interval = duration;
        _favoritePeekTimer.Start();
    }

    /// <summary>那一下还要露多久的计时（测试看它按状态换了没有，不必真等）；没在露时为 null。</summary>
    internal TimeSpan? FavoritePeekInterval => _favoritePeeking ? _favoritePeekTimer?.Interval : null;

    private DispatcherTimer CreateFavoritePeekTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = FavoriteLook.PeekDuration };
        timer.Tick += (_, _) => EndFavoritePeek();
        return timer;
    }

    /// <summary>那 3 秒到了：淡出（系统关了「动画效果」时直接收）。测试也直接调它，不必真等 3 秒。</summary>
    internal void EndFavoritePeek()
    {
        _favoritePeekTimer?.Stop();
        if (!_favoritePeeking) return;

        _favoritePeeking = false;
        ApplyFavoriteLook(SystemParameters.ClientAreaAnimation ? 400 : 0);
    }

    /// <summary>点亮那一下正在淡入的填充；淡入完之前别被 <see cref="ApplyFavoriteLook"/> 换掉。</summary>
    private SolidColorBrush? _bloomFill;

    /// <summary>
    /// Apple Music 里这首歌喜爱了没有（控制器读到 / 点了之后先翻过去的那个）。
    /// <paramref name="bloom"/>：这是用户刚点亮的 —— 做一下 G2「点亮一圈」；读到的变化不做（那不是用户此刻的动作）。
    /// </summary>
    public void SetFavorite(FavoriteState state, bool bloom)
    {
        var lit = state == FavoriteState.Yes && _favorite != FavoriteState.Yes;
        var changed = state != _favorite;
        _favorite = state;
        if (bloom && lit && SystemParameters.ClientAreaAnimation) PlayFavoriteBloom();

        // 切歌后那一下露多久看这首喜没喜爱（已喜爱 1 秒、其余 3 秒），而切歌那一刻状态多半还读不到（读取在换歌后 0.9 秒）——
        // 按换歌那一刻算的话，已喜爱的星在读到之后只剩 0.1 秒、一闪就没。所以读到（状态变了）时按新状态重新计时。
        if (changed && _favoritePeeking) RestartFavoritePeekTimer(FavoriteLook.PeekFor(state));

        ApplyFavoriteLook(0);
    }

    /// <summary>
    /// 按状态、悬停、锁定给那颗星上样子（见 <see cref="FavoriteLook"/>）。<paramref name="milliseconds"/> 为 0 时当场到位。
    /// 颜色跟着配色走：实心用正文色（设计稿上的「白」—— 浅色配色上是深色字，星也跟着深），描边用次要色。
    /// 不用红：这个窗口上朱红归「≈」、#F0504F 归副歌，多一种红就多一种要分辨的意思。
    /// </summary>
    private void ApplyFavoriteLook(int milliseconds)
    {
        var look = FavoriteLook.For(_favorite, _hasTrack, _hovering, _hoverControls, _locked, _favoritePeeking);

        FavoriteButton.IsEnabled = look.Clickable;
        FavoriteButton.IsHitTestVisible = look.Opacity > 0;
        if (milliseconds > 0)
        {
            FavoriteButton.BeginAnimation(OpacityProperty, new DoubleAnimation(look.Opacity, TimeSpan.FromMilliseconds(milliseconds)));
        }
        else
        {
            FavoriteButton.BeginAnimation(OpacityProperty, null);
            FavoriteButton.Opacity = look.Opacity;
        }

        var text = _textBrush ?? System.Windows.Media.Brushes.White;
        var muted = _mutedBrush ?? System.Windows.Media.Brushes.Gray;
        if (look.Filled)
        {
            if (_bloomFill is null) FavoriteGlyph.Fill = text;
            FavoriteGlyph.Stroke = text;
            FavoriteGlyph.StrokeThickness = 1.1;
        }
        else
        {
            _bloomFill = null;
            FavoriteGlyph.Fill = System.Windows.Media.Brushes.Transparent;
            FavoriteGlyph.Stroke = muted;
            FavoriteGlyph.StrokeThickness = 1.4;
        }

        FavoriteRing.Stroke = text;

        var (name, tip) = _favorite switch
        {
            FavoriteState.Yes => ("取消喜爱", "已喜爱。点一下在 Apple Music 里取消喜爱"),
            FavoriteState.No => ("喜爱", "在 Apple Music 里喜爱这首"),
            _ => ("喜爱（此刻读不到状态）", "读不到 Apple Music 的喜爱状态：它的窗口最小化了、在迷你播放器里，或者没开着"),
        };
        System.Windows.Automation.AutomationProperties.SetName(FavoriteButton, name);
        FavoriteButton.ToolTip = tip;
    }

    /// <summary>
    /// G2「点亮一圈」（设计稿 Feedback 那张，逐点照抄）：星的填充 90ms 淡入；同时一圈细光从星的大小
    /// 往外散到 1.9 倍（三次缓出）、透明度 0.6 → 0，320ms 走完。只改 Opacity 与缩放，不用任何 Effect。
    /// </summary>
    private void PlayFavoriteBloom()
    {
        var color = (_textBrush as SolidColorBrush)?.Color ?? Colors.White;
        var fill = new SolidColorBrush(color) { Opacity = 0 };
        _bloomFill = fill;
        FavoriteGlyph.Fill = fill;
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(90));
        fade.Completed += (_, _) =>
        {
            if (ReferenceEquals(_bloomFill, fill)) _bloomFill = null;
        };
        fill.BeginAnimation(Brush.OpacityProperty, fade);

        var scale = new ScaleTransform(1, 1);
        FavoriteRing.RenderTransform = scale;
        var grow = new DoubleAnimation(1, 1.9, TimeSpan.FromMilliseconds(320)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
        FavoriteRing.BeginAnimation(OpacityProperty, new DoubleAnimation(0.6, 0, TimeSpan.FromMilliseconds(320)));
    }

    private void Animate(DependencyProperty property, double to, int milliseconds) =>
        BeginAnimation(property, new DoubleAnimation(to, TimeSpan.FromMilliseconds(milliseconds)));

    /// <summary>
    /// 铺一层抖动噪点，把 8bit 渐变的带状条纹打散。
    ///
    /// **只给封面渐变那一档。** 纯色没有渐变、没有条纹可打；亚克力的底是 DWM 合成的，
    /// 它自己就带噪点，我们再叠一层只是白白加一层颗粒。
    ///
    /// 平铺单元要**逐设备像素**对齐：抖动的全部意义就是相邻像素取到不同的扰动，
    /// 一旦被缩放插值抹平就等于没有。所以 Viewport 用绝对单位、按 DPI 除回去，
    /// 再配 XAML 上那个 <c>NearestNeighbor</c>。
    /// </summary>
    private void ApplyDither(BarBackdrop backdrop, Color from, Color to)
    {
        if (backdrop != BarBackdrop.CoverGradient)
        {
            Dither.Visibility = Visibility.Collapsed;
            return;
        }

        Dither.Visibility = Visibility.Visible;

        // 渐变两端取中值当代表明度。振幅在整段上的偏差不到半个色阶，
        // 而抖动本来就只需要「大致对」——真正要紧的是两个方向的振幅比例。
        var level = (from.R + from.G + from.B + to.R + to.G + to.B) / 6;
        if (level == _ditherLevel) return;

        _ditherLevel = level;
        Dither.Background = BuildDitherBrush((byte)level, _dpiScale);
    }

    private static Brush BuildDitherBrush(byte level, double dpiScale)
    {
        const int size = DitherPattern.Size;

        var bitmap = BitmapSource.Create(
            size, size, 96, 96, PixelFormats.Bgra32, null, DitherPattern.Create(level), size * 4);
        bitmap.Freeze();

        var scale = dpiScale > 0 && double.IsFinite(dpiScale) ? dpiScale : 1.0;
        var brush = new ImageBrush(bitmap)
        {
            TileMode = TileMode.Tile,
            ViewportUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, size / scale, size / scale),
            Stretch = Stretch.Fill,
        };

        brush.Freeze();
        return brush;
    }

    private static void AnimateStop(GradientStop stop, Color to, bool animate)
    {
        if (!animate)
        {
            stop.BeginAnimation(GradientStop.ColorProperty, null);
            stop.Color = to;
            return;
        }

        stop.BeginAnimation(
            GradientStop.ColorProperty,
            new ColorAnimation(to, TimeSpan.FromMilliseconds(BackdropFadeMilliseconds)));
    }

    private static Color ToColor(Rgb rgb) => Color.FromRgb(rgb.R, rgb.G, rgb.B);

    private static Brush ToBrush(Rgb rgb)
    {
        var brush = new SolidColorBrush(ToColor(rgb));
        brush.Freeze();
        return brush;
    }
}
