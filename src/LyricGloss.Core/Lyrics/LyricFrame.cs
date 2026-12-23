using LyricGloss.Core.Interop;

namespace LyricGloss.Core.Lyrics;

/// <summary>
/// 这首歌的时间轴学到了多少行。
///
/// 存在的理由是一句用户反馈：「要一边听一边显示差多少」。
/// 离线歌词唯一的获取方式就是开着歌词页把歌放完（Apple Music 不接受 SMTC 定位，
/// 没有捷径 —— 见 docs/DEVELOPMENT.md），所以"还差多少"是用户判断"能不能关歌词页了"的
/// **唯一**依据。看不见这个数字的时候，"再听一遍"和"已经听完了"是同一种体验。
/// </summary>
/// <param name="Learned">已经观测到起始时刻的行数。</param>
/// <param name="Total">这份歌词一共多少行。0 表示还不知道，此时整个进度无意义。</param>
public readonly record struct TimelineProgress(int Learned, int Total)
{
    public static readonly TimelineProgress None = new(0, 0);

    public bool HasValue => Total > 0;

    public bool IsComplete => Total > 0 && Learned >= Total;
}

/// <summary>这一帧的当前行是从哪来的。</summary>
public enum LyricSourceKind
{
    /// <summary>没有当前行。</summary>
    None,

    /// <summary>实时 UIA 观测 —— 权威来源，走完整的三道校验。</summary>
    Live,

    /// <summary>本机档案 + 播放时间推算。界面上要标记。</summary>
    Archive,
}

/// <summary>
/// 交给展示层的一帧。两种显示形态共用同一个载荷。
///
/// 刻意不带任何几何信息：叠加层的坐标来自快照矩形，歌词条的来自窗口自己，
/// 两者没有共同的坐标系。这里只装"该显示什么"，"显示在哪"各自解决。
/// </summary>
/// <param name="Previous">
/// 上一行的**原文**（不是译文）。空串 = 没有上一行 / 不适用。
///
/// **只能是上一句，绝不能是下一句。** 下一句要按时间轴预测此刻之后会唱什么，
/// 正是 README 第三条硬约束（禁止预测性切换）挡住的东西。上一句是**已经发生过的**
/// 观测结果，回放它不构成任何预测 —— 推算来源（<see cref="LyricSourceKind.Archive"/>）下
/// 也一样成立，因为那一档弯折的只是「当前行是哪一行」，而不是「时间会往哪走」。
/// </param>
/// <param name="IsChorus">
/// **当前这一行**在不在副歌里 —— 这一帧要不要给原文与译文亮那圈红光（已经并进了设置开关）。
///
/// 它是一个标签：优先来自 Apple Music 本机缓存里的段落标注，没有标注时才从这首歌**自己的原文**里推
/// （整首里重复最多的那一段，见 <see cref="ChorusDetector"/> 与 <c>ChorusResolver</c>）。
/// 两种来源都只贴在已经选定的当前行上：不看播放进度、
/// 不决定显示哪一行、不提前亮下一句，所以不构成预测性切换（README 硬约束 3）。
///
/// **只能是值类型。** 这条记录的相等性就是 <c>BarFrameGate</c> 的判重：
/// 往这里加数组或列表，要么每拍都判成「变了」（每拍一次完整排版），
/// 要么内容变了引用没变、判成「没变」。整张副歌表留在控制器里，帧上只带这一个标量。
/// </param>
/// <param name="Ruby">
/// 当前这一句的罗马音（逐词，歌词条「逐词对齐」，设计稿「歌词条 · 罗马音」C）。null = 这首不标
/// （不是日文歌、设置关着、读音还在后台算）；不是 null 时歌词条在原文头上留出一条，英文那几句给的是不带读音的那种。
///
/// 上面那条「只能是值类型」的**唯一例外**：<see cref="RubyLine"/> 自己实现了逐段的值相等，
/// 每一拍从缓存取出来的是同一份、重算出来的也相等，判重照样成立。别照着它往这里加普通的数组或列表。
/// 它和副歌标记一样只贴在已经选定的当前行上，不决定显示哪一行。
/// </param>
/// <param name="Words">
/// 当前这一句的逐字时刻（Apple 本机缓存里逐词计时的 TTML，见 <see cref="LineWordTiming"/>），只在这一句是副歌时给：
/// 歌词条让灯管跟着逐字走（还没唱到的字压暗，唱到的涌到全亮）。null = 不分字（大多数歌是逐行计时的；设置关着；不是副歌）。
/// 与 <see cref="Ruby"/> 同属那条「只能是值类型」的例外：<see cref="LineWordTiming"/> 自己实现了逐个元素的值相等，
/// 每一拍从内存里取出来的是同一份。时刻相对**这一行的起点**，起点由歌词条自己按看到这一行变成当前行的那一刻定 ——
/// 它不决定显示哪一行、什么时候换行。
/// </param>
/// <param name="WordOnsetMs">
/// 实时链路估出来的「Apple Music 开始唱这一句的那一刻」（<c>Stopwatch</c> 毫秒，见 <see cref="LineOnsetModel"/>）；不知道是 NaN。
/// 有它时歌词条的逐字从这一刻算起，而不是从这一句出现在歌词条上的那一刻（像素认出新的一句平均要晚 0.3 秒）。
/// 一句里只算一次、不会变，所以不影响判重；NaN 与 NaN 相等（record 用 <c>double.Equals</c>）。
/// </param>
public sealed record LyricFrame(
    TrackInfo Track,
    string Original,
    string Translation,
    int LineIndex,
    LyricSourceKind Source,
    TimelineConfidence Confidence,
    bool IsPlaying,
    string Notice = "",
    TimelineProgress Progress = default,
    string Previous = "",
    bool IsChorus = false,
    RubyLine? Ruby = null,
    LineWordTiming? Words = null,
    double WordOnsetMs = double.NaN)
{
    public static readonly LyricFrame Idle = new(
        TrackInfo.Unknown, string.Empty, string.Empty, -1,
        LyricSourceKind.None, TimelineConfidence.Unknown, IsPlaying: false);

    public bool HasTrack => !Track.IsEmpty;

    public bool HasLyric => Original.Length > 0 || Translation.Length > 0;

    /// <summary>有没有上一句可显示。</summary>
    public bool HasPrevious => Previous.Length > 0;

    /// <summary>
    /// 没有歌词时给用户看的一句话。
    ///
    /// 空着不是中性的：一个只有歌名、下面一大片留白的卡片，看起来就是"坏了"。
    /// 说清楚是"歌词页没开"还是"这首还没有档案"，用户至少知道下一步该做什么。
    /// 只在**持续**的状态下给 —— 间奏、行与行之间那种转瞬即逝的空档不该弹出一句提示来。
    /// </summary>
    public bool HasNotice => !HasLyric && Notice.Length > 0;

    /// <summary>
    /// 这一行是推算出来的而不是观测到的。
    ///
    /// 界面上必须标出来。整个程序只在这一种情况下弯折「禁止预测性切换」这条硬约束，
    /// 而弯折的前提就是用户看得见自己此刻在看的是推算结果。
    /// </summary>
    public bool IsInferred => Source == LyricSourceKind.Archive;

    /// <summary>
    /// 该不该在界面上显示学习进度。
    ///
    /// 只在**实时**来源时显示：那时候歌词页开着，学习正在发生，数字会动，
    /// 用户看着它就知道还要放多久。离线时数字不会动，说它只是噪音 ——
    /// 那种情况下要说的是"为什么没有词"，那句话在 <see cref="Notice"/> 里。
    /// </summary>
    public bool ShowsProgress => Source == LyricSourceKind.Live && Progress.HasValue;

    public LyricFrame WithoutLyric() =>
        this with
        {
            Original = string.Empty,
            Translation = string.Empty,
            LineIndex = -1,
            Source = LyricSourceKind.None,
            Confidence = TimelineConfidence.Unknown,

            // 连当前行都没有了，"上一句"就无从谈起 —— 留着它等于在一片空白之上
            // 挂一句来路不明的歌词，而且它属于上一份快照。
            Previous = string.Empty,

            // 副歌标记只属于那一行；行都没了还亮着，就是一圈照着空白的红光，
            // 而且那是上一份快照里的结论。
            IsChorus = false,

            // 罗马音同理：只属于那一行。
            Ruby = null,

            // 逐字时刻同理。
            Words = null,
            WordOnsetMs = double.NaN,
        };
}
