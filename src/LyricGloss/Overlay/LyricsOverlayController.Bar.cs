using System.Diagnostics;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LyricGloss.Bar;
using LyricGloss.Core.Audio;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Rendering;
using LyricGloss.Core.Translation;
using LyricGloss.Settings;

namespace LyricGloss.Overlay;

/// <summary>
/// 控制器里属于「歌词条」的那一半。
///
/// 单独一个文件是刻意的：叠加层那条路径改不得，把新逻辑塞进同一个方法里，
/// 谁也没法一眼确认它没被碰过。这里只加分支的落点，
/// <see cref="Apply"/> 里对应的四处改动全是"多一个 if"的形状。
///
/// 这一整块存在的理由是一句话：**Apple Music 的歌词页一关，UIA 树里就再没有歌词行了。**
/// 而歌词条被要求在那时候仍然随歌推进，所以它需要第二条数据链路。
/// </summary>
public sealed partial class LyricsOverlayController
{
    /// <summary>
    /// 离线推进的节奏。4Hz —— 换行误差上限 250ms，叠在时间轴本身的偏差上不显著。
    ///
    /// 刻意不做"算出下一个锚点时刻再动态设 Interval"：省下的那点 CPU 本来就不是问题，
    /// 换来的是一整类"下次唤醒时刻算错"的 bug。
    /// </summary>
    private static readonly TimeSpan BarTickInterval = TimeSpan.FromMilliseconds(250);

    private LyricBarWindow? _bar;
    private OfflineLyricSource? _offline;
    private SpectrumMonitor? _spectrum;
    private DispatcherTimer? _barTimer;

    /// <summary>
    /// 唯一一路环回捕获，分给频谱柱子、和声轮廓、认底鼓三个消费方（见 <see cref="LoopbackHub"/>）。
    /// 第一次有人要时才建：几样都关着的用户，这个程序从头到尾不碰系统音频。
    /// </summary>
    private LoopbackHub? _loopback;

    /// <summary>
    /// 认底鼓那一路：封面跟着底鼓往下踩（「跟着音乐的动效」里的 E2）、副歌的霓虹灯管跟着底鼓涌亮。只算「这一刻有没有底鼓、多强」，不存样本。第一次要时才建。
    /// </summary>
    private KickFeed? _kicks;

    /// <summary>
    /// 「Apple Music 连续静了多久」，交给歌词条的副歌逐字停表用（见 <c>ChorusGlowLayer.HoldForSilence</c>）。
    /// 不是样本的新用途：捕获本来就在算「这一批是不是全 0」（记日志、决定换不换捕获对象），这里只读那个数。缓存一份委托，免得每拍分配。
    /// </summary>
    private Func<long>? _silenceProbe;

    /// <summary>频谱那一路此刻是不是接着（接在 hub 上、也交给了歌词条）。</summary>
    private bool _spectrumFeeding;

    /// <summary>
    /// 实时链路上「Apple Music 开始唱这一句的那一刻」：按 TTML 的起点把每次换句夹出来的区间对齐（见 <see cref="LineOnsetModel"/>），
    /// 歌词条的副歌逐字从这一刻算起。只在 UI 线程上用。
    /// </summary>
    private readonly LineOnsetModel _lineOnsets = new();

    /// <summary>上一份交给 <see cref="_lineOnsets"/> 的观测与估出来的时刻：一句里只算一次（每一拍都带着同一份观测），句间停住时照用。</summary>
    private LineOnset? _liveOnset;
    private string _liveOnsetFingerprint = string.Empty;
    private double _liveOnsetMs = double.NaN;

    /// <summary>Apple Music 静了这么久就当暂停过（同 <c>ChorusGlowLayer.SilenceHoldMs</c>）：这首歌的 0 毫秒挪了，之前夹出来的作废。</summary>
    private const long OnsetSilenceResetMs = 200;

    /// <summary>「边听边记住歌曲结构」：把环回样本记成和声轮廓，按曲目位置落帧，听完一遍落库。</summary>
    private TrackFeatureRecorder _recorder = null!;

    /// <summary><see cref="_recorder"/> 的样本入口，缓存成委托（每拍换 hub 上的引用时不重复分配）。</summary>
    private LoopbackTap _recorderTap = null!;

    /// <summary>音频补认（影子模式），接在副歌表缓存的补强口子上。</summary>
    private AudioChorusAugmenter _audioChorus = null!;

    /// <summary>
    /// 和声轮廓的落库一件接一件排队（后一件要读前一件写进去的那份来合并），退出时等它排空再关库。
    /// </summary>
    private Task _featurePersist = Task.CompletedTask;

    /// <summary>只护着 <see cref="_featurePersist"/> 这条队列的换头。和写库那把锁分开：排队可能发生在捕获线程上，
    /// 而写库那把锁一拿就是十几到几十毫秒（合并 + 量一致性 + SQLite），捕获线程不能等它。</summary>
    private readonly Lock _featureQueueGate = new();

    /// <summary>落库与「清空之后代号 +1」互斥：清空之后还在路上的那一件不许写回去。</summary>
    private readonly Lock _featureWriteGate = new();

    /// <summary>清空档案 / 缓存一次就 +1。还在路上的落库带着旧号，到了发现号变了就不写 —— 否则清完之后又被写回去。</summary>
    private long _featureGeneration;

    /// <summary>退出时置位：最后那一遍同步落库，不再排进线程池（进程马上要没了）。</summary>
    private volatile bool _featureShutdown;

    /// <summary>出帧判重。见 <see cref="BarFrameGate"/>：要跟窗口上画着的比，不是跟上次算出来的比。</summary>
    private readonly BarFrameGate _frames = new();
    private CoverColors _coverColors = CoverColors.Neutral;

    /// <summary>
    /// 上一次解码好的封面。**必须留着。**
    ///
    /// <c>ArtworkChanged</c> 只在图真的变了时才发，同一首歌不会再发第二次；
    /// 而切显示形态、切背景档位都会把歌词条窗口整个重建。不缓存的话，
    /// 新窗口就一直空着，直到用户切歌 —— 这正是"有时候看不到封面，要切歌才有"。
    /// </summary>
    private BitmapSource? _coverImage;

    /// <summary>
    /// 本进程里已经归档过的每一对（曲目, 指纹）→ 当时写进去的时长。归档内容不会变，同一份没必要反复写库。
    ///
    /// 键见 <see cref="TrackLyricPairing.KeyFor"/>，**不能只用指纹**：只按指纹时，换歌那一瞬存到错的歌名下一次，
    /// 轮到对的歌名就被当成「归档过了」，那首歌自己名下永远没有档案。
    ///
    /// 记住时长是因为它**可能当时还没到手**：换歌后 SMTC 的曲目与时间轴不同步，
    /// 有一两秒 `Duration` 是 0。那一刻落盘的档案会永久丢掉版本判据 ——
    /// 而版本判据正是"现场版别拿录音室版的时间轴"这条防线。时长到手后补写一次。
    /// </summary>
    private readonly Dictionary<string, long> _archived = [];

    /// <summary>
    /// 「最近一次被实时确认过」的重写间隔。
    ///
    /// <c>last_live_at</c> 只在离线挑档案时当判据用（同一首歌的多份指纹里挑最近被确认的那一份），
    /// 而两份指纹之间的移交至少隔着一次人手操作 —— 分钟级精度绰绰有余。
    ///
    /// 有这个节流是因为 <see cref="ArchiveSnapshot"/> 是**每一拍**都会走到的：
    /// 常态档 200ms、急速档 50ms，每一拍一次 SQLite UPDATE，非 WAL 下就是一个带 fsync 的
    /// 事务，而且全落在 UI 线程上。附带的第二笔开销更隐蔽：<c>TouchArchive</c> 会自增
    /// <c>ArchiveRevision</c>，于是 <c>OfflineLyricSource.Load</c> 的判重每一拍都失效，
    /// 跟着重跑一遍 archives ⨝ timelines 的 JOIN —— 只为确认什么都没变。
    /// </summary>
    private static readonly TimeSpan TouchThrottle = TimeSpan.FromMinutes(1);

    /// <summary>
    /// 上一次真的写过 <c>last_live_at</c> 的那一对（曲目, 指纹）与时刻。见 <see cref="TouchThrottle"/>。
    ///
    /// 指纹是键的一部分，所以**换宿主那一刻不受节流限制、立刻写** ——
    /// 主窗口与迷你播放器之间切换正是这个判据要记的那个事件，压掉它就等于压掉了判据本身。
    /// </summary>
    private string _touchedPair = string.Empty;
    private DateTimeOffset _touchedAt;

    /// <summary>上一次归档没写进去：到这个时刻再试。每一拍都会来归档，写不进去的库不能每拍都写一遍。</summary>
    private DateTimeOffset _archiveRetryAt;

    /// <summary>
    /// 从实时掉到推算的那一瞬间，不许退回上一行。
    ///
    /// 学到的时间戳系统性偏晚，所以刚切过去时 <c>Locate</c> 很可能给出比最后那个实时行
    /// 小 1 的结果 —— 用户看到的是"我一关歌词页，歌词条倒退了一行"。
    /// 这是个只在切换那一刻生效的单向闩，切歌与跳转必须清掉它，
    /// 否则它会变成一个永久的棘轮，把单曲循环卡在最后一行。
    /// </summary>
    private int _barFloorIndex = -1;
    private string _barFloorFingerprint = string.Empty;

    /// <summary>
    /// 歌词条上最后一句被实时确认过的行。两句之间判不出高亮时停在它上面，见 <see cref="ApplyBarHold"/>。
    /// </summary>
    private readonly BarLineHold _barHold = new();

    /// <summary>Apple Music 说过「此歌曲的歌词不可用」的那几首。见 <see cref="NoLyricsMemory"/>。</summary>
    private readonly NoLyricsMemory _noLyrics = new();

    /// <summary>
    /// 副歌表，按 (指纹, 行数) 缓存，实时与推算共用（档案的原文与指纹就是归档那一刻快照的，
    /// 同一指纹两条链路上的行文本逐字相同）。见 <see cref="BarChorusCache"/>。
    ///
    /// **只在 UI 线程上的路径里清**（换歌、销毁歌词条、清空档案）。不要挂到 <c>InvalidateHold</c> 上 ——
    /// 那个方法会被 SMTC 的 WinRT 回调线程直接调到。
    ///
    /// 依据的顺序见 <see cref="ChorusResolver"/>：Apple 段落标注 → 文本（+段落吸附）→ 补强。
    /// 补强是环回音频那条路（<see cref="AudioChorusAugmenter"/>），现在是影子模式：只跑、只记日志，不改亮不亮。
    /// 在 <see cref="InitializeBar"/> 里建（要拿到缓存与设置）。
    /// </summary>
    private BarChorusCache _chorus = null!;

    /// <summary>
    /// 歌词条的罗马音表（「逐词对齐」）。与副歌表同样按 (指纹, 行数) 缓存、同几处清；
    /// 不同的是没命中时在后台线程上算（系统分词器一行几毫秒，整首放 UI 线程上会卡一拍），这一拍先不标。
    /// 读音先用 Apple 的罗马音（<see cref="RomajiFor"/>），没有的句子用 Windows 词典。
    /// </summary>
    private readonly BarRubyCache _ruby = new();

    /// <summary>
    /// 上一次见到的「读取 Apple Music 的段落标注」。它关掉时缓存里来的罗马音不能再用，罗马音表要清一次重算；
    /// 别的设置变了（比如拖不透明度滑块，每一下都走 <see cref="RefreshBarStyle"/>）不清 —— 清一次头上那一条就空一拍。
    /// </summary>
    private bool _rubyReadsAppleCache = true;

    /// <summary>
    /// Apple Music 本机歌词缓存里的段落结构（有 Chorus 标注时副歌按它算）。见 <see cref="AppleStructureSource"/>：
    /// 纯文件 IO、在自己的后台工作者上，与 Apple Music 之间没有任何 UIA 或窗口消息。
    /// 设置「读取 Apple Music 的段落标注」关着时不扫描、存着的结构也不用。
    /// </summary>
    private AppleStructureSource? _appleStructure;

    /// <summary>
    /// 上一拍实时链路有没有合格宿主。
    ///
    /// 用来决定要不要给用户看一句"为什么没有歌词"：歌词页开着、只是恰好落在两行之间时，
    /// 弹一句"这首歌还没有档案"是错的，而且会一闪一闪。
    /// </summary>
    private bool _hasLiveHost;

    /// <summary>
    /// 学习器此刻正由实时歌词页喂着的那份指纹；没在喂时为空。只在 <c>LearnTimeline</c>（与看门狗超时）里改。
    ///
    /// 「忘掉这首的时间轴」靠它判断学习器手上那份是不是正在放的这首。不能借 <see cref="_hasLiveHost"/>：
    /// 它在「显示译文」关着时不更新（Apply 在那之前就返回了），而学习器照样跟着歌词页换指纹 ——
    /// 关掉总开关之后关歌词页、换歌，再点「忘掉」，删掉的会是上一首的时间轴。
    /// </summary>
    private string _liveLearnerFingerprint = string.Empty;

    private void InitializeBar()
    {
        // 「用段落标注里的时刻补时间轴」只在「读取 Apple Music 的段落标注」也开着时生效：后者关着时库里存着的结构也不用。
        _offline = new OfflineLyricSource(
            _cache, () => _settings.ReadAppleLyricCache && _settings.BarAppleLineTiming, guard: _store);
        _appleStructure = new AppleStructureSource(_cache, () => _settings.ReadAppleLyricCache);
        _rubyReadsAppleCache = _settings.ReadAppleLyricCache;

        _recorder = new TrackFeatureRecorder(() => _smtc.Clock, OnListenFinished)
        {
            Enabled = _settings.LearnSongStructure,
        };
        _recorderTap = _recorder.OnSamples;
        _audioChorus = new AudioChorusAugmenter(() => _settings.LearnSongStructure, LoadFusionMaterial);
        _chorus = new BarChorusCache(augmenter: _audioChorus);

        // 封面事件跑在 WinRT 回调线程上，这里必须 marshal 回 UI 线程 ——
        // BitmapSource 只能在创建它的线程上用，跨线程碰它是随机的崩。
        _smtc.ArtworkChanged += bytes =>
            _dispatcher.BeginInvoke(DispatcherPriority.Background, () => ApplyArtwork(bytes));

        // 暂停期间用户拖进度条只会触发这一个事件，不重算的话歌词条会停在拖动前那一行。
        _smtc.PositionSampled += () =>
            _dispatcher.BeginInvoke(DispatcherPriority.Background, RefreshBarIfOffline);

        _barTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = BarTickInterval,
        };
        _barTimer.Tick += ErrorNet.Steady(PresentBarOffline);
    }

    private bool IsBarMode => _settings.DisplayMode == DisplayMode.Bar && _bar is not null;

    /// <summary>
    /// 歌词条右上角「×」那个只在本次运行里有效的收起标志。由 App 在构造之后接上；null 当作没收起。
    /// 见 <see cref="Bar.BarSession"/>：它不动总开关，所以这里每一处看 <c>_settings.Enabled</c> 决定歌词条显隐的地方都要连它一起看。
    /// </summary>
    internal BarSession? BarSession { get; set; }

    private bool BarHiddenForSession => BarSession?.Hidden == true;

    /// <summary>
    /// 歌词条这一拍该不该露出来。
    ///
    /// 「×」收起的歌词条单独一项，**不能**并进总开关：原来「×」就是把总开关关掉，
    /// 落了盘、重启之后歌词条也不出来，还顺带停了环回与结构学习。
    /// </summary>
    internal static bool BarShouldShow(
        bool enabled, bool hiddenForSession, bool autoHideWhenPaused, bool playing, bool hasTrack) =>
        enabled && !hiddenForSession && (!autoHideWhenPaused || (playing && hasTrack));

    /// <summary>
    /// 歌词条上有没有东西要跟着底鼓动：封面往下踩（「跟着音乐的动效」）、副歌的霓虹灯管涌亮（副歌光，
    /// 选定的「B 鼓点涌亮」）。两样都是同一个用处 —— 只算「这一刻有没有底鼓、多强」，不存声音，
    /// 所以副歌光单独开着时也要听。系统关了「动画效果」时两样都不动，不听。
    /// </summary>
    internal static bool WantsKicks(AppSettings settings, bool animations) =>
        animations && (settings.BarInstrumentalShow || settings.BarChorusGlow);

    /// <summary>
    /// 环回捕获这一拍谁要。「×」收起的歌词条当作「没有歌词条」：频谱与认底鼓只画在它上面，收着就不要；
    /// 结构学习不看歌词条（两种形态都学），照常。
    ///
    /// 收着这一项**不能**并进 <paramref name="enabled"/>：那样结构学习跟着停，正是「×」原来的毛病。
    /// 单独成函数是为了能测 —— 写在 SyncLoopback 里时，测试只能拿 barMode 写死去调 Decide，守不住这一条。
    /// </summary>
    internal static LoopbackDemand LoopbackDemandFor(
        bool enabled, bool barMode, bool hiddenForSession, bool playing,
        bool barSpectrum, bool learnStructure, bool barMotion) =>
        LoopbackDemand.Decide(enabled, playing, barMode && !hiddenForSession, barSpectrum, learnStructure, barMotion);

    /// <summary>
    /// 「×」收起 / 叫回之后由 App 调：不等下一拍，当场按新的可见性出一帧（收起时立刻淡出，叫回时立刻画上最新一帧）。
    /// 收着的时候帧照样在算（<c>BarFrameGate</c> 记着最新那一帧），叫回来画的就是此刻这一句。
    /// </summary>
    public void RefreshBarVisibility()
    {
        if (!IsBarMode) return;
        PresentBar(_frames.Last);
    }

    /// <summary>
    /// 设置界面改了外观项时由 App 直接推一次，不必等下一拍。
    ///
    /// 没有它也能生效（控制器每拍都会应用），但那最长要等一秒 ——
    /// 拖不透明度滑块时那一秒的迟滞很明显，会让人以为没生效。
    /// </summary>
    public void RefreshBarStyle()
    {
        _bar?.ApplySettings(_settings);

        // 「边听边记住歌曲结构」「频谱」拨了立刻生效：开 / 停捕获不等下一拍。
        SyncLoopback(_smtc.IsPlaying);

        // 「读取 Apple Music 的段落标注」关掉时，手上的目录监视与索引要拆掉（没有等着的请求时工作者不会自己醒）。
        _appleStructure?.SettingsChanged();

        // 同一个开关管着缓存里来的罗马音：拨了就按新的来源重算（只升不降的那张表自己不会降回词典）。
        if (_rubyReadsAppleCache != _settings.ReadAppleLyricCache)
        {
            _rubyReadsAppleCache = _settings.ReadAppleLyricCache;
            _ruby.Clear();
        }

        // 「用段落标注里的时刻补时间轴」拨了立刻换一份表：暂停时推算定时器是停着的，不重画的话要等到下次按播放。
        RefreshBarIfOffline();

        // Discord 的开关与应用 ID 也从这条路进来（设置窗的任何改动都会调到这里）。
        ApplyDiscordSettings();
    }

    /// <summary>切模式时由 App 调。传 null 表示歌词条已经销毁。</summary>
    public void AttachBar(LyricBarWindow? bar)
    {
        _bar = bar;
        _frames.Reset();
        ClearBarFloor();

        // 新窗口（或没有窗口）上还没接频谱：下一次同步时按需重新接。捕获本身不一定停 ——
        // 叠加层模式下「边听边记住歌曲结构」照样要样本。
        DetachSpectrumFeed();

        if (bar is null)
        {
            _barTimer?.Stop();
            _favoriteTimer?.Stop();
            _chorus.Clear();
            _ruby.Clear();
            SyncLoopback(_smtc.IsPlaying);
            return;
        }

        // 新窗口没有任何封面，而同一首歌不会再发一次 ArtworkChanged —— 这里补上。
        bar.SetArtwork(_coverImage);
        bar.SetColors(_coverColors, animate: false);
        bar.ApplyLock(_settings.BarLocked);
        PresentBarOffline();

        // 新窗口不知道这首喜爱了没有：先当读不到，马上读一次。
        _favorite.TrackChanged(_smtc.CurrentTrack.Title);
        bar.SetFavorite(_favorite.Shown, bloom: false);
        RequestFavoriteRead(300);
        StartFavoriteTimer();
    }

    public TimeSpan CurrentDuration => _smtc.Duration;

    // ==================== 传输控制 ====================
    //
    // 由 App 在创建歌词条窗口时接线（那里只会接一次）。放在控制器上是因为它持有 _smtc，
    // 而窗口不该直接拿到 SMTC 会话 —— 那会让"谁能控制播放器"这件事散到两个地方。

    public void MediaPrevious() => Fire(_smtc.PreviousAsync(), "上一曲");

    /// <summary>
    /// 播放 / 暂停。Apple Music 接受了，<see cref="SmtcWatcher"/> 就先把状态翻过去（它报状态要晚 10 秒），
    /// 播放键、动效、推算位置当场跟上。
    /// </summary>
    public void MediaPlayPause() => Fire(_smtc.TogglePlayPauseAsync(), "播放/暂停");

    public void MediaNext() => Fire(_smtc.NextAsync(), "下一曲");

    // ==================== 喜爱 ====================
    //
    // 歌词条曲名后面那颗星（设计稿「歌词条 · 喜爱按钮」，选定 B + 白 + G2）。SMTC 没有「喜爱」，
    // 只能替用户点 Apple Music 顶栏那颗星、再截图看它是实心还是空心（见 AppleMusicFavorite）。
    // 点和读都交给采集线程；显示什么由 FavoriteTracker 定（换歌作废、点了先翻、等确认、没生效退回）。

    private readonly FavoriteTracker _favorite = new();
    private DispatcherTimer? _favoriteTimer;
    private long _favoriteHoverReadAt = long.MinValue / 2;

    /// <summary>每隔这么久读一次，接住用户在 Apple Music 里自己点的喜爱 / 取消。</summary>
    private static readonly TimeSpan FavoriteRefresh = TimeSpan.FromSeconds(8);

    /// <summary>歌词条上点了星。读不到状态时不点（不知道这一下是喜爱还是取消），改成马上读一次。</summary>
    public void ToggleFavorite()
    {
        if (!IsBarMode) return;

        if (!_favorite.BeginToggle(Environment.TickCount64))
        {
            Log.WriteDeduped("[喜爱]", "此刻读不到状态，这一下不点");
            RequestFavoriteRead(0);
            return;
        }

        // 先翻过去、先亮：截图读回来要几百毫秒，等它再亮就像没点上。
        _bar?.SetFavorite(_favorite.Shown, bloom: true);
        _scheduler.Favorite.RequestToggle();
        _scheduler.Wake();
    }

    /// <summary>鼠标进了歌词条：用户多半要去点星了，读一次（两次之间至少隔 1.5 秒）。</summary>
    public void FavoriteHover()
    {
        var now = Environment.TickCount64;
        if (now - _favoriteHoverReadAt < 1500) return;
        _favoriteHoverReadAt = now;
        RequestFavoriteRead(0);
    }

    private void RequestFavoriteRead(long delayMs)
    {
        if (!IsBarMode || _bar is null) return;
        _scheduler.Favorite.RequestRead(Environment.TickCount64, delayMs);
        _scheduler.Wake();
    }

    private void StartFavoriteTimer()
    {
        if (_favoriteTimer is null)
        {
            _favoriteTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = FavoriteRefresh };
            _favoriteTimer.Tick += ErrorNet.Steady(() =>
            {
                // 条藏着（关了显示、暂停自动隐藏）或者没在放歌时不读：那时读来也没人看，
                // 每一次都是让 Apple Music 在它自己的 UI 线程上把整个窗口画一遍。
                if (_bar is { IsVisible: true } && !_smtc.CurrentTrack.IsEmpty) RequestFavoriteRead(0);
            });
        }

        _favoriteTimer.Start();
    }

    private void ApplyFavoriteReading(FavoriteReading reading)
    {
        if (_disposed || !IsBarMode) return;

        var result = _favorite.Apply(reading, Environment.TickCount64);
        switch (result)
        {
            case FavoriteApply.Waiting:
                RequestFavoriteRead(500);
                return;
            case FavoriteApply.Stale:
                Log.WriteDeduped("[喜爱]", "顶栏上还是别的歌，稍后再读");
                RequestFavoriteRead(1000);
                return;
            case FavoriteApply.Confirmed:
                Log.Write($"[喜爱] 确认{Describe(_favorite.Shown)}（点下之后 {_favorite.LastConfirmMs}ms 读到）");
                break;
            case FavoriteApply.Reverted:
                Log.Write($"[喜爱] 点了之后等满 {FavoriteTracker.ConfirmWindowMs}ms Apple Music 还是{Describe(_favorite.Shown)}，当这一下没生效");
                break;
            case FavoriteApply.Changed:
                Log.Write($"[喜爱] 读到{Describe(_favorite.Shown)}"
                          + (reading.Why.Length > 0 ? $"（{reading.Why}）" : string.Empty)
                          + $"，{reading.ElapsedMs}ms");
                break;
        }

        _bar?.SetFavorite(_favorite.Shown, bloom: false);
    }

    private void OnFavoriteToggled(AppleMusicFavorite.InvokeOutcome outcome, nint before, nint appleMusic, long ms)
    {
        if (_disposed) return;

        if (outcome != AppleMusicFavorite.InvokeOutcome.Pressed)
        {
            Log.Write($"[喜爱] 点星没点出去：{outcome}（{ms}ms）");
            _favorite.ToggleFailed();
            _bar?.SetFavorite(_favorite.Shown, bloom: false);
            RequestFavoriteRead(0);
            return;
        }

        Log.Write($"[喜爱] 点星：Apple Music 用了 {ms}ms 接受");

        // Invoke 会顺带把前台给 Apple Music（实测当场被拿走）：还给用户原来的窗口。
        ForegroundReturn.Run(before, appleMusic, "[喜爱] 点星时", () => !_disposed);

        // 它重画要一会儿（实测 1.5 秒内）；先隔 400ms 读一次，没画好 Tracker 会说 Waiting、再排。
        RequestFavoriteRead(400);
    }

    private static string Describe(FavoriteState state) => state switch
    {
        FavoriteState.Yes => "已喜爱",
        FavoriteState.No => "没喜爱",
        _ => "读不到",
    };

    /// <summary>
    /// 按下之后不等结果 —— 那是一次跨进程调用，在 UI 线程上等会把整个界面卡住。
    /// 播放器不接受这个动作（播放列表第一首没有上一曲）时安静地记一条就够了。
    /// </summary>
    private void Fire(Task<bool> action, string what)
    {
        // 记下 Apple Music 多久才接受：按了播放键「没反应」时，要分得清是它慢还是我们慢。
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        _ = action.ContinueWith(
            task =>
            {
                var ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (task.IsCompletedSuccessfully && task.Result)
                {
                    Log.Write($"[歌词条] {what}：Apple Music 用了 {ms:0}ms 接受");
                    return;
                }

                Log.WriteDeduped("[歌词条]", $"{what} 没被接受（{ms:0}ms）");
            },
            TaskScheduler.Default);
    }

    // ==================== 归档 ====================

    /// <summary>
    /// 把这一份原文存进本机档案。
    ///
    /// 只在用户打开了离线歌词时写 —— 那个开关的说明文字里写明了"会把听过的歌词原文
    /// 存到本机"，是用户对这件事唯一的知情来源，所以开关必须真的管住写入。
    ///
    /// **歌名与歌词站稳了才写**（<see cref="TrackLyricPairing"/>）：两边换歌有先后，原来每一拍都写，
    /// 换歌那一瞬就把一首歌的词存到了另一首名下。
    /// </summary>
    private void ArchiveSnapshot(LyricSnapshot snapshot)
    {
        if (!_settings.BarOfflineLyrics) return;
        if (!snapshot.HasLyrics) return;

        var fingerprint = snapshot.DocFingerprint;
        if (fingerprint.Length == 0) return;

        var track = _smtc.CurrentTrack;
        if (track.IsEmpty || !_pairSettled) return;

        var pair = TrackLyricPairing.KeyFor(track, fingerprint);
        var durationMs = (long)_smtc.Duration.TotalMilliseconds;

        // 已经归档过的只需要更新"最近一次被实时确认过"——那是离线挑档案时唯一基于观测的判据。
        // 例外：当时时长还没到手（存成了 0），现在到手了，补写一次把版本判据找回来。
        var patching = _archived.TryGetValue(pair, out var archivedDuration);
        if (patching && (archivedDuration > 0 || durationMs <= 0))
        {
            TouchArchiveThrottled(track, fingerprint, pair);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (now < _archiveRetryAt) return;
        if (patching) Log.Write($"[歌词条] 补写档案时长 指纹={Short(fingerprint)} 时长={durationMs / 1000}s");

        // 写成了才记进去重表：原来先记，库忙那一下没写成的歌，这次运行里再听多少遍都不会存。
        if (!_store.Write("归档原文", cache => cache.PutArchive(LyricArchive.FromSnapshot(snapshot, track, durationMs))))
        {
            _archiveRetryAt = now + TouchThrottle;
            return;
        }

        _archived[pair] = durationMs;

        // PutArchive 自己就把 last_live_at 写成了当下（FromSnapshot 取的是 UtcNow），
        // 节流表跟着对齐，免得下一拍再白写一次 UPDATE。
        MarkTouched(pair);

        Log.Write($"[歌词条] 已归档 指纹={Short(fingerprint)} 行数={snapshot.Lines.Count} " +
                  $"时长={_smtc.Duration.TotalSeconds:F0}s");
    }

    /// <summary>
    /// 刷新「最近一次被实时确认过」，但同一对（曲目, 指纹）至少隔 <see cref="TouchThrottle"/> 才真写一次。
    /// </summary>
    private void TouchArchiveThrottled(TrackInfo track, string fingerprint, string pair)
    {
        var now = DateTimeOffset.UtcNow;
        if (string.Equals(_touchedPair, pair, StringComparison.Ordinal)
            && now - _touchedAt < TouchThrottle)
        {
            return;
        }

        _store.Write(
            "刷新档案时间戳",
            cache => cache.TouchArchive(TrackIdentity.KeyFor(track.Title, track.Artist), fingerprint));
        MarkTouched(pair, now);
    }

    private void MarkTouched(string pair, DateTimeOffset? at = null)
    {
        _touchedPair = pair;
        _touchedAt = at ?? DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// 让下一拍无条件重写一次时间戳。切歌与清空档案时调 ——
    /// 那两件事之后节流表里记的那份"刚确认过"已经不再成立。
    /// </summary>
    private void ResetTouchThrottle()
    {
        _touchedPair = string.Empty;
        _touchedAt = default;
    }

    /// <summary>
    /// 清空本机歌词档案，返回清掉之前库里有多少份。
    ///
    /// **必须走控制器持有的这份 <see cref="TranslationCache"/> 实例。**
    /// 设置界面原本是 <c>new TranslationCache(DefaultPath)</c> 另开一个实例去 DELETE 的，
    /// 那样有两处会静默地留下错误状态，补哪一处都不够：
    ///
    /// 一是 <c>ArchiveRevision</c> 是**实例内**的计数器。另开实例清库，控制器手上那份的
    /// revision 纹丝不动，<c>OfflineLyricSource.Load</c> 的三元组判重（曲目 + 时长 + revision）
    /// 看不出库变过，于是继续复用上一次那个"成功"的结论、抱着内存里那份已经被删掉的档案
    /// 接着出词 —— 歌词条照旧显示用户以为已经删干净的歌词。
    ///
    /// 二是 <see cref="_archived"/> 这张进程级去重表，它只在这个进程的内存里。
    /// 不清它的话，本会话内再听同一首歌只会走到 <c>TouchArchive</c>
    /// （<c>UPDATE … WHERE track_key=? AND fingerprint=?</c> 匹配 0 行，什么也没发生），归档再也回不来：
    /// 用户听完整整一首歌回设置页仍然是"已存档 0 首"，只能重启程序。
    ///
    /// **这里不走 <see cref="_store"/>，出错照样抛**：设置窗口要靠它告诉用户「没清掉」，吞掉就等于骗他删干净了。
    /// </summary>
    public int ClearArchives()
    {
        // 数要在删之前取 —— 删完再数永远是 0。
        var removed = _cache.CountArchives();

        // 段落结构是从这些档案派生出来的，库里那张表 ClearArchives 会一起删。
        // 内存里的**先**忘：它与后台落库共用一把锁、按代号判，先忘掉就不会有一行在删库之后被写回去。
        _appleStructure?.ForgetAll();

        // 和声轮廓同理：代号先 +1（与落库同一把锁），手上没存的那一遍、补认的结论一起忘掉。
        ForgetStructureLearning();

        _cache.ClearArchives();
        _archived.Clear();
        ResetTouchThrottle();
        _offline?.Clear();

        // 不清也不会错（键是指纹，同一个键永远同一个结果），但用户刚说了「删掉」，
        // 内存里就别再攥着从那些档案里算出来的东西。
        _chorus.Clear();
        _ruby.Clear();

        Log.Write($"[歌词条] 已清空歌词档案 {removed} 份");

        // 立刻重画一帧。不加这一句的话，暂停时推算定时器是停着的，
        // 屏幕上那一行已删掉的歌词会一直挂到用户下次按播放。
        if (IsBarMode) PresentBarOffline();

        return removed;
    }

    // ==================== 出帧 ====================

    /// <summary>
    /// 两句之间判不出高亮时，歌词条停在刚唱过的那一句上。
    ///
    /// Apple Music 在两句之间会把高亮淡掉，像素判不出当前行。叠加层有 1.2 秒宽限
    /// （<c>ApplyHold</c>），但句间空档常常比这长，宽限一过歌词条就掉进离线推算：
    /// 档案不能用时只剩曲目卡，**跳回歌名**；档案能用时切到推算，同一句多出一个「≈」。
    /// 下一句一开唱又跳回来。实测 2026-09-18 的日志里是一串
    /// 「Live 行=11 → None 行=-1 → Live 行=12」和「Live 行=16 → Archive 行=16 Stale → Live 行=17」，
    /// 用户反馈「会跳回到歌曲名字，很影响观感」。
    ///
    /// 停在上一句只会**滞后**、绝不会提前，是安全的那一侧 —— 显示的是已经唱过的观测结果，
    /// 不是预测。叠加层不能这么做（它要把译文贴在那一行的矩形底下，行滚走了就没地方贴），
    /// 歌词条没有这个约束。
    ///
    /// 什么时候放手：
    /// <list type="bullet">
    ///   <item>判出了新的一行 —— 以它为准；</item>
    ///   <item>歌词换了一份（换歌、换版本、换宿主）—— 指纹不同，行号没有可比性；</item>
    ///   <item>跳转、换歌、宿主移交 —— 走 <c>InvalidateHold</c>，上一句已经无关了；</item>
    ///   <item>本机档案按时间轴**确定**已经唱到后面去了（锚点两端都观测过）——
    ///         歌词页被手动滚走、高亮一直判不出时，推算比一句冻住的旧词更接近真相。</item>
    /// </list>
    /// </summary>
    private LyricSnapshot ApplyBarHold(LyricSnapshot snapshot)
    {
        var index = _barHold.Resolve(
            snapshot.CurrentIndex, snapshot.DocFingerprint, snapshot.Lines.Count,
            held => ArchiveHasMovedPast(snapshot.DocFingerprint, held));

        return index == snapshot.CurrentIndex ? snapshot : snapshot.WithCurrentIndex(index);
    }

    private void ClearBarHold() => _barHold.Clear();

    /// <summary>
    /// 本机档案是不是**确定**已经唱过了停住的那一句。
    ///
    /// 只认同一份指纹（行数不同的两份排版之间行号没有可比性），只认 <c>Anchored</c>
    /// （两端锚点都观测过）。<c>Stale</c> 的意思恰恰是「不知道走到哪了、所以停在原地」，
    /// 拿它来否决实时观测没有道理 —— 日志里那串 Archive Stale 给出的就是同一行。
    /// 判据见 <see cref="MovedPastHeld"/>：只认学到的起点，TTML 补的不算。
    /// </summary>
    private bool ArchiveHasMovedPast(string fingerprint, int held)
    {
        if (!_settings.BarOfflineLyrics || _offline is null) return false;

        var track = _smtc.CurrentTrack;
        if (track.IsEmpty) return false;
        if (!_offline.Load(track, _smtc.Duration)) return false;
        if (!string.Equals(_offline.DocFingerprint, fingerprint, StringComparison.Ordinal)) return false;

        var position = _smtc.EstimatePosition(DateTimeOffset.UtcNow)
                       + TimeSpan.FromMilliseconds(_settings.BarTimelineOffsetMs);
        var line = _offline.Locate(position);
        var offline = _offline;
        return line is not null && MovedPastHeld(line.Index, line.Confidence, held, offline.BasisAt);
    }

    /// <summary>
    /// 推算位置是不是确定越过了停住的第 <paramref name="held"/> 行：推算出的行要 <c>Anchored</c>、在它后面，
    /// 而且 (held, 推算行] 之间至少有一行的起点是**学到的**。
    ///
    /// TTML 补的起点不算：它不是观测，留一法回放里 5.5% 的行比学到的早（早过 0.5 秒的 13/1713）。
    /// 歌词页开着、句间判不出高亮时拿它推翻实时停留，就是在 Apple Music 高亮之前 0.1–0.7 秒换到下一句
    /// （硬约束 3）。加 TTML 之前没学到的行在这里本来就是洞，停留不会被它放开。
    ///
    /// 不能只看推算行自己那一端：放开之后 <see cref="BarLineHold"/> 手上的行号还在、每拍还会再问，
    /// 位置走进下一句 TTML 补的行时判据若变回 false，歌词条会倒跳回停住的那句。
    /// 「区间里有学到的起点」随位置前进只增不减，放开了就一直放开。
    /// 偏移表非递减，所以区间里任何一行的起点都不晚于推算行的起点、也就不晚于此刻位置。
    /// </summary>
    internal static bool MovedPastHeld(int lineIndex, TimelineConfidence confidence, int held, Func<int, AnchorBasis> basisAt)
    {
        if (confidence != TimelineConfidence.Anchored || lineIndex <= held) return false;
        for (var i = Math.Max(held + 1, 0); i <= lineIndex; i++)
        {
            if (basisAt(i) == AnchorBasis.Learned) return true;
        }
        return false;
    }

    /// <summary>
    /// 后台托管替用户点开歌词页之后，这么久之内不采信实时结果。
    ///
    /// 实测 2026-09-18：歌词页刚打开时页面还在往当前行滚，那半秒里像素判高亮把第 8 行
    /// 认成了当前行（真实是第 17 行，推算给的也是 17），歌词条「17 → 8 → 17」往回跳了一下。
    /// 这段时间继续用推算，滚完了再接实时。
    /// </summary>
    private const long LyricsPageSettleMs = 1200;

    /// <summary>实时链路给出了一行。这是权威来源，走完整的三道校验。</summary>
    private void PresentBarLive(LyricSnapshot snapshot, string? translation)
    {
        var index = snapshot.CurrentIndex;

        if (Environment.TickCount64 - _scheduler.LyricsPage.LastAttemptMs < LyricsPageSettleMs)
        {
            PresentBarOffline();
            return;
        }

        // **"实时"的定义是"给出了一个真实的行"，不是"有宿主"。**
        // 歌词面板刚打开的那几百毫秒里 PrintWindow 抓到的是半渲染画面，高亮判不出来；
        // 这时候要继续走离线，否则歌词条会从"有词"掉成一片空白再跳回来。
        if (index < 0 || index >= snapshot.Lines.Count)
        {
            PresentBarOffline();
            return;
        }

        _barTimer?.Stop();

        // 记下实时行，供切到推算的那一瞬间当下限用。
        _barFloorIndex = index;
        _barFloorFingerprint = snapshot.DocFingerprint;

        var chorus = LiveIsChorus(snapshot, index);
        var onset = LiveWordOnset(snapshot, index);
        PresentBar(new LyricFrame(
            _smtc.CurrentTrack,
            snapshot.Lines[index].Text,
            translation ?? string.Empty,
            index,
            LyricSourceKind.Live,
            TimelineConfidence.Anchored,
            _smtc.IsPlaying,
            Progress: LiveProgress(snapshot),
            Previous: index > 0 ? snapshot.Lines[index - 1].Text : string.Empty,
            IsChorus: chorus,
            Ruby: LiveRuby(snapshot, index),
            Words: chorus ? WordsFor(snapshot.DocFingerprint, snapshot.Lines.Count, index, snapshot.Lines[index].Text) : null,
            WordOnsetMs: onset));
    }

    /// <summary>
    /// 实时这一句是 Apple Music 哪一刻开始唱的（Stopwatch 毫秒；不知道是 NaN，歌词条就照原来从这一句出现的那一刻算）。
    ///
    /// 像素认出新的一句平均比 Apple Music 换句晚约 290ms（日志实测 2026-12-06，见 <see cref="LineOnsetObserver"/>），
    /// 副歌的逐字原来从「出现在歌词条上的那一刻」起算，就一直慢这么一截（用户反馈「逐字这个红色的有点慢」）。
    /// 这里只给逐词计时的歌算（要 TTML 每一句的起点），而且每一句都喂给 <see cref="_lineOnsets"/>（不只是副歌），它要靠连着的几次换句夹紧。
    /// 一句里只算一次、之后不变：帧的判重不受影响。暂停过、没出声就把夹出来的作废（这首歌的 0 毫秒挪了）。
    /// </summary>
    private double LiveWordOnset(LyricSnapshot snapshot, int index)
    {
        if (!_smtc.IsPlaying || (_silenceProbe is { } silent && silent() >= OnsetSilenceResetMs)) _lineOnsets.Reset();

        var fingerprint = snapshot.DocFingerprint;
        var sameSong = string.Equals(fingerprint, _liveOnsetFingerprint, StringComparison.Ordinal);
        if (snapshot.CurrentOnset is not { } onset || onset.Line != index)
        {
            // 句间停在刚唱过的那一句（ApplyBarHold 交来的快照没带观测）：照用那一句的。
            return sameSong && _liveOnset is { } held && held.Line == index ? _liveOnsetMs : double.NaN;
        }

        if (sameSong && _liveOnset == onset) return _liveOnsetMs;

        _liveOnset = onset;
        _liveOnsetFingerprint = fingerprint;
        _liveOnsetMs = _appleStructure?.LookupWordTiming(fingerprint, snapshot.Lines.Count) is { } timing
            ? _lineOnsets.Estimate(fingerprint, onset, timing.LineBeginMs(index))
            : double.NaN;
        return _liveOnsetMs;
    }

    /// <summary>
    /// 这一句的逐字时刻（副歌灯管跟着逐字走）。只在这一句是副歌时查（调用方判）；设置「读取 Apple Music 的段落标注」关着、
    /// 这首不是逐词计时、还没找到、行数或这一句的长度对不上时是 null —— 那就整句一起亮，与原来一样。
    /// 每帧调，零分配：一次并发字典查找。
    /// </summary>
    private LineWordTiming? WordsFor(string fingerprint, int lineCount, int index, string text) =>
        _appleStructure?.LookupWordTiming(fingerprint, lineCount)?.ForLine(index, text);

    /// <summary>实时这一行的罗马音。设置关着时连查都不查；命中时不分配（同 <see cref="LiveIsChorus"/>）。</summary>
    private RubyLine? LiveRuby(LyricSnapshot snapshot, int index) =>
        _settings.BarRomaji
            ? _ruby.Lookup(
                snapshot.DocFingerprint, snapshot.Lines.Count, snapshot, static s => s.ToTextArray(), index,
                snapshot.Romaji ?? RomajiFor(snapshot.DocFingerprint, snapshot.Lines.Count))
            : null;

    /// <summary>
    /// 这一份歌词在 Apple 本机缓存里的罗马音（设置「读取 Apple Music 的段落标注」关着、还没找到、行数对不上时是 null）。
    /// 歌词页开着时优先用快照里同一次 FindAll 读到的那份（<see cref="LyricSnapshot.Romaji"/>），它不走缓存、不看那个开关。
    /// 每帧调，零分配：一次并发字典查找。
    /// </summary>
    private AppleRomaji? RomajiFor(string fingerprint, int lineCount) =>
        _appleStructure?.LookupRomaji(fingerprint, lineCount);

    /// <summary>
    /// 实时这一行是不是副歌。设置关着时连查都不查。
    /// 取文本的回调是 <c>static</c> 的、状态参数单独传：缓存命中时这一拍一个对象都不分配。
    /// </summary>
    private bool LiveIsChorus(LyricSnapshot snapshot, int index) =>
        _settings.BarChorusGlow
        && _chorus.IsChorus(
            snapshot.DocFingerprint, snapshot.Lines.Count, StructureFor(snapshot.DocFingerprint, snapshot.Lines.Count),
            snapshot, static s => s.ToTextArray(), index, "实时");

    /// <summary>
    /// 这一份歌词的段落结构（设置关着、还没找到、行数对不上时是 <see cref="StructureLookup.None"/>）。
    /// 每帧调，零分配：一次并发字典查找。
    /// </summary>
    private StructureLookup StructureFor(string fingerprint, int lineCount) =>
        _appleStructure?.Lookup(fingerprint, lineCount) ?? StructureLookup.None;

    /// <summary>
    /// 看到一份歌词（实时快照或挑中的档案）就去要它的段落结构。已经有结果 / 正在等的只是一次字典查找。
    /// 叠加层模式下也要：结构是「看到一次就存一次」的，Apple 的缓存过几天就清掉了。
    /// </summary>
    private void RequestStructure(string fingerprint, int lineCount) =>
        _appleStructure?.Request(fingerprint, lineCount);

    /// <summary>
    /// 没有实时来源时按档案 + 播放时间推算。
    ///
    /// 这是整个程序里唯一一处弯折「禁止预测性切换」的地方，边界卡得很死：
    /// 限于歌词条模式、限于实时链路给不出行、可以整个关掉、且界面上带「≈」标记。
    /// </summary>
    private void PresentBarOffline()
    {
        if (!IsBarMode) return;

        var track = _smtc.CurrentTrack;
        var playing = _smtc.IsPlaying;

        if (track.IsEmpty)
        {
            _barTimer?.Stop();
            PresentBar(LyricFrame.Idle);
            return;
        }

        // Apple Music 自己说过这首没有歌词：提示照搬它那句，不再说「这首还没听过」——
        // 没词的歌永远不会有档案，那句话是在叫用户做一件做不成的事。
        _noLyrics.Track(track, Environment.TickCount64);
        var silent = _noLyrics.CurrentNotice;
        if (silent.Length > 0)
        {
            _barTimer?.Stop();
            PresentBar(TrackOnlyFrame(track, playing, silent));
            return;
        }

        if (!_settings.BarOfflineLyrics || _offline is null)
        {
            _barTimer?.Stop();
            PresentBar(TrackOnlyFrame(track, playing, "打开 Apple Music 的歌词页即可看到译文"));
            return;
        }

        if (!_offline.Load(track, _smtc.Duration))
        {
            _barTimer?.Stop();

            // 歌词页没开也能补时间轴：拿档案里那份**Apple Music 自己的原文**
            // 去跟 lrclib 逐行比对。安全性与拿实时快照比对完全一样，
            // 而它不要求用户把歌词页开着 —— 那正是这个功能存在的理由。
            var candidate = _offline.BestCandidate;
            TrySeedTimelineFromArchive(candidate);

            // 也去要这份的段落结构：Apple 的 TTML 晚到时（落库会让档案版本号前进），这首就能靠它补时间轴、离线显示。
            // 已经有结果 / 正在等的只是一次字典查找。
            if (candidate is not null) RequestStructure(candidate.DocFingerprint, candidate.Lines.Count);

            // 用来源自己说的那句 —— 「从没听过」和「听过但没学全」的解法完全不同。
            PresentBar(TrackOnlyFrame(track, playing, BuildOfflineNotice(candidate)));
            return;
        }

        // 挑中了一份档案：要它的段落结构（多半早就在库里了 —— 听的时候存过）。只是一次字典查找。
        RequestStructure(_offline.DocFingerprint, _offline.Lines.Count);

        // 暂停时停表：位置本来就不动，接着跑只是白烧 CPU，
        // 而且外推会让歌词条在暂停十分钟之后"唱"到曲末。
        if (playing) _barTimer?.Start();
        else _barTimer?.Stop();

        // **本地外推，零跨进程调用。** GetPosition 是一次对 Apple Music 的 COM 调用，
        // 在 UI 线程上每秒来四次，对面一卡这边就跟着卡。
        var position = _smtc.EstimatePosition(DateTimeOffset.UtcNow);

        // 补偿只对本机观测来的档案生效，而且默认是 0：
        // 偏晚是安全的那一侧，提前一行当场就看得出来。
        var offset = TimeSpan.FromMilliseconds(_settings.BarTimelineOffsetMs);
        var line = _offline.Locate(position + offset);

        if (line is null)
        {
            PresentBar(TrackOnlyFrame(track, playing));
            return;
        }

        var index = ApplyBarFloor(line.Index);
        var source = _offline.Lines;
        if (index < 0 || index >= source.Count)
        {
            PresentBar(TrackOnlyFrame(track, playing));
            return;
        }

        // 同样按最终的 index 查，**不是** line.Index：刚从实时掉下来那一瞬两者可能不同，
        // 用错了就是屏幕上这一句不亮、它的下一句却在亮。
        var chorus = _settings.BarChorusGlow
                     && _chorus.IsChorus(
                         _offline.DocFingerprint, source.Count, StructureFor(_offline.DocFingerprint, source.Count),
                         source, static s => s, index, "档案");

        PresentBar(new LyricFrame(
            track,
            source[index],
            ResolveArchiveTranslation(index, source),
            index,
            LyricSourceKind.Archive,
            line.Confidence,
            playing,
            // index 已经过 ApplyBarFloor，就是最终要显示的那一行，直接减一即可。
            // 推算档下这仍然只是"回放已经唱过的那一句"，不是在预测下一句。
            Previous: index > 0 ? source[index - 1] : string.Empty,
            IsChorus: chorus,
            Words: chorus ? WordsFor(_offline.DocFingerprint, source.Count, index, source[index]) : null,

            // 罗马音也按最终的 index 查，理由同上。Apple 的罗马音只有缓存那一个来源（歌词页关着）；
            // 实时那边读到过的，罗马音表自己记着（只升不降），这里不带也不会降回词典。
            Ruby: _settings.BarRomaji
                ? _ruby.Lookup(
                    _offline.DocFingerprint, source.Count, source, static s => s, index,
                    RomajiFor(_offline.DocFingerprint, source.Count))
                : null));
    }

    /// <summary>
    /// 刚从实时掉下来时不许退回上一行。指纹不同就不比 —— 两份排版的行号之间没有可比性。
    /// </summary>
    private int ApplyBarFloor(int index)
    {
        if (_barFloorIndex < 0) return index;
        if (_offline is null) return index;
        if (!string.Equals(_barFloorFingerprint, _offline.DocFingerprint, StringComparison.Ordinal))
        {
            return index;
        }

        if (index > _barFloorIndex)
        {
            // 推算已经追上并越过了那一行，闩到此为止。
            ClearBarFloor();
            return index;
        }

        return _barFloorIndex;
    }

    private void ClearBarFloor()
    {
        _barFloorIndex = -1;
        _barFloorFingerprint = string.Empty;
    }

    /// <summary>
    /// 取档案里这一行的译文。
    ///
    /// **仍然要做那道逐字校验。** 原文与译文这次都来自同一个库，
    /// 人会下意识觉得"肯定对得上"从而省掉比对 —— 而它们之间隔着一次
    /// 按指纹的查库，指纹碰撞、库被手改、迁移半途中断，任何一样都会让它们错开。
    /// </summary>
    private string ResolveArchiveTranslation(int index, IReadOnlyList<string> source)
    {
        if (_offline is null) return string.Empty;

        var fingerprint = _offline.DocFingerprint;
        if (fingerprint.Length == 0) return string.Empty;

        TranslationResultLookup lookup;
        try
        {
            lookup = LookupArchiveTranslation(fingerprint, source);
        }
        catch (Exception ex)
        {
            Log.WriteDeduped("[歌词条]", $"读档案译文失败：{ex.GetType().Name}");
            return string.Empty;
        }

        if (lookup.Lines is null) return string.Empty;
        if (lookup.Lines.Count != source.Count) return string.Empty;
        if (index >= lookup.Lines.Count) return string.Empty;

        return lookup.Lines[index];
    }

    private readonly record struct TranslationResultLookup(IReadOnlyList<string>? Lines);

    private TranslationResultLookup LookupArchiveTranslation(
        string fingerprint, IReadOnlyList<string> source)
    {
        // 与实时路径共用同一套缓存键：引擎 / 语言 / 模型 一变，档案里的译文自然失效，
        // 这是对的 —— 用户换了模型就该看到新模型的译文。
        var stamp = BuildTranslator(out var translator);
        if (translator is null) return new TranslationResultLookup(null);

        // 只为了拿引擎名与模型名建的，用完就放掉（在线服务的会带一个 HttpClient）。
        using var _ = translator;

        var cached = _store.Read("读档案译文", cache => stamp.Load(cache, fingerprint, source), null);

        return new TranslationResultLookup(cached?.Lines);
    }

    /// <summary>
    /// 离线拿不到词时给用户看的那句话，把 lrclib 的进展也算进去。
    ///
    /// 不说的话用户只看到一句不动的"时间轴 0/66"，完全不知道 lrclib 试没试过、
    /// 结果如何 —— 那跟没有这个功能是一样的体验，而他还会一直等下去。
    /// </summary>
    private string BuildOfflineNotice(LyricArchive? candidate)
    {
        if (_offline is null) return string.Empty;

        var failure = _offline.LastFailure;
        if (candidate is null) return failure;

        var outcome = TimelineSeedOutcome(candidate.DocFingerprint);
        if (outcome is null) return failure;

        // 空串 = 正在问。
        if (outcome.Length == 0) return $"{failure}（正在问 lrclib…）";

        // outcome 自带后半句（LrcSeedSchedule 里那几句）：「没有 / 对不上」是「只能开着歌词页放一遍」，
        // 「暂时不可用」是「稍后再问」—— 原来一律接「只能开着歌词页放一遍」，lrclib 回个 429 也这么说。
        var head = failure.Split(" —— ")[0];
        return $"{head} —— {outcome}";
    }

    /// <summary>
    /// 只有曲目、没有歌词的一帧。
    ///
    /// <paramref name="notice"/> 只在**歌词页确实看不见**时才给：歌词页开着、
    /// 只是恰好落在两行之间时弹一句"这首还没有档案"是错的，而且会一闪一闪。
    /// </summary>
    private LyricFrame TrackOnlyFrame(TrackInfo track, bool playing, string notice = "") => new(
        track, string.Empty, string.Empty, -1,
        LyricSourceKind.None, TimelineConfidence.Unknown, playing,
        _hasLiveHost ? string.Empty : notice);

    /// <summary>
    /// 这一拍谁要环回捕获（<see cref="LoopbackDemand"/>）：频谱只在「歌词条模式 + 总开关 + 频谱开关 + 正在播放」时要；
    /// 「边听边记住歌曲结构」在「总开关 + 学习开关 + 正在播放」时要，两种显示形态都要；
    /// 认底鼓在「歌词条模式 + 总开关 +（动效或副歌光）+ 系统没关动画 + 正在播放」时要（<see cref="WantsKicks"/>）。至少一方要才开捕获。
    ///
    /// 暂停就停掉，不是为了省那点 CPU（捕获线程优先级很低、大部分时间在睡），
    /// 而是**没在放歌就没有理由读系统音频**。开关关掉时同理，立刻停。
    ///
    /// 每拍都会调（歌词条出帧、看门狗 500ms 一跳、设置改动），状态没变就只是几次比较。
    /// </summary>
    private void SyncLoopback(bool playing)
    {
        if (_disposed) return;

        // 频率轴跟着样式走：只有 Legacy 回到最早的按八度均分。改样式时捕获多半正跑着，
        // 所以这一句要排在下面那个「状态没变就返回」之前。
        if (_spectrum is not null)
        {
            _spectrum.Profile = ProfileFor(_settings.BarSpectrumStyle);

            // 一根线一个频段：段数按这条的宽度要（已量化，拖动时不会每像素重建一次）。
            if (_bar is not null) _spectrum.Bands = _bar.DesiredSpectrumBands;
        }

        // 总开关也要算进去：歌词条被关掉时切歌、定位照样会出帧，
        // 少了这一条的话窗口藏着、捕获却被切歌重新拉起来（实测 2026-09-18 日志里有）。
        // 系统关了「动画效果」时封面本来就不动，没理由为它听。
        // 「×」收起的歌词条当作「没有歌词条」：频谱与认底鼓只画在它上面，收着就不要；
        // 结构学习不看歌词条（两种形态都学），照常。
        var barShown = IsBarMode && !BarHiddenForSession;
        var demand = LoopbackDemandFor(
            _settings.Enabled, IsBarMode, BarHiddenForSession, playing, _settings.BarSpectrum, _settings.LearnSongStructure,
            barMotion: WantsKicks(_settings, System.Windows.SystemParameters.ClientAreaAnimation));

        // 学习开关关掉时，记录器把手上没存的那一遍直接丢掉（用户说了不要记）。
        _recorder.Enabled = _settings.LearnSongStructure;

        var capturing = demand.Any && (_loopback ??= new LoopbackHub()).Ensure(true);
        if (!demand.Any) _loopback?.Ensure(false);

        if (_loopback is not null) _loopback.Structure = capturing && demand.Structure ? _recorderTap : null;

        var kicks = capturing && demand.Kicks ? (_kicks ??= new KickFeed()) : null;
        if (_loopback is not null && !ReferenceEquals(_loopback.Kicks, kicks))
        {
            // 重新接上时捕获可能一直在跑（频谱或学习要着），中间那段它没听：从头来，
            // 不拿摘下之前的电平去比接上之后的。
            kicks?.Reset();
            _loopback.Kicks = kicks;
        }

        _bar?.AttachKicks(kicks);

        // 捕获在跑才知道 Apple Music 出没出声（读系统混音时 hub 自己报「不知道」）。
        _bar?.AttachSilence(capturing ? _silenceProbe ??= _loopback!.AppleMusicSilentForMs : null);

        var feed = capturing && demand.Spectrum;
        if (feed == _spectrumFeeding) return;

        if (feed)
        {
            _spectrum ??= new SpectrumMonitor();
            _spectrum.Profile = ProfileFor(_settings.BarSpectrumStyle);
            if (_bar is not null) _spectrum.Bands = _bar.DesiredSpectrumBands;
            _loopback!.Spectrum = _spectrum;
            _spectrumFeeding = true;
            _bar?.AttachSpectrum(_spectrum);
            return;
        }

        DetachSpectrumFeed();

        // 只是暂停（别的条件都成立）：新样式把柱子收回地平线、留一道暗线；
        // 关开关、关歌词条、捕获起不来（没有输出设备、被独占、格式不是浮点 —— 原因 LoopbackCapture 记过日志）
        // 则整条撤掉。读音频的那一侧几种情况一样 —— 频谱这一路都已经不收样本了。
        var pausedOnly = barShown && _settings.Enabled && _settings.BarSpectrum && !playing;
        _bar?.AttachSpectrum(null, rest: pausedOnly);
    }

    /// <summary>频谱这一路不再收样本：从 hub 上摘下来、分析器清零。不碰捕获本身。</summary>
    private void DetachSpectrumFeed()
    {
        if (_loopback is not null) _loopback.Spectrum = null;
        _spectrum?.Reset();
        _spectrumFeeding = false;
    }

    /// <summary>
    /// 看门狗每 500ms 调一次（两种显示形态都在跑）：按播放状态开 / 停捕获，并让记录器看见暂停、换歌 ——
    /// 暂停时 WASAPI 一个包都不投递，捕获线程上的记录器自己看不见。
    /// </summary>
    private void TickStructureLearning()
    {
        SyncLoopback(_smtc.IsPlaying);

        // 纯附加功能，而这里是看门狗的 DispatcherTimer.Tick —— 抛出去的话每 500ms 一次，
        // 几秒之内就会被全局兜底（UnhandledErrorPolicy）当成「反复出错」收尾退出（两小时以上的曲目收尾时就这么抛过，见 TrackFeatureRecorder.TooLong）。
        try
        {
            _recorder.Poll();
        }
        catch (Exception ex)
        {
            Log.WriteDeduped("[副歌]", $"和声轮廓 推进失败：{ex.GetType().Name}");
        }
    }

    /// <summary>
    /// 听完一遍、覆盖够了：排队落库（后台、一件接一件）。在捕获线程或 UI 线程上被调，这里只排队、不等。
    /// </summary>
    private void OnListenFinished(FinishedListen listen)
    {
        var generation = Interlocked.Read(ref _featureGeneration);
        if (_featureShutdown)
        {
            PersistListen(listen, generation);
            return;
        }

        lock (_featureQueueGate)
        {
            _featurePersist = _featurePersist.ContinueWith(
                _ => PersistListen(listen, generation), TaskScheduler.Default);
        }
    }

    /// <summary>
    /// 与库里那份合并（先量两遍对不对得上，见 <see cref="AudioFeatureStore"/>）再写回。只记数字。
    /// </summary>
    private void PersistListen(FinishedListen listen, long generation)
    {
        try
        {
            var clock = Stopwatch.StartNew();
            AudioFeatureSave? save;
            lock (_featureWriteGate)
            {
                // 清空档案 / 缓存之后才到的：不写回去。
                if (Interlocked.Read(ref _featureGeneration) != generation) return;

                save = _store.Read<AudioFeatureSave?>(
                    "存和声轮廓",
                    cache => AudioFeatureStore.Save(
                        cache, listen.TrackKey, listen.DurationMs, listen.Features,
                        TrackFeatureRecorder.HeadTrimMs, TrackFeatureRecorder.TailTrimMs, DateTimeOffset.UtcNow),
                    null, wait: true);
            }

            clock.Stop();
            if (save is null) return;
            if (save.Skipped.Length > 0)
            {
                Log.Write($"[副歌] 和声轮廓 这一遍不存：{save.Skipped}");
                return;
            }

            Log.Write($"[副歌] 和声轮廓 已记 {listen.KeptFrames} 帧 覆盖 {save.Coverage:P0} 合并后 listens={save.Listens} " +
                      $"耗时 {clock.Elapsed.TotalMilliseconds:F1} ms（{listen.Runs} 段，丢 {listen.DroppedFrames} 帧，" +
                      $"{Describe(save.Decision)}，{listen.Reason}）");

            if (save.Consistency.Known)
            {
                var c = save.Consistency;
                Log.Write($"[副歌] 和声轮廓 两遍一致性 偏移 {c.OffsetFrames} 帧 抖动 {c.OffsetSpreadFrames} 帧 " +
                          $"中位余弦 {c.MedianCosine:F3} 峰值 {c.PeakMeanCosine:F3} 重叠 {c.OverlapFrames} 帧 窗 {c.WindowCount}");
            }
        }
        catch (Exception ex)
        {
            // 纯附加功能，写不进去不影响任何主流程。
            Log.WriteDeduped("[副歌]", $"和声轮廓落库失败：{ex.GetType().Name}");
        }
    }

    private static string Describe(ListenMergeDecision decision) => decision switch
    {
        ListenMergeDecision.First => "第一遍",
        ListenMergeDecision.Merged => "与上一遍合并",
        _ => "与上一遍对不上，换成这一遍",
    };

    /// <summary>
    /// 音频补认要的材料（后台线程上调）：档案认出这份歌词是哪首歌 → 那首歌的和声轮廓 → 这份歌词的时间轴。
    /// </summary>
    private (FusionMaterial? Material, string Why) LoadFusionMaterial(string fingerprint, int lineCount) =>
        _store.Read<(FusionMaterial?, string)>(
            "读和声轮廓", cache => LoadFusionMaterial(cache, fingerprint, lineCount), (null, "缓存库读不出来"), wait: true);

    private static (FusionMaterial? Material, string Why) LoadFusionMaterial(
        TranslationCache cache, string fingerprint, int lineCount)
    {
        var tracks = cache.FindArchiveTracks(fingerprint);
        if (tracks.Count == 0) return (null, "没有档案，认不出是哪首");

        AudioFeatureRow? row = null;
        foreach (var (trackKey, durationMs) in tracks)
        {
            if (durationMs <= 0) continue;
            var found = cache.GetAudioFeatures(trackKey, durationMs);
            if (found?.Features is null) continue;
            row = found;
            break;
        }

        if (row?.Features is null) return (null, "还没有完整听过一遍的和声轮廓");

        var offsets = cache.GetTimeline(fingerprint);
        if (offsets is null || offsets.Count != lineCount) return (null, "没有时间轴");

        return (new FusionMaterial(row.Features, row.UpdatedAtMs, offsets, row.DurationMs), string.Empty);
    }

    /// <summary>清空档案 / 缓存时：代号 +1（与落库同一把锁），记录器与补认手上的东西一起忘掉。</summary>
    private void ForgetStructureLearning()
    {
        lock (_featureWriteGate) Interlocked.Increment(ref _featureGeneration);
        _recorder.Forget();
        _audioChorus.Forget();
    }

    /// <summary>
    /// 退出：停捕获，手上这一遍覆盖够了就同步落库，等排队的落库做完（最多 2 秒）再让调用方关库。
    /// </summary>
    private void ShutdownStructureLearning()
    {
        _loopback?.Dispose();
        _loopback = null;

        Task pending;
        lock (_featureQueueGate) pending = _featurePersist;
        try
        {
            pending.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // PersistListen 自己兜了异常，这里不会有；万一有也不拦退出。
        }

        _featureShutdown = true;

        // 退出路径上抛出去的话，Dispose 后面关 SMTC、关库，以及 OnExit 里撤托盘、放互斥量都走不到了。
        try
        {
            _recorder.FinishNow("退出");
        }
        catch (Exception ex)
        {
            Log.WriteDeduped("[副歌]", $"和声轮廓 退出时收尾失败：{ex.GetType().Name}");
        }

        _audioChorus.Dispose();
    }

    private static SpectrumProfile ProfileFor(BarSpectrumStyle style) =>
        style == BarSpectrumStyle.Legacy ? SpectrumProfile.Legacy : SpectrumProfile.Focused;

    private void PresentBar(LyricFrame frame)
    {
        var bar = _bar;
        if (bar is null) return;

        // 与看门狗（TickStructureLearning）用**同一个**判据，不用这一帧的 IsPlaying：曲目为空时出的是 LyricFrame.Idle，
        // 它的 IsPlaying 写死为 false，而 SMTC 此刻可能正报着「在放」（挂会话时读曲目失败过一次）——
        // 两个驱动方一个说开、一个说停，捕获每 0.5–1 秒被起停一次（每次新线程 + COM 激活）。
        SyncLoopback(_smtc.IsPlaying);

        // Discord 状态卡上的那一句 = 歌词条上这一帧的原文（推算的、句间停住的都算：它们就是此刻显示着的）。
        // 排在下面判重之前：窗口藏着、内容没变时也要报，否则那一句会按「显示链路停了」过期。
        NoteDiscordLine(frame.Track, frame.Original);

        // 没在播放就淡出。整条隐藏而不是留一个空壳 —— 一个写着"未在播放"的常驻小窗很碍眼。
        var visible = BarShouldShow(
            _settings.Enabled, BarHiddenForSession, _settings.BarAutoHideWhenPaused, frame.IsPlaying, frame.HasTrack);

        // 外观设置每一拍都应用一遍（窗口内部按签名判重）。
        // **不能等到下面那个"帧没变就早退"之后** —— 用户拖滑块时帧恰恰是不变的。
        bar.ApplySettings(_settings);

        bar.SetVisible(visible, _settings);

        // 内容一个字没变就不重画。这个方法每 250ms 会被调到一次。
        var previous = _frames.Last;
        if (!_frames.Admit(frame, visible)) return;

        // 播放键跟着 SMTC 变了：记下晚了多久。「按了没反应」的第三段就在这里。
        if (frame.IsPlaying != previous.IsPlaying && frame.HasTrack)
        {
            var lag = Environment.TickCount64 - _smtc.PlayingChangedAtMs;
            Log.Write($"[歌词条] 播放键 → {(frame.IsPlaying ? "暂停键" : "播放键")}，距 SMTC 报状态 {lag}ms");
        }

        // 副歌标记变了也记一条：设置里切开关、同一行号换了指纹，行号都不变，
        // 不记的话日志里看不出红光为什么亮了 / 灭了。
        // 罗马音同理：后台算完的那一拍行号不变，不记的话看不出头上那一条什么时候出来的。逐字时刻也一样（晚到的那一拍）。
        if (frame.Source != previous.Source || frame.LineIndex != previous.LineIndex
            || frame.IsChorus != previous.IsChorus || (frame.Ruby is null) != (previous.Ruby is null)
            || (frame.Words is null) != (previous.Words is null))
        {
            // 推算的那一行起点是学到的还是 TTML 补的，排障时一眼看出提前 / 滞后该怪谁。
            var basis = frame.Source == LyricSourceKind.Archive && _offline is not null
                ? $" 依据={BasisName(_offline.BasisAt(frame.LineIndex))}"
                : string.Empty;

            Log.WriteDeduped("[歌词条]",
                $"来源={frame.Source} 行={frame.LineIndex} 可信度={frame.Confidence} " +
                $"原文={frame.Original.Length}字 译文={frame.Translation.Length}字 " +
                $"副歌={(frame.IsChorus ? 1 : 0)} 罗马音={(frame.Ruby is null ? 0 : frame.Ruby.HasReading ? 2 : 1)} " +
                $"逐字={(frame.Words is null ? 0 : 1)}{basis}{OnsetNote(frame)}");
        }

        bar.Render(frame, _settings);
    }

    /// <summary>逐字从多早起算（实时链路估出来的换句时刻离出帧这一刻多远）与夹得多紧。只有数字。</summary>
    private string OnsetNote(LyricFrame frame)
    {
        if (frame.Words is null || !double.IsFinite(frame.WordOnsetMs)) return string.Empty;
        var width = _lineOnsets.Width;
        return $" 逐字起点=提前{LineOnsetObserver.NowMs() - frame.WordOnsetMs:F0}ms 区间={(double.IsFinite(width) ? $"{width:F0}ms" : "无下沿")}";
    }

    private static string BasisName(AnchorBasis basis) => basis switch
    {
        AnchorBasis.Ttml => "TTML",
        AnchorBasis.Learned => "学到",
        _ => "无",
    };

    private void RefreshBarIfOffline()
    {
        if (!IsBarMode) return;
        if (_frames.Last.Source == LyricSourceKind.Live) return;
        PresentBarOffline();
    }

    private void HideBar()
    {
        _barTimer?.Stop();
        SyncLoopback(false);
        _bar?.SetVisible(false, _settings);
    }

    /// <summary>切歌：档案、推算行号、闩，全部作废。</summary>
    private void ResetBarForNewTrack()
    {
        // 「喜爱」是这一首的：先当读不到，等 Apple Music 顶栏换过来再读（换歌那一瞬它或 SMTC 总有一个慢半拍）。
        _favorite.TrackChanged(_smtc.CurrentTrack.Title);
        _bar?.SetFavorite(_favorite.Shown, bloom: false);
        RequestFavoriteRead(900);

        ClearBarFloor();
        ClearBarHold();
        _offline?.Clear();
        _frames.Reset();

        // 换歌把副歌表清掉。这里是 marshal 回 UI 线程之后才跑的，可以碰它；
        // SMTC 的 TrackChanged 处理器本身不行（那在 WinRT 回调线程上）。
        _chorus.Clear();
        _ruby.Clear();

        // 单曲循环时指纹不变，光靠指纹判不出这是新的一遍。放行一次写入，
        // 让这一遍的 last_live_at 也记上 —— 每首歌最多多一次 UPDATE。
        ResetTouchThrottle();

        if (IsBarMode) PresentBarOffline();
    }

    // ==================== 封面 ====================

    private void ApplyArtwork(byte[]? bytes)
    {
        if (_disposed) return;

        BitmapSource? image;
        CoverColors colors;

        try
        {
            (image, colors) = CoverImage.Decode(bytes);
        }
        catch (Exception ex)
        {
            Log.WriteDeduped("[歌词条]", $"封面处理失败：{ex.GetType().Name}");
            (image, colors) = (null, CoverColors.Neutral);
        }

        _coverColors = colors;
        _coverImage = image;

        var bar = _bar;
        if (bar is null) return;

        bar.SetArtwork(image);
        bar.SetColors(colors, animate: true);
    }

    /// <summary>供设置界面的预览取当前配色，免得预览和真机对不上。</summary>
    public CoverColors CurrentCoverColors => _coverColors;

    private void DisposeBar()
    {
        _barTimer?.Stop();
        _barTimer = null;

        // 捕获属于 hub（两个消费方共用），在 ShutdownStructureLearning 里停；这里只把频谱这一路摘掉。
        DetachSpectrumFeed();
        _spectrum?.Dispose();
        _spectrum = null;

        _chorus.Clear();
        _ruby.Clear();
        _bar = null;
    }
}
