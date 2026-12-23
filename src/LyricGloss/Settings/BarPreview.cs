using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using LyricGloss.Bar;
// WinForms 的隐式 using 会带进同名类型，这里全部锁到 WPF 侧。
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using TextBlock = System.Windows.Controls.TextBlock;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace LyricGloss.Settings;

/// <summary>
/// 歌词条页顶上的静态小预览：圆角条、封面、曲名、原文、译文、一排静态频谱，
/// 跟着字号 / 圆角 / 不透明度 / 背景档位 / 频谱开关与样式实时变。
///
/// 两条刻意的限制：
/// · **排版直接调 <see cref="BarLayout.For"/>**，与真的歌词条同一套算式 ——
///   字号调到 30 时真条上原文会被挤掉，预览上也得被挤掉，否则它就是在骗人。
/// · **不实例化 LyricBarWindow。** 那个窗口挂着静态的 CompositionTarget.Rendering（消散效果）、
///   分层窗口与命中测试钩子；在设置窗里 new 一个等于多一个常驻的渲染订阅。
///
/// 尺寸固定按默认的 460×148（<c>AppSettings.BarWidth / BarHeight</c> 的默认值）画，
/// 宽于 1100 的三区分栏不在这里模拟 —— 预览主要服务「还在叠加层模式、想先看看歌词条什么样」的人，
/// 真条在屏幕上时改动本来就即时生效。
/// </summary>
public sealed class BarPreview : Border
{
    public const double BarWidth = 460;
    public const double BarHeight = 148;

    // 示意用的「封面」：一张暖色的日落渐变，歌词条从它取出的深色渐变与柔光照 CoverPalette 的路数手配。
    private static readonly Color CoverA = Color.FromRgb(0xF2, 0x8F, 0x5E);
    private static readonly Color CoverB = Color.FromRgb(0xB8, 0x3B, 0x5E);
    private static readonly Color CoverC = Color.FromRgb(0x5E, 0x2A, 0x6E);
    private static readonly Color PlateFrom = Color.FromRgb(0x55, 0x2D, 0x45);
    private static readonly Color PlateTo = Color.FromRgb(0x20, 0x19, 0x24);

    private static readonly Brush TextBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)));
    private static readonly Brush TextMutedBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xB4, 0xB4, 0xBA)));

    private readonly Grid _bar;
    private readonly Border _plate;
    private readonly Border _glow;
    private readonly Grid _body;
    private readonly Border _cover;
    private readonly StackPanel _text;
    private readonly TextBlock _title;
    private readonly TextBlock _meta;
    private readonly TextBlock _original;
    private readonly TextBlock _translation;
    private readonly SpectrumThumb _spectrum;

    public BarPreview()
    {
        // 「桌面」：几团柔和的色块。亚克力与不透明度要有东西透过来才看得出差别，纯白底上两者一模一样。
        CornerRadius = new CornerRadius(8);
        ClipToBounds = true;
        Background = Frozen(new LinearGradientBrush(
            Color.FromRgb(0xEC, 0xE8, 0xF1), Color.FromRgb(0xF4, 0xE8, 0xE1), new Point(0, 0), new Point(1, 1)));
        Padding = new Thickness(14, 12, 14, 12);

        var desk = new Grid();
        desk.Children.Add(Blob(Color.FromRgb(0xF3, 0xB3, 0x9C), 170, 120, HorizontalAlignment.Left, new Thickness(-30, -40, 0, 0)));
        desk.Children.Add(Blob(Color.FromRgb(0xA8, 0xC3, 0xE9), 200, 140, HorizontalAlignment.Right, new Thickness(0, 10, -40, -50)));

        _plate = new Border
        {
            Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Direction = 270, Opacity = 0.42, Color = Colors.Black },
        };
        _glow = new Border { IsHitTestVisible = false };

        _spectrum = new SpectrumThumb
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            Height = 16,
            Opacity = 0.42,
            Ink = Color.FromRgb(0xF4, 0xDD, 0xD2),
            Accent = Color.FromRgb(0xF6, 0xA2, 0x86),
        };

        _cover = new Border
        {
            Background = Frozen(new LinearGradientBrush(
                new GradientStopCollection { new(CoverA, 0), new(CoverB, 0.55), new(CoverC, 1) },
                new Point(0, 0), new Point(1, 1))),
            VerticalAlignment = VerticalAlignment.Center,
            Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 3, Direction = 270, Opacity = 0.3, Color = Colors.Black },
        };

        // 示意文字是编的，不是任何一首真歌 —— 这个程序从不把歌词写到别处，预览也不破例。
        _title = Line("Paper Lanterns", TextBrush, FontWeights.SemiBold);
        _meta = Line(string.Empty, TextMutedBrush, FontWeights.Normal);
        _original = Line("Hold the light until the morning", TextBrush, FontWeights.SemiBold);
        _translation = Line("把这盏灯捧到天亮", TextMutedBrush, FontWeights.Normal);
        _original.TextWrapping = TextWrapping.Wrap;
        _translation.TextWrapping = TextWrapping.Wrap;

        _text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        _text.Children.Add(_title);
        _text.Children.Add(_meta);
        _text.Children.Add(_original);
        _text.Children.Add(_translation);

        _body = new Grid();
        _body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_text, 1);
        _body.Children.Add(_cover);
        _body.Children.Add(_text);

        // 外面那 6px 是投影留白（BarLayout.PlateInset），和真条的 Root Margin 同一个数。
        var root = new Grid { Margin = new Thickness(BarLayout.PlateInset) };
        root.Children.Add(_plate);
        root.Children.Add(_glow);
        root.Children.Add(_spectrum);
        root.Children.Add(_body);

        _bar = new Grid { Width = BarWidth, Height = BarHeight };
        _bar.Children.Add(root);

        // 窗口窄于 460 + 边距时整体等比缩小，不裁不折。
        var fit = new Viewbox { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Child = _bar };
        desk.Children.Add(fit);
        Child = desk;

        Update(17, 14, 1.0, BarBackdrop.CoverGradient, spectrum: true, BarSpectrumStyle.Horizon);
    }

    /// <summary>按当前设置重排一遍。参数都来自设置页上的控件，不读 AppSettings —— 预览要跟着「还没写回」的值走。</summary>
    public void Update(
        double fontSize, double cornerRadius, double opacity, BarBackdrop backdrop,
        bool spectrum, BarSpectrumStyle style)
    {
        var layout = BarLayout.For(BarWidth, BarHeight, fontSize);

        // 亚克力那一档圆角由系统定（真条上是 8），用户设的数不生效 —— 预览也不该跟着它变。
        var radius = backdrop == BarBackdrop.Acrylic ? 8 : Math.Max(0, cornerRadius);
        _plate.CornerRadius = new CornerRadius(radius);
        _glow.CornerRadius = new CornerRadius(radius);
        _bar.Opacity = Math.Clamp(opacity, 0.3, 1.0);

        switch (backdrop)
        {
            case BarBackdrop.Acrylic:
                // 玻璃：半透明的深色 + 很淡的封面色。离屏渲染抓不到真正的 DWM 模糊，这里只示意「透」。
                _plate.Background = Frozen(new SolidColorBrush(Color.FromArgb(0xB8, 0x26, 0x24, 0x2A)));
                _glow.Background = Glow(Color.FromArgb(0x30, PlateFrom.R, PlateFrom.G, PlateFrom.B));
                break;
            case BarBackdrop.Solid:
                _plate.Background = Frozen(new SolidColorBrush(PlateFrom));
                _glow.Background = null;
                break;
            default:
                _plate.Background = Frozen(new LinearGradientBrush(PlateFrom, PlateTo, new Point(0, 0), new Point(1, 1)));
                _glow.Background = Glow(Color.FromArgb(0x3A, CoverA.R, CoverA.G, CoverA.B));
                break;
        }

        _body.Margin = new Thickness(layout.Padding);

        var hasCover = layout.CoverSize > 0;
        _cover.Visibility = hasCover ? Visibility.Visible : Visibility.Collapsed;
        _cover.Width = _cover.Height = Math.Max(0, layout.CoverSize);
        _cover.CornerRadius = new CornerRadius(layout.CoverRadius);
        _text.Margin = new Thickness(hasCover ? layout.ColumnGap : 0, 0, 0, 0);

        _meta.Text = layout.ShowAlbum ? "Harbor Lights · Night Ferry" : "Harbor Lights";

        // 行高必须显式写进 LineHeight（与真条同一条规矩）：不写的话中文字体的行盒更大，
        // BarLayout 算出来放得下、画出来就会被切掉半行。
        var first = true;
        Place(_title, layout.ShowTitle, layout.TitleSize, 1, layout.RowGap, ref first);
        Place(_meta, layout.ShowMeta, layout.MetaSize, 1, layout.RowGap, ref first);
        Place(_original, layout.ShowOriginal, layout.OriginalSize, layout.OriginalMaxLines, layout.RowGap, ref first);
        Place(_translation, true, layout.TranslationSize, layout.TranslationMaxLines, layout.RowGap, ref first);

        // 频谱：新样式只占歌词那一栏，Legacy 是整条卡片宽、左右让出圆角 —— 与 ApplySpectrumLane 同一个分法。
        _spectrum.Visibility = spectrum ? Visibility.Visible : Visibility.Collapsed;
        _spectrum.Appearance = style;
        if (style == BarSpectrumStyle.Legacy)
        {
            var inset = Math.Max(10, radius);
            _spectrum.Margin = new Thickness(inset, 0, inset, 5);
            _spectrum.Height = 22;
        }
        else
        {
            var left = layout.Padding + (hasCover ? layout.CoverSize + layout.ColumnGap : 0);
            _spectrum.Margin = new Thickness(left, 0, layout.Padding, 6);
            _spectrum.Height = 16;
        }
    }

    private static void Place(TextBlock block, bool show, double size, int maxLines, double gap, ref bool first)
    {
        block.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;

        block.FontSize = size;
        block.LineHeight = BarLayout.Line(size);
        block.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        block.MaxHeight = BarLayout.Line(size) * Math.Max(1, maxLines);
        block.Margin = new Thickness(0, first ? 0 : gap, 0, 0);
        first = false;
    }

    private static TextBlock Line(string text, Brush brush, FontWeight weight) => new()
    {
        Text = text,
        Foreground = brush,
        FontWeight = weight,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    private static Brush Glow(Color color) => Frozen(new RadialGradientBrush(
        new GradientStopCollection { new(color, 0), new(Color.FromArgb(0, color.R, color.G, color.B), 1) })
    {
        Center = new Point(0.16, 0.12),
        GradientOrigin = new Point(0.16, 0.12),
        RadiusX = 0.9,
        RadiusY = 1.1,
    });

    private static FrameworkElement Blob(Color color, double width, double height, HorizontalAlignment align, Thickness margin) => new System.Windows.Shapes.Ellipse
    {
        Width = width,
        Height = height,
        HorizontalAlignment = align,
        VerticalAlignment = align == HorizontalAlignment.Left ? VerticalAlignment.Top : VerticalAlignment.Bottom,
        Margin = margin,
        Fill = Frozen(new RadialGradientBrush(
            Color.FromArgb(0xB0, color.R, color.G, color.B), Color.FromArgb(0, color.R, color.G, color.B))),
        IsHitTestVisible = false,
    };

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
