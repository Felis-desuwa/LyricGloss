using System.Security.Cryptography;
using System.Text;
using System.Windows;

namespace LyricGloss.Core.Lyrics;

/// <summary>
/// 单个宿主窗口在某一时刻的原子歌词快照。
/// 所有字段来自同一次带 CacheRequest 的 UIA 查询，因此内部状态自洽 —— 这是"禁止错行"的基础。
/// </summary>
public sealed class LyricSnapshot
{
    /// <summary>空快照：歌词面板未打开或不可用。</summary>
    public static readonly LyricSnapshot Empty = new(Array.Empty<LyricLine>(), Rect.Empty, DateTimeOffset.MinValue);

    public IReadOnlyList<LyricLine> Lines { get; }

    /// <summary>歌词面板（TimeBasedLyrics ScrollViewer）的屏幕矩形，用于裁剪。</summary>
    public Rect PanelRect { get; }

    public DateTimeOffset CapturedAt { get; }

    /// <summary>全曲歌词文本指纹。译文表绑定到它；不一致则一律不显示译文。</summary>
    public string DocFingerprint { get; }

    /// <summary>高亮行下标，-1 表示当前没有高亮行（间奏 / 滚出视区 / 该宿主非活动）。</summary>
    public int CurrentIndex { get; }

    public bool HasLyrics => Lines.Count > 0;

    public LyricLine? CurrentLine => CurrentIndex >= 0 ? Lines[CurrentIndex] : null;

    /// <summary>
    /// 同一次 FindAll 里读到的 Apple 罗马音（每一行下面那条 <c>LinePronunciationTextBlock</c>），按行对齐；歌词页上没有就是 null。
    /// **不参与 <see cref="DocFingerprint"/>，也不在 <see cref="ToTextArray"/> 里** —— 指纹与送去翻译的只有原文。
    /// 只给歌词条标罗马音用，见 <see cref="LyricLineAssembler"/>。
    /// </summary>
    public AppleRomaji? Romaji { get; }

    /// <summary>
    /// 当前这一句是 Apple Music 在哪个区间里开始唱的（<see cref="Interop.LineOnsetObserver"/>，采集线程上按 PrintWindow 的时刻记）；
    /// 判不出高亮、或者不知道时是 null。只给歌词条的逐字起点用（<see cref="LineOnsetModel"/>），不决定显示哪一句。
    /// </summary>
    public Interop.LineOnset? CurrentOnset { get; private init; }

    /// <param name="detectedCurrentIndex">
    /// 由 <see cref="Interop.HighlightDetector"/> 通过渲染像素判定出的高亮行下标。
    /// 传 null 表示回退到 UIA 的 CurrentLine 标记 —— 但实测该标记在常规播放时并不维护，
    /// 所以生产路径总是传入像素判定的结果。
    /// </param>
    /// <param name="romaji">同一次 FindAll 里读到的 Apple 罗马音，行数必须与 <paramref name="lines"/> 相同，否则当没有。</param>
    public LyricSnapshot(
        IReadOnlyList<LyricLine> lines,
        Rect panelRect,
        DateTimeOffset capturedAt,
        int? detectedCurrentIndex = null,
        AppleRomaji? romaji = null)
    {
        Lines = lines;
        PanelRect = panelRect;
        CapturedAt = capturedAt;
        DocFingerprint = ComputeFingerprint(lines);
        CurrentIndex = detectedCurrentIndex ?? FindUiaMarkedCurrent(lines);
        Romaji = romaji is not null && romaji.Count == lines.Count ? romaji : null;
    }

    /// <summary>
    /// 把全部矩形平移 (dx, dy)，产出一份新快照。
    ///
    /// 拖动宿主窗口时用它顶替真实采集。拖动期间歌词内容一个字都不会变，变的只有屏幕坐标 ——
    /// 而一次真实采集要跨进程遍历整棵子树，还要 PrintWindow 让**目标窗口在它自己的 UI 线程上**
    /// 重渲染一遍。拖动会持续刷 EVENT_OBJECT_LOCATIONCHANGE，按急速档 50ms 打过去，
    /// Apple Music 当场卡住（实测迷你播放器拖动时会短暂假死）。
    ///
    /// 指纹只由行文本决定，平移之后不变，因此译文表继续有效。
    /// </summary>
    public LyricSnapshot Translate(double dx, double dy)
    {
        if (dx == 0 && dy == 0) return this;

        var moved = new LyricLine[Lines.Count];
        for (var i = 0; i < moved.Length; i++)
        {
            var line = Lines[i];
            moved[i] = line with { Rect = Offset(line.Rect, dx, dy), HitRect = Offset(line.HitRect, dx, dy) };
        }

        return new LyricSnapshot(moved, Offset(PanelRect, dx, dy), CapturedAt, CurrentIndex, Romaji) { CurrentOnset = CurrentOnset };
    }

    /// <summary>
    /// Rect.Offset 对 <see cref="Rect.Empty"/> 会抛 InvalidOperationException，
    /// 而滚出视区的行**正是** Empty —— 不挡这一下，一拖窗口就崩。
    /// </summary>
    private static Rect Offset(Rect rect, double dx, double dy)
    {
        if (rect.IsEmpty) return rect;

        var moved = rect;
        moved.Offset(dx, dy);
        return moved;
    }

    /// <summary>基于快照重建一份只改高亮下标的副本。文本与矩形完全复用，指纹因此不变。</summary>
    public LyricSnapshot WithCurrentIndex(int index) =>
        new(Lines, PanelRect, CapturedAt, index >= 0 && index < Lines.Count ? index : -1, Romaji);

    /// <summary>同上，顺带记下这一句是在哪个区间里开始唱的（与 <paramref name="index"/> 不是同一句就不记）。</summary>
    public LyricSnapshot WithCurrentIndex(int index, Interop.LineOnset? onset)
    {
        var current = index >= 0 && index < Lines.Count ? index : -1;
        return new LyricSnapshot(Lines, PanelRect, CapturedAt, current, Romaji)
        {
            CurrentOnset = onset is { } o && current >= 0 && o.Line == current ? o : null,
        };
    }

    private static int FindUiaMarkedCurrent(IReadOnlyList<LyricLine> lines)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].IsCurrent) return i;
        }

        return -1;
    }

    /// <summary>
    /// 指纹只由行文本与行数决定，与滚动位置、窗口大小、宿主无关，
    /// 因此同一首歌在主窗口与 mini player 之间切换时指纹保持一致。
    /// </summary>
    public static string ComputeFingerprint(IReadOnlyList<LyricLine> lines)
    {
        if (lines.Count == 0) return string.Empty;

        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            sb.Append(line.Text);
            sb.Append('\n');
        }

        return Hash(sb);
    }

    /// <summary>
    /// 同一个指纹，只是输入是纯文本行。给 Apple Music 本机歌词缓存（<see cref="AppleTtml"/>）用：
    /// 那份 TTML 的 <c>&lt;p&gt;</c> 文本与 UIA 读到的行逐字节相同（实测 2026-09-22：本机档案 63 个曲目键
    /// 的指纹全部与缓存里某份 TTML 的指纹相等），所以**必须是同一个函数** —— 两边各写一份哈希，
    /// 哪天有人改了其中一边的分隔符，采信闸就会整批静默地对不上，而那和「缓存里没有这首」分不出来。
    /// </summary>
    public static string ComputeFingerprint(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0) return string.Empty;

        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            sb.Append(line);
            sb.Append('\n');
        }

        return Hash(sb);
    }

    private static string Hash(StringBuilder sb) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));

    /// <summary>供翻译管线使用的全曲原文（按行序）。</summary>
    public string[] ToTextArray()
    {
        var result = new string[Lines.Count];
        for (var i = 0; i < Lines.Count; i++) result[i] = Lines[i].Text;
        return result;
    }
}
