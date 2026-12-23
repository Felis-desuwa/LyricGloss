using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LyricGloss.Core.Translation;

namespace LyricGloss.Settings;

/// <summary>
/// 译文找谁要。<see cref="Ollama"/> 之外的每一个都对应 <see cref="OnlineServiceCatalog"/> 里 Key 同名的那一家。
/// **必须让 Ollama 是 0 值**：配置里出现不认识的名字（从新版本退回旧版本）会落到 0，而它是唯一不把歌词发出去的。
/// </summary>
public enum TranslationEngine
{
    Ollama,
    DeepSeek,
    Claude,
    OpenAI,
    Gemini,
    OpenRouter,
    Custom,
}

public static class TranslationEngineExtensions
{
    /// <summary>这个引擎对应的在线服务；本机 Ollama 是 null。</summary>
    public static OnlineService? Service(this TranslationEngine engine) =>
        engine == TranslationEngine.Ollama ? null : OnlineServiceCatalog.Find(engine.ToString());
}

/// <summary>一家在线服务各自记的东西。DeepSeek 不在这里 —— 它比别家早，字段直接在 <see cref="AppSettings"/> 上。</summary>
public sealed class OnlineServiceSettings
{
    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;

    /// <summary>只有自定义那家用得着。</summary>
    [JsonPropertyName("baseUrl")]
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>DPAPI 密文（Base64）。绝不存明文。</summary>
    [JsonPropertyName("apiKeyProtected")]
    public string ApiKeyProtected { get; set; } = string.Empty;

    /// <summary>看过「原文歌词会发给这家」的提示了。每家各问一次：换一家就是换一个收歌词的人。</summary>
    [JsonPropertyName("noticeAcknowledged")]
    public bool NoticeAcknowledged { get; set; }
}

/// <summary>译文显示在哪儿。两种形态二选一。</summary>
public enum DisplayMode
{
    /// <summary>
    /// 贴在 Apple Music 歌词页里当前高亮行的正下方。**必须是 0 值。**
    ///
    /// 枚举反序列化遇到不认识的字符串会落到 0 —— 旧配置文件、手改坏的值、
    /// 从新版本退回旧版本，都会走到那里。落到"现有行为"才是安全的默认。
    /// </summary>
    Overlay = 0,

    /// <summary>独立的常驻歌词条，置顶、可拖可缩。</summary>
    Bar,
}

/// <summary>歌词条的背景画法。</summary>
public enum BarBackdrop
{
    /// <summary>从专辑封面取主色做柔和渐变。Apple Music 的 Now Playing 就是这么做的。</summary>
    CoverGradient = 0,

    /// <summary>Windows 11 系统亚克力。Win10 上没有这个能力，会降级成半透明纯色。</summary>
    Acrylic,

    /// <summary>纯色，深浅跟着封面明暗翻。最省电，也最不打扰。</summary>
    Solid,
}

/// <summary>
/// 歌词条底部频谱的画法。
///
/// 前四种画在**歌词那一栏**底下（三区档下是中栏），低频在左、压缩后的频率轴，
/// 带峰值点，换行时跟着粒子消散的扫描线走一道光；暂停时收回到一道暗线。
/// <see cref="Legacy"/> 是最早那一版，从外观到频率划分到暂停行为都原样保留。
///
/// 0 值是推荐的那一档，不是 Legacy：枚举读到非法值会落到 0（<c>TolerantEnumConverter</c>），
/// 老用户升级上来也直接看到新样式。
/// </summary>
public enum BarSpectrumStyle
{
    /// <summary>地平线光栅：2px 细线从一条 1px 地平线往上长。</summary>
    Horizon = 0,

    /// <summary>镜像波形：3px 胶囊从一条中线同时往上下长，带一点辉光。</summary>
    Mirror,

    /// <summary>点阵：3px 方点，没亮的点留一层暗格，峰值按行一格格落。</summary>
    Matrix,

    /// <summary>示波轮廓：一条穿过各频段的平滑曲线，下面一层淡出的填充。</summary>
    Contour,

    /// <summary>最早那一版：整条卡片宽的 28 根圆角柱，正文色压淡。</summary>
    Legacy,
}

/// <summary>
/// 用户配置。存于 %LOCALAPPDATA%\LyricGloss\settings.json。
/// API Key 单独用 DPAPI 加密，不以明文落盘。
/// </summary>
public sealed class AppSettings
{
    public static string Directory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LyricGloss");

    public static string FilePath => _testFilePath ?? Path.Combine(Directory, "settings.json");

    /// <summary>测试进程里 <see cref="FilePath"/> 指向的临时文件。见 <see cref="UsePathForTests"/>。</summary>
    private static string? _testFilePath;

    /// <summary>
    /// 测试进程把配置文件指到临时目录（<c>TestSetup</c> 里设）。
    ///
    /// 与日志、cache.db 同一类问题：「藏起 Apple Music」「点叉收起歌词条」都会 <see cref="Save"/>，
    /// 测这几条路径时不能往用户真实的 settings.json 里写 —— 那里面存着他此刻是不是藏着 Apple Music、
    /// 原位在哪，写坏了就是这套代码最不能接受的那种失败。
    /// </summary>
    internal static void UsePathForTests(string path) => _testFilePath = path;

    /// <summary>
    /// 这一份配置存到哪。null = <see cref="FilePath"/>。只有测试会设：每条测试一个临时文件，
    /// 并行跑的测试类不会把各自的配置写到同一个文件里互相覆盖。
    /// </summary>
    [JsonIgnore]
    internal string? StorePath { get; set; }

    // ---- 翻译引擎 ----

    [JsonPropertyName("engine")]
    [JsonConverter(typeof(TolerantEnumConverter<TranslationEngine>))]
    public TranslationEngine Engine { get; set; } = TranslationEngine.Ollama;

    [JsonPropertyName("targetLanguage")]
    public string TargetLanguage { get; set; } = "简体中文";

    [JsonPropertyName("ollamaBaseUrl")]
    public string OllamaBaseUrl { get; set; } = "http://localhost:11434";

    /// <summary>留空表示"自动挑选"：启动时按已安装模型自动决定，避免默认值对不上。</summary>
    [JsonPropertyName("ollamaModel")]
    public string OllamaModel { get; set; } = string.Empty;

    [JsonPropertyName("deepSeekBaseUrl")]
    public string DeepSeekBaseUrl { get; set; } = "https://api.deepseek.com";

    /// <summary>
    /// 新装的默认值取官方文档里现在的名字。原来是 deepseek-chat：2026-12-23 查文档时它已经不在了，
    /// 但还应答 —— 所以配置里已经存着它的不去改，改了等于把译过的歌全部作废重译（型号是缓存键的一部分）。
    /// 设置页会提示它不在服务商的列表里，换不换由用户定。
    /// </summary>
    [JsonPropertyName("deepSeekModel")]
    public string DeepSeekModel { get; set; } = DefaultDeepSeekModel;

    internal const string DefaultDeepSeekModel = "deepseek-flash";

    /// <summary>DPAPI 密文（Base64）。绝不存明文。</summary>
    [JsonPropertyName("deepSeekApiKeyProtected")]
    public string DeepSeekApiKeyProtected { get; set; } = string.Empty;

    /// <summary>DeepSeek 之外各家的模型、Key、地址，键是 <see cref="OnlineService.Key"/>。读写走下面 Online 开头的那几个方法。</summary>
    [JsonPropertyName("onlineServices")]
    public Dictionary<string, OnlineServiceSettings> OnlineServices { get; set; } = [];

    /// <summary>上次用的是哪家在线服务。切去 Ollama 再切回来时还是它。</summary>
    [JsonPropertyName("lastOnlineEngine")]
    [JsonConverter(typeof(TolerantEnumConverter<TranslationEngine>))]
    public TranslationEngine LastOnlineEngine { get; set; } = TranslationEngine.DeepSeek;

    // ---- 显示 ----

    /// <summary>自适应模式：字号、配色、底色浓度全部按实际排版与背景自动推算。</summary>
    [JsonPropertyName("adaptive")]
    public bool Adaptive { get; set; } = true;

    [JsonPropertyName("fontFamily")]
    public string FontFamily { get; set; } = "Microsoft YaHei UI";

    /// <summary>字重。取 WPF FontWeights 的名字：Normal / Medium / SemiBold / Bold。</summary>
    [JsonPropertyName("fontWeight")]
    public string FontWeight { get; set; } = "Normal";

    /// <summary>
    /// 给译文加一圈反色描边。自适应模式在对比度不足时会自己加，这个开关是无条件强制加 ——
    /// 行楷、彩云这类笔画细的艺术字压在花背景上，不描边基本读不出来。
    /// </summary>
    [JsonPropertyName("textOutline")]
    public bool TextOutline { get; set; }

    /// <summary>手动模式下的字号。自适应模式忽略。</summary>
    [JsonPropertyName("fontSize")]
    public double FontSize { get; set; } = 15;

    [JsonPropertyName("textColor")]
    public string TextColor { get; set; } = "#FFFFFFFF";

    [JsonPropertyName("backgroundColor")]
    public string BackgroundColor { get; set; } = "#FF000000";

    [JsonPropertyName("backgroundOpacity")]
    public double BackgroundOpacity { get; set; } = 0.28;

    [JsonPropertyName("cornerRadius")]
    public double CornerRadius { get; set; } = 6;

    /// <summary>译文顶部与高亮行底部的间距（物理像素）。</summary>
    [JsonPropertyName("gap")]
    public double Gap { get; set; } = 2;

    /// <summary>允许译文向下越过行间空档、遮住下一行的最大高度（物理像素）。</summary>
    [JsonPropertyName("overflowLimit")]
    public double OverflowLimit { get; set; } = 16;

    /// <summary>译文最多显示几行。超出后缩小字号，仍放不下则省略。</summary>
    [JsonPropertyName("maxLines")]
    public int MaxLines { get; set; } = 2;

    // ---- 歌词条 ----

    /// <summary>译文显示在哪儿。两种形态二选一，默认沿用原本的叠加层。</summary>
    [JsonPropertyName("displayMode")]
    [JsonConverter(typeof(TolerantEnumConverter<DisplayMode>))]
    public DisplayMode DisplayMode { get; set; } = DisplayMode.Overlay;

    [JsonPropertyName("barBackdrop")]
    [JsonConverter(typeof(TolerantEnumConverter<BarBackdrop>))]
    public BarBackdrop BarBackdrop { get; set; } = BarBackdrop.CoverGradient;

    // 窗口几何。null 表示"还没摆过"，由渲染层放到主屏右下角。
    // 恢复之前必须校验矩形还落在某个屏幕的工作区里 —— 副屏拔掉、分辨率改小、
    // 配置被同步工具串改，都会让歌词条跑到永远看不见的地方。
    //
    // 用 double? 而不是 double.NaN 当哨兵：System.Text.Json 在默认设置下
    // **写不出 NaN**（抛 ArgumentException），而 Save() 只兜 IO 类异常 ——
    // 用户第一次改设置就会崩在托盘回调里，连个提示都没有。
    // 而且 `"barLeft": null` 在这份用户会手改的文件里也比 `"barLeft": "NaN"` 好读。

    [JsonPropertyName("barLeft")]
    public double? BarLeft { get; set; }

    [JsonPropertyName("barTop")]
    public double? BarTop { get; set; }

    [JsonPropertyName("barWidth")]
    public double BarWidth { get; set; } = 460;

    [JsonPropertyName("barHeight")]
    public double BarHeight { get; set; } = 148;

    /// <summary>锁定之后整条点击穿透，摆好位置就不会再被误拖。解锁走托盘或热键。</summary>
    [JsonPropertyName("barLocked")]
    public bool BarLocked { get; set; }

    /// <summary>
    /// 没在播放时把歌词条整条淡出。
    ///
    /// **默认关。** 开着的时候，切到歌词条模式之后屏幕上什么都不会出现 ——
    /// 用户看到的是"歌词条坏了"，而且没有任何反馈解释为什么；
    /// 就算开始播放，也要等 SMTC 把 IsPlaying 报上来才慢慢浮现。
    /// 常驻才是这种窗口该有的默认：它就是拿来一直看的。
    /// </summary>
    [JsonPropertyName("barAutoHideWhenPaused")]
    public bool BarAutoHideWhenPaused { get; set; }

    /// <summary>平时只有内容，鼠标移上去才浮出「锁定 / 设置 / 关闭」。</summary>
    [JsonPropertyName("barHoverControls")]
    public bool BarHoverControls { get; set; } = true;

    /// <summary>歌词条的基准字号。原文用它，译文按 0.82 派生。</summary>
    [JsonPropertyName("barFontSize")]
    public double BarFontSize { get; set; } = 17;

    [JsonPropertyName("barCornerRadius")]
    public double BarCornerRadius { get; set; } = 14;

    [JsonPropertyName("barOpacity")]
    public double BarOpacity { get; set; } = 1.0;

    /// <summary>
    /// 歌词页看不见时，按本机档案里学到的时间轴继续显示歌词。
    ///
    /// **打开它同时意味着把听过的歌词原文存到本机** `%LOCALAPPDATA%\LyricGloss\cache.db`。
    /// 这两件事刻意合成一个开关：不存原文就做不到离线显示，拆成两个只会得到
    /// 一个没人明白后果的勾选框。设置界面上那一段说明文字是这个开关的一部分，别删。
    /// </summary>
    [JsonPropertyName("barOfflineLyrics")]
    public bool BarOfflineLyrics { get; set; } = true;

    /// <summary>
    /// 允许用 lrclib 的时间戳补这首歌的时间轴，**前提是它的歌词与 Apple Music 逐行完全相同**。
    ///
    /// 差一行、差一个字就整份作废，不存在"用一部分"。歌词文本仍然全部来自 Apple Music ——
    /// 这里只取一张毫秒表，lrclib 的行一个字都不会被显示或归档
    /// （`PutArchive` 在存储层就只收 <c>LyricOrigin.Observed</c>）。
    ///
    /// 打开它意味着**把曲名、艺人、专辑、时长发给 lrclib.net**。这是它唯一的对外通信，
    /// 不发送任何歌词内容、不发送任何本机标识。
    ///
    /// 与 <see cref="PrewarmFromLrcLib"/> 是两件事，不要合并：那个是拿 lrclib 的**歌词文本**
    /// 提前翻译（会花 token，且文本可能与 AM 不同），默认关；这个只取时间戳、不花 token、
    /// 判据严格得多。
    /// </summary>
    [JsonPropertyName("seedTimelineFromLrcLib")]
    public bool SeedTimelineFromLrcLib { get; set; } = true;

    /// <summary>
    /// Apple Music 的窗口当前被「假关闭」藏到屏幕外了。
    ///
    /// **这个标志必须落盘**，而且要在动窗口**之前**写。程序被强杀、断电、崩溃，
    /// 下次启动就靠它把窗口还原回来 —— 否则用户桌面上会留下一个找不回来的
    /// Apple Music，而他甚至不知道该怪谁。
    /// </summary>
    [JsonPropertyName("appleMusicHidden")]
    public bool AppleMusicHidden { get; set; }

    /// <summary>藏起来之前窗口的位置：[左, 上, 宽, 高]。长度不是 4 就当没有。</summary>
    [JsonPropertyName("appleMusicRect")]
    public int[]? AppleMusicRect { get; set; }

    /// <summary>
    /// 该还原的时候 Apple Music 没在运行（本程序退出时它已经关了、本程序启动时它还没开），
    /// 原位（<see cref="AppleMusicRect"/>）还留着，等下次认到它的主窗口落在够不着的地方时拉回来。
    ///
    /// **不能复用 <see cref="AppleMusicHidden"/>**：那个标志表示「此刻正藏着」，托盘那一项、歌词条上的眼睛、
    /// 托管器都按它走 —— 它还亮着的话眼睛显示「已藏起」、托管器还会去替用户点歌词页，而窗口根本不存在。
    ///
    /// 原来这种情形直接清掉标志与矩形（理由是「位置早就被 Apple Music 自己记住并恢复了」），
    /// 可 Apple Music 记住的恰恰是屏幕外那个位置：它下次启动就落在屏幕外，再没有任何东西去拿它。
    /// 必须落盘：本程序与 Apple Music 谁先启动不一定。
    /// </summary>
    [JsonPropertyName("appleMusicRestorePending")]
    public bool AppleMusicRestorePending { get; set; }

    /// <summary>
    /// 时间轴整体补偿（毫秒，负数表示提前）。
    ///
    /// 学到的时间戳系统性偏晚：<c>TimelineLearner</c> 只在"这一拍发现高亮行动了"时取值，
    /// 而发现动作本身要等下一次采集，再叠上 Apple Music 高亮的淡入过程。
    ///
    /// **默认 0，刻意不补。** 偏晚的方向是安全的那一侧：滞后一点听不出来，
    /// 提前一行当场就看得出。补偿是往危险方向挪，所以交给用户自己按耳朵调。
    /// 补偿只对本机观测来的档案生效。
    /// </summary>
    [JsonPropertyName("barTimelineOffsetMs")]
    public int BarTimelineOffsetMs { get; set; }

    /// <summary>
    /// 歌词条底部那排随音乐跳的频谱柱子。
    ///
    /// **开着它会读取 Apple Music 正在放的声音**（WASAPI 按进程环回捕获，见 <c>LoopbackCapture</c>）。样本只用来算幅度，
    /// 不落盘、不出进程、不进日志，每一帧算完就被下一帧覆盖 —— 但它确实是在读音频。
    /// 读不到 Apple Music 自己的声音时（build 20348 以前的系统、找不到它出声的进程）退回**整个系统的混音**，
    /// 那时别的程序出声柱子也会跳。
    /// </summary>
    [JsonPropertyName("barSpectrum")]
    public bool BarSpectrum { get; set; } = true;

    /// <summary>
    /// 后台托管 Apple Music：它被最小化时改为藏到屏幕外、并替用户点开歌词页，
    /// 于是歌词条一直是实时的；Apple Music 一被激活（点任务栏、Alt+Tab）就挪回原位。
    ///
    /// 默认关：这是在改另一个程序的窗口行为，必须由用户自己打开。只在歌词条模式下生效。
    /// </summary>
    [JsonPropertyName("appleMusicCustody")]
    public bool AppleMusicCustody { get; set; }

    /// <summary>频谱的画法。见 <see cref="LyricGloss.Settings.BarSpectrumStyle"/>。</summary>
    [JsonPropertyName("barSpectrumStyle")]
    [JsonConverter(typeof(TolerantEnumConverter<BarSpectrumStyle>))]
    public BarSpectrumStyle BarSpectrumStyle { get; set; } = BarSpectrumStyle.Horizon;

    /// <summary>
    /// 歌词条：唱到副歌时，当前这一句的原文与译文变成霓虹灯管（字本身变成灯管色、光从笔画往外发、后面的底板上一圈漫光；
    /// 通电时闪两下再亮稳，回到主歌时带着余温熄掉；底鼓上涌亮，见 <c>ChorusNeon</c>）。
    /// 副歌优先取 Apple Music 本机 TTML 里的 Chorus 标注（<see cref="ReadAppleLyricCache"/>，有标注时文本检测器不跑）；
    /// 没有标注时从整首原文里认「重复最多的那一段」（ChorusDetector），有段落结构时再吸附到段落边界（ChorusResolver）。
    /// 只标当前行、不看播放进度。
    /// 开着它（歌词条模式、在放歌、系统没关动画）就会为认底鼓开环回捕获，跟「跟着音乐的动效」同一路、同一个用处
    /// （只算这一刻有没有底鼓、多强，不存声音），另外几样都关着时也会开 ——
    /// 见 <c>LyricsOverlayController.WantsKicks</c>。
    /// </summary>
    [JsonPropertyName("barChorusGlow")]
    public bool BarChorusGlow { get; set; } = true;

    /// <summary>
    /// 歌词条：日文歌的原文每个词头上标罗马音（「逐词对齐」，设计稿「歌词条 · 罗马音」C，选定的）。
    /// 读音先用 Apple Music 自己的罗马音（歌词页上的那一行 / 本机缓存里的 ja-Latn，见 <c>AppleRomaji</c>），
    /// 分不到每个词上的那一句整条放（定的）；Apple 没给的句子用 Windows 自带的日文分词（<c>JapanesePhonetics</c>）。
    /// 不联网；只标含假名的歌。
    /// </summary>
    [JsonPropertyName("barRomaji")]
    public bool BarRomaji { get; set; } = true;

    /// <summary>
    /// 歌词条放歌时的动效 —— 流动封面、封面跟着底鼓往下一踩、鼓点从频谱顶上迸出火星，有没有歌词都演
    /// （起初只给纯音乐，用户试过之后要求统一成一套）。
    /// 设计稿在 Design 画布「纯音乐动效演出」，选定「E1 + E2 + C1」，同一天把 E2 换成了「Q2 往下踩」。
    /// 键名仍叫 barInstrumentalShow：改名会让已经关掉它的人被悄悄重新打开。
    /// 开着它（而且在歌词条模式、在放歌、系统没关动画）就会为认底鼓开环回捕获 ——
    /// 只算有没有底鼓、多强，不存声音；火星仍从已经显示的频谱高度里认。见 <c>Bar/InstrumentalStage</c>、<c>Core/Audio/KickDetector</c>。
    /// </summary>
    [JsonPropertyName("barInstrumentalShow")]
    public bool BarInstrumentalShow { get; set; } = true;

    /// <summary>
    /// 读取 Apple Music 本机歌词缓存（<c>ttmlLyrics*.json</c>，1.1792 起是 <c>syllable-lyrics*.json</c>）里的段落标注，
    /// 有 Chorus 标注的歌副歌按它算。同一份文件里的 Apple 罗马音也只在这一项开着时用（只在内存里，见 <c>AppleRomaji</c>）。
    ///
    /// **默认关，由使用者自己打开**：这是在读别的应用的私有缓存，可能超出 Apple 服务条款预期的用法。只读、不联网、不上传；只打开白名单里这两种文件名，
    /// 同目录下的搜索记录、推荐这些一个字节都不碰；落库的只有每行的段落标签与时刻（<c>song_structure</c>），
    /// 不存歌词。格式没有公开文档，Apple Music 哪次更新之后可能就没了 —— 那时静默退回纯文本检测。
    /// 关着时不扫描、不盯目录，库里存着的结构也不用。
    /// </summary>
    [JsonPropertyName("readAppleLyricCache")]
    public bool ReadAppleLyricCache { get; set; }

    /// <summary>
    /// 歌词页关着、按本机档案推算时，拿 Apple TTML 里的逐行起点补时间轴的空洞（学到的锚点优先，见 <c>TimelineSynthesis</c>）。
    /// 一首没学到时间轴、但 Apple 的缓存与档案逐字节对得上的歌，不用开着歌词页听完就能离线显示。
    ///
    /// 默认开，但跟着上一项走：上一项默认关，所以装好之后它不生效。
    /// **只在 <see cref="ReadAppleLyricCache"/> 也开着时生效**：那一项关着时不扫描、库里存着的结构也不用。
    /// 补出来的时刻按「宁可晚、不可早」取偏移，界面照常带「≈」；不落库，学到的锚点一来就替换它。
    /// 不属于「外观」：「恢复默认」不动它。
    /// </summary>
    [JsonPropertyName("barAppleLineTiming")]
    public bool BarAppleLineTiming { get; set; } = true;

    /// <summary>
    /// 边听边记住歌曲结构：放歌时读 Apple Music 正在放的声音（WASAPI 按进程环回），算成 10 Hz 的 12 个音级能量 + 每帧一个字节的电平（和声轮廓）存进本机
    /// <c>cache.db</c>（<c>audio_features</c>，每首约 30 KB），用来认出**换了词的副歌**。
    ///
    /// **默认关，由使用者自己打开**：它要分析正在放的声音，而且现在只在评估、不改变显示（见下）。只存派生特征、从不存声音，从中恢复不出人声或歌词；
    /// 不联网、不上传；「清除译文缓存」「清空歌词档案」都连它一起删。要完整听过一遍才有用。
    /// 只听 Apple Music 自己；读不到时退回整个系统的混音，那时别的程序出声会混进去。两种显示形态下都记（叠加层模式听过的歌，换到歌词条也认得出）。
    ///
    /// **现在在评估期**：记，但还不改变副歌发光（<c>ChorusFusion.ApplyToDisplay</c> = false，影子模式）。
    /// 关掉时立刻停止捕获（频谱开着的话频谱那一路照旧），手上还没存的那一遍直接丢掉；库里存着的也不再使用。
    /// 不属于「外观」：「恢复默认」不动它。
    /// </summary>
    [JsonPropertyName("learnSongStructure")]
    public bool LearnSongStructure { get; set; }

    /// <summary>用户是否已经看过"频谱会读系统音频"这条一次性提示。</summary>
    [JsonPropertyName("spectrumNoticeAcknowledged")]
    public bool SpectrumNoticeAcknowledged { get; set; }

    /// <summary>用户是否已经看过"边听边记住歌曲结构会读系统音频"这条一次性提示。</summary>
    [JsonPropertyName("structureNoticeAcknowledged")]
    public bool StructureNoticeAcknowledged { get; set; }

    /// <summary>用户是否已经看过"歌词原文会存到本机"这条一次性提示。</summary>
    [JsonPropertyName("lyricArchiveNoticeAcknowledged")]
    public bool LyricArchiveNoticeAcknowledged { get; set; }

    /// <summary>
    /// 第一次点歌词条上的「×」时已经弹过「去托盘里叫回来」的气泡了。
    /// 「×」只在本次运行里收起歌词条（见 <c>BarSession</c>），用户第一次点时不知道它去了哪、怎么叫回来。
    /// </summary>
    [JsonPropertyName("barCloseNoticeAcknowledged")]
    public bool BarCloseNoticeAcknowledged { get; set; }

    // ---- 行为 ----

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>关闭后仅依赖 UIA 事件与兜底轮询，跳转响应略慢但不装全局钩子。</summary>
    [JsonPropertyName("useMouseHook")]
    public bool UseMouseHook { get; set; } = true;

    [JsonPropertyName("startWithWindows")]
    public bool StartWithWindows { get; set; }

    // ---- Discord ----

    /// <summary>
    /// 在 Discord 上显示「正在听」：歌名、艺人、进度条，可选当前这句歌词与封面（见 <c>DiscordPresenceComposer</c>）。
    /// 要先填自己的 Discord 应用 ID（<see cref="DiscordClientId"/>），没填时开着也不连。
    ///
    /// 默认关：打开就是把正在听的歌公开给 Discord 好友，这件事由用户自己拨。
    /// 只连本机 Discord 桌面版的 IPC 管道；Discord 没开时什么都不做（每 15 秒看一眼它开没开）。
    /// </summary>
    [JsonPropertyName("discordPresence")]
    public bool DiscordPresence { get; set; }

    /// <summary>
    /// Discord 应用 ID（状态卡的标题与图标属于这个应用）。**没有默认值**：借别的项目的应用 ID 等于用它的名义发状态，
    /// 而它哪天改名、停用，所有人的状态卡跟着变。在 Discord 开发者后台建一个应用、把 Application ID 填进来就行；
    /// 想要没有封面时的图标与暂停图标，就在那个应用里上传名为 <c>icon</c>、<c>paused</c> 的两张图（见 <c>DiscordPresenceComposer</c>）。
    /// </summary>
    [JsonPropertyName("discordClientId")]
    public string DiscordClientId { get; set; } = string.Empty;

    /// <summary>真的要往 Discord 发吗：开关开着，而且填了应用 ID。</summary>
    [JsonIgnore]
    public bool DiscordActive => DiscordPresence && !string.IsNullOrWhiteSpace(DiscordClientId);

    /// <summary>把当前这句歌词（只放原文）放在 Discord 状态卡封面的悬停文字里。</summary>
    [JsonPropertyName("discordShowLyric")]
    public bool DiscordShowLyric { get; set; } = true;

    /// <summary>
    /// 去 Apple 的公开搜索接口找这一首的封面与 Apple Music 链接（状态卡上的封面与「在 Apple Music 打开」按钮）。
    /// **会把曲名与艺人发给 Apple**；关掉就一个请求都不发，封面换成应用自带的图标、没有按钮。
    /// </summary>
    [JsonPropertyName("discordShowCover")]
    public bool DiscordShowCover { get; set; } = true;

    /// <summary>
    /// 诊断日志开关。默认开 —— Apple Music 一更新就可能全盘失灵，那时日志是唯一的线索，
    /// 而它本身不含任何歌词或译文内容，代价只有一点磁盘。
    /// </summary>
    [JsonPropertyName("logEnabled")]
    public bool LogEnabled { get; set; } = true;

    // ---- 全局快捷键 ----
    // 形如 "Ctrl+Alt+L"。空字符串表示不注册这一个，是合法状态。
    //
    // 三个都默认留空，一个键位都不预占。全局热键是抢占式的：一旦和用户已有的程序撞车，
    // 被抢走的那一方往往毫无提示地失灵，而用户根本不会想到是这个托盘小工具干的。
    // 预设一个"多半没人用"的组合是拿别人的键位赌运气 —— 实测 Ctrl+Alt+R 当场就撞了。
    // 让用户在设置里自己按一下要绑的键，是唯一不会伤到别人的默认。

    [JsonPropertyName("hotkeyToggleOverlay")]
    public string HotkeyToggleOverlay { get; set; } = string.Empty;

    [JsonPropertyName("hotkeyRetranslate")]
    public string HotkeyRetranslate { get; set; } = string.Empty;

    [JsonPropertyName("hotkeyOpenSettings")]
    public string HotkeyOpenSettings { get; set; } = string.Empty;

    [JsonPropertyName("hotkeyToggleBar")]
    public string HotkeyToggleBar { get; set; } = string.Empty;

    [JsonPropertyName("hotkeyLockBar")]
    public string HotkeyLockBar { get; set; } = string.Empty;

    // ---- 预热 ----

    /// <summary>
    /// 歌词页没打开时，按 SMTC 报的曲目去 lrclib.net 拉歌词提前翻译，
    /// 用户打开歌词页就能秒出译文。
    ///
    /// 默认关，因为它有真金白银的代价：lrclib 的文本和 Apple Music 显示的常常对不上
    /// （标点、空行、和声括号），对不上就整份作废 —— token 白花。
    /// 而且绝不允许为了提高命中率去做模糊匹配，那会破坏逐行严格对应。
    /// </summary>
    [JsonPropertyName("prewarmFromLrcLib")]
    public bool PrewarmFromLrcLib { get; set; }

    // ---- 导出 ----

    // ---- 系统提示词 ----

    /// <summary>
    /// 用户自定义的系统提示词模板。空串表示用内置的那份。
    ///
    /// 存模板原文而不是替换后的成品：译文语言是另一个设置项，
    /// 用户改语言时这份提示词必须跟着变，所以占位符要留到发请求那一刻才替换。
    /// </summary>
    [JsonPropertyName("systemPrompt")]
    public string SystemPrompt { get; set; } = string.Empty;

    // ---- 一次性提示 ----

    /// <summary>
    /// 用户是否已经看过"DeepSeek 会把歌词发到第三方服务器"这条提示。
    ///
    /// 这不是可有可无的礼貌：切到 DeepSeek 之后，整首歌的原文会离开本机。
    /// 用户有权在第一次就知道这件事，而不是从代码里读出来。看过一次就不再打扰。
    /// </summary>
    [JsonPropertyName("deepSeekNoticeAcknowledged")]
    public bool DeepSeekNoticeAcknowledged { get; set; }

    // ---- 用量单价 ----
    // 只用于把 token 数换算成钱显示，不影响任何行为。
    // 只折算 DeepSeek 那几行：别家的价格各不相同，套同一个单价算出来的数是误导。
    // 默认值是 DeepSeek 公布的 deepseek-flash 高峰价（元 / 百万 token，输入未命中缓存；2026-12-23 核过，
    // 闲时是它的一半）。官方调价之后这里不会自动更新，所以做成可改的。

    [JsonPropertyName("priceInputPerMillion")]
    public double PriceInputPerMillion { get; set; } = 2;

    [JsonPropertyName("priceOutputPerMillion")]
    public double PriceOutputPerMillion { get; set; } = 8;

    // 各数值项的合法区间。设置界面上 Stepper 的 Minimum/Maximum 必须和这里一致，
    // 否则界面允许的值会被下面的校验悄悄改掉，用户会看到"设了没生效"。
    internal const double MinFontSize = 8;
    internal const double MaxFontSize = 48;
    internal const double MaxCornerRadius = 24;
    internal const double MaxGap = 40;
    internal const double MaxOverflowLimit = 60;
    internal const int MinLines = 1;
    internal const int MaxLines_ = 4;

    // 歌词条。最小尺寸是"封面 48 + 两行字"排得下的下限，再小就只能靠省略号了。
    internal const double MinBarWidth = 260;
    internal const double MinBarHeight = 96;
    internal const double MaxBarSide = 4000;

    /// <summary>
    /// 歌词条的高度上限。**故意压得很低**：纵向拉高之后字号、封面、行数都不跟着长，
    /// 多出来的高度就是一片空白 —— 真机上试过 625，用户反馈「纵向放大之后太丑了」。
    /// 所以纵向缩放整个关掉了（<c>LyricBarWindow.HitTestHook</c> 只给左右两条边），
    /// 这个钳制是配套的：它负责把历史上已经拉大的窗口收回来。
    ///
    /// 200 是让"高"那一档（<c>BarLayout.TallHeight</c> = 190，多显示上一句）
    /// 还够得着，同时不至于空出一大片。
    /// </summary>
    internal const double MaxBarHeight = 200;
    internal const double MinBarFontSize = 11;
    internal const double MaxBarFontSize = 40;
    internal const double MaxBarCornerRadius = 32;
    internal const int MaxBarTimelineOffsetMs = 2000;

    /// <summary>internal 是为了让测试能用与 Save/Load **完全同一份**选项做往返验证。</summary>
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static AppSettings Load() => Load(FilePath);

    /// <summary>从指定文件读。测试用它模拟「重启之后」：读回来的那份之后也存回同一个文件。</summary>
    internal static AppSettings Load(string path)
    {
        var store = path == FilePath ? null : path;
        try
        {
            if (!File.Exists(path)) return new AppSettings { StorePath = store };

            var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions)
                         ?? new AppSettings();
            loaded.Normalize();
            loaded.StorePath = store;
            return loaded;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new AppSettings { StorePath = store };
        }
    }

    public void Save()
    {
        try
        {
            var path = StorePath ?? FilePath;
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 配置写不进去不该让程序崩溃，下次再存。
        }
    }

    /// <summary>
    /// 把越界的值夹回合法区间。
    ///
    /// settings.json 是明文的：用户手改、同步工具串改、旧版本写进来的字段都可能越界。
    /// 设置界面上的 Stepper 各自有上下限，但**渲染层是直接读这个对象的** ——
    /// 在用户打开过设置窗口之前，坏值会一路走到画面上。负字号会让 WPF 直接抛异常，
    /// 而那个异常发生在渲染路径上，等于整个功能失灵。
    ///
    /// 所以校验必须放在读盘这一层，而不是界面上。
    /// </summary>
    internal void Normalize()
    {
        // 矩形残缺就连标志一起作废：拿一个半截的矩形去"还原"，等于把窗口从一个
        // 看不见的地方挪到另一个看不见的地方 —— 比不还原更糟，因为用户以为拿回来了。
        if (AppleMusicRect is not null && AppleMusicRect.Length != 4) AppleMusicRect = null;
        if (AppleMusicRect is null) AppleMusicHidden = false;

        FontSize = Clamp(FontSize, MinFontSize, MaxFontSize, 15);
        BackgroundOpacity = Clamp(BackgroundOpacity, 0, 1, 0.28);
        CornerRadius = Clamp(CornerRadius, 0, MaxCornerRadius, 6);
        Gap = Clamp(Gap, 0, MaxGap, 2);
        OverflowLimit = Clamp(OverflowLimit, 0, MaxOverflowLimit, 16);
        MaxLines = (int)Clamp(MaxLines, MinLines, MaxLines_, 2);

        BarWidth = Clamp(BarWidth, MinBarWidth, MaxBarSide, 460);
        BarHeight = Clamp(BarHeight, MinBarHeight, MaxBarHeight, 148);
        BarFontSize = Clamp(BarFontSize, MinBarFontSize, MaxBarFontSize, 17);
        BarCornerRadius = Clamp(BarCornerRadius, 0, MaxBarCornerRadius, 14);
        BarOpacity = Clamp(BarOpacity, 0.3, 1, 1.0);
        BarTimelineOffsetMs = (int)Clamp(
            BarTimelineOffsetMs, -MaxBarTimelineOffsetMs, MaxBarTimelineOffsetMs, 0);

        // 位置刻意**不**在这里钳制：合法范围取决于当前接了哪些显示器，
        // 而那是渲染层才知道的事。这里只把坏值整对作废 ——
        // 半个坐标没有意义，拿它去摆窗口会得到一个横竖只对了一半的位置。
        if (BarLeft is not { } left || BarTop is not { } top
            || !double.IsFinite(left) || !double.IsFinite(top))
        {
            BarLeft = null;
            BarTop = null;
        }

        PriceInputPerMillion = Clamp(PriceInputPerMillion, 0, 10_000, 2);
        PriceOutputPerMillion = Clamp(PriceOutputPerMillion, 0, 10_000, 8);

        if (string.IsNullOrWhiteSpace(TargetLanguage)) TargetLanguage = "简体中文";
        if (string.IsNullOrWhiteSpace(OllamaBaseUrl)) OllamaBaseUrl = "http://localhost:11434";
        if (string.IsNullOrWhiteSpace(DeepSeekBaseUrl)) DeepSeekBaseUrl = "https://api.deepseek.com";
        if (string.IsNullOrWhiteSpace(DeepSeekModel)) DeepSeekModel = DefaultDeepSeekModel;

        OnlineServices ??= [];
        foreach (var (key, service) in OnlineServices.ToArray())
        {
            if (service is null)
            {
                OnlineServices.Remove(key);
                continue;
            }

            service.Model ??= string.Empty;
            service.BaseUrl ??= string.Empty;
            service.ApiKeyProtected ??= string.Empty;
        }

        // 手改成 Ollama 或不认识的名字：那不是在线服务，退回 DeepSeek。
        if (LastOnlineEngine.Service() is null) LastOnlineEngine = TranslationEngine.DeepSeek;

        // settings.json 里写成 null 的字符串会原样反序列化成 null，绕过属性初值。
        // 手改过配置文件、或旧版本没写这些键，都会走到这里。
        // 空串在各处都有明确含义（不绑定 / 用内置模板），null 则会在赋给 TextBox.Text 时直接抛。
        SystemPrompt ??= string.Empty;
        HotkeyToggleOverlay ??= string.Empty;
        HotkeyRetranslate ??= string.Empty;
        HotkeyOpenSettings ??= string.Empty;
        HotkeyToggleBar ??= string.Empty;
        HotkeyLockBar ??= string.Empty;

        // 空着等于没法连：退回默认那个公开的应用 ID，而不是让一个空 ID 去握手、被拒、每分钟重试一次。
        DiscordClientId = DiscordClientId?.Trim() ?? string.Empty;

        // 字体名留空是合法的（渲染层会退回雅黑），但全是空白就规整成空。
        FontFamily = FontFamily?.Trim() ?? string.Empty;
        FontWeight = FontWeight switch
        {
            "Bold" or "SemiBold" or "Medium" or "Normal" => FontWeight,
            _ => "Normal",
        };
    }

    /// <summary>NaN / 无穷大不能靠 Math.Clamp 兜住（它会原样返回 NaN），单独挡掉。</summary>
    private static double Clamp(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    // ---- 在线服务：每家各记各的模型、Key、地址 ----

    /// <summary>此刻用的（或上次用的）那家在线服务。</summary>
    [JsonIgnore]
    public TranslationEngine OnlineEngine => Engine == TranslationEngine.Ollama ? LastOnlineEngine : Engine;

    public string GetOnlineModel(TranslationEngine engine) =>
        engine == TranslationEngine.DeepSeek ? DeepSeekModel : Stored(engine)?.Model ?? string.Empty;

    public void SetOnlineModel(TranslationEngine engine, string model)
    {
        if (engine == TranslationEngine.DeepSeek) DeepSeekModel = model;
        else if (model != GetOnlineModel(engine)) Writable(engine).Model = model;
    }

    /// <summary>接口根地址。自定义那家没填、或者填的不是网址时是空串。</summary>
    public string GetOnlineBaseUrl(TranslationEngine engine)
    {
        if (engine == TranslationEngine.DeepSeek) return DeepSeekBaseUrl;
        if (engine.Service() is not { } service) return string.Empty;
        if (!service.NeedsAddress) return service.BaseUrl;
        return OnlineService.TryNormalizeAddress(Stored(engine)?.BaseUrl, out var address) ? address : string.Empty;
    }

    /// <summary>用户填的原样，给输入框用。</summary>
    public string GetOnlineAddressText(TranslationEngine engine) => Stored(engine)?.BaseUrl ?? string.Empty;

    public void SetOnlineAddress(TranslationEngine engine, string address)
    {
        if (address != GetOnlineAddressText(engine)) Writable(engine).BaseUrl = address;
    }

    public string GetOnlineApiKey(TranslationEngine engine) =>
        Unprotect(engine == TranslationEngine.DeepSeek ? DeepSeekApiKeyProtected : Stored(engine)?.ApiKeyProtected);

    public void SetOnlineApiKey(TranslationEngine engine, string plainKey)
    {
        // 没变就不重新加密：DPAPI 每次的密文都不同，设置页每动一下都会走到这里。
        if (plainKey == GetOnlineApiKey(engine)) return;

        var cipher = Protect(plainKey);
        if (engine == TranslationEngine.DeepSeek) DeepSeekApiKeyProtected = cipher;
        else Writable(engine).ApiKeyProtected = cipher;
    }

    public bool IsOnlineNoticeAcknowledged(TranslationEngine engine) =>
        engine == TranslationEngine.DeepSeek ? DeepSeekNoticeAcknowledged : Stored(engine)?.NoticeAcknowledged == true;

    public void AcknowledgeOnlineNotice(TranslationEngine engine)
    {
        if (engine == TranslationEngine.DeepSeek) DeepSeekNoticeAcknowledged = true;
        else Writable(engine).NoticeAcknowledged = true;
    }

    private OnlineServiceSettings? Stored(TranslationEngine engine) => OnlineServices.GetValueOrDefault(engine.ToString());

    /// <summary>真要写了才建那一条，光是看一眼某家不往配置里添东西。</summary>
    private OnlineServiceSettings Writable(TranslationEngine engine)
    {
        if (OnlineServices.TryGetValue(engine.ToString(), out var existing)) return existing;
        return OnlineServices[engine.ToString()] = new OnlineServiceSettings();
    }

    // ---- API Key 的 DPAPI 加解密 ----

    private static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return string.Empty;

        try
        {
            return Convert.ToBase64String(ProtectedData.Protect(
                Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException)
        {
            return string.Empty;
        }
    }

    private static string Unprotect(string? cipher)
    {
        if (string.IsNullOrEmpty(cipher)) return string.Empty;

        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(
                Convert.FromBase64String(cipher), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return string.Empty;
        }
    }
}
