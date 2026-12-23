namespace LyricGloss.Core.Lyrics;

/// <summary>
/// 一次 UIA 快照中的单行歌词。Rect 为物理像素屏幕坐标；不可见行 Rect 为 <see cref="System.Windows.Rect.Empty"/>。
/// </summary>
public sealed record LyricLine(int Index, string Text, System.Windows.Rect Rect, bool IsCurrent)
{
    /// <summary>该行当前是否渲染在屏幕上（未被滚出歌词面板可视区）。</summary>
    public bool IsVisible => !Rect.IsEmpty
                             && !double.IsInfinity(Rect.Width)
                             && !double.IsInfinity(Rect.Height)
                             && Rect.Width > 0
                             && Rect.Height > 0;

    /// <summary>
    /// 判「指针压着哪一行」用的矩形（物理像素屏幕坐标）；<see cref="System.Windows.Rect.Empty"/> = 与 <see cref="Rect"/> 相同。
    ///
    /// 逐字歌词（<see cref="LyricLineAssembler"/> 的按钮读法）的 <see cref="Rect"/> 裁到了原文那一截（量墨色深度、叠加层贴位置用），
    /// 而 Apple Music 的悬停样式按整个行按钮改，包括底下那行小字。按裁过的矩形判，指针压在小字上时哪一行都不算被压着，
    /// 被改了样式的那一行照样参加墨色深度的比较（代码审查查出来的）。所以按钮读法把没裁的按钮矩形放在这里。
    /// 逐行读法不设（<c>LineContainer</c> 不含罗马音那一行，同样的缺口还在，但设了会让那份逐位不变的输出变样 —— 先不动）。
    /// </summary>
    public System.Windows.Rect HitRect { get; init; } = System.Windows.Rect.Empty;
}
