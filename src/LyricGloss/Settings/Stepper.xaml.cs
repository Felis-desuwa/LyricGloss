using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
// WinForms 的隐式 using 会带进 System.Drawing 的同名类型，这里锁到 WPF 侧。
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using UserControl = System.Windows.Controls.UserControl;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace LyricGloss.Settings;

/// <summary>
/// 带加减号的数值输入框。
///
/// 外观页那些值（字号、间距、圆角、浓度）都是"微调到顺眼为止"的东西，
/// 让用户反复选中文本再改数字太笨；点一下 ± 就动一格，按住连发，
/// 精确值仍然可以直接敲进去。
/// </summary>
public partial class Stepper : UserControl
{

    /// <summary>值被用户改动时触发。程序赋 <see cref="Value"/> 不触发，避免载入配置时误判成用户操作。</summary>
    public event EventHandler? ValueChanged;

    private double _value;
    private bool _writingText;

    public Stepper()
    {
        InitializeComponent();

        MinusButton.Click += (_, _) => Nudge(-Step);
        PlusButton.Click += (_, _) => Nudge(+Step);

        ValueBox.TextChanged += OnTextChanged;
        ValueBox.LostFocus += (_, _) => WriteText();
        ValueBox.PreviewKeyDown += OnKeyDown;
        ValueBox.PreviewMouseWheel += OnMouseWheel;

        IsEnabledChanged += (_, _) => UpdateChrome();

        // 焦点时边框变朱红、悬停时加深一档 —— 与输入框同一套反馈。
        // 原来 Stepper 获得焦点时边框纹丝不动，而旁边的输入框会变红，两种控件像是两个程序的。
        IsKeyboardFocusWithinChanged += (_, _) => UpdateChrome();
        MouseEnter += (_, _) => UpdateChrome();
        MouseLeave += (_, _) => UpdateChrome();

        // 中区的空白也能点进去编辑：数字只有两三个字符宽，只认那几个像素的话很难点中。
        Center.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource == ValueBox || IsDescendantOfValueBox(e.OriginalSource as DependencyObject)) return;
            ValueBox.Focus();
            ValueBox.SelectAll();
            e.Handled = true;
        };
    }

    /// <summary>数字后面的单位（px、ms、元），浅一档的小字。为空时不占位置。</summary>
    public string? Suffix
    {
        get => SuffixText.Text;
        set
        {
            SuffixText.Text = value ?? string.Empty;
            SuffixText.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    public double Minimum { get; set; }

    public double Maximum { get; set; } = 100;

    public double Step { get; set; } = 1;

    /// <summary>显示与取整用的小数位。0 表示整数。</summary>
    public int Decimals { get; set; }

    public double Value
    {
        get => _value;
        set
        {
            _value = Clamp(value);
            WriteText();
        }
    }

    private void Nudge(double delta)
    {
        var next = Clamp(_value + delta);
        if (Math.Abs(next - _value) < 1e-9) return;

        _value = next;
        WriteText();
        ValueChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnTextChanged(object sender, TextChangedEventArgs e)
    {
        // WriteText 自己写回文本时会再次触发本事件，别把它当成用户输入。
        if (_writingText) return;

        if (!double.TryParse(ValueBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return;
        }

        // 打字中途**不**回写文本框：用户想输 0.05，敲到 "0" 时若立刻夹到下限
        // 并改写文本，后面的字符就再也输不进去了。只在失焦或回车时才规整。
        var clamped = Clamp(parsed);
        if (Math.Abs(clamped - _value) < 1e-9) return;

        _value = clamped;
        ValueChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Up:
                Nudge(+Step);
                e.Handled = true;
                break;
            case Key.Down:
                Nudge(-Step);
                e.Handled = true;
                break;
            case Key.Enter:
                WriteText();
                e.Handled = true;
                break;
        }
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // 只在焦点已经在这个框里时才滚 —— 否则用户滚整页时会把路过的数值一起改掉。
        if (!ValueBox.IsKeyboardFocusWithin) return;

        Nudge(e.Delta > 0 ? +Step : -Step);
        e.Handled = true;
    }

    private double Clamp(double value)
    {
        if (double.IsNaN(value)) return Minimum;

        var rounded = Math.Round(value, Math.Max(0, Decimals), MidpointRounding.AwayFromZero);
        return Math.Clamp(rounded, Minimum, Maximum);
    }

    private void WriteText()
    {
        var text = _value.ToString("F" + Math.Max(0, Decimals), CultureInfo.InvariantCulture);
        if (ValueBox.Text == text) return;

        _writingText = true;
        var caretAtEnd = ValueBox.CaretIndex >= ValueBox.Text.Length;
        ValueBox.Text = text;
        ValueBox.CaretIndex = caretAtEnd ? text.Length : Math.Min(ValueBox.CaretIndex, text.Length);
        _writingText = false;
    }

    private void UpdateChrome()
    {
        Chrome.Background = Theme(IsEnabled ? "Paper" : "HoverFill");
        Chrome.BorderBrush = Theme(
            !IsEnabled ? "Line"
            : IsKeyboardFocusWithin ? "Vermilion"
            : IsMouseOver ? "LineStrong"
            : "Line");
    }

    private bool IsDescendantOfValueBox(DependencyObject? node)
    {
        while (node is not null)
        {
            if (ReferenceEquals(node, ValueBox)) return true;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : null;
        }

        return false;
    }

    private Brush Theme(string key) => (Brush)FindResource(key);
}
