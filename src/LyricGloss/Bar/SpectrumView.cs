using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using LyricGloss.Core.Audio;
using LyricGloss.Settings;
// UseWPF 与 UseWindowsForms 同时开着，这几个名字二义
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace LyricGloss.Bar;

/// <summary>
/// 频谱画在哪一条上，本元素坐标。
///
/// 由窗口按排版算好了递进来，而不是这里自己猜：新样式只占**歌词那一栏**
/// （堆叠档是封面右边那一列，三区档是中栏），那个位置只有排版知道。
/// </summary>
/// <param name="Baseline">柱子从这条线往上长（镜像波形以它为参照）。</param>
/// <param name="MaxHeight">满格时的高度。</param>
public readonly record struct SpectrumLane(double Left, double Right, double Baseline, double MaxHeight)
{
    public double Width => Right - Left;

    public bool IsEmpty => !(Width > 1) || !(MaxHeight > 0) || !double.IsFinite(Baseline);
}

/// <summary>
/// 那排随音乐跳的频谱，低频在左、高频在右。五种画法见 <see cref="BarSpectrumStyle"/>。
///
/// 自绘一个 <see cref="FrameworkElement"/> 而不是摆几十个 <c>Rectangle</c>：
/// 这东西每秒要重画三十次，每次都去动几十个控件的属性会一路触发布局，
/// 而 <see cref="OnRender"/> 里画几十个矩形是一趟直出。
///
/// 画刷按透明度分桶缓存：每根线的透明度每帧都在变，每帧 new 几十支渐变刷
/// 是白给 GC 的活，而 24 档透明度肉眼分不出和连续的有什么区别。
/// </summary>
public sealed class SpectrumView : FrameworkElement
{
    // ---------- Legacy：最早那一版，数字一个不动 ----------

    /// <summary>
    /// 柱子之间的空隙占一格的比例。
    ///
    /// 0.48 让柱子比空隙还窄一点 —— 这是收音机上那种细条的观感。
    /// 早先用 0.34，柱子粗到像一张柱状图，而且压在译文上抢戏。
    /// </summary>
    private const double GapRatio = 0.48;

    /// <summary>最矮也留一点，全零时是一条细底线而不是凭空消失 —— 那样看着像功能坏了。</summary>
    private const double MinBarHeight = 2;

    // ---------- 新样式 ----------

    /// <summary>
    /// 地平线光栅的线距。**固定节距，不固定根数**：窗口越宽线越多，而不是越粗 ——
    /// 固定根数的话超宽档上是一排粗棒子，和窄档不像同一个东西。
    ///
    /// 7px 是用户在设计稿「频谱密集度」上挑的那一档（原来 10px）。
    /// </summary>
    internal const double HorizonPitch = 7;

    /// <summary>镜像波形的胶囊间距。胶囊比细线宽，间距跟着放大。</summary>
    internal const double MirrorPitch = 13;

    /// <summary>点阵的格子宽度。同样是设计稿上挑的那一档 —— 原来是一列一个频段（28 列），太稀。</summary>
    internal const double MatrixPitch = 8;

    /// <summary>根数按这个倍数取整。拖动窗口时每一像素都换一次根数的话，分析器要一直重建。</summary>
    internal const int BandQuantum = 4;

    /// <summary>两端淡出占整条的比例。硬切的两头看起来像被裁掉的，淡出才像「长在」卡片上。</summary>
    private const double EdgeFade = 0.08;

    /// <summary>
    /// 左端只淡出这么一点。**低频就在最左边** —— 和右端一样淡出 8% 的话，底鼓那几根正好被压暗，
    /// 实机上的表现是「kick 之后这个几乎没动」。
    /// </summary>
    private const double LeftFade = 0.025;

    /// <summary>低频前几根：鼓点脉冲只看它们。</summary>
    private const int PulseBands = 5;

    /// <summary>换行那道光的半宽（占整条的比例）。</summary>
    private const double SweepWidth = 0.05;

    /// <summary>暂停时地平线降到的亮度（相对正常）。整条撤掉的话，恢复播放时会从无到有地「弹」出来。</summary>
    private const double RestingDim = 0.45;

    /// <summary>暂停收拢的速度，与分析器的回落速度同一个数 —— 收回去的手感和平时落下去一样。</summary>
    private const double CollapseRate = 0.22;

    private const int AlphaBuckets = 24;

    private readonly SpectrumPeaks _peaks = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Dictionary<(Kind Kind, int Bucket), Brush> _brushes = new();

    private float[] _values = [];
    private Brush _legacyBrush = Brushes.Transparent;
    private Color _text = Colors.White;
    private Color _accent = Color.FromRgb(0x7E, 0xB6, 0xFF);
    private BarSpectrumStyle _style = BarSpectrumStyle.Horizon;
    private SpectrumLane _lane;
    private bool _resting;
    private double _sweepX = double.NaN;
    private double _sweepStrength;
    private Brush? _contourMask;
    private SpectrumLane _contourMaskLane;
    private Pen? _linePen;
    private Pen? _glowPen;
    private Pen? _peakPen;

    private enum Kind
    {
        Accent,
        Text,
        AccentRise,
        Baseline,
        RestingBaseline,
        Axis,
        ContourFill,
        SweepGlow,
        SweepLine,
        PulseLine,
        PulseGlow,
    }

    public SpectrumView() => IsHitTestVisible = false;

    /// <summary>
    /// 这条这么宽时，这种样式要分析器切多少段。
    ///
    /// 地平线 / 镜像 / 点阵都是**一个元素一个频段**，所以根数 = 元素个数；
    /// 示波轮廓与 Legacy 保持 28 段 —— 轮廓是一条平滑曲线，点越多越毛躁，
    /// 而 Legacy 承诺的是和最早那一版一模一样。
    /// </summary>
    internal static int BandsFor(BarSpectrumStyle style, double laneWidth)
    {
        if (!double.IsFinite(laneWidth) || laneWidth <= 0) return SpectrumMonitor.BandCount;

        var pitch = style switch
        {
            BarSpectrumStyle.Horizon => HorizonPitch,
            BarSpectrumStyle.Mirror => MirrorPitch,
            BarSpectrumStyle.Matrix => MatrixPitch,
            _ => 0,
        };

        if (pitch <= 0) return SpectrumMonitor.BandCount;

        var raw = (int)Math.Round(laneWidth / pitch);
        var quantized = (int)Math.Round(raw / (double)BandQuantum) * BandQuantum;
        return Math.Clamp(quantized, SpectrumMonitor.MinBands, SpectrumMonitor.MaxBands);
    }

    /// <summary>当前这条 + 当前样式要多少段。渲染层每拍拿它去对分析器要。</summary>
    internal int DesiredBands => BandsFor(_style, _lane.Width);

    public BarSpectrumStyle Appearance
    {
        get => _style;
        set
        {
            if (_style == value) return;
            _style = value;
            _peaks.Reset();
            InvalidateVisual();
        }
    }

    public SpectrumLane Lane
    {
        get => _lane;
        set
        {
            if (_lane == value) return;
            _lane = value;
            InvalidateVisual();
        }
    }

    /// <summary>
    /// 暂停中：柱子正在（或已经）收回地平线，地平线压暗。Legacy 不用这个 —— 它暂停时整条撤掉。
    /// </summary>
    public bool Resting
    {
        get => _resting;
        set
        {
            if (_resting == value) return;
            _resting = value;
            InvalidateVisual();
        }
    }

    /// <summary>峰值点，测试用。</summary>
    internal IReadOnlyList<float> Peaks => _peaks.Values;

    /// <summary>
    /// 这一条上横向位置 <paramref name="xn"/>（0–1）处此刻画着的高度（0–1）。
    /// 纯音乐的火星从这里出来（见 <see cref="InstrumentalStage"/>）—— 取画着的那一份而不是分析器的，
    /// 暂停收拢时两者不同，粒子要贴着看得见的柱子顶。
    /// </summary>
    internal double LevelAt(double xn) =>
        _values.Length == 0 || !double.IsFinite(xn) ? 0 : Sample(_values, Math.Clamp(xn, 0, 1) * (_values.Length - 1));

    /// <summary>Legacy 那一档的柱子颜色。</summary>
    public void SetBrush(Brush brush)
    {
        _legacyBrush = brush;
        if (_style == BarSpectrumStyle.Legacy) InvalidateVisual();
    }

    /// <summary>新样式的两种颜色：正文色（峰值点、亮点）与封面强调色（柱子本身）。</summary>
    public void SetColors(Color text, Color accent)
    {
        if (text == _text && accent == _accent) return;

        _text = text;
        _accent = accent;
        _brushes.Clear();
        _linePen = _glowPen = _peakPen = null;
        InvalidateVisual();
    }

    /// <summary>
    /// 歌词换行的扫描线此刻在哪（本元素坐标）、走到几成（0–1）。
    /// 频谱上同一个位置亮一下 —— 擦旧字、揭新字、这道光共用同一条线，同位同速。
    /// </summary>
    public void SetSweep(double x, double progress)
    {
        if (!double.IsFinite(x) || !double.IsFinite(progress) || progress < 0 || progress >= 1)
        {
            ClearSweep();
            return;
        }

        _sweepX = x;
        _sweepStrength = Math.Sin(Math.PI * progress);
    }

    public void ClearSweep()
    {
        _sweepX = double.NaN;
        _sweepStrength = 0;
    }

    /// <summary>喂一帧高度（0–1）。内部会拷一份 —— 源数组来自音频线程，随时会被改写。</summary>
    public void Update(IReadOnlyList<float> values)
    {
        if (values.Count == 0)
        {
            if (_values.Length == 0) return;
            _values = [];
            _peaks.Reset();
            InvalidateVisual();
            return;
        }

        if (_values.Length != values.Count) _values = new float[values.Count];

        for (var i = 0; i < values.Count; i++)
        {
            _values[i] = values[i];
        }

        _peaks.Update(_values, _clock.Elapsed.TotalMilliseconds);
        InvalidateVisual();
    }

    /// <summary>
    /// 暂停后往地平线收一帧。还在动就返回 true —— 窗口的定时器靠它决定什么时候停。
    ///
    /// 不在这里整条清空：收回去之后留一道压暗的地平线，恢复播放时柱子从线上长出来，
    /// 而不是整条从无到有地弹出来。
    /// </summary>
    public bool Collapse()
    {
        var moving = false;
        for (var i = 0; i < _values.Length; i++)
        {
            _values[i] -= (float)(_values[i] * CollapseRate);
            if (_values[i] < 0.004f) _values[i] = 0;
            else moving = true;
        }

        _peaks.Update(_values, _clock.Elapsed.TotalMilliseconds);
        foreach (var peak in _peaks.Values)
        {
            if (peak > 0.004f) moving = true;
        }

        // 收完就清干净。峰值点按加速度落，最后一帧会停在一个几乎为零、但不是零的位置上 ——
        // 下次恢复播放时它会被当成「刚才的峰」再停 320ms。
        if (!moving) _peaks.Reset();

        InvalidateVisual();
        return moving;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (_lane.IsEmpty) return;

        if (_style == BarSpectrumStyle.Legacy)
        {
            RenderLegacy(drawingContext);
            return;
        }

        if (_values.Length == 0)
        {
            // 没有数据但在暂停：只留那道暗线。
            if (_resting) DrawBaseline(drawingContext);
            return;
        }

        switch (_style)
        {
            case BarSpectrumStyle.Mirror:
                RenderMirror(drawingContext);
                break;
            case BarSpectrumStyle.Matrix:
                RenderMatrix(drawingContext);
                break;
            case BarSpectrumStyle.Contour:
                RenderContour(drawingContext);
                break;
            default:
                RenderHorizon(drawingContext);
                break;
        }
    }

    // ==================== Legacy ====================

    private void RenderLegacy(DrawingContext dc)
    {
        var count = _values.Length;
        if (count == 0) return;

        var slot = _lane.Width / count;
        var barWidth = slot * (1 - GapRatio);
        if (barWidth < 1) barWidth = 1;

        var radius = Math.Min(barWidth / 2, 2);

        for (var i = 0; i < count; i++)
        {
            var level = _values[i];
            if (!double.IsFinite(level)) level = 0;

            var height = Math.Max(MinBarHeight, level * _lane.MaxHeight);
            var x = _lane.Left + (i * slot) + ((slot - barWidth) / 2);
            var y = _lane.Baseline - height;

            dc.DrawRoundedRectangle(_legacyBrush, null, new Rect(x, y, barWidth, height), radius, radius);
        }
    }

    // ==================== A 地平线光栅 ====================

    private void RenderHorizon(DrawingContext dc)
    {
        var lane = _lane;
        var dim = _resting ? RestingDim : 1;

        // **一根线一个频段**（用户反馈「一根线对应一个频点」）：根数就是分析器给的段数，
        // 由 BandsFor 按这条的宽度向它要。拿不到（刚换宽度、还没重建）时 Sample 仍会插值，
        // 那只是过渡的一两帧。
        var n = Math.Max(8, _values.Length);
        var pitch = lane.Width / n;
        var last = _values.Length - 1;

        DrawBaseline(dc);
        DrawPulse(dc, lane.Baseline);

        for (var j = 0; j < n; j++)
        {
            var xn = j / (double)(n - 1);
            var level = Sample(_values, xn * last);
            var peak = Sample(_peaks.Values, xn * last);
            var edge = Edge(xn, EdgeFade);
            var boost = Boost(xn);

            var height = Math.Max(1, level * lane.MaxHeight);
            var opacity = Math.Min(1, 0.3 + (0.6 * level) + (0.8 * boost)) * edge * dim;
            var x = lane.Left + (j * pitch) + ((pitch - 2) / 2);

            dc.DrawRoundedRectangle(
                Cached(Kind.AccentRise, opacity), null,
                new Rect(x, lane.Baseline - height, 2, height), 1, 1);

            if (peak > 0.06 && !_resting)
            {
                var top = lane.Baseline - Math.Max(height, peak * lane.MaxHeight) - 4;
                dc.DrawRectangle(Cached(Kind.Text, 0.9 * edge), null, new Rect(x, top, 2, 2));
            }
        }

        if (_sweepStrength <= 0) return;

        // 换行那道光：地平线上一团淡淡的光晕，加一截亮线。
        var glowX = Math.Clamp(_sweepX, lane.Left, lane.Right);
        var strength = 0.25 + (0.75 * _sweepStrength);

        dc.PushOpacity(strength);
        dc.DrawEllipse(Cached(Kind.SweepGlow, 1), null, new Point(glowX, lane.Baseline), 70, 14);
        dc.DrawRectangle(Cached(Kind.SweepLine, 1), null, new Rect(glowX - 70, lane.Baseline, 140, 1));
        dc.Pop();
    }

    // ==================== B 镜像波形 ====================

    private void RenderMirror(DrawingContext dc)
    {
        var lane = _lane;
        var dim = _resting ? RestingDim : 1;
        var n = Math.Max(12, _values.Length);
        var pitch = lane.Width / n;
        var last = _values.Length - 1;

        var axis = lane.Baseline - 2;
        var maxHalf = lane.MaxHeight / 2;

        // 往下那一半不能出卡片：窄档的下内边距只有十来像素，满格时会探出底边。
        if (ActualHeight > 0) maxHalf = Math.Min(maxHalf, Math.Max(2, ActualHeight - axis - 1));

        dc.DrawRectangle(Cached(Kind.Axis, dim), null, new Rect(lane.Left, axis, lane.Width, 1));
        DrawPulse(dc, axis);

        for (var j = 0; j < n; j++)
        {
            var xn = j / (double)(n - 1);
            var level = Sample(_values, xn * last);
            var edge = Edge(xn, 0.06);
            var boost = Boost(xn);

            var half = Math.Max(0.75, level * maxHalf);
            var opacity = Math.Min(1, 0.35 + (0.65 * level) + (0.7 * boost)) * edge * dim;
            var x = lane.Left + (j * pitch) + ((pitch - 3) / 2);

            // 辉光：身后垫一圈更宽、更淡的胶囊。真用 DropShadowEffect 的话整条每帧都要过一遍模糊，
            // 而这个窗口是分层窗口，每帧的代价都会算进 UpdateLayeredWindow 里。
            var glow = ((0.5 * level) + (0.5 * boost)) * 0.35 * edge * dim;
            if (glow > 0.01)
            {
                dc.DrawRoundedRectangle(
                    Cached(Kind.Accent, glow), null,
                    new Rect(x - 2, axis - half - 2, 7, (half * 2) + 4), 3.5, 3.5);
            }

            dc.DrawRoundedRectangle(
                Cached(Kind.Accent, opacity), null,
                new Rect(x, axis - half, 3, half * 2), 1.5, 1.5);
        }
    }

    // ==================== C 点阵 ====================

    private void RenderMatrix(DrawingContext dc)
    {
        var lane = _lane;
        var dim = _resting ? RestingDim : 1;
        var cols = _values.Length;
        var rows = Math.Clamp((int)((lane.MaxHeight + 5) / 4), 3, 6);
        var pitch = lane.Width / cols;
        var floor = lane.Baseline + 2;

        // 每列两个点要 7px，窄档（380 宽时一列只有 9px）上两列之间只剩两像素，
        // 离屏目检里整条挤成一片。一列放不下两个点时就只放一个，格子感才留得住。
        var dots = pitch >= 12 ? 2 : 1;
        var block = (dots * 4) - 1;

        for (var c = 0; c < cols; c++)
        {
            var level = Math.Clamp(_values[c], 0f, 1f);
            var peak = c < _peaks.Values.Count ? _peaks.Values[c] : 0;
            var lit = (int)Math.Round(level * rows);
            var peakRow = Math.Min(rows, (int)Math.Ceiling(peak * rows)) - 1;
            var xn = cols == 1 ? 0 : c / (double)(cols - 1);
            var boost = Boost(xn);

            for (var r = 0; r < rows; r++)
            {
                Brush brush;
                if (r < lit)
                {
                    brush = r == lit - 1
                        ? Cached(Kind.Text, 0.95 * dim)
                        : Cached(Kind.Accent, Math.Min(1, 0.38 + (0.08 * r) + (0.5 * boost)) * dim);
                }
                else if (r == peakRow && !_resting)
                {
                    brush = Cached(Kind.Text, 0.6);
                }
                else
                {
                    // 没亮的点留一层暗格：点阵之所以是点阵，靠的就是看得见格子本身。
                    brush = Cached(Kind.Accent, (0.07 + (0.35 * boost)) * dim);
                }

                var y = floor - ((r + 1) * 4) + 1;
                for (var q = 0; q < dots; q++)
                {
                    var x = lane.Left + (c * pitch) + ((pitch - block) / 2) + (q * 4);
                    dc.DrawRectangle(brush, null, new Rect(x, y, 3, 3));
                }
            }
        }
    }

    // ==================== D 示波轮廓 ====================

    private void RenderContour(DrawingContext dc)
    {
        var lane = _lane;
        var dim = _resting ? RestingDim : 1;
        var count = _values.Length;
        var height = lane.MaxHeight;

        var points = new Point[count];
        var peaks = new Point[count];
        for (var i = 0; i < count; i++)
        {
            var x = lane.Left + (count == 1 ? 0 : i / (double)(count - 1) * lane.Width);
            points[i] = new Point(x, lane.Baseline - (Math.Clamp(_values[i], 0f, 1f) * height));

            var peak = i < _peaks.Values.Count ? _peaks.Values[i] : 0;
            peaks[i] = new Point(x, lane.Baseline - (peak * height) - 2);
        }

        dc.PushOpacityMask(ContourMask(lane));

        DrawBaseline(dc);
        DrawPulse(dc, lane.Baseline);

        var line = Curve(points, lane.Baseline, closeTo: null);
        var area = Curve(points, lane.Baseline, closeTo: lane);

        dc.PushOpacity(dim);
        dc.DrawGeometry(Cached(Kind.ContourFill, 1), null, area);
        if (!_resting) dc.DrawGeometry(null, PeakPen(), Curve(peaks, lane.Baseline, closeTo: null));
        dc.DrawGeometry(null, GlowPen(), line);
        dc.DrawGeometry(null, LinePen(), line);
        dc.Pop();

        if (_sweepStrength > 0)
        {
            var x = Math.Clamp(_sweepX, lane.Left, lane.Right);
            var xn = (x - lane.Left) / lane.Width;
            var y = lane.Baseline - (Sample(_values, xn * (count - 1)) * height);
            dc.DrawEllipse(Cached(Kind.Text, _sweepStrength), null, new Point(x, y), 2.5, 2.5);
        }

        dc.Pop();
    }

    /// <summary>
    /// 过各点的平滑曲线（Catmull-Rom 转三次贝塞尔）。控制点的纵坐标夹在地平线以上 ——
    /// 不夹的话两个相邻的零点之间会下探到线下面，像曲线漏了。
    /// </summary>
    private static StreamGeometry Curve(Point[] points, double baseline, SpectrumLane? closeTo)
    {
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(points[0], closeTo is not null, closeTo is not null);

            for (var i = 0; i < points.Length - 1; i++)
            {
                var p0 = points[Math.Max(0, i - 1)];
                var p1 = points[i];
                var p2 = points[i + 1];
                var p3 = points[Math.Min(points.Length - 1, i + 2)];

                var c1 = new Point(p1.X + ((p2.X - p0.X) / 6), Math.Min(baseline, p1.Y + ((p2.Y - p0.Y) / 6)));
                var c2 = new Point(p2.X - ((p3.X - p1.X) / 6), Math.Min(baseline, p2.Y - ((p3.Y - p1.Y) / 6)));
                ctx.BezierTo(c1, c2, p2, true, true);
            }

            if (closeTo is { } lane)
            {
                ctx.LineTo(new Point(lane.Right, baseline), false, false);
                ctx.LineTo(new Point(lane.Left, baseline), false, false);
            }
        }

        geometry.Freeze();
        return geometry;
    }

    private Brush ContourMask(SpectrumLane lane)
    {
        if (_contourMask is not null && _contourMaskLane == lane) return _contourMask;

        var mask = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(lane.Left, 0),
            EndPoint = new Point(lane.Right, 0),
        };
        mask.GradientStops.Add(new GradientStop(Colors.Transparent, 0));
        mask.GradientStops.Add(new GradientStop(Colors.Black, LeftFade));
        mask.GradientStops.Add(new GradientStop(Colors.Black, 0.93));
        mask.GradientStops.Add(new GradientStop(Colors.Transparent, 1));
        mask.Freeze();

        _contourMask = mask;
        _contourMaskLane = lane;
        return mask;
    }

    private Pen LinePen() => _linePen ??= Frozen(new Pen(new SolidColorBrush(_accent), 1.5)
    {
        LineJoin = PenLineJoin.Round,
        StartLineCap = PenLineCap.Round,
        EndLineCap = PenLineCap.Round,
    });

    private Pen GlowPen() => _glowPen ??= Frozen(new Pen(new SolidColorBrush(WithAlpha(_accent, 0.25)), 4)
    {
        LineJoin = PenLineJoin.Round,
        StartLineCap = PenLineCap.Round,
        EndLineCap = PenLineCap.Round,
    });

    private Pen PeakPen() => _peakPen ??= Frozen(new Pen(new SolidColorBrush(WithAlpha(_text, 0.4)), 1)
    {
        DashStyle = new DashStyle([1, 3], 0),
    });

    // ==================== 共用 ====================

    /// <summary>一条 1px 的地平线，两头淡出。暂停时压暗而不是撤掉。</summary>
    private void DrawBaseline(DrawingContext dc)
    {
        var lane = _lane;
        if (_style == BarSpectrumStyle.Mirror)
        {
            dc.DrawRectangle(Cached(Kind.Axis, RestingDim), null, new Rect(lane.Left, lane.Baseline - 2, lane.Width, 1));
            return;
        }

        var kind = _resting ? Kind.RestingBaseline : Kind.Baseline;
        dc.DrawRectangle(Cached(kind, 1), null, new Rect(lane.Left, lane.Baseline, lane.Width, 1));
    }

    /// <summary>
    /// 鼓点脉冲：低频顶起来的那一下，地平线从左边亮一下、泛起一团光。
    ///
    /// 柱子本身只有十几像素高，底鼓把最左边几根顶满也就是那一小块在动；
    /// 让整条地平线跟着「呼吸」一下，节奏才从一个角落扩散到整条上。
    /// 取平方：只有真正的重拍才亮，平时那些中等高度的低频不算数，否则整条一直在闪。
    /// </summary>
    private void DrawPulse(DrawingContext dc, double y)
    {
        if (_resting || _values.Length == 0) return;

        var bass = 0f;
        for (var i = 0; i < Math.Min(PulseBands, _values.Length); i++)
        {
            bass = Math.Max(bass, _values[i]);
        }

        var pulse = Math.Pow(Math.Clamp(bass, 0f, 1f), 2);
        if (pulse < 0.05) return;

        var lane = _lane;
        dc.DrawEllipse(
            Cached(Kind.PulseGlow, pulse), null,
            // 圆心与横半径相等：光晕左沿正好落在这一条的左端，不画出界。
            new Point(lane.Left + (lane.Width * 0.28), y), lane.Width * 0.28, 10);
        dc.DrawRectangle(Cached(Kind.PulseLine, pulse), null, new Rect(lane.Left, y, lane.Width, 1));
    }

    /// <summary>换行那道光在 <paramref name="xn"/>（0–1）处有多亮。</summary>
    private double Boost(double xn)
    {
        if (_sweepStrength <= 0 || _lane.Width <= 0) return 0;

        var sweep = (_sweepX - _lane.Left) / _lane.Width;
        var distance = (xn - sweep) / SweepWidth;

        // 起止两头也淡进淡出，免得光一下子冒出来、一下子没了。
        return Math.Exp(-distance * distance) * Math.Min(1, _sweepStrength * 3);
    }

    /// <summary>两端淡出。左端只淡一点点（见 <see cref="LeftFade"/>），右端淡 <paramref name="width"/>。</summary>
    private static double Edge(double xn, double width) =>
        Smooth(0, Math.Min(width, LeftFade), xn) * Smooth(0, width, 1 - xn);

    private static double Smooth(double from, double to, double x)
    {
        var u = Math.Clamp((x - from) / (to - from), 0, 1);
        return u * u * (3 - (2 * u));
    }

    /// <summary>在相邻两个频段之间线性插值。线比频段多的时候靠它，不插值会一段一段地台阶。</summary>
    internal static double Sample(IReadOnlyList<float> values, double position)
    {
        if (values.Count == 0) return 0;

        var last = values.Count - 1;
        var clamped = Math.Clamp(position, 0, last);
        var i = (int)Math.Floor(clamped);
        var j = Math.Min(last, i + 1);
        var f = clamped - i;

        var a = Math.Clamp(values[i], 0f, 1f);
        var b = Math.Clamp(values[j], 0f, 1f);
        return a + ((b - a) * f);
    }

    private Brush Cached(Kind kind, double alpha)
    {
        var bucket = (int)Math.Round(Math.Clamp(alpha, 0, 1) * AlphaBuckets);
        if (_brushes.TryGetValue((kind, bucket), out var brush)) return brush;

        var a = bucket / (double)AlphaBuckets;
        brush = kind switch
        {
            Kind.Text => new SolidColorBrush(WithAlpha(_text, a)),
            Kind.AccentRise => Vertical(WithAlpha(_accent, a), WithAlpha(_accent, a * 0.18)),
            Kind.Baseline => Horizontal(WithAlpha(_text, 0.2 * a), 0.10),
            Kind.RestingBaseline => Horizontal(WithAlpha(_text, 0.2 * RestingDim * a), 0.10),
            Kind.Axis => Horizontal(WithAlpha(_accent, 0.28 * a), 0.5),
            // 填充：顶上最浓、往下淡出到地平线（相对填充区域自己的外框）。
            Kind.ContourFill => Vertical(WithAlpha(_accent, 0), WithAlpha(_accent, 0.34 * a)),
            Kind.SweepGlow => Radial(WithAlpha(_accent, 0.55 * a)),
            Kind.SweepLine => Horizontal(WithAlpha(_text, 0.95 * a), 0.5),
            Kind.PulseLine => FromLeft(WithAlpha(_accent, 0.85 * a)),
            Kind.PulseGlow => Radial(WithAlpha(_accent, 0.4 * a)),
            _ => new SolidColorBrush(WithAlpha(_accent, a)),
        };

        brush.Freeze();
        _brushes[(kind, bucket)] = brush;
        return brush;
    }

    /// <summary>底部 <paramref name="bottom"/> 到顶部 <paramref name="top"/> 的竖向渐变（相对每个图形自己的外框）。</summary>
    private static Brush Vertical(Color bottom, Color top)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 1), EndPoint = new Point(0, 0) };
        brush.GradientStops.Add(new GradientStop(bottom, 0));
        brush.GradientStops.Add(new GradientStop(top, 1));
        return brush;
    }

    /// <summary>横向：两头透明，<paramref name="shoulder"/> 处到达 <paramref name="color"/>。0.5 = 只在正中最亮。</summary>
    private static Brush Horizontal(Color color, double shoulder)
    {
        var clear = WithAlpha(color, 0);
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        brush.GradientStops.Add(new GradientStop(clear, 0));
        brush.GradientStops.Add(new GradientStop(color, shoulder));
        brush.GradientStops.Add(new GradientStop(color, 1 - shoulder));
        brush.GradientStops.Add(new GradientStop(clear, 1));
        return brush;
    }

    /// <summary>从左往右淡下去：低频在左，脉冲的光从那一头来。</summary>
    private static Brush FromLeft(Color color)
    {
        var clear = WithAlpha(color, 0);
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        brush.GradientStops.Add(new GradientStop(clear, 0));
        brush.GradientStops.Add(new GradientStop(color, LeftFade));
        brush.GradientStops.Add(new GradientStop(WithAlpha(color, color.A / 255.0 * 0.35), 0.5));
        brush.GradientStops.Add(new GradientStop(clear, 1));
        return brush;
    }

    private static Brush Radial(Color center)
    {
        var brush = new RadialGradientBrush();
        brush.GradientStops.Add(new GradientStop(center, 0));
        brush.GradientStops.Add(new GradientStop(WithAlpha(center, 0), 1));
        return brush;
    }

    private static Color WithAlpha(Color color, double alpha) =>
        Color.FromArgb((byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255), color.R, color.G, color.B);

    private static Pen Frozen(Pen pen)
    {
        pen.Freeze();
        return pen;
    }
}
