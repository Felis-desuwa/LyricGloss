using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
// WinForms 的隐式 using 会带进同名类型，这里全部锁到 WPF 侧。
using Brush = System.Windows.Media.Brush;
using Path = System.Windows.Shapes.Path;
using Point = System.Windows.Point;
using Size = System.Windows.Size;
using TextBlock = System.Windows.Controls.TextBlock;

namespace LyricGloss.Settings;

/// <summary>
/// 设置页上的一行：标题 + 一行说明在左，控件在右；长说明折进「详细」。
///
/// 为什么要一个控件而不是继续手抄：原来「标题 + 说明 + 开关」这一段标记手抄了约 15 次，
/// 每一处的字号、边距、说明颜色都略有不同，而且 15 个开关没有一个有可读的名字
/// （读屏只会念「复选框」）。收成一个控件之后这三件事只在一个地方定：
///
/// · 控件原样放进 <see cref="ContentControl.Content"/>（内联内容）——
///   它的 x:Name 仍在窗口的名称域里，code-behind 一行都不用改。
///   放进 ControlTemplate 就不行了：模板里的名字外面拿不到。
/// · 标题自动写成右侧控件的 <see cref="AutomationProperties.NameProperty"/>。
/// · 说明末尾接一个「详细」链接，展开的是原来那段完整说明 —— 一字不删，
///   这个项目的说明文字记录的是「为什么」，只是不该常驻当正文。
///
/// 外观全在 Theme.xaml 的隐式样式里；这里只放行为。
/// </summary>
public class SettingRow : ContentControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(SettingRow),
        new PropertyMetadata(null, (d, _) => ((SettingRow)d).OnTitleChanged()));

    /// <summary>
    /// 一行说明。字符串会接上「详细」链接；也可以放一个元素（比如代码要改写文字的那几句动态说明，
    /// 它们需要一个自己的 x:Name）。
    /// </summary>
    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description), typeof(object), typeof(SettingRow),
        new PropertyMetadata(null, (d, _) => ((SettingRow)d).RebuildDescription()));

    /// <summary>折叠着的完整说明。为 null 时不出现「详细」链接。</summary>
    public static readonly DependencyProperty DetailsProperty = DependencyProperty.Register(
        nameof(Details), typeof(object), typeof(SettingRow),
        new PropertyMetadata(null, (d, _) => ((SettingRow)d).RebuildDescription()));

    public static readonly DependencyProperty IsDetailsOpenProperty = DependencyProperty.Register(
        nameof(IsDetailsOpen), typeof(bool), typeof(SettingRow),
        new FrameworkPropertyMetadata(false, (d, _) => ((SettingRow)d).UpdateLink()));

    /// <summary>常驻、整行铺开的一段说明（放在标题与控件下面）。动态说明、文件路径这类不该折叠、又太长不适合挤在标题下的。</summary>
    public static readonly DependencyProperty NoteProperty = DependencyProperty.Register(
        nameof(Note), typeof(object), typeof(SettingRow), new PropertyMetadata(null));

    /// <summary>控件换到文字下面一行、铺满整行 —— 输入框、下拉这类需要宽度的控件用。</summary>
    public static readonly DependencyProperty StackedProperty = DependencyProperty.Register(
        nameof(Stacked), typeof(bool), typeof(SettingRow), new PropertyMetadata(false));

    private TextBlock? _description;
    private FrameworkElement? _descriptionElement;
    private FrameworkElement? _textPart;
    private bool _pressedOnText;
    private System.Windows.Controls.Button? _link;
    private TextBlock? _linkText;
    private Path? _linkChevron;

    public string? Title
    {
        get => (string?)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public object? Description
    {
        get => GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    public object? Details
    {
        get => GetValue(DetailsProperty);
        set => SetValue(DetailsProperty, value);
    }

    public object? Note
    {
        get => GetValue(NoteProperty);
        set => SetValue(NoteProperty, value);
    }

    public bool IsDetailsOpen
    {
        get => (bool)GetValue(IsDetailsOpenProperty);
        set => SetValue(IsDetailsOpenProperty, value);
    }

    public bool Stacked
    {
        get => (bool)GetValue(StackedProperty);
        set => SetValue(StackedProperty, value);
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();

        if (_textPart is not null)
        {
            _textPart.MouseLeftButtonDown -= OnTextPressed;
            _textPart.MouseLeftButtonUp -= OnTextReleased;
        }

        _description = GetTemplateChild("PART_Description") as TextBlock;
        _descriptionElement = GetTemplateChild("DescriptionElement") as FrameworkElement;
        _textPart = GetTemplateChild("PART_TextPart") as FrameworkElement;

        if (_textPart is not null)
        {
            _textPart.MouseLeftButtonDown += OnTextPressed;
            _textPart.MouseLeftButtonUp += OnTextReleased;
        }

        RebuildDescription();
        UpdateTextCursor();
    }

    protected override void OnContentChanged(object oldContent, object newContent)
    {
        base.OnContentChanged(oldContent, newContent);
        NameContent();
        UpdateTextCursor();
    }

    private void OnTitleChanged() => NameContent();

    /// <summary>
    /// 把标题写成右侧控件的无障碍名字。只在它自己没有名字时写 ——
    /// 显式给过的名字（比如「清除这个快捷键」）比行标题更准。
    /// </summary>
    private void NameContent()
    {
        if (Content is not DependencyObject element || string.IsNullOrEmpty(Title)) return;

        var current = AutomationProperties.GetName(element);
        if (string.IsNullOrEmpty(current) || ReferenceEquals(current, _lastAutoName))
        {
            AutomationProperties.SetName(element, Title);
            _lastAutoName = Title;
        }
    }

    private string? _lastAutoName;

    /// <summary>
    /// 说明那一行：字符串说明 + 行尾的「详细」链接。
    ///
    /// 链接接在同一个 TextBlock 里（InlineUIContainer 装一个小按钮），而不是另起一行：
    /// 它跟着说明文字一起折行，短说明时就挨在句号后面，不会单独占一行把每一行都撑高 18px。
    /// 不用 Hyperlink：中文按字断行，720 宽时「详细」两个字被拆到两行（离屏目检抓到的），
    /// 而 InlineUIContainer 是一个不可分的整体，要折就整个折到下一行。
    /// 说明是元素（动态说明）时，那个元素单独显示，链接落到下一行。
    /// </summary>
    private void RebuildDescription()
    {
        if (_description is null || _descriptionElement is null) return;

        var text = Description as string;
        var element = Description is not null && text is null;
        _descriptionElement.Visibility = element ? Visibility.Visible : Visibility.Collapsed;

        _description.Inlines.Clear();

        if (!string.IsNullOrEmpty(text)) _description.Inlines.Add(new Run(text));

        _link = null;
        if (Details is not null)
        {
            // 链接自己要能拿键盘焦点，否则只用键盘的人永远展不开这段说明。
            // 展开 / 收起只改字和箭头，不重建链接 —— 重建会把刚按过回车的焦点弄丢。
            _linkText = new TextBlock();
            _linkChevron = Chevron();
            var face = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            face.Children.Add(_linkText);
            face.Children.Add(_linkChevron);
            _link = new System.Windows.Controls.Button
            {
                Style = TryFindResource("DetailsLink") as Style,
                Content = face,
                // 嵌在文字行里的元素按行底对齐，而说明文字的 LineHeight=18 把多出来的那 2px 放在了字的下面：
                // 离屏量出来链接比同一行的字高 2px（192 DPI 下 4 个像素）。平移下来对齐基线，不动排版。
                RenderTransform = new TranslateTransform(0, 2),
            };
            _link.Click += (_, _) => IsDetailsOpen = !IsDetailsOpen;

            // 前面垫一个普通空格而不是给按钮加左边距：折行时行尾空格会被吃掉，
            // 链接落到下一行时就顶格，不会凭空缩进一截。
            if (_description.Inlines.Count > 0) _description.Inlines.Add(new Run(" "));
            _description.Inlines.Add(new InlineUIContainer(_link) { BaselineAlignment = BaselineAlignment.Bottom });
            UpdateLink();
        }

        _description.Visibility = _description.Inlines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateLink()
    {
        if (_link is null || _linkText is null || _linkChevron is null) return;

        _linkText.Text = IsDetailsOpen ? "收起" : "详细";
        _linkChevron.Data = Geometry.Parse(IsDetailsOpen ? "M0,4 L3.5,0.5 L7,4" : "M0,0.5 L3.5,4 L7,0.5");
        AutomationProperties.SetName(_link, (IsDetailsOpen ? "收起说明：" : "展开说明：") + Title);
    }

    /// <summary>小 chevron。颜色跟着链接按钮的前景走 —— 悬停时变朱红，箭头也得跟上。</summary>
    private Path Chevron()
    {
        var path = new Path
        {
            StrokeThickness = 1.3,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Margin = new Thickness(4, 1, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            SnapsToDevicePixels = true,
        };
        // 继承下来的 TextElement.Foreground 就是链接按钮此刻的颜色（悬停时是朱红）。绑自己的继承值，不必去找祖先。
        path.SetBinding(Path.StrokeProperty, new System.Windows.Data.Binding
        {
            Path = new PropertyPath(TextElement.ForegroundProperty),
            RelativeSource = System.Windows.Data.RelativeSource.Self,
        });
        return path;
    }

    // ---- 点文字区也能拨开关 ----
    //
    // 开关只有 40x20，而整行有 500 多宽：点在标题、说明上没反应，用户会以为这一行是坏的。
    // 只接在文字区（PART_TextPart：标题 + 一行说明）上，不接整行 —— 展开的详细说明里点一下不该改设置，
    // 「详细」链接自己会把事件标成已处理，也走不到这里。

    private void OnTextPressed(object sender, MouseButtonEventArgs e)
    {
        _pressedOnText = Content is ToggleButton { IsEnabled: true };
    }

    private void OnTextReleased(object sender, MouseButtonEventArgs e)
    {
        if (!_pressedOnText) return;
        _pressedOnText = false;

        if (Content is not ToggleButton { IsEnabled: true } toggle || !IsEnabled) return;

        // 按「在不在链接里」判断，不按类型判断。原来写的是 `OriginalSource is FrameworkContentElement`，
        // 本意是跳过「详细」链接 —— 可链接是 InlineUIContainer 里的 Button（UIElement），而说明文字是
        // Run（FrameworkContentElement）：点在说明文字上时命中测试返回的正是那个 Run，于是这道判断
        // 拦下的恰恰是每一次点在说明上的点击，点同一行文字右边的空白反而能拨。
        if (_link is not null && e.OriginalSource is DependencyObject source && IsWithin(source, _link)) return;

        toggle.IsChecked = toggle.IsChecked != true;
        e.Handled = true;
    }

    private static bool IsWithin(DependencyObject node, DependencyObject ancestor)
    {
        for (var current = node; current is not null;)
        {
            if (ReferenceEquals(current, ancestor)) return true;
            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private void UpdateTextCursor()
    {
        if (_textPart is null) return;
        _textPart.Cursor = Content is ToggleButton ? System.Windows.Input.Cursors.Hand : null;
    }
}

/// <summary>
/// 一张卡片里的行容器：纵向排列，并告诉每一行「要不要在顶上画分隔线」。
///
/// 规则只有一条：**第一条可见的行不画，其余可见的行都画**。按可见性算而不是按位置算 ——
/// 条件显示的行（只对 DeepSeek 出现的字段、没测过就不出现的结果胶囊）折叠时，
/// 它旁边那条线要一起消失，否则会出现两条线叠在一起、或者卡片顶上凭空一道线。
///
/// 在 Measure 里设：行的可见性一变，父面板的 Measure 本来就会重跑。
/// 设的值只影响分隔线的 Hidden/Visible（不是 Collapsed），不改变任何尺寸，
/// 所以不会反过来再触发一轮布局。
/// </summary>
public class RowStack : StackPanel
{
    public static readonly DependencyProperty ShowDividerProperty = DependencyProperty.RegisterAttached(
        "ShowDivider", typeof(bool), typeof(RowStack), new FrameworkPropertyMetadata(false));

    public static bool GetShowDivider(DependencyObject element) => (bool)element.GetValue(ShowDividerProperty);

    public static void SetShowDivider(DependencyObject element, bool value) => element.SetValue(ShowDividerProperty, value);

    protected override Size MeasureOverride(Size constraint)
    {
        var seenVisible = false;
        foreach (UIElement child in InternalChildren)
        {
            if (child is null || child.Visibility == Visibility.Collapsed) continue;

            var show = seenVisible;
            if (GetShowDivider(child) != show) SetShowDivider(child, show);
            seenVisible = true;
        }

        return base.MeasureOverride(constraint);
    }
}

/// <summary>
/// 导航项右侧的小徽标（「● 使用中」）。附加属性而不是另写一个导航控件：
/// 测试按 <c>(RadioButton)FindName("NavLook")</c> 强转，导航项必须还是 RadioButton。
/// </summary>
public static class NavBadge
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(NavBadge), new FrameworkPropertyMetadata(null));

    public static string? GetText(DependencyObject element) => (string?)element.GetValue(TextProperty);

    public static void SetText(DependencyObject element, string? value) => element.SetValue(TextProperty, value);
}
