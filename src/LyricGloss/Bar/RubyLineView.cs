using System.Globalization;
using System.Windows;
using System.Windows.Media;
using LyricGloss.Core.Lyrics;
using Brush = System.Windows.Media.Brush;
using FlowDirection = System.Windows.FlowDirection;
using FontFamily = System.Windows.Media.FontFamily;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace LyricGloss.Bar;

/// <summary>
/// 原文那一行的「逐词对齐」画法（设计稿「歌词条 · 罗马音」C，选定的）：每个词的罗马音悬在那个词正上方，
/// 词与词之间空出原文字号的 0.32 倍；一个词的宽度取「字」与「音」里宽的那个，字和音各自居中 —— 所以原文会被撑开一点，这是设计稿上就有的。
///
/// 数逐位照设计稿：罗马音字号 = 原文 × 0.56（<see cref="BarLayout.RubyScale"/>）、行高 × 1.2、与原文之间 1px、
/// 颜色是正文色压到 0.62（设计稿的「淡白」，浅色配色上跟着正文变深）、正常字重；原文照旧是半粗、行高 × 1.4。
///
/// 自己画（FormattedText），不拼 TextBlock：拼出来的每个词各算各的行盒，基线对不齐；省略号也只能按整个控件截。
/// 放不下时截到最后一个放得下的词，再把下一个词的字截到放得下为止、接一个「…」（那一截不标音）。
///
/// 只画一行。高度 = <see cref="BarLayout.RubyBand"/> + 原文行高，与 <see cref="BarLayout"/> 的预算是同一个式子。
///
/// 整句那种（<see cref="RubyLine.IsWhole"/>：Apple 给的罗马音分不到每个词上）：罗马音整条画在头上那一条里、原文画在下面，
/// **两行都左对齐、都不撑开**（不居中 —— 居中的话原文会随着罗马音的长短左右挪）；各自放不下时各自在末尾接「…」。
/// 字号、颜色、行高、头上那一条的高度与逐词那种完全一样，所以 <see cref="TotalHeight"/> 不变、<see cref="BarLayout"/> 不用知道是哪一种。
/// </summary>
public sealed class RubyLineView : FrameworkElement
{
    /// <summary>词与词之间的空隙 = 原文字号 × 这个数（设计稿 chunkGap）。</summary>
    public const double ChunkGapScale = 0.32;

    /// <summary>罗马音的不透明度（设计稿「淡白」= rgba(255,255,255,0.62)）。</summary>
    public const double RubyOpacity = 0.62;

    private RubyLine? _line;
    private double _baseSize = 17;
    private Brush _foreground = System.Windows.Media.Brushes.White;
    private FontFamily _family = new("Segoe UI");

    /// <summary>上一次排出来的东西，Render 直接用。</summary>
    private readonly List<Placed> _placed = [];

    /// <param name="LeftAligned">整句那种：字与音都贴左边画，不在 <paramref name="Width"/> 里居中。</param>
    /// <param name="SourceStart">这一段的字在整句原文（各段的字依次拼起来）里从哪开始（UTF-16）。</param>
    /// <param name="SourceLength">这一段画出来的是原文里的几个字（截掉的那一段只算留下来的字，不算「…」）。</param>
    private readonly record struct Placed(
        FormattedText Base, FormattedText? Ruby, double X, double Width, bool LeftAligned = false,
        int SourceStart = 0, int SourceLength = 0);

    public RubyLine? Line
    {
        get => _line;
        set
        {
            if (Equals(_line, value)) return;
            _line = value;
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    /// <summary>原文字号。罗马音字号由它推（× <see cref="BarLayout.RubyScale"/>）。</summary>
    public double BaseSize
    {
        get => _baseSize;
        set
        {
            if (!(value > 0) || Math.Abs(_baseSize - value) < 0.001) return;
            _baseSize = value;
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    /// <summary>
    /// 字与音的画刷。换画刷**不重新排版**（字形的尺寸与画刷无关）：副歌灯管跟着逐字走的时候它每一帧都换一支
    /// （按字分色的横向渐变，见 <c>ChorusGlowLayer</c>），重排的话每帧都要把每个词的 FormattedText 重建一遍，
    /// 还会引起一轮排版、再叫醒一次 LayoutUpdated。
    /// </summary>
    public Brush Foreground
    {
        get => _foreground;
        set
        {
            if (ReferenceEquals(_foreground, value)) return;
            _foreground = value;
            foreach (var placed in _placed)
            {
                placed.Base.SetForegroundBrush(value);
                placed.Ruby?.SetForegroundBrush(value);
            }

            InvalidateVisual();
        }
    }

    public double RubySize => _baseSize * BarLayout.RubyScale;

    /// <summary>头上那一条（含 1px）。星要按「这一条之下」居中，见 <see cref="TitleRowPanel.TopInset"/>。</summary>
    public double RubyBand => BarLayout.RubyBand(RubySize);

    public double TotalHeight => RubyBand + BarLayout.Line(_baseSize);

    /// <summary>上一次排版截没截（测试用）。</summary>
    internal bool Trimmed { get; private set; }

    /// <summary>上一次排出来的词，(字, 音, 左边, 宽)。测试用。</summary>
    internal IReadOnlyList<(string Base, string Reading, double X, double Width)> Layout =>
        _placed.Select(p => (p.Base.Text, p.Ruby?.Text ?? string.Empty, p.X, p.Width)).ToList();

    protected override Size MeasureOverride(Size availableSize)
    {
        _placed.Clear();
        Trimmed = false;
        if (_line is null || _line.Chunks.Count == 0) return new Size(0, TotalHeight);

        // 字体跟着窗口走（Window 上的 FontFamily 是继承下来的），每次排版现取。
        _family = (FontFamily)GetValue(TextElementFontFamily);

        var dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var available = double.IsFinite(availableSize.Width) ? availableSize.Width : double.PositiveInfinity;
        if (_line.IsWhole) return MeasureWhole(_line.Chunks[0], available, dip);

        var gap = _baseSize * ChunkGapScale;
        var x = 0.0;
        var source = 0;

        for (var i = 0; i < _line.Chunks.Count; i++)
        {
            var chunk = _line.Chunks[i];
            var baseText = Format(chunk.Base, _baseSize, FontWeights.SemiBold, BarLayout.Line(_baseSize), dip);
            var ruby = chunk.Reading.Length > 0
                ? Format(chunk.Reading, RubySize, FontWeights.Normal, RubySize * BarLayout.RubyLineFactor, dip)
                : null;

            var width = Math.Max(baseText.WidthIncludingTrailingWhitespace, ruby?.WidthIncludingTrailingWhitespace ?? 0);
            var lead = i == 0 || !NeedsGap(_line.Chunks[i - 1], chunk) ? 0 : gap;

            if (x + lead + width > available)
            {
                Truncate(chunk.Base, x, lead, available, dip, source);
                Trimmed = true;
                break;
            }

            x += lead;
            _placed.Add(new Placed(baseText, ruby, x, width, SourceStart: source, SourceLength: chunk.Base.Length));
            x += width;
            source += chunk.Base.Length;
        }

        var used = _placed.Count == 0 ? 0 : _placed[^1].X + _placed[^1].Width;
        return new Size(double.IsFinite(available) ? Math.Min(used, available) : used, TotalHeight);
    }

    /// <summary>
    /// 整句那种的排法：原文、罗马音各自一行、各自截。截用 FormattedText 自己的 <see cref="TextTrimming.CharacterEllipsis"/>
    /// （按字截、接「…」）—— 整句没有「词」可以按词截，逐个字地试又要每个字建一次 FormattedText。
    /// </summary>
    private Size MeasureWhole(RubyChunk chunk, double available, double dip)
    {
        var baseText = Format(chunk.Base, _baseSize, FontWeights.SemiBold, BarLayout.Line(_baseSize), dip);
        var ruby = chunk.Reading.Length > 0
            ? Format(chunk.Reading, RubySize, FontWeights.Normal, RubySize * BarLayout.RubyLineFactor, dip)
            : null;

        if (double.IsFinite(available))
        {
            Trimmed = Fit(baseText, available) | (ruby is not null && Fit(ruby, available));
        }

        var width = Math.Max(baseText.WidthIncludingTrailingWhitespace, ruby?.WidthIncludingTrailingWhitespace ?? 0);
        if (double.IsFinite(available)) width = Math.Min(width, available);

        _placed.Add(new Placed(baseText, ruby, 0, width, LeftAligned: true, SourceStart: 0, SourceLength: chunk.Base.Length));
        return new Size(width, TotalHeight);
    }

    /// <summary>放不下就让它自己截到 <paramref name="available"/> 宽、末尾接「…」。返回截没截。</summary>
    private static bool Fit(FormattedText text, double available)
    {
        if (text.WidthIncludingTrailingWhitespace <= available) return false;
        text.MaxTextWidth = Math.Max(1, available);
        text.Trimming = TextTrimming.CharacterEllipsis;
        return true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var band = RubyBand;
        foreach (var placed in _placed)
        {
            dc.DrawText(placed.Base, new Point(BaseX(placed), band));
            if (placed.Ruby is { } ruby)
            {
                var rubyX = placed.LeftAligned ? placed.X : placed.X + ((placed.Width - ruby.WidthIncludingTrailingWhitespace) / 2);
                dc.PushOpacity(RubyOpacity);
                dc.DrawText(ruby, new Point(rubyX, 0));
                dc.Pop();
            }
        }
    }

    private static double BaseX(Placed placed) =>
        placed.LeftAligned ? placed.X : placed.X + ((placed.Width - placed.Base.WidthIncludingTrailingWhitespace) / 2);

    /// <summary>
    /// 原文每个字（UTF-16 下标，<paramref name="textLength"/> 个）画在这个控件里的哪儿：副歌灯管跟着逐字走要按字分色。
    /// 没画出来的字（截掉了）是 <see cref="Rect.Empty"/>。各段的字拼起来与 <paramref name="textLength"/> 对不上（不是同一句）时返回 null。
    /// 每次排版之后算一次，不是每帧。
    /// </summary>
    internal Rect[]? CharacterBoxes(int textLength)
    {
        if (_line is null || _line.Chunks.Sum(c => c.Base.Length) != textLength) return null;

        var boxes = new Rect[textLength];
        Array.Fill(boxes, Rect.Empty);
        var band = RubyBand;
        foreach (var placed in _placed)
        {
            var origin = new Point(BaseX(placed), band);
            var text = placed.Base.Text;
            for (var j = 0; j < placed.SourceLength && j < text.Length; j++)
            {
                if (char.IsLowSurrogate(text[j])) continue;
                var count = char.IsHighSurrogate(text[j]) && j + 1 < text.Length ? 2 : 1;
                var geometry = placed.Base.BuildHighlightGeometry(origin, j, count);
                if (geometry is null || geometry.Bounds.IsEmpty) continue;

                var index = placed.SourceStart + j;
                if (index + count > textLength) break;
                boxes[index] = geometry.Bounds;
                if (count == 2) boxes[index + 1] = geometry.Bounds;
            }
        }

        return boxes;
    }

    /// <summary>
    /// 词间距只放在两个词都是「要标音的词」或其中之一是时；前一个以空白结尾（英文单词之间本来就有空格）不再加。
    /// 两段都不标音（一句里夹着的英文）按原文的空格排，不额外撑开。
    /// </summary>
    private static bool NeedsGap(RubyChunk previous, RubyChunk current) =>
        previous.Base.Length > 0
        && !char.IsWhiteSpace(previous.Base[^1])
        && (previous.Reading.Length > 0 || current.Reading.Length > 0);

    /// <summary>
    /// 放不下的那个词：字截到放得下、接「…」，不标音。一个字都留不下时「…」直接贴着前一个词（不再空一段词间距）。
    /// 连「…」都放不下就什么都不加。
    /// </summary>
    private void Truncate(string text, double x, double lead, double available, double dip, int source)
    {
        const string Ellipsis = "…";
        for (var length = text.Length - 1; length >= 0; length--)
        {
            if (length > 0 && char.IsLowSurrogate(text[length])) continue;
            var kept = text[..length].TrimEnd();
            var left = kept.Length > 0 ? x + lead : x;
            var candidate = Format(kept + Ellipsis, _baseSize, FontWeights.SemiBold, BarLayout.Line(_baseSize), dip);
            if (left + candidate.WidthIncludingTrailingWhitespace <= available)
            {
                _placed.Add(new Placed(
                    candidate, null, left, candidate.WidthIncludingTrailingWhitespace, SourceStart: source, SourceLength: kept.Length));
                return;
            }
        }
    }

    private FormattedText Format(string text, double size, FontWeight weight, double lineHeight, double dip)
    {
        var formatted = new FormattedText(
            text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(_family, FontStyles.Normal, weight, FontStretches.Normal), size, _foreground, dip)
        {
            LineHeight = lineHeight,
            MaxLineCount = 1,
            Trimming = TextTrimming.None,
        };
        return formatted;
    }

    private static readonly DependencyProperty TextElementFontFamily = System.Windows.Documents.TextElement.FontFamilyProperty.AddOwner(
        typeof(RubyLineView),
        new FrameworkPropertyMetadata(
            System.Windows.SystemFonts.MessageFontFamily, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsMeasure));
}
