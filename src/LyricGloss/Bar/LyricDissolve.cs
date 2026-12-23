using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using LyricGloss.Core.Rendering;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace LyricGloss.Bar;

/// <summary>
/// 歌词换行时的粒子消散层：压在整个卡片最上面，不接收鼠标。
///
/// <see cref="Start"/> 必须在**换字之前**调 —— 它当场给旧的那一句拍照，
/// 顺序反了拍到的就是新的一句。之后它自己跟着 <see cref="CompositionTarget.Rendering"/>
/// 逐帧推进，同时给被揭示的那个元素（新的一句）挂一层随扫描线移动的遮罩，
/// 结束时把遮罩摘掉。数全在 <see cref="LyricDissolveMath"/> 里。
/// </summary>
internal sealed class LyricDissolve : FrameworkElement
{
    /// <summary>
    /// 粒子上限。一句满宽的歌词拆出来几千格，分层窗口每帧还要把整张表面交给
    /// UpdateLayeredWindow，这里再画几千个矩形就开始掉帧了。
    /// </summary>
    private const int MaxParticles = 1400;

    /// <summary>alpha 分几档缓存画刷。粒子每帧都在淡，不分档的话每帧要建上千个画刷。</summary>
    private const int AlphaBuckets = 16;

    private readonly Stopwatch _clock = new();
    private readonly Dictionary<(uint Rgb, int Bucket), Brush> _brushes = new();

    private DissolveSeed _seed = DissolveSeed.Empty;
    private ImageSource? _snapshot;
    private Rect _snapshotRect;
    private double _sweepMs;
    private FrameworkElement? _revealed;
    private Func<double>? _revealedRight;
    private bool _subscribed;

    /// <summary>
    /// 同一条扫描线顺带揭示 / 擦除的别的层（副歌辉光的新旧两份）。见 <see cref="Start"/>。
    /// </summary>
    private IReadOnlyList<UIElement> _alsoReveal = [];
    private IReadOnlyList<UIElement> _alsoErase = [];

    /// <summary>扫描线两头各往外多走多远（DIP）。见 <see cref="Start"/> 的 bleed。</summary>
    private double _bleed;

    public LyricDissolve()
    {
        IsHitTestVisible = false;

        // 粒子往右上飘，不裁的话会飘出卡片、画到窗口那圈透明投影带上。
        ClipToBounds = true;
    }

    /// <summary>效果正在播。测试用。</summary>
    internal bool IsRunning => _subscribed;

    /// <summary>
    /// 测试用：把时钟钉在某个毫秒数上。离屏渲染时没有消息泵，
    /// CompositionTarget.Rendering 一次都不会来，不钉住的话永远只能看到第 0 帧。
    /// </summary>
    internal double? ElapsedOverride { get; set; }

    /// <summary>整段扫完要多久（带 bleed 时含两截外扩）。测试用。</summary>
    internal double SweepMilliseconds => Track().Path.TotalMs;

    /// <summary>这一次扫描线的完整路径（字那一段、外扩、各走多久）。测试用。</summary>
    internal SweepPath Plan => Track().Path;

    private double Elapsed => ElapsedOverride ?? _clock.Elapsed.TotalMilliseconds;

    /// <summary>测试用：扫描线在第 <paramref name="elapsedMs"/> 毫秒时的位置（本层坐标）。</summary>
    internal double FrontAt(double elapsedMs) => Track().Path.FrontAt(elapsedMs);

    /// <summary>测试用：旧的一句拍照时所在的矩形（本层坐标）。</summary>
    internal Rect SnapshotRect => _snapshotRect;

    /// <summary>
    /// 扫描线此刻在哪（本层坐标）、走到几成（0–1）。没在扫时为 null。
    ///
    /// 给频谱用：换行时频谱上同一个位置亮一道光。本层与频谱都铺满 <c>Root</c>、都没有边距，
    /// 所以这个坐标原样就是频谱的坐标 —— 给其中任何一个加 Margin，两条线就会错开。
    /// </summary>
    internal (double X, double Progress)? CurrentSweep
    {
        get
        {
            if (!_subscribed || !(_sweepMs > 0)) return null;

            var path = Track().Path;
            var elapsed = Elapsed;
            if (elapsed >= path.TotalMs) return null;

            return (path.FrontAt(elapsed), elapsed / path.TotalMs);
        }
    }

    /// <summary>
    /// 给 <paramref name="source"/> 当前的样子拍照并开始消散。
    /// 拍出来一个字都没有（上一句本来就是空的）时什么都不做。
    /// </summary>
    /// <param name="contentRight">
    /// 新的一句换上之后，<paramref name="source"/> 里文字的右边界（相对它自己）。
    /// 扫描线要走到新旧两句里更靠右的那个才停 —— 只走到旧句为止的话，
    /// 新句比旧句长的那一截要等效果结束才"啪"地一下出现。
    /// 传回调而不是传数：调 Start 的时候新字还没换上、更没排版。
    /// </param>
    /// <param name="alsoReveal">
    /// 同一条扫描线顺带**揭示**的层（新的一句的副歌辉光）。遮罩与揭示新字用的是同一个 front，
    /// 各自换算到自己的本地坐标。扫完摘掉。
    /// </param>
    /// <param name="alsoErase">
    /// 同一条扫描线顺带**擦除**的层（旧的一句的副歌辉光），遮罩与擦旧字那一支相同。
    /// 扫完就藏起来（不等粒子那 500ms）；<see cref="Cancel"/> 也藏 —— 只摘遮罩不藏的话，
    /// 旧光会整块重新冒出来。这一次没播起来（快照为空）时不碰它们，由调用方看 <see cref="IsRunning"/> 自己撤。
    /// </param>
    /// <param name="bleed">
    /// 扫描线两头各往外多走多远（DIP）。辉光比字宽出一圈（外圈光晕 3σ），不外扩的话，
    /// 换行瞬间字左边那截旧光被 front 左侧的全透明区整块擦掉，终点外那截新光要等扫完才一下子冒出来。
    /// 外扩那两截各走一小段固定时长（最多 <see cref="LyricDissolveMath.MaxBleedRollMs"/>），
    /// **字那一段的起止时刻与速度都与不外扩时最多差这么多** —— 同比拉长的话短句要晚好几百毫秒才开始换字，
    /// 见 <see cref="SweepPath"/>。0 = 与加这个参数之前逐位相同。
    /// </param>
    public void Start(
        FrameworkElement source, Func<double> contentRight,
        IReadOnlyList<UIElement>? alsoReveal = null, IReadOnlyList<UIElement>? alsoErase = null, double bleed = 0)
    {
        Cancel();

        var width = source.ActualWidth;
        var height = source.ActualHeight;
        if (width < 1 || height < 1 || source.Visibility != Visibility.Visible) return;

        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (!(dpi > 0) || !double.IsFinite(dpi)) dpi = 1;

        // 拍照那套（开大位图装下偏移、渲完裁回来，以及为什么不能用 VisualBrush）见 ElementSnapshot。
        if (ElementSnapshot.Capture(source, dpi) is not { } shot) return;

        var bitmap = shot.Bitmap;
        var seed = LyricDissolveMath.Seed(
            shot.Pixels, shot.PixelWidth, shot.PixelHeight, dpi, MaxParticles, Environment.TickCount);
        if (seed.IsEmpty) return;

        Point origin;
        try
        {
            origin = source.TransformToVisual(this).Transform(new Point(0, 0));
        }
        catch (InvalidOperationException)
        {
            // 两者不在同一棵可视树上（窗口正在拆），放弃这一次。
            return;
        }

        _seed = seed;
        _snapshot = bitmap;
        _snapshotRect = new Rect(origin, new Size(width, height));
        _sweepMs = LyricDissolveMath.SweepMilliseconds(seed.InkRight - seed.InkLeft);
        _revealed = source;
        _revealedRight = contentRight;
        _alsoReveal = alsoReveal ?? [];
        _alsoErase = alsoErase ?? [];
        _bleed = double.IsFinite(bleed) ? Math.Max(0, bleed) : 0;

        ApplyReveal(0);
        _clock.Restart();
        CompositionTarget.Rendering += OnRendering;
        _subscribed = true;
        InvalidateVisual();
    }

    /// <summary>
    /// 立刻结束，摘掉遮罩。
    ///
    /// 窗口关闭时**必须**调：<see cref="CompositionTarget.Rendering"/> 是静态事件，
    /// 不退订的话它会一直攥着这个元素（连同整个窗口）不放。
    /// </summary>
    public void Cancel()
    {
        if (_subscribed)
        {
            CompositionTarget.Rendering -= OnRendering;
            _subscribed = false;
        }

        _clock.Reset();

        if (_revealed is not null)
        {
            _revealed.OpacityMask = null;
            _revealed = null;
            _revealedRight = null;
        }

        foreach (var element in _alsoReveal) element.OpacityMask = null;

        // 旧光**必须藏起来**，不能只摘遮罩：摘了遮罩它就整块重新亮出来 ——
        // 取消发生在换行途中又来了一次换行、缩放、关窗，三种都是常态。
        foreach (var element in _alsoErase)
        {
            element.OpacityMask = null;
            element.Visibility = Visibility.Hidden;
        }

        _alsoReveal = [];
        _alsoErase = [];
        _bleed = 0;

        if (_snapshot is not null || !_seed.IsEmpty)
        {
            _snapshot = null;
            _seed = DissolveSeed.Empty;
            InvalidateVisual();
        }
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var elapsed = Elapsed;

        ApplyReveal(elapsed);

        if (elapsed >= Track().Path.TotalMs + LyricDissolveMath.MaxParticleLifeMs)
        {
            Cancel();
            return;
        }

        InvalidateVisual();
    }

    /// <summary>
    /// 这一帧扫描线怎么走：字那一段的起点终点与时长、两头外扩多远、外扩那截走多久（<see cref="SweepPath"/>）。
    ///
    /// 字那一段的时长只看旧句墨迹宽度（「长的句子消失快一点短的慢点」），外扩那两截是固定的短时长 ——
    /// 同比拉长的话扫描线要先空走 48 DIP 才碰到字，短句晚好几百毫秒才开始换。
    /// 跨度每帧现算（理由见 <see cref="Sweep"/>），外扩那截的时长也就跟着现算。
    /// bleed 为 0 时逐位就是原来那一套。
    /// </summary>
    private (SweepPath Path, double RevealedX) Track()
    {
        var (start, end, revealedX) = Sweep();
        return (SweepPath.Of(start, end, _sweepMs, _bleed), revealedX);
    }

    /// <summary>
    /// 扫描线的起点与终点，消散层坐标。起点取两句里更靠左的，终点取更靠右的。
    ///
    /// 每帧现算而不是 Start 时算定：Start 那一刻新字还没换上，
    /// 三区档里歌词又是居中的 —— 新句一短，整块的位置就跟着挪了。
    /// </summary>
    private (double Start, double End, double RevealedX) Sweep()
    {
        var oldStart = _snapshotRect.X + _seed.InkLeft;
        var oldEnd = _snapshotRect.X + _seed.InkRight;

        if (_revealed is null || _revealedRight is null) return (oldStart, oldEnd, 0);

        double revealedX;
        try
        {
            revealedX = _revealed.TransformToVisual(this).Transform(new Point(0, 0)).X;
        }
        catch (InvalidOperationException)
        {
            return (oldStart, oldEnd, 0);
        }

        var newRight = _revealedRight();
        var start = Math.Min(oldStart, revealedX);
        var end = Math.Max(oldEnd, revealedX + (double.IsFinite(newRight) ? Math.Max(0, newRight) : 0));
        return (start, end, revealedX);
    }

    /// <summary>新的一句：扫描线左边露出来，右边藏着。测试可以直接调，以便离屏按进度出图。</summary>
    internal void ApplyReveal(double elapsedMs)
    {
        if (_revealed is null) return;

        var (path, revealedX) = Track();

        if (elapsedMs >= path.TotalMs)
        {
            _revealed.OpacityMask = null;
            foreach (var element in _alsoReveal) element.OpacityMask = null;

            // 旧光扫完就撤，不等粒子那 500ms：它已经整条都在扫描线左边、被遮罩擦干净了，
            // 留着遮罩只是每帧多一层中间表面。
            foreach (var element in _alsoErase)
            {
                element.OpacityMask = null;
                element.Visibility = Visibility.Hidden;
            }

            _alsoReveal = [];
            _alsoErase = [];
            return;
        }

        var frontHere = path.FrontAt(elapsedMs);
        _revealed.OpacityMask = RevealMask(frontHere - revealedX);

        // 辉光那两层与新字、旧字共用同一个 front —— 各自换算到自己的本地坐标
        // （它们铺满 Root、不加边距时换算结果就是 front 本身）。
        foreach (var element in _alsoReveal) element.OpacityMask = RevealMask(frontHere - OriginX(element));
        foreach (var element in _alsoErase) element.OpacityMask = EraseMask(frontHere - OriginX(element));
    }

    /// <summary>扫描线左边露出来、右边藏着（本地坐标下的 front）。</summary>
    private static Brush RevealMask(double front)
    {
        var mask = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(front - LyricDissolveMath.SoftEdge, 0),
            EndPoint = new Point(front, 0),
        };
        mask.GradientStops.Add(new GradientStop(Colors.Black, 0));
        mask.GradientStops.Add(new GradientStop(Colors.Transparent, 1));
        mask.Freeze();
        return mask;
    }

    /// <summary>扫描线左边擦掉、右边还在 —— 与 <see cref="OnRender"/> 里擦旧字那一支同一个形状。</summary>
    private static Brush EraseMask(double front)
    {
        var mask = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(front, 0),
            EndPoint = new Point(front + LyricDissolveMath.SoftEdge, 0),
        };
        mask.GradientStops.Add(new GradientStop(Colors.Transparent, 0));
        mask.GradientStops.Add(new GradientStop(Colors.Black, 1));
        mask.Freeze();
        return mask;
    }

    /// <summary>元素左上角在本层坐标里的横坐标。拆窗途中两者不在同一棵树上时当 0。</summary>
    private double OriginX(UIElement element)
    {
        try
        {
            return element.TransformToVisual(this).Transform(new Point(0, 0)).X;
        }
        catch (InvalidOperationException)
        {
            return 0;
        }
    }

    protected override void OnRender(DrawingContext context)
    {
        if (_snapshot is null || _seed.IsEmpty) return;

        var elapsed = Elapsed;
        var path = Track().Path;
        var front = path.FrontAt(elapsed);

        // 旧的一句：只剩扫描线右边那部分。
        if (elapsed < path.TotalMs)
        {
            var local = front - _snapshotRect.X;
            var mask = new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                StartPoint = new Point(local, 0),
                EndPoint = new Point(local + LyricDissolveMath.SoftEdge, 0),
            };
            mask.GradientStops.Add(new GradientStop(Colors.Transparent, 0));
            mask.GradientStops.Add(new GradientStop(Colors.Black, 1));
            mask.Freeze();

            context.PushTransform(new TranslateTransform(_snapshotRect.X, _snapshotRect.Y));
            context.PushOpacityMask(mask);
            context.DrawImage(_snapshot, new Rect(0, 0, _snapshotRect.Width, _snapshotRect.Height));
            context.Pop();
            context.Pop();
        }

        foreach (var particle in _seed.Particles)
        {
            var releaseMs = path.ReachedAt(_snapshotRect.X + particle.X);
            if (!LyricDissolveMath.Evaluate(particle, releaseMs, elapsed,
                    out var x, out var y, out var size, out var alpha))
            {
                continue;
            }

            var bucket = (int)Math.Round(alpha * (AlphaBuckets - 1));
            if (bucket <= 0) continue;

            x += _snapshotRect.X;
            y += _snapshotRect.Y;
            context.DrawRectangle(
                BrushFor(particle.Argb & 0xFFFFFF, bucket), null,
                new Rect(x - (size / 2), y - (size / 2), size, size));
        }
    }

    private Brush BrushFor(uint rgb, int bucket)
    {
        if (_brushes.TryGetValue((rgb, bucket), out var cached)) return cached;

        // 一句歌词只有两三种颜色（原文 / 译文 / ≈），乘以 16 档也就几十个。
        // 但每次切歌配色都换，长时间开着会一直攒 —— 攒多了整个扔掉重建，代价可以忽略。
        if (_brushes.Count > 256) _brushes.Clear();

        var brush = new SolidColorBrush(Color.FromArgb(
            (byte)(bucket * 255 / (AlphaBuckets - 1)),
            (byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF)));
        brush.Freeze();

        _brushes[(rgb, bucket)] = brush;
        return brush;
    }
}
