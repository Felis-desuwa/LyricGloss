using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LyricGloss.Core.Audio;
using LyricGloss.Core.Rendering;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace LyricGloss.Bar;

/// <summary>
/// 歌词条动效（放歌时，有没有歌词都演）的背景层：E1 流动封面（连同盖在上面的那层压暗）。
///
/// 铺满 Root、**不加任何边距**，排在抖动层之后、副歌光之前 —— 与频谱、火星同一个坐标系。
/// 自己不存状态，画什么全由 <see cref="InstrumentalStage"/> 给。每秒只重画 15 次，见 <see cref="InstrumentalStage"/>。
/// </summary>
public sealed class InstrumentalBackdrop : FrameworkElement
{
    public InstrumentalBackdrop() => IsHitTestVisible = false;

    internal InstrumentalStage? Stage { get; set; }

    protected override void OnRender(DrawingContext drawingContext) => Stage?.RenderBackdrop(drawingContext, RenderSize);
}

/// <summary>
/// E2 封面身后那圈光与荡开的细线。单独一层：它跟着低频每拍都在变，而流动封面只要每秒 15 次 ——
/// 放在同一层里的话，每拍都得把整张流动封面重画一遍。它画的东西只在封面周围，脏区域也就只有那一小块。
/// 同样铺满 Root、不加边距，紧挨在背景层上面。
/// </summary>
public sealed class CoverHaloView : FrameworkElement
{
    public CoverHaloView() => IsHitTestVisible = false;

    internal InstrumentalStage? Stage { get; set; }

    protected override void OnRender(DrawingContext drawingContext) => Stage?.RenderHalo(drawingContext, RenderSize);
}

/// <summary>
/// C1「节拍火星」那一层。排在频谱之后、内容之前 —— 火星从柱子顶上出来，要压在柱子上面、字的下面。
/// 同样铺满 Root、不加边距。
/// </summary>
public sealed class BeatSparksView : FrameworkElement
{
    public BeatSparksView() => IsHitTestVisible = false;

    internal InstrumentalStage? Stage { get; set; }

    protected override void OnRender(DrawingContext drawingContext) => Stage?.RenderSparks(drawingContext, RenderSize);
}

/// <summary>
/// 歌词条动效的编排：什么时候上场、每一拍动多少、三层各画什么。用户在设计画布「纯音乐动效演出」上
/// 选的是「E1 + E2 + C1」（2026-09-23），起初只给没有歌词的时候，试过之后要求有没有歌词都演：
/// <list type="bullet">
///   <item><b>E1 流动封面</b>：封面糊成一张小图，放大成四份叠在底下慢慢转、慢慢漂；低频只调亮度与转速。</item>
///   <item><b>E2 封面脉动</b>：封面在底鼓上往下一踩（缩到 92%、停 30ms、90ms 收回，不过头），身后那圈光同一下闪，
///         够强的底鼓荡开一圈细线。起初是「轻跳 3.5%」，用户嫌不明显，两轮画板之后选了「Q2 往下踩」，只跟底鼓。</item>
///   <item><b>C1 节拍火星</b>：鼓点从对应那几根柱子的顶上迸出一撮粒子往上飘。</item>
/// </list>
///
/// 几条不变式（错了都不报错，只会「看起来不太对」或者白烧 CPU）：
/// <list type="bullet">
///   <item><b>不自己开定时器。</b>每一拍由歌词条那条 30ms 的频谱定时器顺带推一步
///         （<see cref="LyricBarWindow"/> 的 <c>CreateSpectrumTimer</c>）。两条 30ms 的定时器各自 InvalidateVisual，
///         分层窗口就可能一拍推两次 <c>UpdateLayeredWindow</c> —— 整面的代价付两遍。</item>
///   <item><b>不订阅 <c>CompositionTarget.Rendering</c></b>（那是静态事件，关窗漏退订就攥着窗口不放），
///         也不用任何 Effect：模糊只在换封面时算一次（<see cref="CoverBlur"/>）。</item>
///   <item><b>封面只跟底鼓，底鼓单独从环回样本里认</b>（<see cref="KickDetector"/>；只算有没有底鼓、多强，不存样本）。火星仍然从已经显示的频谱高度里认（<see cref="OnsetTracker"/>）——
///         它们本来就从柱子顶上出来。频谱关着时没有火星，封面照样跟底鼓。</item>
///   <item><b>底鼓按起音时刻算年龄</b>（<see cref="KickPulse.Age"/>），不按「哪一拍拿到的」：窗口一收到就提前出一帧，
///         而那一帧上封面已经缩到了它此刻该在的位置。</item>
///   <item>系统关了「动画效果」：不飘、不跳、不迸，四份封面定在原位；暂停：收起、定住，等继续。</item>
///   <item><b>流动封面按四分之一分辨率、每秒 15 帧画成一张小图</b>，再整张拉伸铺满卡片。离屏量过（软件光栅化，2 倍 DPI）：
///         四份大图每帧各自旋转、重采样一遍时，641×134 一帧 17.3ms → 35.0ms、1600×200 47.9ms → 115.6ms，
///         多出来的几乎全是它（封面脉动 + 火星只多 1–4ms）。画的全是糊掉的色块，四分之一分辨率看不出差别；
///         这么慢的转动每秒 15 帧足够顺。</item>
/// </list>
/// </summary>
public sealed class InstrumentalStage
{
    /// <summary>画布上 641×134 那一栏的高度，火星的速度按它换算（见 <see cref="SparkField.Emit"/>）。</summary>
    private const double ReferenceStageHeight = 97;

    /// <summary>低于这个就当已经完全退场。</summary>
    private const double Settled = 0.004;

    /// <summary>一拍最多按这么久算（秒）。定时器被系统拖住之后，动画不该一步跳过去。</summary>
    private const double MaxStep = 0.1;

    private const int AlphaBuckets = 24;

    /// <summary>流动封面那张小图的分辨率（相对卡片的 DIP 尺寸）。</summary>
    internal const double FlowScale = 0.25;

    /// <summary>流动封面每秒重画几次。</summary>
    internal const double FlowFps = 15;

    private readonly InstrumentalBackdrop _backdrop;
    private readonly CoverHaloView _halo;
    private readonly BeatSparksView _sparksView;
    private readonly ScaleTransform _coverScale = new(1, 1);
    private readonly OnsetTracker _onsets = new();
    private readonly List<Onset> _found = [];
    private readonly RelativeLevel _bass = new();
    private readonly SparkField _sparks = new();
    private readonly List<double> _rings = [];
    private readonly List<KickPulse> _punches = [];
    private readonly Dictionary<(int Kind, int Bucket), Brush> _brushes = [];

    private BitmapSource? _flow;
    private bool _flowAllowed = true;
    private Color _veil = Color.FromRgb(0x17, 0x17, 0x1A);
    private Color _accent = Color.FromRgb(0x7E, 0xB6, 0xFF);
    private Brush? _veilBrush;
    private Brush? _haloBrush;
    private Pen? _ringPen;

    private bool _target;
    private bool _playing;
    private double _fade;
    private double _dim = 1;
    private double _drift;
    private double _punch;
    private double _clock;
    private double _lastRing = double.NegativeInfinity;

    private Rect _cover = Rect.Empty;
    private double _coverRadius;
    private double _cornerRadius = 14;
    private (Size Size, double Radius) _clipKey;
    private Geometry? _clip;

    /// <summary>流动封面画好的那张小图，以及它是按什么画的（判要不要重画）。</summary>
    private BitmapSource? _flowFrame;
    private double _flowFrameAt = double.NegativeInfinity;
    private (Size Size, int Fade, int Dim, int Veil, double Drift, BitmapSource? Source, Color VeilColor) _flowKey;

    public InstrumentalStage(InstrumentalBackdrop backdrop, CoverHaloView halo, BeatSparksView sparks, params UIElement[] cover)
    {
        _backdrop = backdrop;
        _halo = halo;
        _sparksView = sparks;
        backdrop.Stage = this;
        halo.Stage = this;
        sparks.Stage = this;

        // 带投影的那块底板（CoverPlate，20% 白）也跟着缩。原来「轻跳」只放大、不缩它：放大时图片盖住底板，
        // 又怕挂着 DropShadowEffect 的底板每一拍重新模糊。换成「往下踩」之后图片要缩到 92%，底板不缩就在四周
        // 露出一圈 3–4px 的浅色边框，每一下底鼓闪一次 —— 画布上没有这个（画布上投影跟着封面一起缩）。
        // 至于代价：光圈那一层每一拍都在封面这一块重画，底板与它的投影本来就每拍跟着重画（分层窗口是整块软件渲染，
        // 脏区域里的东西全部重画），缩不缩放它不多花。这是推断，真机上没量过。
        foreach (var element in cover)
        {
            element.RenderTransformOrigin = new Point(0.5, 0.5);
            element.RenderTransform = _coverScale;
        }
    }

    /// <summary>此刻是不是该演（设置开着 + 歌词栏空着 + 有曲目）。</summary>
    public bool Active => _target;

    /// <summary>淡入淡出的进度（0–1）。测试用。</summary>
    internal double Fade => _fade;

    /// <summary>同屏火星数。测试用。</summary>
    internal int SparkCount => _sparks.Count;

    /// <summary>当前那张糊掉的封面。测试用。</summary>
    internal BitmapSource? FlowImage => _flow;

    /// <summary>同屏的火星。测试用。</summary>
    internal SparkField Sparks => _sparks;

    /// <summary>流动封面此刻画好的那张小图。测试用。</summary>
    internal BitmapSource? FlowFrame => _flowFrame;

    /// <summary>流动封面的钟走到哪了（秒）。测试用。</summary>
    internal double Drift => _drift;

    /// <summary>
    /// 系统「动画效果」开着没有。默认读 <see cref="SystemParameters.ClientAreaAnimation"/>；
    /// 测试换成固定值 —— 否则这批测试的结果取决于跑测试那台机器的系统设置。
    /// </summary>
    internal Func<bool> AnimationsEnabled { get; set; } = static () => SystemParameters.ClientAreaAnimation;

    /// <summary>封面此刻的缩放。测试用。</summary>
    internal double CoverScale => _coverScale.ScaleX;

    /// <summary>底鼓此刻还剩多少（0–1）。测试用。</summary>
    internal double Punch => _punch;

    /// <summary>此刻荡着几圈细线。测试用。</summary>
    internal int RingCount => _rings.Count;

    /// <summary>
    /// 还要不要帧。窗口的定时器靠它决定停不停 —— 暂停后收起、定住了就不再要，
    /// 否则一个暂停着的歌词条会一直以 33fps 重画一张不变的图。
    /// </summary>
    public bool NeedsFrames
    {
        get
        {
            if (_sparks.Count > 0 || _rings.Count > 0 || _punches.Count > 0) return true;

            var fadeTarget = _target ? 1.0 : 0.0;
            if (Math.Abs(_fade - fadeTarget) > Settled) return true;
            if (!_target) return false;

            var dimTarget = _playing ? 1.0 : 0.0;
            if (Math.Abs(_dim - dimTarget) > Settled) return true;

            // 在放、而且允许动：流动封面一直在走，鼓点也随时会来。
            return _playing && AnimationsEnabled();
        }
    }

    /// <summary>该不该上场、是不是在放。每次出帧和改设置时调，幂等。</summary>
    public void SetTarget(bool active, bool playing)
    {
        _target = active;
        _playing = playing;
    }

    /// <summary>歌词条藏着（见 <c>LyricBarWindow.Sleep</c>）：不画流动封面，连换歌、换配色那一张也不画。</summary>
    private bool _asleep;

    /// <summary>
    /// 歌词条藏好了：飞到一半的火星、细线、踩到一半的封面当场收掉 —— 留着的话，过一会儿露出来时会接着演很久以前的那一下。
    /// </summary>
    internal void Sleep()
    {
        _asleep = true;
        ClearTransients();
    }

    /// <summary>歌词条要露出来了：按此刻的封面与配色补一张，不让藏起来之前那一张先闪出来。</summary>
    internal void Wake()
    {
        _asleep = false;
        RefreshFlow(_backdrop.RenderSize, force: true);
    }

    /// <summary>
    /// 换封面。糊掉的那张图在这里一次算好（24×24 → 128×128，约 1ms），之后每帧只做变换。
    /// </summary>
    public void SetArtwork(BitmapSource? image)
    {
        _flow = image is null ? null : BuildFlow(image);
        RefreshFlow(_backdrop.RenderSize, force: true);
    }

    /// <summary>
    /// 换配色。
    /// </summary>
    /// <param name="veil">压暗那层的颜色：卡片渐变的终点色（画布上的 <c>pal.to</c>）。</param>
    /// <param name="accent">光圈、细线、带色火星的颜色：频谱那个强调色。</param>
    /// <param name="flowAllowed">
    /// 只有「封面渐变」背景才画流动封面。「纯色」是用户明说不要花样的底；
    /// 亚克力那一档底下是 DWM 的玻璃，再铺一层不透明的封面会把它整个盖掉。
    /// </param>
    public void SetColors(Color veil, Color accent, bool flowAllowed)
    {
        _flowAllowed = flowAllowed;
        if (veil != _veil)
        {
            _veil = veil;
            _veilBrush = null;
        }

        if (accent != _accent)
        {
            _accent = accent;
            _haloBrush = null;
            _ringPen = null;
            _brushes.Clear();
        }

        RefreshFlow(_backdrop.RenderSize, force: true);
        _halo.InvalidateVisual();
    }

    /// <summary>
    /// 推一步。
    /// </summary>
    /// <param name="seconds">距上一拍的真实间隔（不夹）：鼓点检测要靠它认出「断过一阵」。</param>
    /// <param name="values">这一拍的频谱高度；暂停、频谱关着时是 null。</param>
    /// <param name="spectrum">火星从它此刻画着的柱子顶上出来。</param>
    /// <param name="cover">封面在 Root 坐标里的位置；看不见时传 <see cref="Rect.Empty"/>。</param>
    /// <param name="coverRadius">封面圆角。</param>
    /// <param name="padding">卡片内边距（歌词栏的上沿），火星的速度按歌词栏高度换算。</param>
    /// <param name="cornerRadius">卡片圆角：两层都按它裁，火星飘到角上不出界。</param>
    /// <param name="kicks">上一拍以来认出的底鼓，年龄按起音时刻算（见 <see cref="KickFeed"/>）。</param>
    public void Advance(
        double seconds, IReadOnlyList<float>? values, SpectrumView spectrum,
        Rect cover, double coverRadius, double padding, double cornerRadius,
        IReadOnlyList<KickPulse>? kicks = null)
    {
        var step = double.IsFinite(seconds) ? Math.Clamp(seconds, 0, MaxStep) : 0;
        var reduced = !AnimationsEnabled();

        _cover = cover;
        _coverRadius = coverRadius;
        _cornerRadius = cornerRadius;
        _clock += step;

        _fade = Settle(InstrumentalMotion.Approach(_fade, _target ? 1 : 0, step, InstrumentalMotion.FadeSeconds), _target ? 1 : 0);
        _dim = Settle(InstrumentalMotion.Approach(_dim, _playing ? 1 : 0, step, InstrumentalMotion.DimSeconds), _playing ? 1 : 0);
        if (_playing && !reduced) _drift += step;

        var audio = _playing && values is { Count: > 0 };
        var bass = 0.0;
        if (audio)
        {
            var nb = Math.Max(2, (int)Math.Round(values!.Count * OnsetTracker.LowSplit));
            for (var i = 0; i < Math.Min(nb, values.Count); i++) bass = Math.Max(bass, values[i]);
        }

        _bass.Update(bass, step, audio);

        _found.Clear();
        if (audio) _onsets.Update(values!, seconds, _found);
        else _onsets.Reset();

        // 画布上的 live：没关动画、而且还没退场。退场途中不再迸新的，已经在飞的照样落完。
        var live = !reduced && _fade > 0.02 && _target;

        // 底鼓：已经在收的往前走一拍，新来的按它自己的起音时刻入列。
        for (var i = 0; i < _punches.Count; i++) _punches[i] = _punches[i] with { Age = _punches[i].Age + step };
        _punches.RemoveAll(static p => p.Age >= InstrumentalMotion.PunchLifeSeconds);
        if (live && kicks is not null)
        {
            foreach (var kick in kicks)
            {
                if (!(kick.Age < InstrumentalMotion.PunchLifeSeconds)) continue;
                _punches.Add(kick);
                if (kick.Strength >= InstrumentalMotion.RingStrength
                    && _clock - _lastRing >= InstrumentalMotion.RingMinGapSeconds
                    && !_cover.IsEmpty)
                {
                    _rings.Add(_clock);
                    _lastRing = _clock;
                }
            }
        }

        _punch = InstrumentalMotion.Punch(_punches);

        var lane = spectrum.Lane;
        var scale = Math.Max(0.8, (lane.Baseline - padding) / ReferenceStageHeight);
        foreach (var onset in _found)
        {
            if (live && !lane.IsEmpty)
            {
                _sparks.Emit(
                    onset, lane.Left, lane.Width,
                    xn => lane.Baseline - Math.Max(1, spectrum.LevelAt(xn) * lane.MaxHeight) - 2,
                    scale);
            }
        }

        _sparks.Step(step);
        _rings.RemoveAll(start => _clock - start >= InstrumentalMotion.RingSeconds);

        var pulse = reduced ? 0 : _fade;
        var coverScale = InstrumentalMotion.CoverScale(_punch, _dim, pulse);
        if (Math.Abs(coverScale - _coverScale.ScaleX) > 1e-4 || (coverScale == 1 && _coverScale.ScaleX != 1))
        {
            _coverScale.ScaleX = coverScale;
            _coverScale.ScaleY = coverScale;
        }

        RefreshFlow(_backdrop.RenderSize, force: false);
        _halo.InvalidateVisual();
        _sparksView.InvalidateVisual();
    }

    /// <summary>立刻清场（关窗、测试）。</summary>
    public void Reset()
    {
        _target = false;
        _fade = 0;
        _dim = 1;
        _bass.Reset();
        ClearTransients();
        RefreshFlow(_backdrop.RenderSize, force: true);
    }

    /// <summary>一下一下的东西（踩、火星、细线）全部收掉。</summary>
    private void ClearTransients()
    {
        _punch = 0;
        _punches.Clear();
        _sparks.Clear();
        _rings.Clear();
        _onsets.Reset();
        _coverScale.ScaleX = 1;
        _coverScale.ScaleY = 1;
        _halo.InvalidateVisual();
        _sparksView.InvalidateVisual();
    }

    // ==================== 画 ====================

    internal void RenderBackdrop(DrawingContext dc, Size size)
    {
        if (_flowFrame is null || size.Width <= 0 || size.Height <= 0) return;

        // 那张四分之一分辨率的小图整张拉伸铺满卡片（线性插值 —— 它本来就是糊的）。
        dc.PushClip(Clip(size));
        dc.DrawImage(_flowFrame, new Rect(size));
        dc.Pop();
    }

    /// <summary>
    /// 到点了（每秒 15 次）、或者进出场 / 暂停 / 换封面 / 换配色让它变了，就重画流动封面那张小图。
    /// 定住不动的时候（暂停后、系统关了动画）一张图用到底，不重画。
    /// </summary>
    private void RefreshFlow(Size size, bool force)
    {
        // 藏着的时候一张都不画；露出来时 Wake 会补。
        if (_asleep) return;

        var reduced = !AnimationsEnabled();
        var on = _flowAllowed && _flow is not null && _fade > Settled && size.Width > 0 && size.Height > 0;
        if (!on)
        {
            if (_flowFrame is null) return;
            _flowFrame = null;
            _flowKey = default;
            _backdrop.InvalidateVisual();
            return;
        }

        var veil = InstrumentalMotion.VeilAlpha(_bass.Value, _fade, reduced);
        var key = (size, Quantize(_fade), Quantize(_dim), Quantize(veil), _drift, _flow, _veil);
        if (!force && _flowFrame is not null)
        {
            if (key == _flowKey) return;
            if (_clock - _flowFrameAt < (1 / FlowFps) - 1e-9) return;
        }

        _flowKey = key;
        _flowFrameAt = _clock;
        _flowFrame = DrawFlow(size, veil);
        _backdrop.InvalidateVisual();
    }

    private static int Quantize(double x) => (int)Math.Round(x * 64);

    /// <summary>E1：四份糊掉的封面，大的原地转、小的绕圈走；上面盖一层压暗，字才站得住。画成一张小图。</summary>
    private BitmapSource DrawFlow(Size size, double veil)
    {
        var width = Math.Max(1, (int)Math.Ceiling(size.Width * FlowScale));
        var height = Math.Max(1, (int)Math.Ceiling(size.Height * FlowScale));

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(width / size.Width, height / size.Height));
            for (var i = 0; i < InstrumentalMotion.Copies.Length; i++)
            {
                var (x, y, side, angle) = InstrumentalMotion.Place(i, _drift, size.Width, size.Height);
                var alpha = InstrumentalMotion.CopyAlpha(i, _fade, _dim);
                if (alpha <= Settled || !(side > 0)) continue;

                var m = Matrix.Identity;
                m.Rotate(angle);
                m.Translate(x, y);
                dc.PushTransform(new MatrixTransform(m));
                dc.PushOpacity(alpha);
                dc.DrawImage(_flow, new Rect(-side / 2, -side / 2, side, side));
                dc.Pop();
                dc.Pop();
            }

            if (veil > Settled)
            {
                dc.PushOpacity(veil);
                dc.DrawRectangle(_veilBrush ??= Frozen(new SolidColorBrush(_veil)), null, new Rect(size));
                dc.Pop();
            }

            dc.Pop();
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    internal void RenderHalo(DrawingContext dc, Size size)
    {
        if (_fade <= Settled || size.Width <= 0 || size.Height <= 0) return;

        var reduced = !AnimationsEnabled();
        dc.PushClip(Clip(size));

        // E2：封面身后那圈光，与够强的底鼓荡开的细线。系统关了动画时两样都没有。
        var pulse = reduced ? 0 : _fade;
        if (pulse > Settled && !_cover.IsEmpty && _cover.Width > 0)
        {
            var center = new Point(_cover.X + (_cover.Width / 2), _cover.Y + (_cover.Height / 2));
            var halo = InstrumentalMotion.HaloAlpha(_punch, _dim, pulse);
            if (halo > Settled)
            {
                var radius = _cover.Width * InstrumentalMotion.HaloRadius;
                dc.PushOpacity(halo);
                dc.DrawEllipse(HaloBrush(), null, center, radius, radius);
                dc.Pop();
            }

            foreach (var start in _rings)
            {
                var (grow, a) = InstrumentalMotion.Ring((_clock - start) / InstrumentalMotion.RingSeconds);
                var alpha = a * _dim * pulse;
                if (alpha <= Settled) continue;

                var rect = _cover;
                rect.Inflate(grow, grow);
                dc.PushOpacity(alpha);
                dc.DrawRoundedRectangle(null, RingPen(), rect, _coverRadius + grow, _coverRadius + grow);
                dc.Pop();
            }
        }

        dc.Pop();
    }

    internal void RenderSparks(DrawingContext dc, Size size)
    {
        if (_sparks.Count == 0 || size.Width <= 0 || size.Height <= 0) return;

        dc.PushClip(Clip(size));
        for (var i = 0; i < _sparks.Count; i++)
        {
            ref readonly var p = ref _sparks[i];
            var a = p.Alpha * _fade;
            if (a < 0.01) continue;

            // 大一点的垫一圈淡光：一张两倍大的淡方块，不用 Effect。
            if (p.Size > SparkField.GlowSize)
            {
                dc.DrawRectangle(Cached(1, 0.22 * a), null, new Rect(p.X - p.Size, p.Y - p.Size, p.Size * 2, p.Size * 2));
            }

            dc.DrawRectangle(
                Cached(p.White ? 0 : 1, (p.White ? 0.95 : 0.9) * a), null,
                new Rect(p.X - (p.Size / 2), p.Y - (p.Size / 2), p.Size, p.Size));
        }

        dc.Pop();
    }

    private Geometry Clip(Size size)
    {
        var key = (size, _cornerRadius);
        if (_clip is null || _clipKey != key)
        {
            _clip = Frozen(new RectangleGeometry(new Rect(size), _cornerRadius, _cornerRadius));
            _clipKey = key;
        }

        return _clip;
    }

    /// <summary>光圈：强调色的径向渐变，0.2 倍边长以内满、1.05 倍处落到 0（画布上 Q2 的那两个半径）。</summary>
    private Brush HaloBrush()
    {
        if (_haloBrush is not null) return _haloBrush;

        var clear = Color.FromArgb(0, _accent.R, _accent.G, _accent.B);
        var brush = new RadialGradientBrush
        {
            GradientStops =
            {
                new GradientStop(_accent, 0),
                new GradientStop(_accent, 0.2 / InstrumentalMotion.HaloRadius),
                new GradientStop(clear, 1),
            },
        };
        return _haloBrush = Frozen(brush);
    }

    /// <summary>细线：强调色掺四成白，1.5px。</summary>
    private Pen RingPen() => _ringPen ??= Frozen(new Pen(Frozen(new SolidColorBrush(Lighten(0.4))), 1.5));

    /// <summary>火星的两种颜色（0 = 近白、1 = 强调色掺 35% 白），按 24 档透明度缓存。</summary>
    private Brush Cached(int kind, double alpha)
    {
        var bucket = (int)Math.Round(Math.Clamp(alpha, 0, 1) * AlphaBuckets);
        if (_brushes.TryGetValue((kind, bucket), out var brush)) return brush;

        var baseColor = kind == 0 ? Color.FromRgb(0xF4, 0xF4, 0xF6) : Lighten(0.35);
        var color = Color.FromArgb((byte)Math.Round(255.0 * bucket / AlphaBuckets), baseColor.R, baseColor.G, baseColor.B);
        brush = Frozen(new SolidColorBrush(color));
        _brushes[(kind, bucket)] = brush;
        return brush;
    }

    private Color Lighten(double amount) => Color.FromRgb(
        (byte)Math.Round(_accent.R + ((0xF1 - _accent.R) * amount)),
        (byte)Math.Round(_accent.G + ((0xF1 - _accent.G) * amount)),
        (byte)Math.Round(_accent.B + ((0xF4 - _accent.B) * amount)));

    private static double Settle(double value, double target) => Math.Abs(value - target) <= Settled ? target : value;

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    /// <summary>封面 → 24×24 缩略 → <see cref="CoverBlur"/> → 128×128 的预乘位图。</summary>
    private static BitmapSource? BuildFlow(BitmapSource image)
    {
        if (image.PixelWidth <= 0 || image.PixelHeight <= 0) return null;

        try
        {
            BitmapSource small = new TransformedBitmap(image, new ScaleTransform(
                CoverBlur.SourceSide / (double)image.PixelWidth,
                CoverBlur.SourceSide / (double)image.PixelHeight));
            var converted = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);

            var width = converted.PixelWidth;
            var height = converted.PixelHeight;
            if (width <= 0 || height <= 0) return null;

            var stride = width * 4;
            var pixels = new byte[stride * height];
            converted.CopyPixels(pixels, stride, 0);

            var blurred = CoverBlur.Build(pixels, width, height, stride);
            if (blurred.Length == 0) return null;

            var bitmap = BitmapSource.Create(
                CoverBlur.Size, CoverBlur.Size, 96, 96, PixelFormats.Pbgra32, null, blurred, CoverBlur.Size * 4);
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or InvalidOperationException)
        {
            // 纯附加的效果：算不出来就不画流动封面，别的照旧。
            return null;
        }
    }
}
