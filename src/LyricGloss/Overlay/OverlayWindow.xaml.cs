using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Settings;
// WinForms 的隐式 using 会引入同名的 System.Drawing 类型，这里明确用 WPF 的
using FontFamily = System.Windows.Media.FontFamily;
using Size = System.Windows.Size;

namespace LyricGloss.Overlay;

/// <summary>
/// 译文叠加窗口。
///
/// 几个刻意的设计：
/// - **窗口 = 歌词面板矩形**。这样裁剪是免费的：译文再长也不可能画到播放栏或窗口外。
/// - **不置顶**。窗口被插到 Apple Music 正上方一层而不是 TOPMOST，
///   于是别的程序盖住 Apple Music 时译文会跟着一起被盖住，符合直觉。
/// - **点击穿透**。WS_EX_TRANSPARENT 保证用户点译文区域时事件照常打到 Apple Music，
///   点击歌词跳转不会被挡。
/// </summary>
public partial class OverlayWindow : Window
{
    private static readonly Duration FadeDuration = new(TimeSpan.FromMilliseconds(120));
    private static readonly Duration ShiftDuration = new(TimeSpan.FromMilliseconds(120));

    /// <summary>位移超过这个距离就不做平移动画了，直接跳过去 —— 那是跳转不是滚动。</summary>
    private const double MaxAnimatedShift = 200;

    /// <summary>行高相对字号的经验系数，用于按行数换算高度上限。</summary>
    private const double LineHeightFactor = 1.4;

    /// <summary>自动缩字号的两道下限：不低于算出字号的七成，也不低于 11px。</summary>
    private const double MinFitRatio = 0.7;

    private const double MinFitFontSize = 11;

    /// <summary>每次缩多少。0.5px 一档，既不会缩过头，最多也就试十来次。</summary>
    private const double FitStep = 0.5;

    /// <summary>
    /// 连续多少帧"写了位置却没生效"才算真的卡住。
    /// 单帧对不上是正常的 —— 窗口刚 Show 出来、宿主正在被拖动时都会短暂不一致，
    /// 常态 200ms 一帧，10 帧约 2 秒，到这个份上就不是抖动了。
    /// </summary>
    private const int StuckFrames = 10;

    private nint _hwnd;
    private double _dpiScale = 1.0;
    private nint _lastOwner;
    private string _lastText = string.Empty;
    private double _lastTop = double.NaN;

    // 量文字要走一次 Measure，输入没变就别重算 —— 急速采集时一秒有三十来帧。
    private string _fitText = string.Empty;
    private double _fitWidth;
    private double _fitBudget;
    private double _fitBaseSize;
    private double _fitResult;

    private readonly FailureGate _placeGate = new("定位");
    private readonly FailureGate _restackGate = new("重排 Z 序");
    private readonly FailureGate _readRectGate = new("读窗口矩形");
    private readonly FailureGate _stuckGate = new("位置写入");
    private Win32.RECT _lastTarget;
    private int _stuckStreak;

    public OverlayWindow() => InitializeComponent();

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var source = (HwndSource)PresentationSource.FromVisual(this)!;
        _hwnd = source.Handle;
        _dpiScale = source.CompositionTarget?.TransformToDevice.M11 ?? 1.0;

        // 点击穿透 + 不抢焦点 + 不进 Alt+Tab。
        var exStyle = Win32.GetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE);
        exStyle |= Win32.WS_EX_LAYERED | Win32.WS_EX_TRANSPARENT
                   | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TOOLWINDOW;

        // 这一步失败后果很具体：WS_EX_TRANSPARENT 没设上，叠加层就会把点击吃掉，
        // 用户点歌词跳转会失灵。只在启动时跑一次，直接记，不用节流。
        Marshal.SetLastSystemError(0);
        if (Win32.SetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE, exStyle) == 0
            && Marshal.GetLastPInvokeError() != 0)
        {
            Log.Write($"[定位] 设置扩展样式失败：错误码={Marshal.GetLastPInvokeError()} 句柄=0x{_hwnd:X}");
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        // 用户把 Apple Music 拖到了不同缩放比例的显示器上，
        // 之后所有物理像素 → 逻辑单位的换算都要用新比例。
        _dpiScale = newDpi.DpiScaleX;
    }

    /// <summary>隐藏译文。宿主失格、歌词页关闭、没有高亮行时调用。</summary>
    public void HideOverlay()
    {
        if (!IsVisible && Plate.Opacity == 0) return;

        _lastText = string.Empty;
        _lastTop = double.NaN;
        Plate.BeginAnimation(OpacityProperty, null);
        Plate.Opacity = 0;
        Hide();
    }

    /// <summary>
    /// 渲染一句译文。
    /// 调用方保证 text 确实属于 snapshot.CurrentLine —— 指纹与下标校验在上层完成，
    /// 这里只负责画。
    /// </summary>
    public void Render(
        LyricSnapshot snapshot, string text, OverlayStyle style, AppSettings settings, nint ownerHwnd)
    {
        var current = snapshot.CurrentLine;
        if (current is null || !current.IsVisible || snapshot.PanelRect.IsEmpty || style.AvailableHeight <= 0)
        {
            HideOverlay();
            return;
        }

        // Show() 必须在定位之前：WPF 的 Show() 会重新应用它自己记的 Left/Top，
        // 放在后面会把 SetWindowPos 的结果直接盖掉。
        if (!IsVisible) Show();

        EnsurePanelBounds(snapshot.PanelRect, ownerHwnd);
        ApplyStyle(style, settings);

        // 相对面板左上角的偏移，再换算成 WPF 的逻辑单位。
        var left = (current.Rect.Left - snapshot.PanelRect.Left) / _dpiScale;
        var top = (current.Rect.Bottom + settings.Gap - snapshot.PanelRect.Top) / _dpiScale;
        var width = current.Rect.Width / _dpiScale;

        // 量文字要在文本落进去之后，所以这一步提到定字号之前。
        if (!string.Equals(text, _lastText, StringComparison.Ordinal)) Translation.Text = text;

        // 底板的左右内边距不该从歌词行的宽度里扣 —— 那会让译文比原文窄一圈，
        // 本来一行放得下的句子被挤到第二行。把底板整体左移一个内边距，
        // 译文的文字区就和歌词行严丝合缝地对齐。
        var padding = Plate.Padding;
        var textWidth = Math.Max(1, width);
        Plate.MaxWidth = textWidth + padding.Left + padding.Right;

        FitText(style, settings, textWidth, Math.Max(1, style.AvailableHeight / _dpiScale));

        Canvas.SetLeft(Plate, left - padding.Left);

        AnimateTo(top);

        _lastTop = top;
        _lastText = text;

        FadeIn();
    }

    /// <summary>
    /// 把字号压到译文真能放得下为止。
    ///
    /// 原来是"算出字号 → 放不下就用省略号截掉"，于是任何需要折行的句子都只显示前半截：
    /// 歌词行之间的空档只有 32px，而两行 18px 的译文要 53px，**永远**放不下，
    /// 长句必然被砍。现在先量一遍，放不下就一档一档缩。
    ///
    /// 缩字号会自动优先选"少一行"的解 —— 少一行比小两号省得多，
    /// 所以多数句子的结果是"稍微小一点、但完整地排成一行"，而不是挤成两行小字。
    /// 缩到下限仍放不下才退回截断。
    /// </summary>
    private void FitText(OverlayStyle style, AppSettings settings, double textWidth, double available)
    {
        var vertical = Plate.Padding.Top + Plate.Padding.Bottom;
        var budget = Math.Max(1, available - vertical);
        var baseSize = style.FontSize / _dpiScale;

        var cached = string.Equals(Translation.Text, _fitText, StringComparison.Ordinal)
                     && Math.Abs(textWidth - _fitWidth) < 0.5
                     && Math.Abs(budget - _fitBudget) < 0.5
                     && Math.Abs(baseSize - _fitBaseSize) < 0.01;

        if (!cached)
        {
            _fitResult = FitFontSize(Translation, baseSize, textWidth, budget);
            _fitText = Translation.Text;
            _fitWidth = textWidth;
            _fitBudget = budget;
            _fitBaseSize = baseSize;

            if (_fitResult < baseSize - 0.01)
            {
                Log.Write($"[渲染] 空档不够，字号 {baseSize:0.#} → {_fitResult:0.#}"
                          + $"（可用 {budget:0.#}px，宽 {textWidth:0.#}px）");
            }
        }

        Translation.FontSize = _fitResult;

        // 仍然留着高度上限：缩到下限还放不下的极端长句得截断，
        // 不能让它把下一句歌词整个盖住。
        var maxLines = Math.Max(1, settings.MaxLines);
        Translation.MaxHeight = Math.Min(budget, _fitResult * LineHeightFactor * maxLines);
        Plate.MaxHeight = Translation.MaxHeight + vertical;
    }

    /// <summary>
    /// 从算出的字号往下试，返回第一个放得下的；都放不下就返回下限（由调用方截断）。
    /// 会改动 <paramref name="block"/> 的 FontSize 与 MaxHeight，调用方负责最后定稿。
    /// </summary>
    internal static double FitFontSize(TextBlock block, double baseSize, double textWidth, double budget)
    {
        var floor = Math.Max(MinFitFontSize, baseSize * MinFitRatio);
        var size = baseSize;

        while (true)
        {
            block.FontSize = size;
            // 量的是"它想要多高"，这一步不能带高度上限，否则量出来永远等于上限。
            block.MaxHeight = double.PositiveInfinity;
            block.Measure(new Size(textWidth, double.PositiveInfinity));

            if (block.DesiredSize.Height <= budget || size <= floor) return size;

            size = Math.Max(floor, size - FitStep);
        }
    }

    /// <summary>
    /// 换行时做一小段平移，跟上 Apple Music 自身的滚动缓动。
    /// 用 RenderTransform 而不是改 Canvas.Top，避免每帧触发布局。
    /// </summary>
    private void AnimateTo(double top)
    {
        var delta = _lastTop - top;
        Canvas.SetTop(Plate, top);

        if (double.IsNaN(_lastTop) || Math.Abs(delta) > MaxAnimatedShift || Math.Abs(delta) <= 0.5)
        {
            PlateShift.BeginAnimation(TranslateTransform.YProperty, null);
            PlateShift.Y = 0;
            return;
        }

        PlateShift.Y = delta;
        PlateShift.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(0, ShiftDuration)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
    }

    private void FadeIn()
    {
        if (Plate.Opacity >= 1) return;
        Plate.BeginAnimation(OpacityProperty, new DoubleAnimation(1, FadeDuration));
    }

    private void ApplyStyle(OverlayStyle style, AppSettings settings)
    {
        // 字号不在这里定 —— 它要等文本和可用宽高都知道了才能量，见 FitText。
        Translation.FontFamily = ResolveFontFamily(settings.FontFamily);
        Translation.FontWeight = ResolveFontWeight(settings.FontWeight);
        Translation.Foreground = new SolidColorBrush(style.TextColor);

        Plate.Background = new SolidColorBrush(style.BackgroundColor)
        {
            Opacity = style.BackgroundOpacity,
        };
        Plate.CornerRadius = new CornerRadius(style.CornerRadius / _dpiScale);

        // 对比度实在不够时给文字加一圈反色柔光，等价于描边但不牺牲字形。
        Translation.Effect = style.NeedsStroke
            ? new DropShadowEffect
            {
                Color = style.TextColor.R > 128 ? Colors.Black : Colors.White,
                ShadowDepth = 0,
                BlurRadius = 4,
                Opacity = 0.9,
            }
            : null;
    }

    /// <summary>
    /// 字体名可能来自用户手输，也可能是卸载了的字体。
    /// 解析不出来就退回雅黑 —— 构造 FontFamily 抛异常会把整帧渲染打断。
    /// </summary>
    private static FontFamily ResolveFontFamily(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return new FontFamily("Microsoft YaHei UI");

        try
        {
            return new FontFamily(name);
        }
        catch (ArgumentException)
        {
            return new FontFamily("Microsoft YaHei UI");
        }
    }

    private static FontWeight ResolveFontWeight(string name) => name switch
    {
        "Bold" => FontWeights.Bold,
        "SemiBold" => FontWeights.SemiBold,
        "Medium" => FontWeights.Medium,
        _ => FontWeights.Normal,
    };

    /// <summary>
    /// 把窗口摆到歌词面板的位置，并插到宿主窗口正上方一层。
    ///
    /// Z 序**每帧都重新维持**，不做"没变化就跳过"的优化。
    /// 原因：用户点击歌词时 Apple Music 会重新抬升自己，而此时前台窗口并没有变
    /// （它本来就是前台），任何基于"变化才更新"的条件都不会触发，
    /// 叠加层就被永久压在了下面 —— 表现为点击跳转后译文再也不出现。
    /// SetWindowPos 只是一次廉价的系统调用，没必要为它省。
    ///
    /// 位置和尺寸则仍然只在真正变化时才写，避免每帧触发不必要的窗口重排。
    /// 坐标直接用物理像素，绕开 WPF 的 Left/Top —— 后者在多显示器混合 DPI 下
    /// 会按主屏比例换算，导致副屏上偏移。
    /// </summary>
    private void EnsurePanelBounds(Rect panelRect, nint ownerHwnd)
    {
        var ownerChanged = ownerHwnd != _lastOwner;

        // 宿主换了（主窗口 ↔ 迷你播放器），旧的位置缓存必须作废，
        // 否则会拿上一个窗口的坐标去做平移动画。
        if (ownerChanged) _lastTop = double.NaN;
        _lastOwner = ownerHwnd;

        var targetX = (int)Math.Round(panelRect.Left);
        var targetY = (int)Math.Round(panelRect.Top);
        var targetW = (int)Math.Round(panelRect.Width);
        var targetH = (int)Math.Round(panelRect.Height);

        // 拿系统里的**真实**矩形比对，而不是自己缓存的目标值。
        //
        // 缓存会骗人：WPF 的 Show() 会重新应用它自己记的 Left/Top，把 SetWindowPos
        // 的结果盖掉；此时缓存却认为"已经摆到位了"，于是下一帧加上 SWP_NOMOVE 跳过移动，
        // 偏移就永久留在那里，再也不会自己复位（拖动窗口后正是这个表现）。
        // GetWindowRect 只是一次廉价调用，没必要为它缓存。
        var needsMove = true;
        var rectKnown = Win32.GetWindowRect(_hwnd, out var actual);
        if (rectKnown)
        {
            _readRectGate.Succeed();
            needsMove = actual.Left != targetX
                        || actual.Top != targetY
                        || actual.Width != targetW
                        || actual.Height != targetH;
        }
        else
        {
            var error = Marshal.GetLastPInvokeError();
            _readRectGate.Fail(() => $"错误码={error} 句柄=0x{_hwnd:X}");
        }

        var flags = Win32.SWP_NOACTIVATE | Win32.SWP_NOOWNERZORDER;
        if (!needsMove) flags |= Win32.SWP_NOMOVE | Win32.SWP_NOSIZE;

        var insertAfter = ResolveInsertAfter(ownerHwnd, out var alreadyStacked);

        // 已经在宿主正上方一层时不要再动 Z 序。
        // 关键在于：SetWindowPos 不接受把窗口自己当作 hWndInsertAfter —— 那样整个调用
        // 会因参数非法而失败，**连同位置更新一起被丢弃**。稳态下 above 恒等于自己，
        // 于是播放期间每一帧的定位都是无效的，直到暂停触发 Hide() 让窗口退出 Z 序才恢复。
        if (alreadyStacked) flags |= Win32.SWP_NOZORDER;

        var ok = Win32.SetWindowPos(_hwnd, insertAfter, targetX, targetY, targetW, targetH, flags);
        if (ok)
        {
            _placeGate.Succeed();
        }
        else
        {
            // 错误码必须紧跟调用取，隔一次 P/Invoke 就被冲掉了。
            var error = Marshal.GetLastPInvokeError();
            _placeGate.Fail(() =>
                $"错误码={error} 目标=({targetX},{targetY} {targetW}x{targetH}) "
                + $"插入点=0x{insertAfter:X} 标志=0x{flags:X} 宿主=0x{ownerHwnd:X}");
        }

        TrackStuck(rectKnown, needsMove, new Win32.RECT
        {
            Left = targetX,
            Top = targetY,
            Right = targetX + targetW,
            Bottom = targetY + targetH,
        }, actual);
    }

    /// <summary>
    /// 盯"SetWindowPos 说成功、窗口却没动"这种情况。
    ///
    /// 光看返回值发现不了它：WPF 的 Show() 会把自己记的 Left/Top 重新应用一遍，
    /// 把刚写进去的位置盖掉，调用本身仍然返回 true。表现是译文永久偏在一边，
    /// 而日志里一片正常 —— 拖动窗口后译文错位那类问题就是这么来的。
    /// </summary>
    private void TrackStuck(bool rectKnown, bool needsMove, Win32.RECT target, Win32.RECT actual)
    {
        // 读不到实际矩形就无从判断，这一帧不计入，免得报一串假警。
        if (!rectKnown)
        {
            _stuckStreak = 0;
            return;
        }

        // 目标变了说明是宿主在动，位置本来就该追不上，重新计数。
        var sameTarget = target.Left == _lastTarget.Left && target.Top == _lastTarget.Top
                         && target.Right == _lastTarget.Right && target.Bottom == _lastTarget.Bottom;
        _lastTarget = target;

        if (!needsMove)
        {
            _stuckStreak = 0;
            _stuckGate.Succeed();
            return;
        }

        _stuckStreak = sameTarget ? _stuckStreak + 1 : 1;
        if (_stuckStreak < StuckFrames) return;

        _stuckGate.Fail(() =>
            $"连续 {StuckFrames} 帧未生效。目标=({target.Left},{target.Top} "
            + $"{target.Right - target.Left}x{target.Bottom - target.Top}) "
            + $"实际=({actual.Left},{actual.Top} {actual.Width}x{actual.Height})");
    }

    /// <summary>
    /// 算出要把叠加层插在谁的后面，才能让它恰好压在宿主窗口**上方一层**。
    ///
    /// SetWindowPos 的 hWndInsertAfter 语义是"放到它之后（下方）"，
    /// 所以直接传宿主句柄会把叠加层压到宿主底下 —— 这正是之前译文一直看不见的原因。
    /// 要盖在宿主上面，得插到"宿主上方那个窗口"的后面；宿主已经在最前时用 HWND_TOP。
    ///
    /// 只高宿主一层而不用 HWND_TOPMOST，是为了让别的程序盖住 Apple Music 时，
    /// 译文跟着一起被盖住，而不是浮在所有窗口之上。
    /// </summary>
    private nint ResolveInsertAfter(nint ownerHwnd, out bool alreadyStacked)
    {
        var above = Win32.GetWindow(ownerHwnd, Win32.GW_HWNDPREV);

        // 已经紧贴在宿主上方 —— 调用方应当加 SWP_NOZORDER 跳过 Z 序调整，
        // 绝不能把 _hwnd 自己传下去当 hWndInsertAfter。
        if (above == _hwnd)
        {
            alreadyStacked = true;
            return Win32.HWND_TOP;
        }

        alreadyStacked = false;
        return above == 0 ? Win32.HWND_TOP : above;
    }

    /// <summary>宿主 Z 序变化时把叠加层重新插回宿主上方一层。</summary>
    public void RestackAbove(nint ownerHwnd)
    {
        if (_hwnd == 0 || ownerHwnd == 0) return;
        var insertAfter = ResolveInsertAfter(ownerHwnd, out var alreadyStacked);
        if (alreadyStacked) return;

        var ok = Win32.SetWindowPos(
            _hwnd, insertAfter, 0, 0, 0, 0,
            Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE | Win32.SWP_NOOWNERZORDER);

        if (ok)
        {
            _restackGate.Succeed();
            return;
        }

        var error = Marshal.GetLastPInvokeError();
        _restackGate.Fail(() => $"错误码={error} 插入点=0x{insertAfter:X} 宿主=0x{ownerHwnd:X}");
    }

    /// <summary>
    /// 同一种故障只记一条，恢复时再记一条。
    ///
    /// 定位每帧都要跑（常态 200ms，急速采集时 30ms），一个持续存在的故障
    /// 一秒能写三十多行，几分钟就把日志轮转掉了 —— 真正有用的上下文反而被自己冲没。
    /// </summary>
    private sealed class FailureGate(string what)
    {
        private bool _reported;
        private int _suppressed;

        /// <param name="describe">只在真正要写日志时才求值，正常帧上不产生任何字符串。</param>
        public void Fail(Func<string> describe)
        {
            if (_reported)
            {
                _suppressed++;
                return;
            }

            _reported = true;
            _suppressed = 0;
            Log.Write($"[定位] {what}失败：{describe()}");
        }

        public void Succeed()
        {
            if (!_reported) return;

            Log.Write(_suppressed > 0
                ? $"[定位] {what}已恢复（其间又失败 {_suppressed} 次）"
                : $"[定位] {what}已恢复");

            _reported = false;
            _suppressed = 0;
        }
    }
}
