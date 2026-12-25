using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Translation;
using LyricGloss.Settings;

namespace LyricGloss.Overlay;

/// <summary>
/// 把采集、仲裁、翻译、渲染接起来的中枢。
///
/// 这里是"绝不错行"的最后一道闸门。译文要被画到屏幕上，必须同时满足：
/// 1. 快照里确实存在高亮行（<see cref="LyricSnapshot.CurrentIndex"/> >= 0）；
/// 2. 译文表的指纹与本次快照的指纹**完全一致**；
/// 3. 译文表记录的第 i 行原文与本次快照第 i 行原文**逐字相同**。
/// 任何一条不满足就隐藏译文 —— 宁可这一句没有翻译，也绝不让它显示成别句的翻译。
///
/// 另外这里刻意**不做任何时间推算**：高亮行是哪一句完全由 UIA 观测决定，
/// 绝不用播放进度去预测下一句，否则就会出现"译文比歌词早跳一行"。
/// </summary>
/// <summary>一份备好待存的译文。<see cref="Summary"/> 是给用户看的一句实话。</summary>
public sealed record LrcExportPreview(string Content, bool Synced, string SuggestedFileName, string Summary);

/// <summary>「忘掉这首的时间轴」的结果：有没有正在放的曲目、这首有几份指纹、真删掉了几行。</summary>
public sealed record TimelineForgetResult(bool HasTrack, int Fingerprints, int Removed);

public sealed partial class LyricsOverlayController : IDisposable
{
    private readonly AppSettings _settings;
    private readonly Dispatcher _dispatcher;
    private readonly OverlayWindow _overlay;
    private readonly HostArbiter _arbiter;
    private readonly UiaCaptureScheduler _scheduler;
    private readonly SmtcWatcher _smtc;
    private readonly LyricsClickHook? _clickHook;

    /// <summary>
    /// 缓存库。**读写一律走 <see cref="_store"/>**，不要直接调它：这里大多在界面线程上，漏兜一处，库里坏一页就整个程序退出。
    /// 直接用它的只剩三处：交给自己会兜错的 <c>AppleStructureSource</c>、「清空档案」（失败要报给设置窗口）、退出时关库。
    /// </summary>
    private readonly TranslationCache _cache;
    private readonly CacheGuard _store;
    private readonly WindowEventTracker _windowEvents;

    /// <summary>当前生效的译文，连同它的来源原文 —— 后者用于逐行二次校验。</summary>
    private TranslationResult _translations = TranslationResult.Empty;

    /// <summary>
    /// 眼下这份 <see cref="_translations"/> 是按什么翻的（引擎、模型、目标语言）。换宿主时迁移过去的那份要按**同一个键**再落一份 ——
    /// 中途在设置里换了模型或语言的话，照当前设置拼键就把旧的译文混进了新的键里。
    ///
    /// 三个字段只在 <see cref="HoldTranslations"/> 里一起换。原来模型是起翻译那一刻就先换掉的，而那时手上还是上一份译文：
    /// 新的一批还没回来又切回去的话，旧译文就顶着新的名头被存下去。
    /// </summary>
    private TranslationStamp _translationsStamp = TranslationStamp.None;
    private string[] _translationSource = [];

    /// <summary>用户主动要求重译时置位，让下一次触发绕过缓存。</summary>
    private bool _forceRetranslate;

    /// <summary>
    /// 时间轴学习器。**只写旁路** —— 它记下"第几行大约从第几毫秒开始唱"，
    /// 供导出 LRC 用，但绝不参与"现在该显示第几行"的判断。
    /// 那条红线在 TimelineLearner 里也做了保证：它根本不提供按时间反查行号的方法。
    /// </summary>
    private readonly TimelineLearner _timeline = new();

    /// <summary>
    /// 这一拍能不能喂给学习器：宿主没了让它回到未播种，宿主出现 / 换宿主 / 托管点开歌词页之后 1.2 秒内不采信。
    /// 见 <see cref="TimelineFeedGate"/> —— 那两个入口原来会把「看不见的时候早就开唱了的那一行」记成此刻开唱。
    /// </summary>
    private readonly TimelineFeedGate _timelineGate;

    /// <summary>
    /// 当前指纹在**库里**已有的偏移表。只在换指纹时读一次。
    ///
    /// 为的是把"还差多少"算准：时间轴跨会话累积，这一遍没学到的行上一遍可能已经有了。
    /// 只报本次会话的观测数，会让"听了两遍"看起来像"白听了一遍"。
    /// 读一次缓存起来，是因为这个数字每一帧都要用 —— 每帧查一次库只为算个计数太蠢。
    /// </summary>
    private IReadOnlyList<long>? _timelineBaseline;
    private string _timelineBaselineFingerprint = string.Empty;

    /// <summary>时间轴定期落库的间隔。</summary>
    private static readonly TimeSpan TimelineFlushInterval = TimeSpan.FromSeconds(20);

    private DateTime _lastTimelineFlush = DateTime.MinValue;

    /// <summary>
    /// 跳转冷却窗口的截止时刻。
    ///
    /// 点歌词、拖进度条、切歌之后，播放位置和高亮行会各自变化、彼此不同步，
    /// 这期间配出来的"第几行对应第几秒"是错的。窗口长度对齐急速采集档的 800ms。
    /// </summary>
    private DateTime _jumpUntil = DateTime.MinValue;

    /// <summary>
    /// lrclib 预热的成果：歌词页还没打开时就先翻好的一份。
    ///
    /// 它**不能**直接按指纹存进缓存就算数 —— lrclib 的文本经过 trim，
    /// 而快照指纹用的是 UIA 原文，只要 Apple Music 的行带了首尾空白，指纹就对不上。
    /// 所以留在内存里，等真正的快照到手时用 MatchesExactly 逐行比一遍，
    /// 通过了才按**真实指纹**落缓存。差一个字符就整份丢弃；引擎、模型、提示词、语言换过也丢弃。
    /// </summary>
    private PrewarmedTranslation? _prewarm;

    private LrcLibClient? _lrcLib;
    private readonly Lock _lrcGate = new();

    /// <summary>
    /// 歌名与歌词页说的是不是同一首。归档、刷新「最近确认过」、拿歌名去问 lrclib 都要它点头。每一拍喂一次，
    /// 结果留在 <see cref="_pairSettled"/>（这一拍之内有效）。见 <see cref="TrackLyricPairing"/>。
    /// </summary>
    private readonly TrackLyricPairing _pairing = new();
    private bool _pairSettled;

    /// <summary>
    /// 每一对（曲目, 指纹）找 lrclib 要时间轴问到哪一步了（键见 <see cref="TrackLyricPairing.KeyFor"/>）。
    /// 有结论（采纳 / 没有 / 对不上）的本会话不再问 ——
    /// 采集每 200ms 一拍，不记住的话一首冷门曲会在一分钟里打出三百次 404。
    /// 这一次没问成（429 / 5xx / 超时）的按 1、5、15 分钟退避再问，见 <see cref="LrcSeedSchedule"/>。
    /// 原来是一个只进不出的 HashSet，一次 503 就等于这首整个会话不再问。
    /// </summary>
    private readonly LrcSeedSchedule _timelineSeeds = new();

    /// <summary>
    /// 每一对（曲目, 指纹）上一次问 lrclib 的结果（歌词条上「 —— 」后面那半句）。空串表示正在问。
    ///
    /// 拿来写进歌词条那句提示：用户看到"时间轴 0/66"却不知道 lrclib 到底试没试过、
    /// 结果如何 —— 那和没有这个功能是一样的体验。
    /// </summary>
    private readonly Dictionary<string, string> _timelineSeedOutcome = [];

    private CancellationTokenSource? _translationCts;
    private string _translatingFingerprint = string.Empty;
    private nint _currentOwner;

    private bool _disposed;

    /// <summary>
    /// 按已装的模型解析出来的 Ollama 模型，连同「是按哪份设置解析的」。
    ///
    /// 原来只记结果、而且永远压过设置里的值：启动时解析成 A，用户在设置里改选 B，翻译照样用 A，
    /// 重启才生效 —— 下拉列表选了等于没选。现在设置一变这份就不算数了，见 <see cref="OllamaChoice.For"/>。
    /// </summary>
    private OllamaChoice _ollama = OllamaChoice.None;

    /// <summary>上次去问 Ollama 装了哪些模型是什么时候（<see cref="Environment.TickCount64"/>）。</summary>
    private long _ollamaResolvedAtMs = long.MinValue / 2;

    /// <summary>没解析出模型时隔多久再问一次。翻译那条路每拍都会来，Ollama 没开时不能每拍都连一次。</summary>
    private const int OllamaRetryMs = 10_000;

    /// <summary>
    /// 判定不出时允许沿用上一次已确认结果的最长时间。
    ///
    /// 换行的交叉淡入淡出期间会有几百毫秒判不出来，若直接隐藏，译文每句都要闪一下。
    /// 沿用上一次结果只会**滞后**，绝不会提前跳到下一行 —— 方向上是安全的那一侧。
    /// 一旦发生跳转或换歌，保持立即作废（见 InvalidateHold），因为那时上一行已经无关了。
    /// </summary>
    private static readonly TimeSpan HoldWindow = TimeSpan.FromMilliseconds(1200);

    /// <summary>
    /// 看门狗：超过这个时间没收到新的采集结果，就强制隐藏译文。
    ///
    /// 常态下每 200ms 就有一次结果，2 秒意味着采集链路已经不正常了。
    /// 这时"什么都不显示"是唯一安全的状态 —— 屏幕上冻着一句陈旧的译文，
    /// 比没有译文糟糕得多：用户会以为它对应着当前这句歌词。
    /// </summary>
    private static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(2);

    private DispatcherTimer? _watchdog;
    private DateTime _lastCaptureAt = DateTime.UtcNow;

    private int _heldIndex = -1;
    private DateTime _heldAt = DateTime.MinValue;
    private string _heldFingerprint = string.Empty;

    public LyricsOverlayController(AppSettings settings, OverlayWindow overlay)
    {
        _settings = settings;
        _overlay = overlay;
        _dispatcher = overlay.Dispatcher;

        var selectors = LyricSelectors.LoadOrDefault(
            System.IO.Path.Combine(AppSettings.Directory, "selectors.json"));

        _arbiter = new HostArbiter(selectors);
        _scheduler = new UiaCaptureScheduler(_arbiter);
        _smtc = new SmtcWatcher();

        var opened = OpenedCache.Open(TranslationCache.DefaultPath);
        _cache = opened.Cache;
        CacheNotice = opened.Notice;
        _store = new CacheGuard(_cache);
        _store.DamageFound += () => _dispatcher.BeginInvoke(() => CacheTrouble?.Invoke(OpenedCache.DamagedNotice));

        _timelineGate = new TimelineFeedGate(_timeline);

        _scheduler.Captured += OnCaptured;

        // 「喜爱」星：点与读都在采集线程上做（跨进程 UIA + PrintWindow），结果回到 UI 线程再交给歌词条。
        _scheduler.Favorite.Read += reading => _dispatcher.BeginInvoke(() => ApplyFavoriteReading(reading));
        _scheduler.Favorite.Toggled += (outcome, before, appleMusic, ms) =>
            _dispatcher.BeginInvoke(() => OnFavoriteToggled(outcome, before, appleMusic, ms));

        // 三重急速触发源之三：SMTC 位置跳变（进度条、上一首/下一首、键盘快捷键）。
        // 跳转同时意味着"上一句"不再相关，保持必须立刻作废，否则会显示到错的行上。
        _smtc.PositionJumped += () =>
        {
            MarkJump();
            InvalidateHold();
            _scheduler.RequestRapidCapture();

            // 副歌逐字：跳完还在同一句时帧被判重、不会再画，钟只能从这里拨回这一句开头（只滞后、不抢跑）。
            _dispatcher.BeginInvoke(RestartBarWords);

            // Discord 状态卡上的那一句同样作废：往回跳之后它是这一遍还没唱到的句子。
            _dispatcher.BeginInvoke(ForgetDiscordLine);
        };

        _smtc.TrackChanged += track =>
        {
            MarkJump();
            InvalidateHold();
            _scheduler.RequestRapidCapture();

            // 换歌了，上一首预热的那份再留着只会误伤。
            _prewarm = null;
            StartPrewarm(track);

            // 歌词条这一侧同样要作废：档案、推算行号、以及"别退回上一行"的那个闩。
            // 不清的话切歌瞬间会拿上一首的档案配新歌的位置。
            _dispatcher.BeginInvoke(ResetBarForNewTrack);

            // Discord 状态卡上的那一句也是上一首的了。
            _dispatcher.BeginInvoke(ForgetDiscordLine);
        };

        // 之二：歌词面板内的鼠标点击。
        if (settings.UseMouseHook)
        {
            _clickHook = new LyricsClickHook(() =>
            {
                MarkJump();
                _scheduler.RequestRapidCapture();

                // 点正在唱的那一句（行按钮，点了就从这一句开头重唱）：SMTC 只报 1 秒以上的跳变，句首附近点一下它看不见。
                // 点在别处也会到这里，那只是让逐字从头再走一遍 —— 滞后的一侧。
                // 低级鼠标钩子比 Apple Music 先收到这次抬起：清零那一刻它还没跳过去，所以多等 ClickLeadInMs 再开始填。
                _dispatcher.BeginInvoke(RestartBarWordsAfterClick);
            });
        }

        // Apple Music 的窗口显隐/销毁/最小化都会改变仲裁结果，尽快重新枚举（隔够 250ms）而不是等 2 秒巡检。
        // 别的程序的窗口事件在回调里按进程筛掉；挪窗口只认现任宿主。见 WindowEventFilter。
        _windowEvents = new WindowEventTracker(
            _scheduler.InvalidateHosts, _scheduler.RequestReposition, () => _arbiter.Windows);

        InitializeBar();

        // Discord 状态：按设置连 / 不连（默认关）。连接本身在它自己的后台循环里。
        ApplyDiscordSettings();
    }

    /// <summary>翻译状态变化时通知 UI（托盘提示、设置界面）。</summary>
    public event Action<string>? StatusChanged;

    /// <summary>
    /// 后端坏了、这一首一行译文都没拿到（在 UI 线程上发，参数是给人看的原因）。
    /// <see cref="StatusChanged"/> 只改托盘图标的悬停文字，用户根本看不到 —— 2026-10-01 DeepSeek 不生成的那次，
    /// 用户重译了三遍、等了几分钟，屏幕上什么提示都没有。这个事件由 App 弹一次托盘气泡。
    /// </summary>
    public event Action<string>? TranslationFailed;

    /// <summary>启动时缓存库换过新的、或者打不开：给用户看的一句话。一切正常是空串。由 App 弹一次托盘气泡。</summary>
    public string CacheNotice { get; }

    /// <summary>运行途中读到缓存库里有坏的内容（在 UI 线程上发，一次运行最多一次，参数是给人看的话）。由 App 弹一次托盘气泡。</summary>
    public event Action<string>? CacheTrouble;

    /// <summary>
    /// 重译当前这首。
    ///
    /// 译得不好时原本只有一条出路 —— 清空整个缓存库，把几十首译好的一起赔进去。
    /// 这里只让下一次触发绕过缓存，重译的结果会按同一个键覆盖回去。
    /// </summary>
    public void RetranslateCurrent()
    {
        if (_translatingFingerprint.Length == 0 || _translationSource.Length == 0)
        {
            StatusChanged?.Invoke("当前没有可重译的歌词");
            return;
        }

        _forceRetranslate = true;

        // 清掉指纹，下一拍采集回来就会重新走一遍 EnsureTranslation。
        _translatingFingerprint = string.Empty;
        _translations = TranslationResult.Empty;

        Log.Write("[翻译] 用户要求重译当前曲");
        StatusChanged?.Invoke("正在重译…");
        _scheduler.RequestRapidCapture();
    }

    public TrackInfo CurrentTrack => _smtc.CurrentTrack;

    /// <summary>后台托管用：替用户点开歌词页的那一半在采集线程上，见 <c>LyricsPageKeeper</c>。</summary>
    public LyricsPageKeeper LyricsPageKeeper => _scheduler.LyricsPage;

    /// <summary>托管器要用：点「喜爱」引起的那一下 Apple Music 激活不能当成用户要看它。</summary>
    public AppleMusicFavoriteChannel FavoriteChannel => _scheduler.Favorite;

    public void WakeCapture() => _scheduler.Wake();

    /// <summary>
    /// 启动顺序是有讲究的：**采集链路必须最先跑起来**。
    ///
    /// 原来是先 await 探 Ollama、再 await 起 SMTC，最后才启动采集线程。
    /// 实测遇到过 SMTC 的 WinRT 调用挂住不返回，于是后面几行永远执行不到 ——
    /// 歌词一次都没采过，界面上表现为"程序开着但完全没反应"，而日志里
    /// 只有一条看门狗超时，看不出是被谁卡住的。
    ///
    /// SMTC 和 Ollama 都只是辅助（跳转加速、模型挑选），任何一个卡死都不该
    /// 拖累核心功能，所以它们改到后面跑，并且各自限时。
    /// </summary>
    public async Task StartAsync()
    {
        StartWatchdog();
        _clickHook?.Start();
        _windowEvents.Start();
        _scheduler.Start();

        await ResolveOllamaModelAsync().ConfigureAwait(false);
        await StartSmtcAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 起 SMTC。第一次试完就回来（单次限时 4 秒），成没成都不抛；
    /// 没成的话 SmtcWatcher 自己在后台接着试，日志也由它记。
    /// </summary>
    private Task StartSmtcAsync() => _smtc.StartAsync();

    /// <summary>
    /// 看门狗跑在 UI 线程上，独立于采集线程 ——
    /// 正因为它要防的就是"采集线程没了"，所以绝不能挂在采集线程上。
    /// </summary>
    private void StartWatchdog()
    {
        _watchdog = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(500),
        };

        // 必须包 Steady：它只在这里 Start 一次，抛一次就停到退出，之后没有任何地方会把它开回来。
        _watchdog.Tick += ErrorNet.Steady(() =>
        {
            if (_disposed) return;

            // 环回捕获的起停与和声轮廓的状态推进挂在这里：看门狗两种显示形态下都在跑，
            // 而且不依赖采集链路（Apple Music 卡住时采集停了，放歌与否照样要跟上）。
            TickStructureLearning();

            // Discord 状态同样挂在这里：只拼一份记录交出去，连接与发送在它自己的线程上。纯附加功能，出错不许带走看门狗。
            try
            {
                TickDiscord();
            }
            catch (Exception ex)
            {
                Log.WriteDeduped("[Discord]", $"拼状态出错：{ex.GetType().Name}");
            }

            if (DateTime.UtcNow - _lastCaptureAt <= CaptureTimeout) return;

            _clickHook?.SetHitRect(Rect.Empty);
            InvalidateHold();
            _overlay.HideOverlay();
            _hasLiveHost = false;
            _liveLearnerFingerprint = string.Empty;

            // 只在刚超时的那一刻落库并记一条，之后保持安静。
            // 用自己的闩而不是蹭 [采集] 的去重状态：两者语义不同，
            // 混用会让"恢复之后的第一条采集日志"被误判成重复而吞掉。
            //
            // 落库**必须**排在这道闩里面。看门狗是 500ms 一跳的常驻计时器，
            // 而超时状态会一直保持到 Apple Music 回来 —— 放在闩外面就等于
            // 每 500ms 一次 FlushTimeline → PutTimeline（合并语义：读回旧偏移表 → 合并 →
            // 写回，非 WAL 下一次完整事务，全在 UI 线程上）。更贵的是每写一次
            // _archiveRevision 就 ++，而 OfflineLyricSource.Load 正是拿它做判重的
            // （曲目 + 时长 + revision），于是判重缓存每 500ms 失效一次，
            // FindArchives（SQL JOIN + 反序列化每个候选档案的整份歌词）与
            // TimelineIndex.Build 跟着常驻重跑，直到用户关掉程序。
            // 幂等 + 合并语义让"只落一次"不损失任何东西：这之后学习器不会再收到观测
            //（LearnTimeline 在没有宿主时直接返回），真有遗漏也有 20 秒那条兜底。
            if (!_captureTimedOut)
            {
                _captureTimedOut = true;

                // Apple Music 直接被关掉时走的是这条路，同样要保住刚学到的时间轴。
                // 排在 PresentBarOffline 之前：离线那一侧读的就是库里这份。
                FlushTimeline();

                Log.Write("[看门狗] 超过 2 秒没有采集结果，已强制隐藏译文");
            }

            // 歌词条不跟着一起消失：采集停了只说明 Apple Music 那边没得看了，
            // 而离线推算恰恰是为这种时候准备的。降级歌词区，不撤整个窗口。
            PresentBarOffline();
        });

        _watchdog.Start();
    }

    /// <summary>
    /// 解析实际要用的 Ollama 模型。用户装的模型五花八门，
    /// 配置里写死一个默认值几乎必然对不上，所以启动时按实际已安装的列表挑一个。
    /// </summary>
    private async Task ResolveOllamaModelAsync()
    {
        if (_settings.Engine != TranslationEngine.Ollama) return;

        _ollamaResolvedAtMs = Environment.TickCount64;
        var (url, configured) = (_settings.OllamaBaseUrl, _settings.OllamaModel);

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var probe = new OllamaTranslator(url, configured);
            var installed = await probe.ListModelsAsync(cts.Token).ConfigureAwait(false);

            var picked = OllamaTranslator.PickModel(configured, installed);
            _ollama = new OllamaChoice(url, configured, picked);
            Log.Write($"[引擎] Ollama 已装 {installed.Count} 个模型，选用 '{picked}'");

            if (installed.Count == 0)
            {
                StatusChanged?.Invoke("Ollama 未运行，暂无法翻译");
            }
            else if (picked != configured)
            {
                StatusChanged?.Invoke($"已自动选用模型 {picked}");
            }
        }
        catch (Exception ex)
        {
            Log.Write($"[引擎] 解析 Ollama 模型失败：{ex.GetType().Name} {ex.Message}");
            StatusChanged?.Invoke("Ollama 未运行，暂无法翻译");
        }
    }

    /// <summary>采集线程回调。只做 marshal，所有判定与渲染都在 UI 线程完成。</summary>
    private void OnCaptured(CaptureResult result)
    {
        if (_disposed) return;
        _dispatcher.BeginInvoke(DispatcherPriority.Render, () => Apply(result));
    }

    private bool _captureTimedOut;

    private void Apply(CaptureResult result)
    {
        if (_disposed) return;

        // 宿主此刻能不能用。学时间轴与下面的显示分支看的是同一个判据，只问一次。
        var liveHost = result.Host is not null && result.Host.IsWindowUsable;

        LearnTimeline(result, liveHost);

        _lastCaptureAt = DateTime.UtcNow;
        _captureTimedOut = false;

        // 换歌的时刻按「这里第一次看到新曲目」算 —— 比真正换歌晚、不会早，
        // 于是切歌之前看到的「没有歌词」绝不会被算到新歌头上。
        _noLyrics.Track(_smtc.CurrentTrack, Environment.TickCount64);

        // 采集线程把结果交给 UI 线程之后，隔了多久才真正处理。
        // 这个数大，说明卡的是 UI 线程，不是采集。
        if (result.Host is not null && result.Snapshot.CapturedAt != DateTimeOffset.MinValue)
        {
            var queued = (DateTimeOffset.Now - result.Snapshot.CapturedAt).TotalMilliseconds;
            if (queued >= 500) Log.Write($"[渲染] UI 线程排队 {queued:0}ms");
        }

        LogStateChange(result);

        if (!_settings.Enabled)
        {
            _clickHook?.SetHitRect(Rect.Empty);
            _overlay.HideOverlay();
            HideBar();
            return;
        }

        // 上一拍还有没有宿主 —— 下面那次落库只认"刚刚消失"这一个瞬间，所以要先留一份。
        var hadLiveHost = _hasLiveHost;
        _hasLiveHost = liveHost;

        if (result.Host is null || !liveHost)
        {
            _clickHook?.SetHitRect(Rect.Empty);
            _overlay.HideOverlay();

            // **宿主消失就是离线要接手的那一刻，时间轴必须在这之前落库。**
            //
            // 早先只在换指纹（切歌）时才写，于是"听完一整首、关掉歌词页"时，
            // 刚学到的锚点还全在内存里，库里空的 —— 歌词条报"这首还没有本机档案"，
            // 而用户明明刚听完。实测日志：21:37 归档，21:38 关歌词页报无时间轴，
            // 21:43 切歌才真正产出。
            //
            // 但只落"消失的那一拍"这一次：没有宿主时这个分支每个采集拍都会走到，
            // 而 PutTimeline 是读回旧表 → 合并 → 写回的完整事务，且每写一次
            // _archiveRevision 就 ++，OfflineLyricSource.Load 的判重（曲目 + 时长 + revision）
            // 跟着失效 —— 常态档 200ms 一拍，等于把 FindArchives 与 TimelineIndex.Build
            // 变成常驻重跑。宿主没了之后学习器也收不到新观测（LearnTimeline 会直接返回），
            // 所以"只落一次"不会漏掉任何锚点。
            if (hadLiveHost) FlushTimeline();

            // 停住的那一句只在歌词页一直开着时才作数。关掉再打开时已经唱到别处了，
            // 而重新打开那几百毫秒高亮判不出来 —— 那时该接着推算，不该把关掉之前那句翻出来。
            ClearBarHold();

            // 歌词页开着、Apple Music 写着这首没有歌词。不记日志里那句话本身（虽然它不是歌词）。
            if (result.NoLyricsNotice.Length > 0
                && _noLyrics.Observe(result.NoLyricsNotice, result.NoLyricsObservedMs))
            {
                Log.Write("[歌词条] Apple Music 显示这首没有歌词，提示改用它那句");
            }

            // 歌词页看不见了。叠加层到此为止（它本来就贴在那个窗口上），
            // 但歌词条要接着往下走 —— 那正是它存在的理由。
            PresentBarOffline();
            return;
        }

        var snapshot = result.Snapshot;
        _clickHook?.SetHitRect(snapshot.PanelRect);

        // 读到了这首的歌词行：它有词。之前记下的「没有歌词」作废（比如 Apple Music 后来补上了）。
        if (snapshot.HasLyrics) _noLyrics.ForgetCurrent();

        // Z 序由 OverlayWindow 每帧维持，这里只负责在宿主移交时作废保持。
        // 刻意**不**把焦点作为显示条件 —— Apple Music 失去焦点时译文照常显示；
        // 只有当别的窗口真的盖在它上面时，叠加层才会跟着宿主一起被盖住
        // （因为它只比宿主高一层，不是 TOPMOST）。
        if (result.Host.Hwnd != _currentOwner)
        {
            InvalidateHold();
            _currentOwner = result.Host.Hwnd;
        }

        // 歌词文档变了（切歌、换版本、歌词重载）→ 触发翻译。
        if (snapshot.HasLyrics && snapshot.DocFingerprint != _translations.DocFingerprint)
        {
            EnsureTranslation(snapshot);
        }

        snapshot = ApplyHold(snapshot);

        // 叠加层模式下 Discord 状态卡上的那一句 = 判出来的高亮行（含上面那 1.2 秒宽限）。歌词条模式在 PresentBar 里报。
        if (!IsBarMode) NoteDiscordLine(_smtc.CurrentTrack, snapshot.CurrentLine?.Text);

        // 歌词条比叠加层多一层：两句之间一直停在刚唱过的那一句上，见 ApplyBarHold。
        // 排在 ApplyHold 之后：叠加层那 1.2 秒的宽限照旧先生效，这一层只接它接不住的。
        if (IsBarMode) snapshot = ApplyBarHold(snapshot);

        // 把这一份原文归档。只在开了离线歌词时写，且同一份指纹一个进程里只写一次。
        ArchiveSnapshot(snapshot);

        // 顺带要这一份的段落结构（Apple Music 本机缓存里的 TTML）。只是一次字典查找，读文件在后台。
        if (snapshot.HasLyrics) RequestStructure(snapshot.DocFingerprint, snapshot.Lines.Count);

        var text = ResolveTranslation(snapshot);

        if (IsBarMode)
        {
            PresentBarLive(snapshot, text);
            return;
        }

        if (text is null)
        {
            LogRender($"隐藏：{DescribeWhyNoText(snapshot)}");
            _overlay.HideOverlay();
            return;
        }

        // 用高亮行正下方实际采到的背景色决定配色。传 null 会退回猜测，
        // 而歌词页背景随专辑封面变化，猜出来必然有配错的时候。
        var backdrop = result.Host.Backdrop;
        var sampled = backdrop is null
            ? (System.Windows.Media.Color?)null
            : System.Windows.Media.Color.FromRgb(backdrop.Value.R, backdrop.Value.G, backdrop.Value.B);

        var style = AdaptiveStyle.Compute(_settings, snapshot, sampled);
        var line = snapshot.CurrentLine!;
        LogRender($"绘制：行={snapshot.CurrentIndex} 译文长度={text.Length} " +
                  $"字号={style.FontSize:F1} 可用高度={style.AvailableHeight:F0} " +
                  $"背景={(backdrop is null ? "未采到" : $"RGB({backdrop.Value.R},{backdrop.Value.G},{backdrop.Value.B})")} " +
                  $"文字=RGB({style.TextColor.R},{style.TextColor.G},{style.TextColor.B}) " +
                  $"底色透明度={style.BackgroundOpacity:F2} " +
                  $"行矩形=({line.Rect.Left:F0},{line.Rect.Top:F0} {line.Rect.Width:F0}x{line.Rect.Height:F0}) " +
                  $"面板=({snapshot.PanelRect.Left:F0},{snapshot.PanelRect.Top:F0} {snapshot.PanelRect.Width:F0}x{snapshot.PanelRect.Height:F0})");
        _overlay.Render(snapshot, text, style, _settings, result.Host.Hwnd);
    }

    /// <summary>
    /// 判定不出时，沿用上一次已确认的高亮行。
    /// 只有当歌词文档没变、且那一行仍在屏幕上时才沿用 —— 否则宁可隐藏。
    ///
    /// 暂停时不设时限：Apple Music 在暂停后会把高亮整个淡掉（实测比值从 3.9 一路掉到 1.0），
    /// 但暂停期间歌词不可能推进，上一次确认的行**就是**当前行，沿用它是逻辑上必然正确的，
    /// 不是猜测。恢复播放后那一行的高亮要等切到下一行才重新画满，
    /// 所以这里在暂停期间持续刷新时间戳，让恢复瞬间仍有完整的宽限窗口接上。
    /// </summary>
    private LyricSnapshot ApplyHold(LyricSnapshot snapshot)
    {
        if (snapshot.CurrentIndex >= 0)
        {
            _heldIndex = snapshot.CurrentIndex;
            _heldAt = DateTime.UtcNow;
            _heldFingerprint = snapshot.DocFingerprint;
            return snapshot;
        }

        if (_heldIndex < 0) return snapshot;
        if (_heldFingerprint != snapshot.DocFingerprint) return snapshot;
        if (_heldIndex >= snapshot.Lines.Count) return snapshot;
        if (!snapshot.Lines[_heldIndex].IsVisible) return snapshot;

        if (!_smtc.IsPlaying)
        {
            _heldAt = DateTime.UtcNow;
            return snapshot.WithCurrentIndex(_heldIndex);
        }

        return DateTime.UtcNow - _heldAt > HoldWindow
            ? snapshot
            : snapshot.WithCurrentIndex(_heldIndex);
    }

    /// <summary>跳转、换歌、宿主移交后，上一句不再相关，保持必须作废。</summary>
    /// <summary>标记刚发生过跳转，接下来一小段时间的时间轴观测一律不采信。</summary>
    private void MarkJump() => _jumpUntil = DateTime.UtcNow.AddMilliseconds(800);

    /// <summary>
    /// 喂一拍观测给时间轴学习器。
    ///
    /// 位置必须在**拿到快照之后**才取 —— observationLag 算的就是这两者之间的差，
    /// 学习器要拿它把滞后扣掉。顺序反了这个补偿就没有意义。
    /// </summary>
    private void LearnTimeline(CaptureResult result, bool liveHost)
    {
        var snapshot = result.Snapshot;
        _pairSettled = false;

        // 看不见歌词的时候歌名照样在换（没有歌词的歌、歌词页关着），它也得知道。
        _pairing.SeeTrack(_smtc.CurrentTrack, _smtc.IsPlaying, Environment.TickCount64);

        // 宿主没了（歌词页关掉、最小化、窗口没了）：学习器回到未播种。原来这里直接 return、学习器还攥着关掉之前的下标，
        // 重新打开时把「此刻」记成当时那一行的起点 —— 那一行早在看不见的时候就开唱了。
        if (result.Host is null || !liveHost)
        {
            _timelineGate.Absent();
            _liveLearnerFingerprint = string.Empty;
            return;
        }

        if (!snapshot.HasLyrics)
        {
            _liveLearnerFingerprint = string.Empty;
            return;
        }

        // 每一拍都要喂，它靠连续看到来计时。排在归档之前：同一拍里 ArchiveSnapshot 也看这个结果。
        _pairSettled = _pairing.Observe(
            _smtc.CurrentTrack, snapshot.DocFingerprint, _smtc.IsPlaying, Environment.TickCount64);

        // 换歌了：把上一首学到的落库，再重置。
        // 必须用学习器自己记的指纹，不能用手上这份快照的 —— 否则会把上一首的时间轴写到新指纹下。
        if (_timeline.DocFingerprint.Length > 0
            && !string.Equals(_timeline.DocFingerprint, snapshot.DocFingerprint, StringComparison.Ordinal))
        {
            FlushTimeline();
        }

        _timeline.Reset(snapshot.DocFingerprint, snapshot.Lines.Count);
        _liveLearnerFingerprint = snapshot.DocFingerprint;
        LoadTimelineBaseline(snapshot.DocFingerprint);
        TrySeedTimelineFromLrcLib(snapshot);

        // 宿主刚出现 / 换了宿主 / 托管刚替用户点开歌词页：页面还在往当前行滚，判出来的行不可信。
        // 不采信时学习器已经回到未播种，也就不必去问 SMTC 要位置（那是一次对 Apple Music 的 COM 调用）。
        if (_timelineGate.Admit(result.Host.Hwnd, Environment.TickCount64, _scheduler.LyricsPage.LastAttemptMs))
        {
            _timeline.Observe(
                snapshot.CurrentIndex,
                _smtc.GetPosition(),
                DateTimeOffset.Now - snapshot.CapturedAt,
                DateTime.UtcNow < _jumpUntil);
        }

        // 定期兜底。上面那几个触发点都覆盖不到"程序被强杀""系统重启"这类情况，
        // 而合并语义让多写几次没有代价。20 秒一次，一首歌里也就十来次小写入。
        if (DateTime.UtcNow - _lastTimelineFlush >= TimelineFlushInterval) FlushTimeline();
    }

    /// <summary>
    /// 拿 lrclib 的时间戳补这首歌的时间轴 —— **只在它的歌词与 Apple Music 逐行完全相同时**。
    ///
    /// 这是唯一能做到"不用把歌听完"的路子。另外两条都实测堵死了：
    /// SMTC 定位请求 Apple Music 不接受，UIA 树上也没有任何时刻（都记在 docs/DEVELOPMENT.md 里）。
    ///
    /// 采纳的只有一张毫秒表。歌词文本仍然全部来自 Apple Music，
    /// lrclib 的行一个字都不会被显示或归档。判据在 <see cref="LrcTimelineSeed"/>，
    /// 那里是纯函数、可测，每一条拒绝路径都有对应的测试。
    /// </summary>
    private void TrySeedTimelineFromLrcLib(LyricSnapshot snapshot)
    {
        if (!snapshot.HasLyrics) return;

        // 问 lrclib 靠的是歌名。换歌换到一半时拿上一首的歌名去问，问来的「没有」会算到这份歌词头上。
        if (!_pairSettled) return;

        // 已经满了就不必问人家。补洞才是这件事的意义。
        if (HasCompleteTimeline(snapshot.Lines.Count)) return;

        SeedTimeline(snapshot.DocFingerprint, snapshot.ToTextArray(), _smtc.Duration);
    }

    /// <summary>
    /// 歌词页**没开**时也能补时间轴：拿档案里存的原文去跟 lrclib 比对。
    ///
    /// 档案里那份原文本来就是从 Apple Music 的 UIA 树上读下来的，与实时快照同源。
    /// 把播种绑死在实时快照上是我一开始想窄了 —— 那样用户必须先把歌词页打开，
    /// 而"不用开歌词页"恰恰是这个功能存在的理由。
    /// </summary>
    public void TrySeedTimelineFromArchive(LyricArchive? archive)
    {
        if (archive is null || archive.Lines.Count < 2) return;

        // 时长只认 SMTC 此刻报的。原来它还没报出来时拿档案里记着的顶替，可正在放的也许恰好是另一个版本 ——
        // 那正是核对时长要挡的。等一两秒它就报了，那时再问。
        SeedTimeline(archive.DocFingerprint, archive.Lines, _smtc.Duration);
    }

    /// <summary>此刻这首歌的这份歌词，上次问 lrclib 的结果，给界面用。没问过返回 null。</summary>
    public string? TimelineSeedOutcome(string fingerprint) =>
        _timelineSeedOutcome.TryGetValue(TrackLyricPairing.KeyFor(_smtc.CurrentTrack, fingerprint), out var reason)
            ? reason
            : null;

    private void SeedTimeline(string fingerprint, IReadOnlyList<string> lines, TimeSpan duration)
    {
        if (!_settings.BarOfflineLyrics || !_settings.SeedTimelineFromLrcLib) return;
        if (fingerprint.Length == 0) return;

        var track = _smtc.CurrentTrack;
        if (track.IsEmpty) return;

        // 时长还没报出来（换歌后一两秒）：先不问，也不占重试次数，下一拍再来。
        if (!LrcTimelineSeeder.CanAsk(duration)) return;

        var pair = TrackLyricPairing.KeyFor(track, fingerprint);

        // 去重表要等到**真的要发请求了**才标记。
        //
        // 这一句原本排在上面那道曲目判断之前，于是启动阶段必然踩中：
        // SMTC 会话解析是异步的，而 UIA 采集常常先一步交出快照 ——
        // 此时 track 还是空的，什么都没做，指纹却已经被标成"问过了"，
        // 这首歌整个会话再也不会问 lrclib。症状是"第一首歌的时间轴永远只能靠听"，
        // 而且与"lrclib 上没这首"在用户那边完全无法区分。
        var now = DateTimeOffset.UtcNow;
        if (!_timelineSeeds.IsDue(pair, now)) return;

        // lrclib 刚回过 429：冷却期间谁都不问它（冷却记在客户端上，预热那条路也守着）。
        // 不占这首的重试次数 —— 冷却一过，下一拍自然会问。
        var client = EnsureLrcLib();
        if (client.CooldownRemaining > TimeSpan.Zero)
        {
            _timelineSeedOutcome.TryAdd(pair, LrcSeedSchedule.UnavailableNotice);
            return;
        }

        _timelineSeeds.TryBegin(pair, now);
        _timelineSeedOutcome[pair] = string.Empty;

        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));

                // get 一份、不中再搜多候选，**闸门一点不放松**：每一份都要单独过 LrcTimelineSeed。见 LrcTimelineSeeder。
                var attempt = await LrcTimelineSeeder
                    .TryAsync(client, track, duration, lines, cts.Token)
                    .ConfigureAwait(false);

                if (attempt.Conclusion != LrcSeedConclusion.Accepted)
                {
                    // 细节只进日志。歌词条上那块地方最多两行，
                    // 塞一句嵌套三层括号的判据等于什么都没说。
                    Log.Write($"[时间轴] lrclib 未采纳：试了 {attempt.Tried} 份，" +
                              $"最后一条判据「{attempt.Verdict.Reason}」（{attempt.Detail}） 指纹={Short(fingerprint)}");

                    _dispatcher.BeginInvoke(() => CompleteSeed(pair, fingerprint, attempt.Conclusion, attempt.Tried));
                    return;
                }

                // 合并语义（旧值优先）：本机实测到的锚点保持不动，lrclib 只填空洞。
                // 观测值系统性偏晚而 lrclib 是精确的，混在一起最多差一个采集周期，
                // 而覆盖掉实测值就等于用第三方数据推翻本机观测 —— 那个方向不能开。
                var anchors = 0;
                if (!_store.Write(
                        "存 lrclib 时间轴",
                        cache => anchors = cache.PutTimeline(fingerprint, attempt.Verdict.Offsets!),
                        wait: true))
                {
                    // 没存进去就等于没问成，按退避再来。
                    _dispatcher.BeginInvoke(
                        () => CompleteSeed(pair, fingerprint, LrcSeedConclusion.Unavailable, attempt.Tried));
                    return;
                }

                Log.Write($"[时间轴] lrclib {attempt.Verdict.Reason}，合并后 {anchors}/{lines.Count} " +
                          $"指纹={Short(fingerprint)}");

                // 立刻让基线反映进来，否则右上角那个进度要等到换指纹才跳。
                _dispatcher.BeginInvoke(() =>
                {
                    CompleteSeed(pair, fingerprint, LrcSeedConclusion.Accepted, attempt.Tried);
                    ReloadTimelineBaseline(fingerprint);
                });
            }
            catch (Exception ex)
            {
                // 25 秒总时限到了（OperationCanceledException）或者别的意外：这一次算没问成，按退避再问。
                // 原来这里什么都不写，歌词条上那句一直停在「正在问 lrclib…」。
                Log.Write(ex is OperationCanceledException
                    ? $"[时间轴] lrclib 25 秒内没问完 指纹={Short(fingerprint)}"
                    : $"[时间轴] lrclib 取时间戳失败：{ex.GetType().Name} {ex.Message}");
                _dispatcher.BeginInvoke(() => CompleteSeed(pair, fingerprint, LrcSeedConclusion.Unavailable, 0));
            }
        });
    }

    /// <summary>问完一次（UI 线程上）：记进 <see cref="_timelineSeeds"/>，换上歌词条那句话。</summary>
    private void CompleteSeed(string pair, string fingerprint, LrcSeedConclusion conclusion, int tried)
    {
        var now = DateTimeOffset.UtcNow;
        var next = _timelineSeeds.Complete(pair, conclusion, tried, now);

        if (conclusion == LrcSeedConclusion.Accepted)
        {
            _timelineSeedOutcome.Remove(pair);
            return;
        }

        _timelineSeedOutcome[pair] = next.Notice;

        if (conclusion != LrcSeedConclusion.Unavailable) return;

        Log.Write(next.RetryAt is { } at
            ? $"[时间轴] lrclib 这一次没问成（第 {next.Failures} 次），{Math.Round((at - now).TotalMinutes):0} 分钟后再问 指纹={Short(fingerprint)}"
            : $"[时间轴] lrclib 连着 {next.Failures} 次没问成，本会话不再问 指纹={Short(fingerprint)}");
    }

    /// <summary>库里这首的锚点是不是已经一个不缺。</summary>
    private bool HasCompleteTimeline(int lineCount)
    {
        var baseline = _timelineBaseline;
        if (baseline is null || baseline.Count != lineCount) return false;

        foreach (var value in baseline)
        {
            if (value < 0) return false;
        }

        return true;
    }

    /// <summary>
    /// 两处都会新建它，而 <c>??=</c> 不是原子的 —— 并发进来会各造一个 HttpClient，
    /// 其中一个永远不会被 Dispose。
    /// </summary>
    private LrcLibClient EnsureLrcLib()
    {
        lock (_lrcGate) return _lrcLib ??= new LrcLibClient();
    }

    /// <summary>库里已有的偏移表，换指纹时读一次。读不到就当没有。</summary>
    private void LoadTimelineBaseline(string fingerprint)
    {
        if (string.Equals(_timelineBaselineFingerprint, fingerprint, StringComparison.Ordinal)) return;

        _timelineBaselineFingerprint = fingerprint;
        _timelineBaseline = _store.Read("读时间轴", cache => cache.GetTimeline(fingerprint), null);
    }

    /// <summary>库里那份变了，强制重读一次。</summary>
    private void ReloadTimelineBaseline(string fingerprint)
    {
        if (!string.Equals(_timelineBaselineFingerprint, fingerprint, StringComparison.Ordinal)) return;

        _timelineBaselineFingerprint = string.Empty;
        LoadTimelineBaseline(fingerprint);
    }

    /// <summary>
    /// 这首歌的时间轴学到了多少 —— 库里已有的与本次会话观测到的**并集**。
    /// 纯计数，拿不到任何一行的时刻，不是反查。
    /// </summary>
    private TimelineProgress LiveProgress(LyricSnapshot snapshot)
    {
        if (!snapshot.HasLyrics) return TimelineProgress.None;
        if (!string.Equals(_timeline.DocFingerprint, snapshot.DocFingerprint, StringComparison.Ordinal))
        {
            return TimelineProgress.None;
        }

        return new TimelineProgress(
            _timeline.CountMergedAnchors(_timelineBaseline), snapshot.Lines.Count);
    }

    /// <summary>
    /// 把当前学到的时间轴落库。学得太少（不足两条）时 BuildSnapshot 返回 null，不写。
    ///
    /// 会被反复调用（切歌、宿主消失、看门狗、定期兜底、导出、退出），这没问题：
    /// <c>PutTimeline</c> 是**合并**语义，旧值优先，多写几次只会让表越来越全。
    /// </summary>
    private void FlushTimeline()
    {
        _lastTimelineFlush = DateTime.UtcNow;

        var fingerprint = _timeline.DocFingerprint;
        if (fingerprint.Length == 0) return;

        // 带上这一轮的观测编号：库里的纠错要「两遍独立观测」才改旧值，同一轮反复落库不能自己给自己作证。
        // 学时间轴是纯附加功能，写不进去不该影响任何主流程；反正还会反复写，这一次没成下一次补上。
        if (_timeline.BuildObservation() is not { } observation) return;
        _store.Write(
            "存时间轴",
            cache => cache.PutTimeline(fingerprint, observation.Offsets, session: observation.Session));
    }

    /// <summary>
    /// 托盘「忘掉这首的时间轴」：只删**正在放的这首**的 <c>timelines</c> 行（这首在档案里的每一份指纹，
    /// 外加歌词页此刻开着时学习器手上那一份），译文、档案原文、段落结构一律不碰。
    ///
    /// 原来要删一个学错的锚点只能「清除译文缓存」，几十首译好的一起赔进去。
    /// 学习器手上那一轮也要一起忘：它多半正攥着那个错值，不忘的话下一次落库（最多 20 秒）就原样写回去了。
    /// </summary>
    /// <returns>有没有曲目、这首有几份指纹、删掉了几行。</returns>
    public TimelineForgetResult ForgetCurrentTimeline()
    {
        var track = _smtc.CurrentTrack;
        if (track.IsEmpty) return new TimelineForgetResult(false, 0, 0);

        var fingerprints = _store
            .Read<IReadOnlyList<LyricArchive>>("忘掉时间轴时查档案", cache => cache.FindArchives(track.Title, track.Artist), [])
            .Select(archive => archive.DocFingerprint)
            .ToHashSet(StringComparer.Ordinal);

        // 没开离线歌词时档案表里没有这首，但歌词页开着的话学习器手上那份就是它（换歌时学习器跟着换指纹）。
        // 判「歌词页开着、学习器正喂着这份」用 _liveLearnerFingerprint，不用 _hasLiveHost（见字段注释）。
        var learnerFingerprint = _timeline.DocFingerprint;
        if (LearnerIsLive(learnerFingerprint, _liveLearnerFingerprint)) fingerprints.Add(learnerFingerprint);

        var removed = 0;
        _store.Write("忘掉时间轴", cache => removed = cache.DeleteTimelines(fingerprints), wait: true);

        var resetLearner = learnerFingerprint.Length > 0 && fingerprints.Contains(learnerFingerprint);
        if (resetLearner)
        {
            _timeline.Forget();
            ReloadTimelineBaseline(learnerFingerprint);
        }

        Log.Write($"[时间轴] 忘掉当前曲目的时间轴：指纹 {fingerprints.Count} 份，删了 {removed} 行" +
                  $"{(resetLearner ? "，学习器这一轮也清了" : string.Empty)}");

        // 歌词条正在按档案推算的话，立刻换成删掉之后的样子（DeleteTimelines 已经让档案版本号前进）。
        RefreshBarIfOffline();

        return new TimelineForgetResult(true, fingerprints.Count, removed);
    }

    /// <summary>学习器手上那份指纹是不是此刻实时歌词页正在喂的那一份（空的一律不算）。</summary>
    internal static bool LearnerIsLive(string learnerFingerprint, string liveLearnerFingerprint) =>
        learnerFingerprint.Length > 0
        && string.Equals(learnerFingerprint, liveLearnerFingerprint, StringComparison.Ordinal);

    // ==================== 译文 LRC 导出 ====================

    /// <summary>
    /// 备好一份可导出的译文（**从不含原文**，见 <see cref="LrcExportRequest"/>）。没有可导出的内容时返回 null。
    ///
    /// 先生成再弹保存对话框，而不是反过来 —— 扩展名要看有没有时间轴才能定：
    /// 把一份没有时间戳的稿子命名成 .lrc，播放器加载后一行都不显示。
    /// </summary>
    public LrcExportPreview? PrepareExport()
    {
        if (_translationSource.Length == 0 || _translatingFingerprint.Length == 0) return null;

        // 导出前先把当前学到的落一次库，让这次导出用上最新的观测。
        FlushTimeline();

        var track = _smtc.CurrentTrack;
        var offsets = ReadTimeline(_translatingFingerprint, _translationSource.Length);

        var translations = new string[_translationSource.Length];
        for (var i = 0; i < translations.Length; i++)
        {
            translations[i] = _translations.GetFor(_translatingFingerprint, i) ?? string.Empty;
        }

        var result = LrcExporter.Build(new LrcExportRequest(
            track.Title, track.Artist, track.Album,
            translations, offsets, _translations.Engine));

        // 一行译文都没有，写出去就是一份只有元数据的空文件。
        // 与其让用户存下来再打开发现是空的，不如当作"没有可导出的内容"。
        if (result.TranslatedLines == 0) return null;

        var baseName = LrcExporter.SuggestFileName(track.Title, track.Artist);

        var scope = $"只含译文，共 {result.TranslatedLines} 行（原文 {_translationSource.Length} 行不会写进文件）。";

        var timing = result.Synced
            ? "时间轴是播放过程中学到的，可能有零点几秒偏差。"
            : "没有采集到时间轴，导出的是无法同步的纯文本。";

        var summary = scope + timing;

        Log.Write($"[导出] {_translationSource.Length} 行，有译文 {result.TranslatedLines} 行，"
                  + $"带时间戳 {result.TimedLines} 行，同步={result.Synced}");

        return new LrcExportPreview(
            result.Content, result.Synced, baseName + (result.Synced ? ".lrc" : ".txt"), summary);
    }

    /// <summary>
    /// 读回时间轴。行数对不上一律当作没有 ——
    /// 那说明这份时间轴属于另一个版本的歌词，硬用会让每一行都错位。
    /// </summary>
    private IReadOnlyList<long>? ReadTimeline(string fingerprint, int lineCount)
    {
        var offsets = _store.Read("导出时读时间轴", cache => cache.GetTimeline(fingerprint), null);
        return offsets is not null && offsets.Count == lineCount ? offsets : null;
    }

    /// <summary>Apple Music 里跳转过：歌词条上副歌逐字从这一句开头重新计时（见 <c>LyricBarWindow.RestartWords</c>）。UI 线程。</summary>
    private void RestartBarWords() => _bar?.RestartWords();

    /// <summary>
    /// 点歌词面板之后从这一句开头重新计时，但多等这么久才开始填：钩子在 Apple Music 处理这次点击、跳过去、重新出声之前就到了。
    /// **没量过**（「点击 → 定位」的延迟不知道是几十还是几百毫秒）；按「宁可晚」取的。实时那边判高亮本来就晚 50–200ms，
    /// 量出来之后再调，比它小的话这一句剩下的时间里会比 Apple Music 早。
    /// </summary>
    internal const double ClickLeadInMs = 300;

    private void RestartBarWordsAfterClick() => _bar?.RestartWords(ClickLeadInMs);

    private void InvalidateHold()
    {
        _heldIndex = -1;
        _heldFingerprint = string.Empty;
        ClearBarHold();
    }


    private void LogRender(string message) => Log.WriteDeduped("[渲染]", message);

    /// <summary>
    /// 歌词页还没打开时，按 SMTC 报的曲目去 lrclib 取歌词先翻一份。
    ///
    /// 全程静默：拉不到、翻不成、后端没配好，一律当没发生 —— 这只是个加速，
    /// 失败了走原来的"打开歌词页再抓再翻"就行，不该弹任何东西打扰用户。
    /// </summary>
    private void StartPrewarm(TrackInfo track)
    {
        if (!_settings.PrewarmFromLrcLib || track.IsEmpty) return;

        _ = Task.Run(async () =>
        {
            try
            {
                var client = EnsureLrcLib();

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_translationCts?.Token ?? default);
                cts.CancelAfter(TimeSpan.FromSeconds(30));

                // 时长没有：TrackInfo 不带它，lrclib 允许省略，只是匹配精度略降。
                // 预热不重试：它本来就是投机，没问成就当没发生。冷却期间客户端不发请求（与播种共用一个冷却）。
                var lyrics = (await client
                    .FetchAsync(track.Title, track.Artist, track.Album, _smtc.Duration, "[预取]", cts.Token)
                    .ConfigureAwait(false)).Lyrics;

                if (lyrics is null || lyrics.Lines.Count == 0) return;

                // 引擎、模型、提示词、语言在这一刻定下来，一直跟到采纳那一步。
                var stamp = BuildTranslator(out var translator);
                if (translator is null) return;

                using (translator)
                {
                    var warm = await PrewarmedTranslation
                        .RunAsync(lyrics, track, translator, stamp, _store, cts.Token)
                        .ConfigureAwait(false);

                    if (warm is null)
                    {
                        Log.Write("[预热] 一行都没翻出来，不留");
                        return;
                    }

                    Log.Write($"[预热] lrclib {lyrics.Lines.Count} 行已翻好，等歌词页打开后逐行比对");
                    _dispatcher.BeginInvoke(() => _prewarm = warm);
                }
            }
            catch (OperationCanceledException)
            {
                // 切歌或退出，正常路径。
            }
            catch (Exception ex)
            {
                Log.Write($"[预热] 失败：{ex.GetType().Name} {ex.Message}");
            }
        });
    }

    /// <summary>把"为什么没有译文"分解成具体原因，避免只知道结果不知道卡在哪。</summary>
    private string DescribeWhyNoText(LyricSnapshot snapshot)
    {
        var index = snapshot.CurrentIndex;
        if (index < 0) return "当前无高亮行";
        if (_translations.Lines.Count == 0) return "尚无译文";
        if (_translations.DocFingerprint != snapshot.DocFingerprint) return "译文指纹与快照不符";
        if (index >= _translationSource.Length) return $"下标越界 {index} >= {_translationSource.Length}";
        if (!string.Equals(_translationSource[index], snapshot.Lines[index].Text, StringComparison.Ordinal))
        {
            return $"第 {index} 行原文与翻译时不一致";
        }

        return index < _translations.Lines.Count && _translations.Lines[index].Length == 0
            ? $"第 {index} 行本就没有译文（已是中文 / 语气词 / 空行）"
            : "未知";
    }

    /// <summary>状态变化时记一条，便于排查"为什么不显示"。不记录任何歌词文本。</summary>
    private void LogStateChange(CaptureResult result)
    {
        var snapshot = result.Snapshot;
        var state = result.Host is null
            ? "无宿主"
            : $"{result.Host.Kind} 行数={snapshot.Lines.Count} 高亮={snapshot.CurrentIndex} " +
              $"指纹={Short(snapshot.DocFingerprint)} 已译={_translations.TranslatedCount} " +
              $"| {result.Host.HighlightDiagnostic}";

        Log.WriteDeduped("[采集]", state);
    }

    private static string Short(string fingerprint) =>
        fingerprint.Length <= 8 ? fingerprint : fingerprint[..8];

    /// <summary>
    /// 取出当前高亮行的译文。三道校验，任何一道不过就返回 null（隐藏）。
    /// </summary>
    private string? ResolveTranslation(LyricSnapshot snapshot)
    {
        var index = snapshot.CurrentIndex;
        if (index < 0) return null;

        // 校验一 + 二：指纹必须一致，下标必须在范围内。
        var text = _translations.GetFor(snapshot.DocFingerprint, index);
        if (text is null) return null;

        // 校验三：这一行的原文必须和翻译时看到的原文逐字相同。
        // 指纹已经覆盖了整篇，这一条是针对"指纹碰撞"和"内部状态被改坏"的额外保险。
        if (index >= _translationSource.Length) return null;
        if (!string.Equals(_translationSource[index], snapshot.Lines[index].Text, StringComparison.Ordinal))
        {
            return null;
        }

        return text;
    }

    /// <summary>
    /// 确保这份歌词有译文。命中缓存则立即生效，否则起一个后台任务整篇翻译。
    /// 同一份指纹只会翻一次；切歌会取消上一首未完成的翻译。
    /// </summary>
    private void EnsureTranslation(LyricSnapshot snapshot)
    {
        var fingerprint = snapshot.DocFingerprint;
        if (fingerprint == _translatingFingerprint) return;

        var source = snapshot.ToTextArray();
        var stamp = BuildTranslator(out var translator);

        if (translator is null)
        {
            Log.Write($"[翻译] 无可用后端，跳过。指纹={Short(fingerprint)} 行数={source.Length}");
            return;
        }

        Log.Write($"[翻译] 触发。指纹={Short(fingerprint)} 行数={source.Length} "
                  + $"引擎={stamp.Engine}/{stamp.Model}");

        var forced = _forceRetranslate;
        _forceRetranslate = false;

        // 缓存命中：秒出，且不消耗任何 API。
        // 传 source 进去是为了让老库里没记过缺失行的记录能拿原文重算，历史缓存自愈。
        // 库读不出来就当没有、照常翻译。一首只读这一次，读不到就要花钱重翻，所以库正忙时也等一下（wait）。
        var cached = forced ? null : _store.Read("读译文", cache => stamp.Load(cache, fingerprint, source), null, wait: true);
        if (cached is not null)
        {
            HoldTranslations(cached, source, stamp);
            _translatingFingerprint = fingerprint;

            if (cached.IsComplete)
            {
                translator.Dispose();
                Log.Write($"[翻译] 命中缓存，{cached.TranslatedCount}/{source.Length} 行");
                StatusChanged?.Invoke($"已从缓存加载译文（{cached.TranslatedCount}/{source.Length} 行）");
                return;
            }

            // 不完整的缓存曾经是个死结：上一次因为网络抖动或模型漏行没译出来的那几行，
            // 以空字符串固化进了缓存，之后每次播放都直接命中，永远不会再试。
            // 现在先把已有的显示出来，缺的那几行在后台补 —— 用户看到的是逐步补齐，不是永远缺着。
            Log.Write($"[翻译] 命中缓存但不完整，{cached.TranslatedCount}/{source.Length} 行，"
                      + $"补译 {cached.MissingIndices.Count} 行");
            StatusChanged?.Invoke($"正在补译缺失的 {cached.MissingIndices.Count} 行…");
            StartTranslation(translator, stamp, stamp, source, fingerprint, cached);
            return;
        }

        // 主窗口 ↔ 迷你播放器是同一首歌的两份排版，行数常常对不上（实测 58 行 vs 57 行），
        // 指纹因此不同，旧译文整份作废、按新指纹重翻一遍 ——
        // "点完迷你播放器要等好几秒译文才出现"的那几秒，全部是这一趟模型往返。
        // 按原文逐字相同把译文迁过来即可，判据与渲染时那道内容校验一模一样，不放松任何约束。
        // 目标语言换过的不迁：那是另一种语言的译文。
        if (!forced)
        {
            var inherited = TranslationInheritance.Inherit(
                _translations, _translationSource, _translationsStamp, fingerprint, source, stamp);

            if (inherited is not null)
            {
                // 它是按什么翻的不变，仍存在原来的键下。
                var original = _translationsStamp;
                HoldTranslations(inherited, source, original);
                _translatingFingerprint = fingerprint;

                if (inherited.IsComplete)
                {
                    // 按新指纹也落一份：下次再切过来就是普通的缓存命中，连迁移这一步都省了。
                    translator.Dispose();
                    _store.Write("存迁移的译文", cache => original.Save(cache, inherited, _smtc.CurrentTrack), wait: true);

                    Log.Write($"[翻译] 沿用当前曲目已有的译文，{inherited.TranslatedCount}/{source.Length} 行，未发起请求");
                    StatusChanged?.Invoke($"已沿用当前曲目的译文（{inherited.TranslatedCount}/{source.Length} 行）");
                    return;
                }

                // 新排版多出来的那几行旧译文里没有。只补这几行，不为它们重翻整首。
                Log.Write($"[翻译] 沿用当前曲目已有的译文，缺 {inherited.MissingIndices.Count} 行，转补译");
                StatusChanged?.Invoke($"正在补译新增的 {inherited.MissingIndices.Count} 行…");
                StartTranslation(translator, stamp, original, source, fingerprint, inherited);
                return;
            }

            // 迁移不成立的常态是"真的换歌了"，那时新旧行数与内容都对不上，走完整翻译天经地义。
            // 但如果日志里看到行数只差一两行却仍然没迁移成功，那就是判据出了问题 ——
            // 把两边的行数写出来，才分得清这两种情况。
            if (_translationSource.Length > 0)
            {
                Log.Write($"[翻译] 未能沿用旧译文（旧 {_translationSource.Length} 行 → 新 {source.Length} 行），走完整翻译");
            }
        }

        // 缓存没有，但歌词页打开前已经按 lrclib 预翻过一份 —— 逐行完全一致、引擎与语言也没换过才认。
        // 预热那份是按 lrclib 的指纹翻的，比对通过之后按真实指纹重新装一份。
        if (!forced && _prewarm?.AdoptFor(fingerprint, source, stamp) is { } adopted)
        {
            translator.Dispose();

            HoldTranslations(adopted, source, stamp);
            _translatingFingerprint = fingerprint;
            _prewarm = null;

            // 按**真实**指纹落一份，下次播放走正常的缓存命中，不必再依赖预热。
            _store.Write("存预热译文", cache => stamp.Save(cache, adopted, _smtc.CurrentTrack), wait: true);
            Log.Write($"[翻译] 采纳预热译文，{adopted.TranslatedCount}/{source.Length} 行");
            StatusChanged?.Invoke($"已采用提前翻译的结果（{adopted.TranslatedCount}/{source.Length} 行）");
            return;
        }

        StartTranslation(translator, stamp, stamp, source, fingerprint, baseResult: null);
    }

    /// <summary>换上一份译文：译文、它的原文、它是按什么翻的，三样必须一起换（见 <see cref="_translationsStamp"/>）。</summary>
    private void HoldTranslations(TranslationResult result, string[] source, TranslationStamp stamp)
    {
        _translations = result;
        _translationSource = source;
        _translationsStamp = stamp;
    }

    /// <summary>
    /// 起一个后台翻译。<paramref name="baseResult"/> 非空表示这是**补译**：
    /// 只翻它记录的缺失行，回来后并进它，而不是从头再翻一遍整首。
    /// </summary>
    /// <param name="worker">这一趟真正干活的引擎与模型，用量记在它名下。</param>
    /// <param name="saveAs">
    /// 结果存在哪个键下，**现在就定死**：回来要几秒到几十秒，那时设置里的语言、模型可能已经换过了。
    /// 补译迁移来的译文时它是原来那份的键，与 <paramref name="worker"/> 可以不同。
    /// </param>
    private void StartTranslation(
        ITranslator translator,
        TranslationStamp worker,
        TranslationStamp saveAs,
        string[] source,
        string fingerprint,
        TranslationResult? baseResult)
    {
        _translationCts?.Cancel();
        _translationCts?.Dispose();
        _translationCts = new CancellationTokenSource();
        _translatingFingerprint = fingerprint;

        var token = _translationCts.Token;
        var track = _smtc.CurrentTrack;
        var patching = baseResult is not null;
        if (!patching) StatusChanged?.Invoke($"正在翻译：{track}");

        _ = Task.Run(async () =>
        {
            try
            {
                // 管线、合并、判结局都在 TranslationJob 里（拆出来是为了能测）；这里只接它的三个出口。
                await TranslationJob.RunAsync(
                    translator, source, fingerprint, track, baseResult,

                    // 分批回填：先译好的部分立刻可用，不必等整首译完。
                    // 补译时不接这个事件 —— 半份补丁单独回填会把已有的译文覆盖成空。
                    onPartial: patching
                        ? null
                        : partial => _dispatcher.BeginInvoke(() => AdoptTranslation(partial, source, fingerprint, saveAs)),

                    onCompleted: (result, produced) =>
                    {
                        // 存不进去只记日志：译文已经在手上了，照常显示。原来写库出错会冒进 TranslationJob 的兜底，
                        // 花钱翻好的一首被报成「翻译失败」，屏幕上一个字都没有。
                        _store.Write("存译文", cache => saveAs.Save(cache, result, track), wait: true);

                        // 补译不算新的一首歌，songs 传 0。
                        _store.Write(
                            "记用量",
                            cache => cache.AddUsage(
                                worker.EngineFamily, worker.Model,
                                produced.Usage.PromptTokens, produced.Usage.CompletionTokens,
                                patching ? 0 : 1),
                            wait: true);

                        _dispatcher.BeginInvoke(() =>
                        {
                            AdoptTranslation(result, source, fingerprint, saveAs);
                            StatusChanged?.Invoke(
                                $"{(patching ? "补译完成" : "翻译完成")}（{result.TranslatedCount}/{source.Length} 行）");
                        });
                    },

                    // 失败（一行都没译出来，或者冒出来别的异常）只有这一个收尾：**不清 _translatingFingerprint** ——
                    // 清了的话下一拍（200ms）EnsureTranslation 就再发一遍，后端挂着时等于每 45 秒白等一次、
                    // 流式读到一半断线时是断一次紧接着整首重发一次，循环不止。这一遍就只显示原文（或已经回填的那几批）；
                    // 点「重译当前曲」或下次播放这首时再试。StatusChanged 只改托盘悬停文字，用户看不到，所以还要 TranslationFailed。
                    onFailed: reason => _dispatcher.BeginInvoke(() =>
                    {
                        StatusChanged?.Invoke($"翻译失败：{reason}");
                        TranslationFailed?.Invoke(reason);
                    }),
                    token).ConfigureAwait(false);
            }
            finally
            {
                translator.Dispose();
            }
        }, token);
    }

    /// <summary>
    /// 采纳一份译文。带指纹检查是因为回填是异步的 ——
    /// 结果回来时用户可能已经切歌了，那份译文必须直接丢弃。
    /// </summary>
    private void AdoptTranslation(TranslationResult result, string[] source, string fingerprint, TranslationStamp stamp)
    {
        if (_translatingFingerprint != fingerprint) return;
        HoldTranslations(result, source, stamp);
    }

    /// <summary>
    /// 按配置构造翻译后端，连同它的译文该存在哪个键下（<see cref="TranslationStamp"/>）。没有可用后端时返回
    /// <see cref="TranslationStamp.None"/>。实时、预热与离线（档案）三条路都从这里取，键才会一样。
    ///
    /// 设置只在这里读一遍，语言与提示词交给后端的和进缓存键的是同一份：设置窗口随时可能改，
    /// 分两次读的话，可能按简体翻、按繁體存。
    ///
    /// 模型是键的一部分：换模型必须重译，否则用户换了个更强的模型却看到一模一样的旧译文。
    /// 自定义提示词同理，而且更隐蔽：改了提示词等于换了一套译文标准，但指纹、引擎、语言、模型四项一个都没变，
    /// 缓存照命中不误 —— 用户会看到译文一个字都没改，以为设置没生效。把提示词的短哈希拼进模型名解决。
    /// 改回内置模板时哈希为空串，自动落回原来的键，之前的缓存照样能用。
    /// </summary>
    private TranslationStamp BuildTranslator(out ITranslator? translator)
    {
        translator = null;
        var language = _settings.TargetLanguage;
        var prompt = _settings.SystemPrompt;

        if (_settings.Engine.Service() is { } service)
        {
            var engine = _settings.Engine;
            var key = _settings.GetOnlineApiKey(engine);
            var model = _settings.GetOnlineModel(engine);
            var address = _settings.GetOnlineBaseUrl(engine);

            var missing = service.KeyRequired && key.Length == 0 ? $"未配置 {service.Name} 的 API Key"
                : address.Length == 0 ? "自定义服务的地址还没填，或者不是有效的网址"
                : model.Length == 0 ? $"还没给 {service.Name} 选模型"
                : null;
            if (missing is not null)
            {
                StatusChanged?.Invoke(missing);
                return TranslationStamp.None;
            }

            translator = service.CreateTranslator(
                key, model, address, language, systemPrompt: prompt);
            return StampOf(translator);
        }

        var ollamaModel = _ollama.For(_settings.OllamaBaseUrl, _settings.OllamaModel);
        if (ollamaModel.Length == 0)
        {
            // 设置里留空（自动挑选）而手上没有解析结果：启动时用的是别的引擎，或者当时 Ollama 没开。
            // 原来就停在这里直到重启。
            if (Environment.TickCount64 - _ollamaResolvedAtMs > OllamaRetryMs) _ = ResolveOllamaModelAsync();
            StatusChanged?.Invoke("未找到可用的 Ollama 模型");
            return TranslationStamp.None;
        }

        translator = new OllamaTranslator(
            _settings.OllamaBaseUrl, ollamaModel, language,
            systemPrompt: prompt);
        return StampOf(translator);

        TranslationStamp StampOf(ITranslator backend) =>
            new(backend.Name, backend.Model + Prompts.TemplateTag(prompt), language);
    }

    public void Dispose()
    {
        DisposeBar();

        if (_disposed) return;
        _disposed = true;

        _watchdog?.Stop();
        _watchdog = null;

        // 退出前把这一首学到的时间轴落库。不落的话，用户听完整首却什么都没留下，
        // 下次导出还是"没有时间轴"。
        FlushTimeline();

        // 停捕获；手上听完的那一遍同步落库，排队的落库做完。必须在关库之前。
        ShutdownStructureLearning();

        _translationCts?.Cancel();
        _translationCts?.Dispose();
        _windowEvents.Dispose();
        _scheduler.Dispose();
        _clickHook?.Dispose();
        DisposeDiscord();
        _smtc.Dispose();
        _lrcLib?.Dispose();

        // 段落结构的后台工作者可能正要写库，必须在关库之前停掉（它最多等一秒）。
        _appleStructure?.Dispose();
        _cache.Dispose();
    }
}
