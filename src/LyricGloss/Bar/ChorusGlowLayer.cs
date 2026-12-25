using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Rendering;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Image = System.Windows.Controls.Image;
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;
using Size = System.Windows.Size;

namespace LyricGloss.Bar;

/// <summary>
/// 副歌的霓虹灯管（Design 画布「歌词条 · 副歌红光跟着鼓点闪」第三版，选定「B 鼓点涌亮」）的 WPF 这一半：
/// 字的颜色、两份光的缓冲、换行时的交接、贴图位置。式子与数在 <see cref="ChorusNeon"/>，像素活在 <see cref="TextGlowMath"/>。
///
/// <para>
/// **字本身就是灯管。** 原文、罗马音、译文的 Foreground 是这一层自己的三支画刷（不跟标题、按钮共用那支），
/// 每一帧按 <see cref="ChorusNeon.Fill"/> 改颜色：主歌时逐位就是配色给的字色，副歌时混成灯管色。
/// 光分两组贴在字**底下**：灯管光（从笔画往外发，不透明度 on × L）与墙上的漫光（on × W）。
/// 原来那一版（「B 灯丝」）是白字底下垫一圈红光，用户反馈是「像盖上去一层东西一样」。
/// </para>
///
/// <para>
/// **为什么住在 Root 下单独一层、不塞进歌词区。** 粒子消散拍的是歌词区（<c>LyricZone</c>）的快照，
/// 而且裁到它自己的矩形：光塞进去的话，矩形外那一圈光（字左边、译文下方、三区档的右边）换行时
/// 会整块硬切掉，矩形内的光会被拆成红粒子、还会把墨迹左右边界撑宽，扫描的起止与时长全跟着变。
/// 放在 Root 下、不加边距（与 <c>Dissolve</c>、<c>Spectrum</c> 同一个坐标系），由消散层用
/// **同一条扫描线**给新光挂揭示遮罩、给旧光挂擦除遮罩。字的颜色在字上，消散拍到的就是此刻的灯管色。
/// </para>
///
/// <para>
/// **光是预先算好的位图，不是 Effect。** 拍**真的** <c>OriginalText</c> / <c>TranslationText</c>
/// （折行、段落省略号、行高天然一致，不存在副本），取 alpha 做模糊，贴成图；之后只改 Opacity 与画刷颜色。
/// 上一句（<c>PreviousText</c>）与「≈」从来不拍、颜色也不动，永远不发光。
/// </para>
///
/// <para>
/// **不用 WPF 的动画，全部按一个钟现算**（<see cref="Tick"/>）：通电那一下（闪两下再稳）、余温、底鼓上的涌亮
/// 三样要乘在一起，而底鼓是随时来的；拆成几条 WPF 动画就得在它们之间来回同步。现算还能在测试里把钟换成假的、
/// 逐帧量通电那一下 —— 离屏没有渲染循环，WPF 的动画时钟一格都不走。谁来推：窗口那条 30ms 定时器
/// （频谱、动效、滚动共用的那一条，见 <see cref="NeedsFrames"/>），以及每次出帧。
/// </para>
///
/// <para>
/// 换行时的交接（顺序是硬的：先让消散拍旧字的照，再换字，再设进入的那份）：
/// 进入的那份**从外出那份此刻的 on 起步**，再往这一句的目标（副歌 1 / 否则 0）走 ——
/// <list type="bullet">
///   <item>主歌 → 副歌：从 0 起通电（闪两下再亮稳），新字被扫描线揭示时光一起露出来；</item>
///   <item>副歌 → 副歌：已经是 1，原样交接，不会每一句重新通一次电；</item>
///   <item>副歌 → 主歌：**有意的设计**—— 新的主歌那句
///         带着副歌此刻的亮度出来，按余温曲线暗下去；外出那份同步暗、同时被扫描线擦掉，交界处没有台阶。</item>
/// </list>
/// 外出那份**永远不会变亮**：点亮时它原地冻住等着被擦；它的 L / W 也不许超过交接那一刻的值 ——
/// 它装的是上一句的光，底鼓来了让它涌亮就是在已经唱过的那句上重新亮灯。
/// 同一句上状态翻转（设置开关、检测结果晚到）就在当前这份上往目标走。
/// </para>
///
/// <para>
/// **逐字**（Design 画布「歌词条 · 副歌灯管跟着逐字走」，选定的「B 先亮一半，唱到全亮」）：副歌这一句带着
/// Apple 的逐字时刻（<see cref="LineWordTiming"/>）时，还没唱到的字压暗、唱到的字涌到全亮 —— 字的颜色换成按字分色的横向渐变
/// （每个字一种颜色，硬边），原文那三张光的贴图挂上按字的遮罩（柔边：光本来就是糊开的，一刀切下去唱过的字那圈光会被齐齐切断）。
/// 时刻相对**这一行的起点**，起点是这一句出现在歌词条上的那一刻（<see cref="SetWords"/>）；暂停时钟停。
/// 没有逐字时刻、系统关了动画、不是副歌、字还没量好时一律整句一起亮，与原来逐位相同。
/// 光是照**整句**的笔画糊出来的，遮罩是乘在糊好的图上的，与画布上「每个字各带各的光」略有不同：唱过的字那圈光
/// 漫到还没唱的字上面时会被压暗一些，分界处有一段柔边过渡。要逐位一样就得每帧按字重算模糊，6ms 一帧，不值。
/// </para>
/// </summary>
internal sealed class ChorusGlowLayer
{
    /// <summary>
    /// 换行时扫描线两头各多走多远（DIP）。原来按「最宽那层光晕（σ 24）的 2σ」定的；换成灯管之后最宽的是墙上那层
    /// （σ 40），但它铺得很开、很淡：一行 20px 的字糊到 σ 40 时平台只有约 0.2 × 0.28 ≈ 0.056，
    /// 离字端 48 DIP 处再乘 Φ(−1.2) ≈ 0.115，不到两个色阶；σ 20 那层在那里乘 Φ(−2.4) ≈ 0.008，几乎是 0。
    /// 被一下子擦掉看不出来，所以不加长（加长的话两头那两截固定时长里空走得更远）。
    /// </summary>
    public const double Bleed = 48;

    /// <summary>浅色配色上墙上漫光的浓度系数。见 <see cref="SetPalette"/>。</summary>
    internal const double LightWallScale = 0.7;

    private readonly Grid _host;
    private readonly FrameworkElement _root;
    private readonly TextBlock _original;

    /// <summary>
    /// 原文的另一种画法（标罗马音时的「逐词对齐」）。露着的是哪一种就拍哪一种 —— 音也跟着发光，
    /// 它是那一句的一部分；不拍的话光会照着一个已经收起来的 TextBlock，亮在空白里。
    /// 颜色也跟着原文走（同一支画刷）。
    /// </summary>
    private readonly RubyLineView? _originalRuby;
    private readonly TextBlock _translation;
    private readonly Func<double> _cornerRadius;
    private readonly GlowBuffer _a = new();
    private readonly GlowBuffer _b = new();
    private GlowBuffer _current;

    /// <summary>原文（含罗马音）与译文的画刷：这一层独有、每帧改颜色。</summary>
    private readonly SolidColorBrush _originalFill = new(Colors.White);
    private readonly SolidColorBrush _translationFill = new(Colors.White);

    /// <summary>配色给的字色（主歌时字就是这个颜色）。</summary>
    private Rgb _originalRest = Rgb.White;
    private Rgb _translationRest = new(201, 195, 209);
    private bool _dark = true;

    /// <summary>最近的底鼓：起音时刻（<see cref="Clock"/> 的毫秒）与强度。</summary>
    private readonly List<(double AtMs, double Strength)> _kicks = [];
    private readonly List<KickPulse> _pulses = [];

    /// <summary>测试 / 目检用：把 L、W 钉在某个值上（null = 按底鼓现算）。</summary>
    private (double L, double W)? _surgeOverride;

    /// <summary>缩放循环里（第一次真的改尺寸之后）整层藏起来、不重算。见 <see cref="Suspend"/>。</summary>
    private bool _suspended;

    /// <summary>墙上漫光的浓度系数，按配色明暗给。见 <see cref="SetPalette"/>。</summary>
    private double _wallScale = 1;

    private Size _clipSize;
    private double _clipRadius = -1;

    /// <summary>这一句是不是副歌（最近一次 <see cref="CompleteLineChange"/> / <see cref="SetTarget"/> 给的）。逐字只在副歌上。</summary>
    private bool _chorus;

    /// <summary>这一句的逐字时刻（null = 整句一起亮）。</summary>
    private LineWordTiming? _words;

    /// <summary>这一句已经唱了多久：停着时攒下的 + 正在走的那一段从什么时候起（null = 暂停中）。<see cref="Clock"/> 的毫秒。</summary>
    private double _wordBaseMs;

    private double? _wordSinceMs;

    /// <summary>最近一帧说的「在不在放」（SMTC 的，可能晚 10 秒）。</summary>
    private bool _wordPlaying;

    /// <summary>钟是因为 Apple Music 没出声才停的（见 <see cref="HoldForSilence"/>）：又出声了由 <see cref="Tick"/> 接着走。</summary>
    private bool _wordHeld;

    /// <summary>原文每个字画在哪（排版之后量，见 <see cref="WordGeometry"/>）。null = 还没量 / 量不了。</summary>
    private WordGeometry? _wordGeometry;

    /// <summary>每个字唱到了多少（0–1），每帧现算。</summary>
    private double[] _wordFill = [];

    /// <summary>上一次 <see cref="Apply"/> 是不是按字画的（退出时要把画刷换回整句那支、把遮罩摘掉）。</summary>
    private bool _wordMode;

    /// <summary>上一次按字画时的 L（灯管光的遮罩要除以它；行边渐隐变了重挂遮罩时用）。</summary>
    private double _wordL = 1;

    /// <summary>
    /// 按字画时字的那支画刷、原文三张光的遮罩：每份只在字的位置变了时建一次，之后每帧只改色标 ——
    /// 改一支已经挂着的、没冻住的画刷不用重画字（与 <see cref="_originalFill"/> 每帧只改颜色是同一个办法）；
    /// 每帧换一支新画刷的话 TextBlock 要等下一轮排版重画才换得上（离屏测试里换上去的一直是上一支），还每帧分配一堆。
    /// 换一句时整个换新（<see cref="ResetWordBrushes"/>）：外出那份的贴图还挂着旧遮罩，不能跟着新的一句变。
    /// </summary>
    private RowBrushCache _wordText = new();
    private RowBrushCache[] _wordMasks = [new(), new(), new()];

    /// <summary>同上，折成几行的那句的光遮罩（见 <see cref="UpdateRowMask"/>）。</summary>
    private RowMaskCache[] _wordMaskBitmaps = [new(), new(), new()];

    private readonly List<(double X, double V)> _profile = [];
    private readonly List<(double X, double V)> _mapped = [];
    private readonly List<(double X, double V)> _laned = [];
    private readonly List<(double X, double V)> _lanePoints = [];
    private (double X0, double X1, double V)[] _rowBoxes = [];

    /// <summary>
    /// 光的遮罩的柔边半宽（DIP），按那张图的模糊半径定：贴着笔画那两层 σ 0.5 / 1.5，周围那三层 σ 3.5–13，墙上 σ 20–40。
    /// </summary>
    private static double MaskSoftness(GlowPart part) => part switch
    {
        GlowPart.Near => 1.5,
        GlowPart.Far => 6,
        _ => 20,
    };

    public ChorusGlowLayer(
        Grid host, FrameworkElement root, TextBlock original, TextBlock translation, Func<double> cornerRadius,
        RubyLineView? originalRuby = null)
    {
        _host = host;
        _root = root;
        _original = original;
        _originalRuby = originalRuby;
        _translation = translation;
        _cornerRadius = cornerRadius;

        _host.IsHitTestVisible = false;
        _host.Children.Add(_a.Element);
        _host.Children.Add(_b.Element);

        _current = _a;
        _current.Bound = true;
        _b.Element.Visibility = Visibility.Hidden;

        // 字的颜色归这一层管：窗口换配色时不再直接给这三处赋画刷，而是调 SetPalette。
        _original.Foreground = _originalFill;
        if (_originalRuby is not null) _originalRuby.Foreground = _originalFill;
        _translation.Foreground = _translationFill;
        ApplyFill(0, 1);
    }

    /// <summary>
    /// 测试用：强制开 / 关动画（null = 跟系统「动画效果」走）。关着时通电、余温直接落到终点，
    /// 也不跟底鼓涌亮（L = W = 1，画布上 intensity 0 的「只亮着不颤」）。
    /// </summary>
    internal bool? AnimationsOverride { get; set; }

    /// <summary>
    /// 这一层的钟（毫秒）。默认是 <see cref="Stopwatch"/>：与 <c>KickFeed</c> 给的起音时刻同一个时基。
    /// 测试换成手拨的钟。
    /// </summary>
    internal Func<double> Clock { get; set; } = LineOnsetObserver.NowMs;

    /// <summary>测试用：生成位图时的 DPI（null = 跟窗口走）。离屏的窗口没有显示器，DPI 恒为 1。</summary>
    internal double? DpiOverride { get; set; }

    /// <summary>最近一次生成位图花了多久（毫秒）、原文快照多大（像素）。测试与日志用。</summary>
    internal double LastGenerationMs { get; private set; }

    internal (int Width, int Height) LastGenerationPixels { get; private set; }

    /// <summary>当前这份（贴着正在显示的那一句）此刻两组光的不透明度。测试用。</summary>
    internal (double Tube, double Wall) CurrentLevels => (_current.Tube.Opacity, _current.Wall.Opacity);

    /// <summary>当前这份此刻的 on。测试用。</summary>
    internal double CurrentOn => _current.On(Clock());

    /// <summary>当前这份正往哪走（1 通电 / 0 熄灭 / null 冻住）。测试用。</summary>
    internal double? CurrentTarget => _current.Target;

    /// <summary>外出那份（上一句）两组光的不透明度与可见性。测试用。</summary>
    internal (double Tube, double Wall, bool Visible) OutgoingState =>
        (Other.Tube.Opacity, Other.Wall.Opacity, Other.Element.Visibility == Visibility.Visible);

    /// <summary>外出那份正往哪走（null = 原地冻住等扫描线擦掉）。测试用。</summary>
    internal double? OutgoingTarget => Other.Target;

    /// <summary>原文 / 译文此刻的颜色。测试用。</summary>
    internal Color OriginalFill => _originalFill.Color;

    internal Color TranslationFill => _translationFill.Color;

    /// <summary>原文 / 译文用的那两支画刷（窗口与测试要认它们）。</summary>
    internal SolidColorBrush OriginalBrush => _originalFill;

    internal SolidColorBrush TranslationBrush => _translationFill;

    /// <summary>当前这份的元素（揭示遮罩挂在它上面）。测试用。</summary>
    internal UIElement CurrentElement => _current.Element;

    internal UIElement OutgoingElement => Other.Element;

    /// <summary>一共开始过几段通电 / 熄灭（真的要走的那种，原地不动的不算）。测试用：同一帧重复 Render 不许重新开始。</summary>
    internal int TransitionStarts { get; private set; }

    /// <summary>当前这份某一张贴图在 Root 坐标里的矩形（没有图时 null）。测试用。</summary>
    internal Rect? ImageBounds(bool original, GlowPart part)
    {
        var image = _current.Image(original, part);
        if (image.Source is null || image.RenderTransform is not TranslateTransform move) return null;
        return new Rect(move.X, move.Y, image.Width, image.Height);
    }

    /// <summary>当前这份某一张贴图挂着的遮罩（字在滚时收住行边用的，见 <see cref="ClipToLane"/>）。测试用。</summary>
    internal System.Windows.Media.Brush? ImageMask(bool original, GlowPart part) => _current.Image(original, part).OpacityMask;

    /// <summary>重拍重算过几次。测试用：字在滚的时候光只平移，一次都不该重算。</summary>
    internal int GenerationCount { get; private set; }

    /// <summary>当前这份 / 外出那份墙上那张原文（或译文）贴图的 Opacity（浅色配色压一档）。测试用。</summary>
    internal double WallImageOpacity(bool current, bool original = true) => (current ? _current : Other).Image(original, GlowPart.Wall).Opacity;

    /// <summary>此刻是不是按字画的（副歌、有逐字时刻、字已经量好、没关动画）。测试用。</summary>
    internal bool WordMode => _wordMode;

    /// <summary>此刻每个字唱到了多少。测试用。</summary>
    internal IReadOnlyList<double> WordFill => _wordFill;

    /// <summary>这一句已经唱了多久（毫秒）。测试用。</summary>
    internal double WordElapsedMs => WordElapsed(Clock());

    /// <summary>量好的字的位置。测试用。</summary>
    internal WordGeometry? WordGeometryForTest => _wordGeometry;

    /// <summary>当前这份原文那张贴图的遮罩上，<paramref name="x"/>（字的本地 DIP）处的不透明度。测试用。</summary>
    internal double? MaskAlphaAt(GlowPart part, double x)
    {
        var image = _current.Image(true, part);
        var bitmap = _current.Bitmap(true, part);
        if (image.OpacityMask is not LinearGradientBrush brush) return image.OpacityMask is null ? 1 : null;
        var local = x - bitmap.Left;
        return SampleAlpha(brush, local);
    }

    /// <summary>
    /// 折成几行时，当前这份原文那张贴图的遮罩上 (<paramref name="x"/>, <paramref name="y"/>)（字的本地 DIP）处的不透明度，
    /// 按渲染时的双线性算。遮罩不是那张位图（单行、没按字画、或者还是按行切条的那种）时 null。测试用。
    /// </summary>
    internal double? MaskAlphaAt(GlowPart part, double x, double y)
    {
        var image = _current.Image(true, part);
        var bitmap = _current.Bitmap(true, part);
        var cache = _wordMaskBitmaps[(int)part];
        if (cache.Brush is null || !ReferenceEquals(image.OpacityMask, cache.Brush)) return null;
        return cache.SampleAt(x - bitmap.Left, y - bitmap.Top);
    }

    /// <summary>当前这份原文贴图挂的遮罩是哪一种。测试用。</summary>
    internal System.Windows.Media.Brush? OriginalMask(GlowPart part) => _current.Image(true, part).OpacityMask;

    /// <summary>当前这份原文 / 译文的贴图有没有内容。测试用。</summary>
    internal bool HasContent => _current.OriginalNear.Source is not null || _current.TranslationNear.Source is not null;

    /// <summary>
    /// 测试 / 目检用：把当前这份钉在某个 on 上、把 L / W 钉在某个值上（离屏没有渲染循环，拍不到中间帧）。
    /// 传 null 的 L / W 放开，回到按底鼓现算。
    /// </summary>
    internal void PinForTest(double on, double? l = null, double? w = null)
    {
        var now = Clock();
        _current.Target = null;
        _current.From = on;
        _current.StartMs = now;
        _surgeOverride = l is { } pinL && w is { } pinW ? (pinL, pinW) : null;
        Apply(now);
    }

    private GlowBuffer Other => ReferenceEquals(_current, _a) ? _b : _a;

    private bool Animations => AnimationsOverride ?? SystemParameters.ClientAreaAnimation;

    // ==================== 换行 ====================

    /// <summary>
    /// 换行第一步，**在 <c>Dissolve.Start</c> 之前**调：这一次谁被揭示（进入）、谁被擦除（外出），
    /// 以及扫描线要不要外扩（新旧两句只要有一句带光就外扩）。不改任何状态。
    /// </summary>
    public (UIElement Incoming, UIElement Outgoing, double Bleed) PrepareLineChange(bool on)
    {
        var outgoing = _current;
        var incoming = Other;
        var lit = outgoing.Element.Visibility == Visibility.Visible && outgoing.On(Clock()) > 0.001;
        return (incoming.Element, outgoing.Element, on || lit ? Bleed : 0);
    }

    /// <summary>
    /// 换行第二步，**在换字之后**调。
    /// </summary>
    /// <param name="on">新的这一句要不要亮。</param>
    /// <param name="dissolveRunning">
    /// 消散真的播起来了没有。没播（第一句、系统关了动画、缩放中、旧句是空的）就没有扫描线来擦旧光，
    /// 旧光当场撤掉。
    /// </param>
    public void CompleteLineChange(bool on, bool dissolveRunning)
    {
        var now = Clock();
        var outgoing = _current;
        var incoming = Other;

        // 外出那份此刻的 on（通电 / 余温走到一半取的就是此刻的值）。它藏着的话就当是暗的。
        var visible = outgoing.Element.Visibility == Visibility.Visible;
        var level = visible ? outgoing.On(now) : 0;
        var (l, w) = Surge(now);

        // 副歌 → 副歌而外出那份的通电还没走完（主歌换到副歌之后不到 290ms 又换了一句：译文晚到算一次换行、
        // 极短的一句、推算 250ms 一拍刚好跨过去）：进入那份**接着同一段走**（同一个起点、同一个时刻）。
        // 不接的话它从此刻的亮度（可能正是 90ms 那个谷底 0.1）再走一遍关键帧，闪两下变成闪三四下，
        // 与「副歌 → 副歌原样交接、不会每一句重新通一次电」对不上。交界处两边的 on 相同，没有台阶。
        // 代码审查查出来的（改之前是 WPF 的单调缓动，从中途重起只是速度顿一下；换成闪两下的关键帧之后才看得出来）。
        (double From, double StartMs)? carry = on && visible && outgoing.Target == 1.0 && !outgoing.Settled(now)
            ? (outgoing.From, outgoing.StartMs)
            : null;

        outgoing.Bound = false;
        if (!dissolveRunning)
        {
            outgoing.Element.OpacityMask = null;
            outgoing.Element.Visibility = Visibility.Hidden;
            outgoing.Settle(0);
        }
        else
        {
            // 永远不变亮：L / W 封顶在交接这一刻；on 冻住（新的一句要亮）或同步熄（新的一句是主歌）。
            outgoing.LCap = Math.Min(outgoing.LCap, l);
            outgoing.WCap = Math.Min(outgoing.WCap, w);
            outgoing.Target = null;
            outgoing.From = level;
            outgoing.StartMs = now;
            if (!on) Go(outgoing, 0, now, count: false);
        }

        incoming.Clear();
        incoming.Element.Visibility = Visibility.Visible;
        incoming.Bound = true;
        incoming.NeedsContent = on || level > 0.001;
        incoming.Target = null;
        incoming.From = level;
        incoming.StartMs = now;

        _current = incoming;
        _chorus = on;

        // 换了一句：原来那句的字的位置作废，等这一句排完版再量（量好之前整句一起亮 —— 这时 on 刚从 0 起步，看不出来）。
        _wordGeometry = null;
        ResetWordBrushes();
        Go(incoming, on ? 1 : 0, now, count: carry is null);
        if (carry is { } c)
        {
            incoming.From = c.From;
            incoming.StartMs = c.StartMs;
        }

        Apply(now);
    }

    /// <summary>
    /// 同一句上的目标（副歌 1 / 否则 0）。每次 Render 都调，**幂等**：目标没变不会重新开始 ——
    /// 重新开始的话每一拍都从头通一次电，副歌里会一直闪。
    /// </summary>
    public void SetTarget(bool on)
    {
        var now = Clock();
        _chorus = on;
        Go(_current, on ? 1 : 0, now);
        Apply(now);
    }

    // ==================== 逐字 ====================

    /// <summary>
    /// 每次出帧调（在换字之后、<see cref="CompleteLineChange"/> / <see cref="SetTarget"/> 之前）：这一句的逐字时刻、
    /// 要不要从头计时（换了一句才从头：原文变了或行号变了 —— 译文晚到一拍不算）、此刻在不在放。
    /// 「这一句的起点」原来就是它出现在歌词条上的这一刻；实时链路估得出 Apple Music 换句的那一刻时（<paramref name="onsetMs"/>）从那一刻算 ——
    /// 像素认出新的一句平均要晚约 290ms，逐字就一直慢这么一截（2026-12-06）。那一刻一定不晚于真实换句（见 <c>LineOnsetModel</c>），
    /// 所以照样只会比 Apple Music 晚、不会抢先。
    /// </summary>
    /// <param name="onsetMs">Apple Music 开始唱这一句的那一刻（<see cref="Clock"/> 的毫秒）；不知道是 NaN。只在从头计时、在放时用。</param>
    public void SetWords(LineWordTiming? words, bool restart, bool playing, double onsetMs = double.NaN)
    {
        var now = Clock();
        _wordPlaying = playing;

        // 从头计时不清字的位置：原文变了的话 CompleteLineChange 本来就清、换字也会引出排版；原文没变（相邻两句一模一样、
        // 只是行号变了）的话位置照样对 —— 清了的话，逐字时刻也相同时下面提前返回、没人要排版，这一句会整句亮到有人碰巧排一次版
        // （代码审查查出来的；默认设置下频谱 / 动效每拍都排版，只差一拍，两样都关着时整句提前亮满）。
        if (restart)
        {
            _wordBaseMs = 0;
            _wordSinceMs = null;
            _wordHeld = false;
        }

        if (!playing)
        {
            PauseWords(now);
            _wordHeld = false;
        }
        else if (_wordSinceMs is null)
        {
            _wordSinceMs = now;
        }

        // 这一句其实早就开始了：已经唱过的那一截算进基数。夹一个上限，万一时基出错（不该发生）最多整句提前满一点，不会一直错下去。
        if (restart && playing && double.IsFinite(onsetMs)) _wordBaseMs = Math.Clamp(now - onsetMs, 0, MaxOnsetAgeMs);

        HoldForSilence(now);

        if (Equals(words, _words)) return;

        _words = words;
        _wordGeometry = null;

        // 时刻晚到（后台刚读完缓存）：字一个没变，不会有排版，自己要一轮（只重排这一层），好去量字的位置。
        if (words is not null) _host.InvalidateArrange();
    }

    /// <summary>
    /// 歌词条藏起来了（「暂停时自动隐藏」、点了「×」、关了「显示译文」）：逐字的钟停在此刻。
    ///
    /// 能停表的只有出帧时带来的 IsPlaying，而藏着的时候帧不画（<c>BarFrameGate</c>）—— 开着「暂停时自动隐藏」时，
    /// 暂停那一帧恰恰就是藏起来的那一帧，窗口永远看不到 IsPlaying = false：钟一直走，继续放时整段暂停都算成「已经唱了」，
    /// 那一句提前亮满（代码审查查出来的）。藏着的时候干脆不走：重新露出来时第一帧照常交 IsPlaying，在放就接着走。
    /// 藏着而 Apple Music 照样在放（点了「×」）的话钟会落后 —— 那是滞后的一侧，不抢跑。
    /// </summary>
    public void PauseWords()
    {
        PauseWords(Clock());

        // 藏着的时候不许因为「又出声了」接着走（见 HoldForSilence）：要等露出来的第一帧交 IsPlaying。
        _wordHeld = false;
    }

    private void PauseWords(double now)
    {
        if (_wordSinceMs is not { } since) return;
        _wordBaseMs += Math.Max(0, now - since);
        _wordSinceMs = null;
    }

    /// <summary>
    /// Apple Music 出声的那个进程此刻已经连续静了多久（毫秒；-1 = 在出声，或者不知道：没在按进程捕获、捕获没开）。
    /// 控制器接上环回捕获时给（<c>LoopbackHub.AppleMusicSilentForMs</c>）。见 <see cref="HoldForSilence"/>。
    /// </summary>
    public Func<long>? AudioSilentForMs { get; set; }

    /// <summary>静了这么久才算「Apple Music 停了」。往回扣，所以它只决定字最多多走多少（见 <see cref="HoldForSilence"/>）。</summary>
    internal const long SilenceHoldMs = 200;

    /// <summary>
    /// 逐字最多往回补这么多（见 <see cref="SetWords"/> 的 onsetMs）。正常是认出新的一句那一拍的滞后加出帧，实测 124–464ms；
    /// 歌词条藏着时换了句、露出来才画的那一帧会更久，补少了只是晚（滞后那一侧）。
    /// </summary>
    internal const double MaxOnsetAgeMs = 1_500;

    /// <summary>
    /// 帧上说在放、Apple Music 却已经不出声了：钟停在它开始静的那一刻（往回扣），出声了再接着走。
    ///
    /// 停表本来只靠帧上的 IsPlaying，而**从 Apple Music 外面暂停**（系统媒体浮窗、媒体键、耳机按键）时它当场停，
    /// SMTC 却要晚约 10 秒才报（见 docs/DEVELOPMENT.md「SMTC 的 PlaybackInfoChanged 靠不住」；<c>PlaybackExpectation</c> 只管得了歌词条自己那颗播放键）。
    /// 这 10 秒里钟照走，一句副歌整句提前亮满；SMTC 最后报暂停时不判跳转、多走的那段扣不回来，之后在 Apple Music 里继续放，
    /// 它从停下的那个字接着填，歌词条这一句早亮完了 —— 抢跑（代码审查查出来的）。
    ///
    /// 按进程捕获对准的进程不出声时给的是**真正的 0**（见 <c>LoopbackCapture.HasSound</c>），停了就看得见。用的是捕获本来就在算的
    /// 「这一批是不是全 0」（原来只拿来记日志、决定换不换捕获对象），不读别的。读系统混音（按进程捕获起不来）时不知道 → 不停，照旧。
    /// 误判只会往滞后那一侧偏：歌里真有一段数字静音、用户在音量合成器里把 Apple Music 静音了，字停在那儿，换下一句再从头。
    /// </summary>
    private void HoldForSilence(double now)
    {
        if (!_wordPlaying) return;

        var silent = AudioSilentForMs?.Invoke() ?? -1;
        if (silent >= SilenceHoldMs)
        {
            if (_wordSinceMs is null) return;

            // 往回扣到开始静的那一刻（这一句在那之后才开始计时的话什么都不扣）。
            PauseWords(now - silent);
            _wordHeld = true;
            return;
        }

        if (!_wordHeld) return;

        _wordHeld = false;
        _wordSinceMs ??= now;
    }

    /// <summary>
    /// Apple Music 里跳过一次（拖进度条、点歌词页上的一句、媒体键）：这一句从头计时。
    ///
    /// 换了一句的话出帧时本来就从头（<see cref="SetWords"/>）；麻烦的是**跳完还在同一句**（点正在唱的那一句再听一遍、
    /// 在这一句里往回拖几秒）—— 原文、行号都没变，帧被判重、根本不画，钟接着按跳之前的进度走，跑在 Apple Music 前面。
    /// 从这一句开头重新算：往回跳是对的或稍晚（前提是清零那一刻 Apple Music 已经跳过去了，见 <paramref name="leadInMs"/>），
    /// 往前跳是晚 —— 都在滞后那一侧（硬约束 3）。不知道跳到这一句的哪儿：
    /// 那要把 SMTC 的位置与 TTML 的时刻对到同一个时基上，两者之间的常量还没量清（见 docs/DEVELOPMENT.md「时基不一致」）。
    /// 停着的就停着（基数清零，继续放时从这一句开头走）。
    /// </summary>
    /// <param name="leadInMs">
    /// 再多等多久才开始填（基数记成负的）。点歌词面板那条路要它：鼠标钩子先于 Apple Music 收到抬起，
    /// 清零那一刻 Apple Music 还没跳过去，不留余量的话这一句剩下的时间里一直比它早一个「点击 → 定位」的延迟（代码审查查出来的）。
    /// SMTC 报的跳转是跳完之后才来的，本来就晚，传 0。
    /// </param>
    public void RestartWords(double leadInMs = 0)
    {
        var now = Clock();
        _wordBaseMs = -Math.Max(0, leadInMs);
        if (_wordSinceMs is not null) _wordSinceMs = now;

        // 整句已经唱完、退回了整句那支画刷的话，这一下要回到按字画。
        Apply(now);
    }

    private double WordElapsed(double now) => _wordBaseMs + (_wordSinceMs is { } since ? Math.Max(0, now - since) : 0);

    /// <summary>逐字这一路此刻该不该开着（不看字量没量好）。</summary>
    private bool WordsWanted => _words is not null && _chorus && Animations;

    /// <summary>还在逐字往前走（在放、还没唱完）：要帧。</summary>
    private bool WordsRunning(double now) =>
        WordsWanted && _wordSinceMs is not null && WordElapsed(now) < _words!.EndMs;

    /// <summary>帧上说在放、因为 Apple Music 没出声而停着、这一句还没唱完（见 <see cref="HoldForSilence"/>）。</summary>
    private bool WordsHeldBySilence(double now) =>
        _wordHeld && _wordPlaying && WordsWanted && WordElapsed(now) < _words!.EndMs;

    /// <summary>
    /// 排版之后：字的位置变了（换了字、换了画法、尺寸变了）就重量。便宜：先比键。
    /// </summary>
    private void MeasureWords()
    {
        if (_words is not { } words || !_chorus)
        {
            return;
        }

        var source = OriginalSource();
        var key = source is RubyLineView ruby
            ? (object)(ruby, ruby.Line, ruby.ActualWidth, ruby.ActualHeight, ruby.BaseSize, words)
            : (_original, _original.Text, _original.ActualWidth, _original.ActualHeight, _original.FontSize, words);
        if (_wordGeometry is { } known && Equals(known.Key, key)) return;

        _wordGeometry = WordGeometry.Measure(source, words, key);
    }

    /// <summary>
    /// 按字画：字的颜色、原文三张光的遮罩。不该按字画的时候把画刷换回整句那支（颜色 <see cref="ApplyFill"/> 已经改好）、摘掉遮罩。
    /// </summary>
    private void ApplyWords(double now, double on, double l)
    {
        var geometry = _wordGeometry;
        if (!WordsWanted || geometry is null || _words is not { } words || geometry.ElementCount != words.ElementCount)
        {
            if (_wordMode) ExitWordMode();
            return;
        }

        if (_wordFill.Length != words.ElementCount) _wordFill = new double[words.ElementCount];
        _wordL = l;
        var elapsed = WordElapsed(now);
        for (var e = 0; e < _wordFill.Length; e++) _wordFill[e] = words.Fill(e, elapsed);

        // 整句唱完：每个字都是 1，按字画与整句画逐位相同（ChorusNeon.WordL(l, 1) = l，两种遮罩都是 1）。
        // 退回整句那支画刷，之后的底鼓涌亮就不用每帧重建渐变。
        if (elapsed >= words.EndMs)
        {
            if (_wordMode) ExitWordMode();
            return;
        }

        // 字：每个字一种颜色，硬边。
        var rest = _originalRest;
        var dark = _dark;
        var brush = UpdateRowBrush(_wordText, geometry, 0, 0, 0, Inflate(geometry), f =>
        {
            var rgb = ChorusNeon.WordFill(rest, l, on, f, dark);
            return Color.FromRgb(rgb.R, rgb.G, rgb.B);
        }, mapAlpha: null, lane: null);

        var source = OriginalSource();
        if (source is RubyLineView rubyView)
        {
            if (!ReferenceEquals(rubyView.Foreground, brush)) rubyView.Foreground = brush;
        }
        else if (!ReferenceEquals(_original.Foreground, brush))
        {
            _original.Foreground = brush;
        }

        // 另一种画法露出来过的话把它换回整句那支（它此刻藏着，下次露出来时按那时的状态再画）。
        if (source is RubyLineView && !ReferenceEquals(_original.Foreground, _originalFill)) _original.Foreground = _originalFill;
        if (source is TextBlock && _originalRuby is { } ruby && !ReferenceEquals(ruby.Foreground, _originalFill)) ruby.Foreground = _originalFill;

        _wordMode = true;

        // 缩放中光藏着、贴图还是拖之前的（对不上新的折行），遮罩算了也白算：折了几行的那种每次折行变了要重建三张位图
        // （宽窗口上墙上那张能过 85 KB 进大对象堆）。Resume 之后重拍重算，Place 那里按那时的状态把遮罩挂上。字的颜色照样跟着走。
        if (_suspended) return;
        foreach (var part in Parts) SetMask(_current, original: true, part);
    }

    private void ExitWordMode()
    {
        _wordMode = false;
        if (!ReferenceEquals(_original.Foreground, _originalFill)) _original.Foreground = _originalFill;
        if (_originalRuby is { } ruby && !ReferenceEquals(ruby.Foreground, _originalFill)) ruby.Foreground = _originalFill;
        foreach (var part in Parts) SetMask(_current, original: true, part);
    }

    /// <summary>字的画刷画多大一块（字之外多留一圈：渐变画刷 Pad 不怕越界，但多行那种是 DrawingBrush，越界就没颜色了）。</summary>
    private Rect Inflate(WordGeometry geometry)
    {
        var source = OriginalSource();
        var width = Math.Max(source.ActualWidth, geometry.Rows.Max(r => r.Boxes.Length == 0 ? 0 : r.Boxes[^1].X1));
        var height = Math.Max(source.ActualHeight, geometry.Rows[^1].Bottom);
        var rect = new Rect(0, 0, Math.Max(1, width), Math.Max(1, height));
        rect.Inflate(64, 64);
        return rect;
    }

    /// <summary>
    /// 按行拼一支横向渐变：一行 = 一支 <see cref="LinearGradientBrush"/>；好几行 = 每行一条的 <see cref="DrawingBrush"/>
    /// （折成两行的长句：一支横向渐变管不了「第一行唱完、第二行刚开始」）。
    /// <paramref name="dx"/> / <paramref name="dy"/>：从字的坐标换到画这支画刷的元素的坐标（光的贴图比字往外多出一圈）。
    /// 结构（几行、每行的条带）只在键变了时重建，之后每帧只改色标；返回的那支一直是同一个对象。
    /// </summary>
    private System.Windows.Media.Brush UpdateRowBrush(
        RowBrushCache cache, WordGeometry geometry, double half, double dx, double dy, Rect bounds, Func<double, Color> color,
        Func<double, double>? mapAlpha, IReadOnlyList<(double X, double V)>? lane)
    {
        var key = (geometry, half, dx, dy, bounds);
        if (cache.Brush is null || !Equals(cache.Key, key))
        {
            cache.Key = key;
            cache.Rows = new LinearGradientBrush[geometry.Rows.Count];
            for (var r = 0; r < cache.Rows.Length; r++)
            {
                cache.Rows[r] = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute };
            }

            if (geometry.Rows.Count == 1)
            {
                cache.Brush = cache.Rows[0];
            }
            else
            {
                var group = new DrawingGroup();
                for (var r = 0; r < geometry.Rows.Count; r++)
                {
                    var row = geometry.Rows[r];
                    var top = r == 0 ? bounds.Top : ((geometry.Rows[r - 1].Bottom + row.Top) / 2) + dy;
                    var bottom = r == geometry.Rows.Count - 1 ? bounds.Bottom : ((row.Bottom + geometry.Rows[r + 1].Top) / 2) + dy;
                    if (!(bottom > top)) continue;
                    group.Children.Add(new GeometryDrawing(
                        cache.Rows[r], null, new RectangleGeometry(new Rect(bounds.Left, top, bounds.Width, bottom - top))));
                }

                cache.Brush = new DrawingBrush(group)
                {
                    ViewboxUnits = BrushMappingMode.Absolute,
                    Viewbox = bounds,
                    ViewportUnits = BrushMappingMode.Absolute,
                    Viewport = bounds,
                    Stretch = Stretch.Fill,
                    TileMode = TileMode.None,
                };
            }
        }

        for (var r = 0; r < cache.Rows.Length; r++)
        {
            // 字在滚只会是单行（放得下才折行），行边的渐隐只乘在单行上。
            var points = RowPoints(geometry.Rows[r], half, dx, mapAlpha, cache.Rows.Length == 1 ? lane : null);
            SetStops(cache.Rows[r], points, color);
        }

        return cache.Brush;
    }

    /// <summary>
    /// 把折点写进一支横向渐变（Absolute，按目标元素的本地 DIP）。色标个数没变就逐个改（只改变了的），变了才换一份 ——
    /// 同一句、同一份位置，每帧只有值在变。没有折点 = 全亮，一个折点 = 纯色。
    /// </summary>
    private static void SetStops(LinearGradientBrush brush, List<(double X, double V)> points, Func<double, Color> color)
    {
        var count = Math.Max(1, points.Count);
        var x0 = points.Count > 0 ? points[0].X : 0;
        var span = points.Count > 1 ? points[^1].X - x0 : 0;
        if (!(span > 1e-6)) span = 1e-3;

        var start = new Point(x0, 0);
        var end = new Point(x0 + span, 0);
        if (brush.StartPoint != start) brush.StartPoint = start;
        if (brush.EndPoint != end) brush.EndPoint = end;

        var stops = brush.GradientStops;
        if (stops.Count != count)
        {
            var fresh = new GradientStopCollection(count);
            for (var i = 0; i < count; i++) fresh.Add(new GradientStop());
            brush.GradientStops = fresh;
            stops = fresh;
        }

        for (var i = 0; i < count; i++)
        {
            var (x, v) = points.Count > 0 ? points[i] : (x0, 1);
            var c = color(v);
            var offset = Math.Clamp((x - x0) / span, 0, 1);
            var stop = stops[i];
            if (stop.Color != c) stop.Color = c;
            if (stop.Offset != offset) stop.Offset = offset;
        }
    }

    /// <summary>换一句、退出按字画：字的那支与三张遮罩都换新（旧的那几支可能还挂在外出那份的贴图上）。</summary>
    private void ResetWordBrushes()
    {
        _wordText = new RowBrushCache();
        _wordMasks = [new(), new(), new()];
        _wordMaskBitmaps = [new(), new(), new()];
    }

    /// <summary>一支逐帧改色标的画刷与它的结构（见 <see cref="UpdateRowBrush"/>）。</summary>
    private sealed class RowBrushCache
    {
        public object? Key;

        public System.Windows.Media.Brush? Brush;

        public LinearGradientBrush[] Rows = [];
    }

    /// <summary>一行的折点（已经换到目标坐标、映射成目标值、乘过行边的渐隐）。返回的是共用的列表，用完即弃。</summary>
    private List<(double X, double V)> RowPoints(
        WordRow row, double half, double dx, Func<double, double>? mapAlpha, IReadOnlyList<(double X, double V)>? lane)
    {
        if (_rowBoxes.Length < row.Elements.Length) _rowBoxes = new (double, double, double)[row.Elements.Length];
        for (var i = 0; i < row.Elements.Length; i++)
        {
            _rowBoxes[i] = (row.Boxes[i].X0 + dx, row.Boxes[i].X1 + dx, _wordFill[row.Elements[i]]);
        }

        WordFillProfile.Build(_rowBoxes.AsSpan(0, row.Elements.Length), half, _profile);
        if (mapAlpha is null) return _profile;

        _mapped.Clear();
        foreach (var (x, f) in _profile) _mapped.Add((x, mapAlpha(f)));
        if (lane is null || lane.Count == 0) return _mapped;

        WordFillProfile.Multiply(_mapped, lane, _laned);
        return _laned;
    }

    /// <summary>横向渐变在 <paramref name="x"/>（元素本地 DIP）处的 alpha（0–1）。测试用。</summary>
    private static double SampleAlpha(LinearGradientBrush brush, double x)
    {
        var x0 = brush.StartPoint.X;
        var span = brush.EndPoint.X - x0;
        var offset = span > 0 ? (x - x0) / span : 0;
        var stops = brush.GradientStops;
        if (stops.Count == 0) return 1;
        if (offset <= stops[0].Offset) return stops[0].Color.A / 255.0;
        for (var i = 1; i < stops.Count; i++)
        {
            if (offset > stops[i].Offset) continue;
            var a = stops[i - 1];
            var b = stops[i];
            var t = b.Offset > a.Offset ? (offset - a.Offset) / (b.Offset - a.Offset) : 1;
            return (a.Color.A + ((b.Color.A - a.Color.A) * t)) / 255.0;
        }

        return stops[^1].Color.A / 255.0;
    }

    /// <summary>
    /// 从此刻的 on 起往 <paramref name="target"/> 走。往亮走是通电（<see cref="ChorusNeon.IgniteAt"/>），
    /// 往暗走是余温（<see cref="ChorusNeon.AfterglowAt"/>）；关了动画直接落到终点。
    /// </summary>
    private void Go(GlowBuffer buffer, double target, double now, bool count = true)
    {
        if (buffer.Target == target) return;

        var from = buffer.On(now);
        buffer.Target = target;
        buffer.From = from;
        buffer.StartMs = now;
        buffer.Instant = !Animations;
        if (count && !buffer.Instant && Math.Abs(from - target) > 0.001) TransitionStarts++;

        // 要亮了而图还没有：同一句上翻转（设置开关、检测结果晚到）时文字一个字没变，
        // 不会有排版，也就等不来 LayoutUpdated —— 自己要一轮（只重排这一层，很便宜）。
        if (target > 0)
        {
            buffer.NeedsContent = true;
            if (buffer.Key is null) _host.InvalidateArrange();
        }
    }

    // ==================== 每一帧 ====================

    /// <summary>
    /// 认出一下底鼓。<paramref name="atMs"/> 是起音时刻（<see cref="Clock"/> 的毫秒，可以比此刻早），
    /// <paramref name="strength"/> 0–1。只记下来，下一次 <see cref="Tick"/> 才算。
    /// </summary>
    public void AddKick(double atMs, double strength)
    {
        if (!double.IsFinite(atMs) || !double.IsFinite(strength) || strength <= 0) return;

        _kicks.Add((atMs, Math.Min(1, strength)));

        // 防一手：UI 线程被拖住很久之后一次来一大串（KickFeed 自己最多留 16 下）。
        if (_kicks.Count > 32) _kicks.RemoveRange(0, _kicks.Count - 32);
    }

    /// <summary>按此刻的钟把字的颜色、两组光的不透明度算一遍。便宜（两份缓冲、几次比较），每一帧都可以调。</summary>
    public void Tick()
    {
        var now = Clock();

        // Apple Music 停没停出声：出帧时也看，但实时那边停着不动时帧被判重、根本不出（见 HoldForSilence）。
        HoldForSilence(now);
        Apply(now);
    }

    /// <summary>
    /// 还要不要帧：通电 / 余温还没走完，或者灯亮着而最近一下底鼓的涌亮还没落完。窗口那条 30ms 定时器靠它决定停不停 ——
    /// 灯稳稳亮着、没有底鼓时一帧都不要（分层窗口每一帧都要整张交给 UpdateLayeredWindow）。
    /// </summary>
    public bool NeedsFrames
    {
        get
        {
            var now = Clock();
            var lit = false;
            foreach (var buffer in Buffers)
            {
                if (buffer.Element.Visibility != Visibility.Visible) continue;
                if (!buffer.Settled(now)) return true;
                lit |= buffer.On(now) > 0.001;
            }

            // 逐字还在往前走：每一帧都有字在变亮。因为 Apple Music 没出声停着的也要帧：靠 Tick 看它什么时候又出声
            // （帧上一直说在放，不会有一帧来叫醒它）。SMTC 晚到的那一下暂停一报，帧上的 IsPlaying 就把它清掉。
            if (WordsRunning(now) || WordsHeldBySilence(now)) return true;

            if (!lit || !Animations || _surgeOverride is not null) return false;
            foreach (var (atMs, _) in _kicks)
            {
                if (now - atMs < ChorusNeon.KickLifeMs) return true;
            }

            return false;
        }
    }

    private IEnumerable<GlowBuffer> Buffers
    {
        get
        {
            yield return _a;
            yield return _b;
        }
    }

    private void Apply(double now)
    {
        var (l, w) = Surge(now);
        foreach (var buffer in Buffers)
        {
            var level = buffer.On(now);
            SetOpacity(buffer.Tube, level * Math.Min(l, buffer.LCap));
            SetOpacity(buffer.Wall, level * Math.Min(w, buffer.WCap));
        }

        var on = _current.On(now);
        ApplyFill(on, l);
        ApplyWords(now, on, l);
    }

    /// <summary>此刻灯管多亮（L）、墙上多亮（W）。顺手丢掉早就落完的底鼓。</summary>
    private (double L, double W) Surge(double now)
    {
        if (_surgeOverride is { } pinned) return pinned;

        _kicks.RemoveAll(kick => now - kick.AtMs >= ChorusNeon.KickLifeMs);
        _pulses.Clear();
        foreach (var (atMs, strength) in _kicks) _pulses.Add(new KickPulse((now - atMs) / 1000, strength));
        return ChorusNeon.Surge(_pulses, Animations ? 1 : 0);
    }

    private void ApplyFill(double on, double l)
    {
        var original = ChorusNeon.Fill(_originalRest, ChorusNeon.TubeRgb(l, _dark), on);
        var translation = ChorusNeon.Fill(_translationRest, ChorusNeon.TranslationTubeRgb(l, _dark), on);
        SetColor(_originalFill, original);
        SetColor(_translationFill, translation);
    }

    private static void SetColor(SolidColorBrush brush, Rgb rgb)
    {
        var color = Color.FromRgb(rgb.R, rgb.G, rgb.B);
        if (brush.Color != color) brush.Color = color;
    }

    /// <summary>值没变就不赋：赋一次就是一次重画，而这个方法每一帧都会被调到。</summary>
    private static void SetOpacity(UIElement element, double value)
    {
        var v = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
        if (Math.Abs(element.Opacity - v) > 0.0001) element.Opacity = v;
    }

    // ==================== 缩放、DPI、配色 ====================

    /// <summary>
    /// 缩放循环里**第一次真的改尺寸**时调（WM_SIZING），不是进入循环时调 ——
    /// 拖着窗口**移动**也会发 WM_ENTERSIZEMOVE，在那里藏的话每拖一下光就闪没一次。
    /// 尺寸在变，折行跟着变，旧位图已经对不上字了；藏起来、不重算，<see cref="Resume"/> 时再算。
    /// 字的颜色不藏（字还在那儿）。
    /// </summary>
    public void Suspend()
    {
        if (_suspended) return;
        _suspended = true;
        _host.Visibility = Visibility.Hidden;
    }

    public void Resume()
    {
        if (!_suspended) return;
        _suspended = false;
        _host.Visibility = Visibility.Visible;
        Invalidate();
    }

    /// <summary>
    /// 位图作废（DPI 变了、缩放完了）：下一次排版之后重拍重算。顺手要一轮排版 ——
    /// 平常这两件事本身就会引起排版，要这一下只是不赌它。
    /// </summary>
    public void Invalidate()
    {
        _a.Key = null;
        _b.Key = null;
        _host.InvalidateArrange();
    }

    /// <summary>
    /// 换配色：主歌时字的颜色（<paramref name="text"/> / <paramref name="secondary"/>，原来直接赋给那三处的画刷），
    /// 以及灯管走哪一套颜色（<see cref="ChorusNeon.TubeRgb"/> 的 dark）。
    ///
    /// 浅色底上墙上的漫光压到 <see cref="LightWallScale"/>：同样的红雾在浅底上读起来是一层粉，字与字之间糊成一片
    /// （原来那一版量过：外圈光晕 1.0 → 0.7 时字边 20–40px 的色差 3.0 → 2.3，深色底上同一处 5.4，本来就不需要压）。
    /// 灯管光不动 —— 它是这个效果的主体。改的是 Image 的 Opacity，不用重算位图。
    /// </summary>
    public void SetPalette(bool isDark, Rgb text, Rgb secondary)
    {
        _dark = isDark;
        _originalRest = text;
        _translationRest = secondary;

        var scale = isDark ? 1.0 : LightWallScale;
        if (Math.Abs(scale - _wallScale) > 0.001)
        {
            _wallScale = scale;
            foreach (var buffer in Buffers)
            {
                buffer.OriginalWall.Opacity = scale;
                buffer.TranslationWall.Opacity = scale;
            }
        }

        Apply(Clock());
    }

    // ==================== 排版之后 ====================

    /// <summary>
    /// 窗口每轮排版之后调（<c>LayoutUpdated</c>）：它在同一帧渲染之前触发，换字之后新光第一帧就在位。
    /// **必须便宜**：任何一处排版都会触发它。只在「要显示的东西」变了时才重拍重算；
    /// 位置只改 <see cref="TranslateTransform"/>，不会再引起排版。
    /// </summary>
    public void OnLayoutUpdated()
    {
        UpdateClip();

        // 字的颜色在缩放中也要跟着折行走（光藏着，字没藏）：量字的位置排在「缩放中不重算光」之前。
        OnLayoutForWords();

        if (_suspended) return;

        var buffer = _current;
        if (!buffer.Bound || !buffer.NeedsContent) return;

        var dpi = DpiOverride ?? VisualTreeHelper.GetDpi(_original).DpiScaleX;
        if (!(dpi > 0) || !double.IsFinite(dpi)) dpi = 1;

        var source = OriginalSource();
        var original = source is RubyLineView ruby ? Describe(ruby) : Describe(_original);
        var translation = Describe(_translation);
        var key = new GlowKey(original, translation, dpi);

        if (buffer.Key != key)
        {
            Generate(buffer, source, original, translation, dpi);
            buffer.Key = key;
        }

        PlaceAll(buffer, source);
    }

    /// <summary>
    /// 排版之后量一遍字的位置（逐字那一路要用），量好了当场按字画一遍 —— 这一轮排版之后就是渲染，新的一句第一帧就按字分好色。
    /// 与上面那段分开：没有图（主歌、还没生成）时字的颜色也归它管。
    /// </summary>
    private void OnLayoutForWords()
    {
        if (_words is null || !_chorus) return;

        var before = _wordGeometry;
        MeasureWords();
        if (!ReferenceEquals(before, _wordGeometry)) Apply(Clock());
    }

    /// <summary>
    /// 字在滚（<see cref="MarqueeLane"/>）的时候每帧调：只把当前这份光挪到字此刻的位置、更新那一行两端的遮罩。
    /// 平移是渲染属性，不引起排版，<see cref="OnLayoutUpdated"/> 不会来。外出那份不动 —— 它装的是上一句，
    /// 停在换行那一刻，等着被扫描线擦掉。
    /// </summary>
    public void Follow()
    {
        if (_suspended) return;

        var buffer = _current;
        if (!buffer.Bound || !buffer.NeedsContent || buffer.Key is null) return;

        PlaceAll(buffer, OriginalSource());
    }

    private void PlaceAll(GlowBuffer buffer, FrameworkElement source)
    {
        foreach (var part in Parts)
        {
            Place(buffer, original: true, part, source);
            Place(buffer, original: false, part, _translation);
        }
    }

    private static readonly GlowPart[] Parts = [GlowPart.Wall, GlowPart.Far, GlowPart.Near];

    /// <summary>
    /// 光层按卡片的圆角裁。墙上那层 3σ 有 120 DIP，必然越过卡片边，画进那圈 6px 的透明留白
    /// （分层窗口里那一圈是看得见的），再被窗口边直直切断。这个裁剪不在任何文字的祖先链上。
    /// </summary>
    private void UpdateClip()
    {
        var size = new Size(_root.ActualWidth, _root.ActualHeight);
        var radius = _cornerRadius();
        if (size == _clipSize && Math.Abs(radius - _clipRadius) < 0.001) return;

        _clipSize = size;
        _clipRadius = radius;

        var clip = new RectangleGeometry(new Rect(size), radius, radius);
        clip.Freeze();
        _host.Clip = clip;
    }

    /// <param name="Content">TextBlock 的字，或者逐词那种的 <see cref="RubyLine"/>（值相等）。</param>
    private readonly record struct TextState(
        object Content, bool Visible, double Width, double Height, double FontSize, Rect? VisibleRect);

    private FrameworkElement OriginalSource() =>
        _originalRuby is { } ruby && IsShown(ruby) ? ruby : _original;

    private TextState Describe(RubyLineView ruby)
    {
        var line = ruby.Line;
        var visible = line is not null && line.Chunks.Count > 0;
        return new TextState(
            (object?)line ?? string.Empty, visible, ruby.ActualWidth, ruby.ActualHeight, ruby.BaseSize,
            visible ? VisibleRect(ruby) : null);
    }

    private readonly record struct GlowKey(TextState Original, TextState Translation, double Dpi);

    private TextState Describe(TextBlock text)
    {
        var visible = IsShown(text) && text.Text.Length > 0;
        return new TextState(
            text.Text, visible, text.ActualWidth, text.ActualHeight, text.FontSize,
            visible ? VisibleRect(text) : null);
    }

    /// <summary>它自己和一路往上到 Root 都是可见的。</summary>
    private bool IsShown(UIElement element)
    {
        for (DependencyObject? node = element; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is UIElement ui && ui.Visibility != Visibility.Visible) return false;
            if (ReferenceEquals(node, _root)) return true;
        }

        return false;
    }

    /// <summary>
    /// 祖先们的裁剪在这段文字自己坐标里的交集（DIP，从左边量起，与拍出来的快照同一套）。null = 没有祖先裁它。
    ///
    /// 为的是并排档：横向 StackPanel 给文字的可用宽度是无穷，长句超出中栏上限时整块歌词区被布局裁剪
    /// 硬切，而 RenderTargetBitmap 拍文字时不带祖先的裁剪 —— 不挡的话光会亮在一段看不见的字周围。
    /// 只挡发光的来源（范围外的墨迹不参与模糊），看得见的那部分字，光照样往外晕开。
    /// </summary>
    private Rect? VisibleRect(FrameworkElement text)
    {
        Rect? visible = null;
        var scrolling = false;
        try
        {
            for (var node = VisualTreeHelper.GetParent(text); node is Visual visual; node = VisualTreeHelper.GetParent(node))
            {
                if (ReferenceEquals(node, _root)) break;

                // 放不下在滚的那一行（MarqueeLane）只露一段，但光要照**整句**算：字在滚，光跟着平移，
                // 新露出来的字得带着光出来。那一行的左右边由 Follow 里的遮罩挡（见 MarqueeMath.GlowWindow）。
                if (visual is MarqueeLane lane)
                {
                    scrolling = lane.Scrolls;
                    continue;
                }

                var clip = VisualTreeHelper.GetClip(visual);
                if (clip is null) continue;

                var bounds = visual.TransformToDescendant(text)?.TransformBounds(clip.Bounds);
                if (bounds is not { } b) continue;

                // 字在滚时，更外面的裁剪只认上下。矮条上几行的高各自取整之后可能比这一栏高一两个 DIP，布局就在外面裁一刀；
                // 它的左右换到字的坐标里会跟着平移走，判重的键每帧都变，等于每帧重拍重算一遍整句光（实测 748×100 字号 17、
                // 1400×134 字号 22）。左右本来就由上面说的遮罩管。
                if (scrolling && !b.IsEmpty) b = new Rect(0, b.Y, text.ActualWidth, b.Height);
                else b = LeftBased.Of(text, b);

                var next = visible is { } v ? Rect.Intersect(v, b) : b;
                visible = next.IsEmpty ? Rect.Empty : next;
            }
        }
        catch (InvalidOperationException)
        {
            // 拆窗途中不在同一棵树上。按没有裁剪算，下一轮排版会再来。
        }

        return visible;
    }

    private void Generate(
        GlowBuffer buffer, FrameworkElement source, TextState original, TextState translation, double dpi)
    {
        var clock = Stopwatch.StartNew();
        GenerationCount++;

        // 拍照只能在 UI 线程上（RenderTargetBitmap）。
        var originalShot = Capture(source, original, dpi);
        var translationShot = Capture(_translation, translation, dpi);

        // 六张图（原文 / 译文 × 贴着笔画 / 灯管周围 / 墙上）互不相干，都是只读快照字节的纯函数：并行算，
        // UI 线程上只等最慢的那一张。串行时 2 倍 DPI 下一句满宽的歌词要 13–14ms（Release，原文三张各 2.4–3.6ms），
        // 而这一刻正是换行消散开始播的那一帧。Parallel.For 自己也在调用线程上干活，线程池忙的时候最坏退回串行。
        var jobs = new (bool Original, GlowPart Part, (ElementSnapshot Shot, (double, double, double, double)? Visible)? Input, GlowLayer[] Layers)[]
        {
            (true, GlowPart.Near, originalShot, ChorusNeon.OriginalTubeNear),
            (true, GlowPart.Far, originalShot, ChorusNeon.OriginalTubeFar),
            (true, GlowPart.Wall, originalShot, ChorusNeon.OriginalWall),
            (false, GlowPart.Near, translationShot, ChorusNeon.TranslationTubeNear),
            (false, GlowPart.Far, translationShot, ChorusNeon.TranslationTubeFar),
            (false, GlowPart.Wall, translationShot, ChorusNeon.TranslationWall),
        };

        var bitmaps = new GlowBitmap[jobs.Length];
        Parallel.For(0, jobs.Length, i =>
        {
            var (_, _, input, layers) = jobs[i];
            bitmaps[i] = input is { } job
                ? TextGlowMath.Build(
                    job.Shot.Pixels, job.Shot.PixelWidth, job.Shot.PixelHeight, dpi, layers, ChorusNeon.Red,
                    TextGlowMath.DownsampleFor(layers, dpi), job.Visible)
                : GlowBitmap.Empty;
        });

        for (var i = 0; i < jobs.Length; i++)
        {
            buffer.SetBitmap(jobs[i].Original, jobs[i].Part, bitmaps[i]);
            Assign(buffer.Image(jobs[i].Original, jobs[i].Part), bitmaps[i]);
        }

        clock.Stop();
        LastGenerationMs = clock.Elapsed.TotalMilliseconds;
        LastGenerationPixels = originalShot is { } shot ? (shot.Shot.PixelWidth, shot.Shot.PixelHeight) : (0, 0);

        // 只写数字 —— Log 从不写歌词。每一句副歌最多一行（同一句不重算）。
        if (original.Visible || translation.Visible)
        {
            Log.Write($"[歌词条] 副歌辉光 生成 {LastGenerationMs:F1}ms {LastGenerationPixels.Width}x{LastGenerationPixels.Height}");
        }
    }

    /// <summary>拍一段字（看不见、或者整段都在裁剪外时不拍），连同看得见的那块（快照里的 DIP）。</summary>
    private static (ElementSnapshot Shot, (double, double, double, double)? Visible)? Capture(
        FrameworkElement text, TextState state, double dpi)
    {
        if (!state.Visible || state.VisibleRect is { IsEmpty: true }) return null;

        var shot = ElementSnapshot.Capture(text, dpi);
        if (shot is null) return null;

        (double, double, double, double)? visible = state.VisibleRect is { } r ? (r.Left, r.Top, r.Right, r.Bottom) : null;
        return (shot, visible);
    }

    private static void Assign(Image image, GlowBitmap bitmap)
    {
        if (bitmap.IsEmpty)
        {
            image.Source = null;
            image.Visibility = Visibility.Collapsed;
            return;
        }

        var source = BitmapSource.Create(
            bitmap.Width, bitmap.Height, 96 * bitmap.PixelsPerDip, 96 * bitmap.PixelsPerDip,
            PixelFormats.Pbgra32, null, bitmap.Pixels, bitmap.Width * 4);
        source.Freeze();

        // 尺寸写死：不写的话 Image 按位图的 DPI 自己算，任何一点舍入都会让它被拉伸一个像素。
        image.Width = bitmap.DipWidth;
        image.Height = bitmap.DipHeight;
        image.Source = source;
        image.Visibility = Visibility.Visible;
    }

    private void Place(GlowBuffer buffer, bool original, GlowPart part, FrameworkElement text)
    {
        var image = buffer.Image(original, part);
        var bitmap = buffer.Bitmap(original, part);
        if (bitmap.IsEmpty || image.RenderTransform is not TranslateTransform move) return;

        Point origin;
        try
        {
            origin = LeftBased.TopLeft(text, _root);
        }
        catch (InvalidOperationException)
        {
            return;
        }

        var x = origin.X + bitmap.Left;
        var y = origin.Y + bitmap.Top;
        if (Math.Abs(move.X - x) > 0.001) move.X = x;
        if (Math.Abs(move.Y - y) > 0.001) move.Y = y;

        buffer.Lanes[GlowBuffer.Index(original, part)] = ClipToLane(text, bitmap, x);
        SetMask(buffer, original, part);
    }

    /// <summary>
    /// 一张贴图的遮罩 = 行边的渐隐（字在滚时，见 <see cref="ClipToLane"/>）× 逐字的明暗（当前这份原文、按字画的时候）。
    /// 只有渐隐时挂的就是原来那支四个色标的渐变，一个数都不变；两样都没有时不挂。
    /// </summary>
    private void SetMask(GlowBuffer buffer, bool original, GlowPart part)
    {
        var image = buffer.Image(original, part);
        var lane = buffer.Lanes[GlowBuffer.Index(original, part)];
        if (lane.Hidden)
        {
            image.OpacityMask = Brushes.Transparent;
            return;
        }

        var words = original && _wordMode && ReferenceEquals(buffer, _current) && _wordGeometry is { } geometry
                    && buffer.Bitmap(original, part) is { IsEmpty: false } bitmap
            ? (geometry, bitmap)
            : ((WordGeometry, GlowBitmap)?)null;

        if (words is not { } w)
        {
            var laneBrush = lane.Brush;
            if (!ReferenceEquals(image.OpacityMask, laneBrush)) image.OpacityMask = laneBrush;
            return;
        }

        _lanePoints.Clear();
        if (lane.Brush is not null)
        {
            _lanePoints.Add((lane.Start, 0));
            _lanePoints.Add((Math.Min(lane.Start + lane.FadeLeft, lane.End), 1));
            _lanePoints.Add((Math.Max(lane.End - lane.FadeRight, Math.Min(lane.Start + lane.FadeLeft, lane.End)), 1));
            _lanePoints.Add((lane.End, 0));
        }

        var l = _wordL;
        Func<double, double> map = part == GlowPart.Wall
            ? static f => ChorusNeon.WordWallMask(f)
            : f => ChorusNeon.WordTubeMask(l, f);

        // 贴图比字往左上多出一圈：字的坐标 − bitmap.Left / Top = 贴图的坐标。
        var bounds = new Rect(0, 0, Math.Max(1, image.Width), Math.Max(1, image.Height));
        var lanePoints = _lanePoints.Count > 0 ? _lanePoints : null;
        var mask = w.Item1.Rows.Count > 1
            ? UpdateRowMask(_wordMaskBitmaps[(int)part], w.Item1, MaskSoftness(part), -w.Item2.Left, -w.Item2.Top, bounds, map, lanePoints)
            : UpdateRowBrush(
                _wordMasks[(int)part], w.Item1, MaskSoftness(part), -w.Item2.Left, -w.Item2.Top, bounds,
                static a => Color.FromArgb((byte)Math.Clamp(Math.Round(a * 255), 0, 255), 0, 0, 0),
                map, lanePoints);
        if (!ReferenceEquals(image.OpacityMask, mask)) image.OpacityMask = mask;
    }

    /// <summary>
    /// 折成几行的那句，原文三张光的遮罩：一张小位图，**每一行字的中线上一排像素**（上下各多垫几排，取首末两行的值），
    /// 横向一个 DIP 一个像素，按双线性拉开 —— 于是行与行之间是两行遮罩的线性过渡，横向照旧是 <see cref="WordFillProfile"/> 的柔边。
    ///
    /// 原来与字的颜色一样按行切成上下几条（<see cref="UpdateRowBrush"/> 的 DrawingBrush），每条一刀切在两行中间。
    /// 字的颜色那样切没事（笔画不会跨过去），光不行：光是从整段字的快照模糊出来的，第一行的光往下晕过分界线（外圈 σ 到 13、
    /// 墙上 σ 到 40 DIP），过了线就乘上第二行的遮罩 —— 第一行唱完、第二行还没唱时，分界线下面的红光一下子压到一成多，
    /// 横贯整行一道齐齐的水平台阶（代码审查查出来的，离屏图上「We light the whole sk」底下那条直边就是它）。
    /// 这正是横向用柔边要避免的「被齐齐切断」，只是转了九十度。
    ///
    /// 像素行按首末两行中线等距排（行高是显式写死的，各行中线本来就等距；中间几行即使差一点，也只是过渡的中点挪一点）。
    /// 结构（位图尺寸、画刷）只在键变了时建，之后每帧写一遍像素：宽一两千、高十来排，每帧几十 KB。
    /// </summary>
    private System.Windows.Media.Brush UpdateRowMask(
        RowMaskCache cache, WordGeometry geometry, double half, double dx, double dy, Rect bounds, Func<double, double> mapAlpha,
        IReadOnlyList<(double X, double V)>? lane)
    {
        var rows = geometry.Rows;
        var key = (geometry, half, dx, dy, bounds);
        if (cache.Brush is null || !Equals(cache.Key, key))
        {
            var first = Center(rows[0]) + dy;
            var last = Center(rows[^1]) + dy;
            var step = (last - first) / (rows.Count - 1);
            if (!(step >= 1)) step = Math.Max(1, rows[0].Bottom - rows[0].Top);

            // 上下各垫到贴图之外至少两排：画刷的视口外是透明的，双线性在视口边上会与透明混。
            var padTop = Math.Max(2, (int)Math.Ceiling((first - bounds.Top) / step) + 2);
            var padBottom = Math.Max(2, (int)Math.Ceiling((bounds.Bottom - last) / step) + 2);
            var height = padTop + rows.Count + padBottom;
            var left = Math.Floor(bounds.Left) - 2;
            var width = (int)(Math.Ceiling(bounds.Right) + 2 - left);

            cache.Key = key;
            cache.Width = width;
            cache.Height = height;
            cache.PadTop = padTop;
            cache.Left = left;
            cache.Top = first - ((padTop + 0.5) * step);
            cache.Step = step;
            cache.Pixels = new byte[width * height * 4];
            cache.Values = new double[rows.Count * width];
            cache.Bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Pbgra32, null);
            var brush = new ImageBrush(cache.Bitmap)
            {
                Stretch = Stretch.Fill,
                ViewportUnits = BrushMappingMode.Absolute,
                Viewport = new Rect(left, cache.Top, width, height * step),
                TileMode = TileMode.None,
            };
            RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.Linear);
            cache.Brush = brush;
        }

        // 每一行在每个像素列中心（left + i + 0.5）上的值。
        for (var r = 0; r < rows.Count; r++)
        {
            var points = RowPoints(rows[r], half, dx, mapAlpha, lane);
            WordFillProfile.Sample(points, cache.Left + 0.5, 1, cache.Values.AsSpan(r * cache.Width, cache.Width));
        }

        // 像素行 k 是第 k − PadTop 行字（夹到首末两行）。预乘的黑色：遮罩只看 alpha。
        var pixels = cache.Pixels;
        for (var k = 0; k < cache.Height; k++)
        {
            var r = Math.Clamp(k - cache.PadTop, 0, rows.Count - 1);
            var values = cache.Values.AsSpan(r * cache.Width, cache.Width);
            var offset = k * cache.Width * 4;
            for (var i = 0; i < values.Length; i++)
            {
                pixels[offset + (i * 4) + 3] = (byte)Math.Clamp(Math.Round(values[i] * 255), 0, 255);
            }
        }

        cache.Bitmap!.WritePixels(new Int32Rect(0, 0, cache.Width, cache.Height), pixels, cache.Width * 4, 0);
        return cache.Brush;

        static double Center(WordRow row) => (row.Top + row.Bottom) / 2;
    }

    /// <summary>折行那句的一张光遮罩（见 <see cref="UpdateRowMask"/>）。</summary>
    private sealed class RowMaskCache
    {
        public object? Key;

        public ImageBrush? Brush;

        public WriteableBitmap? Bitmap;

        public byte[] Pixels = [];

        /// <summary>每一行字在每个像素列上的值，一行接一行。</summary>
        public double[] Values = [];

        public int Width;

        public int Height;

        public int PadTop;

        /// <summary>像素列 i 的中心在 Left + i + 0.5，像素行 k 的中心在 Top + (k + 0.5)·Step（贴图本地 DIP）。</summary>
        public double Left;

        public double Top;

        public double Step;

        /// <summary>贴图本地坐标 (x, y) 处的遮罩值，按双线性（与渲染时一样）。测试用。</summary>
        public double SampleAt(double x, double y)
        {
            var fx = Math.Clamp(x - Left - 0.5, 0, Width - 1);
            var fy = Math.Clamp(((y - Top) / Step) - 0.5, 0, Height - 1);
            int x0 = (int)Math.Floor(fx), y0 = (int)Math.Floor(fy);
            int x1 = Math.Min(x0 + 1, Width - 1), y1 = Math.Min(y0 + 1, Height - 1);
            double tx = fx - x0, ty = fy - y0;
            double A(int px, int py) => Pixels[(((py * Width) + px) * 4) + 3] / 255.0;
            var top = A(x0, y0) + ((A(x1, y0) - A(x0, y0)) * tx);
            var bottom = A(x0, y1) + ((A(x1, y1) - A(x0, y1)) * tx);
            return top + ((bottom - top) * ty);
        }
    }

    /// <summary>
    /// 字所在那一行放不下、在滚的时候：光是照整句算的，被遮住那截字周围的光也要遮住，跟字一起在行边渐隐；
    /// 没有字被遮住的那一侧照旧往外晕开。区间与渐隐宽度见 <see cref="MarqueeMath.GlowWindow"/>。不滚时不挂遮罩。
    /// </summary>
    private LaneMask ClipToLane(FrameworkElement text, GlowBitmap bitmap, double imageLeft)
    {
        var lane = MarqueeLane.Of(text, _root);
        if (lane is null || !lane.Scrolls || bitmap.DipWidth <= 0) return LaneMask.None;

        double laneLeft;
        try
        {
            laneLeft = lane.TransformToAncestor(_root).Transform(new Point(0, 0)).X;
        }
        catch (InvalidOperationException)
        {
            return LaneMask.None;
        }

        // 光往字外伸出去多远 = 贴图左边比字左边多出来的那段（光是左右对称模糊出来的）。
        var reach = Math.Max(0, -bitmap.Left);
        var (left, right, fadeLeft, fadeRight) = MarqueeMath.GlowWindow(lane.ActualWidth, lane.Overflow, lane.HiddenLeft, reach);

        // 换到贴图自己的坐标（Absolute 画刷按元素本地 DIP 算）。
        var start = laneLeft + left - imageLeft;
        var end = laneLeft + right - imageLeft;
        var span = end - start;
        if (!(span > 0)) return LaneMask.HiddenMask;

        var mask = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(start, 0),
            EndPoint = new Point(end, 0),
            GradientStops =
            {
                new GradientStop(Colors.Transparent, 0),
                new GradientStop(Colors.Black, Math.Clamp(fadeLeft / span, 0, 1)),
                new GradientStop(Colors.Black, Math.Clamp(1 - (fadeRight / span), 0, 1)),
                new GradientStop(Colors.Transparent, 1),
            },
        };
        mask.Freeze();
        return new LaneMask(mask, false, start, end, fadeLeft, fadeRight);
    }

    /// <summary>
    /// 一张贴图在行边的渐隐：<see cref="Brush"/> 是原来那支四个色标的渐变（null = 不滚、不挂），<see cref="Hidden"/> = 整张遮住；
    /// 起止与两头的渐隐宽度（贴图本地 DIP）留着，逐字的遮罩要与它相乘。
    /// </summary>
    private readonly record struct LaneMask(
        System.Windows.Media.Brush? Brush, bool Hidden, double Start, double End, double FadeLeft, double FadeRight)
    {
        public static readonly LaneMask None = new(null, false, 0, 0, 0, 0);

        public static readonly LaneMask HiddenMask = new(null, true, 0, 0, 0, 0);
    }

    /// <summary>
    /// 一份光：墙上的漫光一组（在下）、灯管光一组（在上，周围那三层的图在下、贴着笔画那两层的图在上 ——
    /// CSS text-shadow 先列的在上面），每组里原文、译文各一张图（灯管光各两张）。两组各自动 Opacity。
    /// </summary>
    private sealed class GlowBuffer
    {
        public readonly Canvas Element = new() { IsHitTestVisible = false };
        public readonly Canvas Wall = new() { IsHitTestVisible = false, Opacity = 0 };
        public readonly Canvas Tube = new() { IsHitTestVisible = false, Opacity = 0 };
        public readonly Image OriginalWall = NewImage(BitmapScalingMode.Linear);
        public readonly Image TranslationWall = NewImage(BitmapScalingMode.Linear);
        public readonly Image OriginalFar = NewImage(BitmapScalingMode.HighQuality);
        public readonly Image TranslationFar = NewImage(BitmapScalingMode.HighQuality);
        public readonly Image OriginalNear = NewImage(BitmapScalingMode.HighQuality);
        public readonly Image TranslationNear = NewImage(BitmapScalingMode.HighQuality);

        private readonly GlowBitmap[] _bitmaps = Enumerable.Repeat(GlowBitmap.Empty, 6).ToArray();

        /// <summary>每张图在行边的渐隐（字在滚时），顺序同 <see cref="Index"/>。</summary>
        public readonly LaneMask[] Lanes = Enumerable.Repeat(LaneMask.None, 6).ToArray();

        /// <summary>贴着正在显示的那一句（排版之后要跟着更新）。外出的那份不贴。</summary>
        public bool Bound;

        /// <summary>这一份要不要有图。一直暗着的主歌句不拍不算。</summary>
        public bool NeedsContent;

        /// <summary>图是按什么画的。变了就重拍重算。</summary>
        public GlowKey? Key;

        /// <summary>正往哪走：1 = 通电，0 = 余温熄灭，null = 冻住（停在 <see cref="From"/>）。</summary>
        public double? Target = 0;

        /// <summary>这一段从多少起、从什么时候起（<see cref="Clock"/> 的毫秒）。</summary>
        public double From;

        public double StartMs;

        /// <summary>开始这一段时系统关着动画：直接就是终点。</summary>
        public bool Instant = true;

        /// <summary>
        /// 外出那份的 L / W 封顶（交接那一刻的值）：永远不变亮。当前这份是 1（不封）。
        /// </summary>
        public double LCap = 1;

        public double WCap = 1;

        public GlowBuffer()
        {
            Wall.Children.Add(OriginalWall);
            Wall.Children.Add(TranslationWall);
            Tube.Children.Add(OriginalFar);
            Tube.Children.Add(TranslationFar);
            Tube.Children.Add(OriginalNear);
            Tube.Children.Add(TranslationNear);
            Element.Children.Add(Wall);
            Element.Children.Add(Tube);
        }

        /// <summary>此刻的 on。</summary>
        public double On(double now) => Target switch
        {
            null => From,
            { } target when Instant => target,
            1.0 => ChorusNeon.IgniteAt(now - StartMs, From),
            _ => ChorusNeon.AfterglowAt(now - StartMs, From),
        };

        /// <summary>这一段走完了没有（冻住的算走完）。</summary>
        public bool Settled(double now)
        {
            if (Target is not { } target || Instant || Math.Abs(From - target) < 0.0005) return true;
            return now - StartMs >= (target > 0 ? ChorusNeon.IgniteMs : ChorusNeon.AfterglowMs);
        }

        /// <summary>直接停在某个值上（没有扫描线来擦的外出那份当场撤掉）。</summary>
        public void Settle(double value)
        {
            Target = value;
            From = value;
            Instant = true;
            Tube.Opacity = value;
            Wall.Opacity = value;
        }

        public Image Image(bool original, GlowPart part) => (original, part) switch
        {
            (true, GlowPart.Near) => OriginalNear,
            (true, GlowPart.Far) => OriginalFar,
            (true, _) => OriginalWall,
            (false, GlowPart.Near) => TranslationNear,
            (false, GlowPart.Far) => TranslationFar,
            _ => TranslationWall,
        };

        public GlowBitmap Bitmap(bool original, GlowPart part) => _bitmaps[Index(original, part)];

        public void SetBitmap(bool original, GlowPart part, GlowBitmap bitmap) => _bitmaps[Index(original, part)] = bitmap;

        public static int Index(bool original, GlowPart part) => (original ? 0 : 3) + (int)part;

        public void Clear()
        {
            foreach (var image in new[] { OriginalWall, TranslationWall, OriginalFar, TranslationFar, OriginalNear, TranslationNear })
            {
                image.Source = null;
                image.Visibility = Visibility.Collapsed;
                image.OpacityMask = null;
            }

            Array.Fill(_bitmaps, GlowBitmap.Empty);
            Array.Fill(Lanes, LaneMask.None);
            Key = null;
            NeedsContent = false;
            LCap = 1;
            WCap = 1;
        }

        private static Image NewImage(BitmapScalingMode scaling)
        {
            var image = new Image
            {
                IsHitTestVisible = false,
                Stretch = Stretch.Fill,
                Visibility = Visibility.Collapsed,
                RenderTransform = new TranslateTransform(),
            };

            // 墙上那层按四分之一分辨率算，放大回去要插值；灯管周围那三层在 2 倍 DPI 下按三分之一算（σ 3.5 DIP，
            // 见 TextGlowMath.DownsampleFor），同样要放大 —— 用 HighQuality。贴着笔画那两层按原分辨率算，不放大。
            RenderOptions.SetBitmapScalingMode(image, scaling);
            return image;
        }
    }
}

/// <summary>一份光里的三张图：贴着笔画的两层、灯管周围的三层、墙上的漫光。</summary>
internal enum GlowPart
{
    Near = 0,
    Far = 1,
    Wall = 2,
}
