using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LyricGloss.Core.Rendering;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using FlowDirection = System.Windows.FlowDirection;
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;
using Size = System.Windows.Size;

namespace LyricGloss.Bar;

/// <summary>
/// 歌词条上装一行歌词（原文 / 译文）的外壳：放得下照旧，放不下时让那一行改成单行、按字的全宽排、
/// 用平移把整句慢慢露完（「读完停住」，节奏全在 <see cref="MarqueeMath"/>）。用户反馈
/// 「窗口太小的时候让文字自行滑动，让它显示完全」，设计稿 Design 画布「歌词条 · 放不下时滚动」A（2026-11-24）。
///
/// <para>
/// **什么时候滚。** 排版（<c>BarLayout</c>）给这一行几行（<see cref="MaxLines"/>）：折行之后放得下就照旧折行，
/// 一个字都不动；折了 <see cref="MaxLines"/> 行还放不下（或者这一行本来就只给一行），才改成单行滚动。
/// 原来那种情形是省略号，后半句根本看不到。罗马音（<see cref="RubyLineView"/>）本来就是单行，量全宽比一比。
/// 宽度是无穷（并排档：横向 StackPanel 给孩子的宽度是无穷）或者关了动画（<see cref="Enabled"/>）时一律照旧。
/// </para>
///
/// <para>
/// **平移挂在孩子（一层包着字的 Grid）上，不挂在字自己身上。** 粒子消散拍的是整个歌词区、副歌光拍的是字本身，
/// 都用 <c>RenderTargetBitmap.Render(元素)</c> —— 它会带上元素自己的 RenderTransform（<see cref="ElementSnapshot"/> 只按布局偏移裁），
/// 挂在字上的话光拍出来就是挪过的、裁掉一截的。挂在外面那层：拍歌词区时连平移、裁剪、渐隐一起拍进去（旧的一句按它
/// **此刻滚到的位置**化成粒子），拍字时拍到的是整句（光照整句算、再由光层跟着平移）。
/// </para>
///
/// <para>
/// **行高不变。** 单行滚动时这一行只占一行高（字的 LineHeight 是排版写进去的），比排版给的预算只少不多；
/// 不滚的时候孩子照原来的约束量、原样排，产出与加这一层之前逐位相同。
/// </para>
/// </summary>
public sealed class MarqueeLane : System.Windows.Controls.Decorator
{
    private readonly TranslateTransform _shift = new();
    private readonly GradientStop _fadeInStart = new(Color.FromArgb(0, 0, 0, 0), 0);
    private readonly GradientStop _fadeInEnd = new(Color.FromArgb(255, 0, 0, 0), 0);
    private readonly GradientStop _fadeOutStart = new(Color.FromArgb(255, 0, 0, 0), 1);
    private readonly GradientStop _fadeOutEnd = new(Color.FromArgb(0, 0, 0, 0), 1);
    private readonly LinearGradientBrush _mask;
    private readonly RectangleGeometry _clip = new();

    private TextBlock? _text;
    private int _maxLines = 1;
    private bool _enabled = true;
    private bool _singleLine;
    private double _overflow;
    private double _elapsed;
    private Size _arranged;
    private object? _content;

    public MarqueeLane()
    {
        // 渐隐遮罩：横向四个色标，坐标用本地 DIP（Absolute），每帧只挪色标、不新建画刷。
        _mask = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0),
            GradientStops = new GradientStopCollection { _fadeInStart, _fadeInEnd, _fadeOutStart, _fadeOutEnd },
        };
    }

    /// <summary>
    /// 这一行的字（<see cref="TextBlock"/>，在孩子里面）。滚动时由这里把它改成单行、不加省略号，不滚时改回去 ——
    /// XAML 里写的是折行 + 省略号，那是不滚时的样子。
    /// </summary>
    public TextBlock? Text
    {
        get => _text;
        set
        {
            if (ReferenceEquals(_text, value)) return;
            _text = value;
            _singleLine = false;
            InvalidateMeasure();
        }
    }

    /// <summary>排版给这一行几行（<c>BarLayout.OriginalMaxLines</c> / <c>TranslationMaxLines</c>）。</summary>
    public int MaxLines
    {
        get => _maxLines;
        set
        {
            value = Math.Max(1, value);
            if (_maxLines == value) return;
            _maxLines = value;
            InvalidateMeasure();
        }
    }

    /// <summary>允不允许滚。系统关了「动画效果」时为 false：那是使用者明确说过不要动的，照旧用省略号。</summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            InvalidateMeasure();
        }
    }

    /// <summary>字的全宽比这一行多出多少（DIP）；不滚时为 0。</summary>
    public double Overflow => _overflow;

    /// <summary>已经走了多少（DIP，从句首那一头算起）。</summary>
    public double Offset => MarqueeMath.Offset(_overflow, _elapsed);

    /// <summary>此刻左边遮住了多少（DIP）= 字往左挪了多少。从右到左的句子句首在右端，先露右端，见 <see cref="MarqueeMath.HiddenLeft"/>。</summary>
    public double HiddenLeft => MarqueeMath.HiddenLeft(
        _overflow, Offset, _text is { Visibility: Visibility.Visible, FlowDirection: FlowDirection.RightToLeft });

    /// <summary>这一行在滚（放不下、单行）。走完停在句尾时仍然是 true —— 裁剪与左边的渐隐还在。</summary>
    public bool Scrolls => MarqueeMath.Scrolls(_overflow);

    /// <summary>还在动（句首停着也算），要帧。</summary>
    public bool Moving => MarqueeMath.Moving(_overflow, _elapsed);

    /// <summary>
    /// 告诉它这一行此刻显示的是什么（字、罗马音、字号……任何值相等的东西）；变了就重新判断要不要滚。
    ///
    /// **不能靠 TextBlock 自己的排版作废传上来**：一句两行放得下的译文换成三行的，TextBlock 按原来的约束重排，
    /// 量出来还是「两行高、栏那么宽」（多出来的被省略号吃掉），尺寸没变，父元素一个都不会被叫醒 ——
    /// 这一行就一直是省略号、不滚（写测试时撞上的）。渲染层每次排版都调，同样的内容什么都不做。
    /// </summary>
    public void Sync(object? content)
    {
        if (Equals(_content, content)) return;
        _content = content;
        InvalidateMeasure();
    }

    /// <summary>换了一句：回到句首、重新停一秒再走。</summary>
    public void Restart()
    {
        _elapsed = 0;
        UpdateVisual();
    }

    /// <summary>
    /// 往前走 <paramref name="seconds"/> 秒（出帧时调）。返回这一下有没有动。
    /// 一拍最多算 0.1 秒：定时器停过一阵（缩放、窗口藏着）再接上时，第一拍的间隔可能是几秒，不夹的话字会一下跳过去。
    /// </summary>
    public bool Advance(double seconds)
    {
        if (!Moving) return false;
        if (!double.IsFinite(seconds) || seconds <= 0) return false;

        _elapsed += Math.Min(seconds, 0.1);
        UpdateVisual();
        return true;
    }

    protected override Size MeasureOverride(Size constraint)
    {
        var child = Child;
        if (child is null)
        {
            _overflow = 0;
            return default;
        }

        var scroll = _enabled && double.IsFinite(constraint.Width) && NeedsScroll(child, constraint);
        SetSingleLine(child, scroll);

        if (scroll)
        {
            child.Measure(new Size(double.PositiveInfinity, constraint.Height));
            var full = child.DesiredSize.Width;
            _overflow = Math.Max(0, full - constraint.Width);
            return new Size(Math.Min(full, constraint.Width), child.DesiredSize.Height);
        }

        child.Measure(constraint);
        _overflow = 0;
        return child.DesiredSize;
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        var child = Child;
        if (child is null) return arrangeSize;

        // 单行时按字的全宽排（至少这一行宽），这样它不会被布局裁掉、也不会被截成省略号；
        // 露哪一段由平移与裁剪决定。不滚的时候照原来的样子排。
        if (_singleLine) child.Arrange(new Rect(0, 0, Math.Max(child.DesiredSize.Width, arrangeSize.Width), arrangeSize.Height));
        else child.Arrange(new Rect(arrangeSize));

        _arranged = arrangeSize;
        UpdateVisual();
        return arrangeSize;
    }

    /// <summary>
    /// 折成 <see cref="MaxLines"/> 行还放不下吗。字用 <see cref="FormattedText"/> 按同样的字体、字号、行高、宽度折一遍数行数
    /// （与 TextBlock 走的是同一套排版器）；不是字（罗马音那种）就量全宽。
    /// </summary>
    private bool NeedsScroll(UIElement child, Size constraint)
    {
        if (_text is { Visibility: Visibility.Visible } text)
        {
            if (text.Text.Length == 0) return false;
            return LinesNeeded(text, constraint.Width) > _maxLines;
        }

        child.Measure(new Size(double.PositiveInfinity, constraint.Height));
        return child.DesiredSize.Width - constraint.Width > MarqueeMath.MinOverflow;
    }

    private static int LinesNeeded(TextBlock text, double width)
    {
        var dip = VisualTreeHelper.GetDpi(text).PixelsPerDip;
        var typeface = new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch);
        var formatted = new FormattedText(
            text.Text, CultureInfo.CurrentUICulture, text.FlowDirection == FlowDirection.RightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
            typeface, text.FontSize, Brushes.Black, dip)
        {
            Trimming = TextTrimming.None,
        };

        if (formatted.WidthIncludingTrailingWhitespace - width <= MarqueeMath.MinOverflow) return 1;

        // 行高是排版显式写进去的（BarLayout.Line）；没写的话按单行比宽度就够了（那时不会给两行）。
        var lineHeight = text.LineHeight;
        if (!(lineHeight > 0) || !double.IsFinite(lineHeight)) return int.MaxValue;

        formatted.MaxTextWidth = Math.Max(1, width);
        formatted.LineHeight = lineHeight;
        return Math.Max(1, (int)Math.Round(formatted.Height / lineHeight));
    }

    /// <summary>
    /// 字在「单行、不加省略号」与 XAML 里写的「折行、省略号」之间切换。切的时候把字到孩子这一路的排版作废 ——
    /// 只改字自己的属性的话，孩子（外面那层 Grid）的排版仍然有效，同样的约束下 <c>Measure</c> 直接返回旧尺寸。
    /// </summary>
    private void SetSingleLine(UIElement child, bool single)
    {
        if (_singleLine == single) return;
        _singleLine = single;

        if (_text is { } text)
        {
            text.TextWrapping = single ? TextWrapping.NoWrap : TextWrapping.Wrap;
            text.TextTrimming = single ? TextTrimming.None : TextTrimming.CharacterEllipsis;

            for (DependencyObject? node = text; node is not null && !ReferenceEquals(node, this); node = VisualTreeHelper.GetParent(node))
            {
                if (node is UIElement element) element.InvalidateMeasure();
            }
        }

        child.InvalidateMeasure();

        // 动着的字按「动画」那套字形微调画，否则每挪一点字形都要重新贴像素格，看着发抖。
        TextOptions.SetTextHintingMode(this, single ? TextHintingMode.Animated : TextHintingMode.Auto);
    }

    /// <summary>按此刻的偏移挪字、更新裁剪与渐隐。只改渲染属性，不引起排版。</summary>
    private void UpdateVisual()
    {
        var child = Child;
        if (child is null) return;

        if (!Scrolls)
        {
            if (child.RenderTransform is not null && !ReferenceEquals(child.RenderTransform, Transform.Identity)) child.RenderTransform = Transform.Identity;
            if (Clip is not null) Clip = null;
            if (OpacityMask is not null) OpacityMask = null;
            return;
        }

        var hidden = HiddenLeft;
        if (!ReferenceEquals(child.RenderTransform, _shift)) child.RenderTransform = _shift;
        _shift.X = -hidden;

        // 只裁左右：上下留足一整行的余量，字形的上伸下伸、罗马音那一条都不会被切。
        var width = _arranged.Width;
        var height = _arranged.Height;
        _clip.Rect = new Rect(0, -height, Math.Max(0, width), height * 3);
        if (!ReferenceEquals(Clip, _clip)) Clip = _clip;

        var (fadeLeft, fadeRight) = MarqueeMath.Fades(_overflow, hidden);
        if (width <= 0 || (fadeLeft <= 0 && fadeRight <= 0))
        {
            if (OpacityMask is not null) OpacityMask = null;
            return;
        }

        _mask.EndPoint = new Point(width, 0);
        _fadeInEnd.Offset = fadeLeft / width;
        _fadeOutStart.Offset = 1 - (fadeRight / width);
        if (!ReferenceEquals(OpacityMask, _mask)) OpacityMask = _mask;
    }

    /// <summary>
    /// <paramref name="element"/> 外面最近的那一层（一直找到 <paramref name="root"/> 为止），没有就是 null。
    /// 副歌光靠它知道字在哪一行里滚、滚到哪了。
    /// </summary>
    internal static MarqueeLane? Of(DependencyObject element, DependencyObject root)
    {
        for (var node = VisualTreeHelper.GetParent(element); node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is MarqueeLane lane) return lane;
            if (ReferenceEquals(node, root)) return null;
        }

        return null;
    }
}
