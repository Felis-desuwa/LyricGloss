using System.Windows;
using System.Windows.Media;
// WinForms 的隐式 using 会带进同名类型，这里全部锁到 WPF 侧。
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace LyricGloss.Settings;

/// <summary>
/// 频谱样式的静态缩略图：设置页里五块样式磁贴，以及歌词条预览底部那一条。
///
/// 为什么不直接拿 <c>Bar/SpectrumView</c> 来画：它带着自己的定时器（收起动画、峰值回落）、
/// 依赖歌词条算好的 <c>SpectrumLane</c>，离屏还得 Update 之后再 UpdateLayout 才拍得到；
/// 设置页只需要「这五种长什么样」的一眼印象，一张画死的图足够，也不会在设置窗里
/// 平白多出五个跑着的定时器。画法照 SpectrumView 的五种样式各取特征：
/// 地平线 = 细线 + 峰值点，镜像 = 上下对称的胶囊，点阵 = 方点，轮廓 = 平滑曲线 + 淡填充，
/// Legacy = 整条的圆角柱。低频在左 —— 和真的那条一致。
/// </summary>
public sealed class SpectrumThumb : FrameworkElement
{
    public static readonly DependencyProperty AppearanceProperty = DependencyProperty.Register(
        nameof(Appearance), typeof(BarSpectrumStyle), typeof(SpectrumThumb),
        new FrameworkPropertyMetadata(BarSpectrumStyle.Horizon, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty InkProperty = DependencyProperty.Register(
        nameof(Ink), typeof(Color), typeof(SpectrumThumb),
        new FrameworkPropertyMetadata(Color.FromRgb(0xEE, 0xE9, 0xE4), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(
        nameof(Accent), typeof(Color), typeof(SpectrumThumb),
        new FrameworkPropertyMetadata(Color.FromRgb(0xF0, 0x8C, 0x74), FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>
    /// 一帧假数据：低频那几根最高（底鼓），中段人声起伏，高频逐渐矮下去。
    /// 取的是 28 段 —— 与轮廓 / Legacy 的真实段数相同；其它样式按宽度重采样。
    /// </summary>
    private static readonly double[] Frame =
    [
        0.78, 0.92, 0.86, 0.64, 0.52, 0.58, 0.70, 0.62, 0.48, 0.56,
        0.66, 0.74, 0.60, 0.50, 0.57, 0.46, 0.40, 0.44, 0.52, 0.38,
        0.33, 0.36, 0.29, 0.31, 0.25, 0.22, 0.18, 0.14,
    ];

    // 峰值点比柱子高出一截，像是刚落下来一点 —— 静态图上靠它认出「地平线」与「点阵」。
    private static readonly double[] Peaks =
    [
        0.90, 0.98, 0.94, 0.76, 0.64, 0.66, 0.80, 0.72, 0.60, 0.66,
        0.76, 0.82, 0.70, 0.62, 0.66, 0.58, 0.52, 0.55, 0.62, 0.50,
        0.44, 0.46, 0.40, 0.41, 0.35, 0.31, 0.27, 0.22,
    ];

    public BarSpectrumStyle Appearance
    {
        get => (BarSpectrumStyle)GetValue(AppearanceProperty);
        set => SetValue(AppearanceProperty, value);
    }

    public Color Ink
    {
        get => (Color)GetValue(InkProperty);
        set => SetValue(InkProperty, value);
    }

    public Color Accent
    {
        get => (Color)GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => new(0, 0);

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 4 || h < 4) return;

        switch (Appearance)
        {
            case BarSpectrumStyle.Mirror: DrawMirror(dc, w, h); break;
            case BarSpectrumStyle.Matrix: DrawMatrix(dc, w, h); break;
            case BarSpectrumStyle.Contour: DrawContour(dc, w, h); break;
            case BarSpectrumStyle.Legacy: DrawLegacy(dc, w, h); break;
            default: DrawHorizon(dc, w, h); break;
        }
    }

    /// <summary>按位置 0..1 在假数据上线性取值 —— 各样式的段数不同，都从同一帧重采样。</summary>
    private static double Sample(double[] data, double t)
    {
        var x = Math.Clamp(t, 0, 1) * (data.Length - 1);
        var i = (int)Math.Floor(x);
        if (i >= data.Length - 1) return data[^1];
        return data[i] + ((data[i + 1] - data[i]) * (x - i));
    }

    private Brush Solid(Color color, double alpha)
    {
        var brush = new SolidColorBrush(Color.FromArgb((byte)Math.Round(alpha * 255), color.R, color.G, color.B));
        brush.Freeze();
        return brush;
    }

    private void DrawHorizon(DrawingContext dc, double w, double h)
    {
        var baseline = h - 1;
        dc.DrawRectangle(Solid(Ink, 0.35), null, new Rect(0, baseline, w, 1));

        var count = Math.Max(6, (int)(w / 5));
        var pitch = w / count;
        var line = Solid(Ink, 0.85);
        var peak = Solid(Accent, 0.95);

        for (var i = 0; i < count; i++)
        {
            var t = (i + 0.5) / count;
            var x = (i * pitch) + (pitch / 2) - 0.75;
            var bar = Sample(Frame, t) * (h - 4);
            dc.DrawRectangle(line, null, new Rect(x, baseline - bar, 1.5, bar));
            var top = baseline - (Sample(Peaks, t) * (h - 4)) - 1.5;
            dc.DrawRectangle(peak, null, new Rect(x, top, 1.5, 1.5));
        }
    }

    private void DrawMirror(DrawingContext dc, double w, double h)
    {
        var mid = h / 2;
        var count = Math.Max(5, (int)(w / 7));
        var pitch = w / count;
        var glow = Solid(Accent, 0.22);
        var body = Solid(Ink, 0.9);

        for (var i = 0; i < count; i++)
        {
            var t = (i + 0.5) / count;
            var half = Math.Max(1.2, Sample(Frame, t) * (mid - 1.5));
            var x = (i * pitch) + (pitch / 2);
            // 辉光是垫一圈更宽的淡胶囊，和真的那条一样不用 DropShadowEffect。
            dc.DrawRoundedRectangle(glow, null, new Rect(x - 2.5, mid - half - 1.5, 5, (half * 2) + 3), 2.5, 2.5);
            dc.DrawRoundedRectangle(body, null, new Rect(x - 1.25, mid - half, 2.5, half * 2), 1.25, 1.25);
        }
    }

    private void DrawMatrix(DrawingContext dc, double w, double h)
    {
        const double Cell = 4;
        const double Dot = 2.6;
        var columns = Math.Max(4, (int)(w / Cell));
        var rows = Math.Max(3, (int)(h / Cell));
        var offsetX = (w - (columns * Cell)) / 2;
        var offsetY = (h - (rows * Cell)) / 2;
        var lit = Solid(Ink, 0.9);
        var dark = Solid(Ink, 0.12);
        var peak = Solid(Accent, 0.95);

        for (var c = 0; c < columns; c++)
        {
            var t = (c + 0.5) / columns;
            var height = (int)Math.Round(Sample(Frame, t) * rows);
            var peakRow = Math.Min(rows - 1, (int)Math.Round(Sample(Peaks, t) * rows));

            for (var r = 0; r < rows; r++)
            {
                // r = 0 是最底下一格。
                var brush = r < height ? lit : r == peakRow ? peak : dark;
                var x = offsetX + (c * Cell) + ((Cell - Dot) / 2);
                var y = offsetY + ((rows - 1 - r) * Cell) + ((Cell - Dot) / 2);
                dc.DrawRectangle(brush, null, new Rect(x, y, Dot, Dot));
            }
        }
    }

    private void DrawContour(DrawingContext dc, double w, double h)
    {
        var points = new List<Point>();
        const int Steps = 40;
        for (var i = 0; i <= Steps; i++)
        {
            var t = (double)i / Steps;
            points.Add(new Point(t * w, h - 1 - (Sample(Frame, t) * (h - 4))));
        }

        var curve = new StreamGeometry();
        using (var ctx = curve.Open())
        {
            ctx.BeginFigure(points[0], isFilled: false, isClosed: false);
            ctx.PolyLineTo(points.Skip(1).ToList(), isStroked: true, isSmoothJoin: true);
        }

        curve.Freeze();

        var area = new StreamGeometry();
        using (var ctx = area.Open())
        {
            ctx.BeginFigure(new Point(0, h), isFilled: true, isClosed: true);
            ctx.PolyLineTo(points, isStroked: false, isSmoothJoin: true);
            ctx.LineTo(new Point(w, h), isStroked: false, isSmoothJoin: false);
        }

        area.Freeze();

        var fill = new LinearGradientBrush(
            Color.FromArgb(0x55, Accent.R, Accent.G, Accent.B),
            Color.FromArgb(0x00, Accent.R, Accent.G, Accent.B),
            new Point(0, 0), new Point(0, 1));
        fill.Freeze();

        dc.DrawGeometry(fill, null, area);
        var pen = new Pen(Solid(Ink, 0.95), 1.4) { LineJoin = PenLineJoin.Round };
        pen.Freeze();
        dc.DrawGeometry(null, pen, curve);
    }

    private void DrawLegacy(DrawingContext dc, double w, double h)
    {
        var count = Math.Max(6, (int)(w / 6));
        var pitch = w / count;
        var width = Math.Max(1.5, pitch * 0.62);
        var bar = Solid(Ink, 0.55);

        for (var i = 0; i < count; i++)
        {
            var t = (i + 0.5) / count;
            var height = Math.Max(width, Sample(Frame, t) * (h - 1));
            var x = (i * pitch) + ((pitch - width) / 2);
            dc.DrawRoundedRectangle(bar, null, new Rect(x, h - height, width, height), width / 2, width / 2);
        }
    }
}
