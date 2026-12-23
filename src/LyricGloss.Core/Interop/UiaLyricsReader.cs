using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Lyrics;
using UiaCondition = System.Windows.Automation.Condition;

namespace LyricGloss.Core.Interop;

/// <summary>
/// 从 Apple Music 的 UIA 树里采集歌词。
///
/// 性能要点：裸 <c>FindAll</c> 逐属性访问单次约 73–80ms（实测），完全无法支撑 200ms 轮询。
/// 这里统一走 <see cref="CacheRequest"/>，把 N 个元素 × 3 个属性压成一次跨进程 RPC。
///
/// 正确性要点：一次 <see cref="Capture"/> 内的所有行来自同一次 FindAll，
/// 因此"哪一行是 CurrentLine"和"每行的文本、矩形"必然属于同一棵树的同一状态，
/// 不存在读到一半歌词滚动导致的错行。
///
/// 线程：必须在 MTA 线程调用（见 UiaCaptureScheduler）。
/// </summary>
public static class UiaLyricsReader
{
    /// <summary>缓存请求是不可变的，构造一次全局复用。</summary>
    private static readonly CacheRequest LineCache = CreateLineCache();

    private static CacheRequest CreateLineCache()
    {
        var req = new CacheRequest
        {
            TreeScope = TreeScope.Element,
            // None = 只要缓存值，不保留完整元素引用，这是最快的模式。
            AutomationElementMode = AutomationElementMode.None,
        };
        req.Add(AutomationElement.NameProperty);
        req.Add(AutomationElement.BoundingRectangleProperty);
        req.Add(AutomationElement.AutomationIdProperty);
        req.Add(AutomationElement.ControlTypeProperty);
        // 按钮读法要分出「不是行的按钮」（悬停时冒出来的滚动条按钮，见 LyricLineAssembler.IsLineButton）。同一次 RPC，不多一次往返。
        req.Add(AutomationElement.ClassNameProperty);
        return req;
    }

    /// <summary>
    /// 在整个窗口里按 AutomationId 找歌词面板。**只给 UiaProbe 用，而且只能在歌词页开着时用。**
    ///
    /// 面板在的时候找到就停；面板不在的时候它会把整个窗口从头走到尾（曲库那一大片全在里面），
    /// 实测 2026-09-12 会把 Apple Music 的界面线程拖进死循环、再也不恢复。
    /// 运行时一律走 <see cref="PanelLocator.Find"/>。
    ///
    /// 原来这里在按 id 找不到时还会退化成「几何嗅探」：把窗口里每一个 ScrollViewer 翻出来，
    /// 再对每一个取回里面的所有文本元素打分 —— 在主窗口上那等于把整个曲库的界面对象实例化一遍。
    /// 已经删掉，别加回来。
    /// </summary>
    public static AutomationElement? FindPanel(AutomationElement window, LyricSelectors selectors)
    {
        try
        {
            var condition = BuildIdCondition(selectors.PanelIds);
            return condition is null ? null : window.FindFirst(TreeScope.Descendants, condition);
        }
        catch (Exception ex) when (IsTransientUiaFailure(ex))
        {
            return null;
        }
    }

    // 上一次记过的那两句（只在采集线程上读写）。变回「没有」时清掉，下次再出现照样记一次。
    private static string? s_romajiNote;
    private static string? s_layoutNote;

    private static void NoteOnChange(ref string? last, string? message)
    {
        if (string.Equals(last, message, StringComparison.Ordinal)) return;
        last = message;
        if (message is not null) Log.Write("[采集] " + message);
    }

    /// <summary>
    /// 从歌词面板采集一次原子快照。
    /// 面板已消失（歌词页被关闭 / 窗口销毁）时返回 <see cref="LyricSnapshot.Empty"/>，
    /// 调用方据此立即隐藏译文。
    /// </summary>
    public static LyricSnapshot Capture(AutomationElement panel, LyricSelectors selectors)
    {
        try
        {
            // 先取面板矩形：它同时充当"面板是否还活着"的探针（元素消失会抛 ElementNotAvailable）。
            var panelRect = panel.Current.BoundingRectangle;
            if (!IsUsableRect(panelRect)) return LyricSnapshot.Empty;

            // 行与 Apple 的罗马音（LinePronunciationTextBlock）在**同一次** FindAll 里取：多一个 id 不多一次遍历。
            // 哪个是行、哪个是挂在行上的罗马音由 LyricLineAssembler 分 —— 罗马音不算行、不进指纹。
            // 逐字歌词的行没有 LineContainer，原文在行按钮的名字上（2026-12-05 实测），所以按钮也在同一次里取（条件里多一个控件类型）；
            // 搜索范围照旧只是面板底下，不多走一个节点。逐行歌词照旧按行 id 读，按钮跳过（见 LyricLineAssembler）。
            var condition = BuildCondition(
                [.. selectors.LineIds, .. selectors.CurrentLineIds, .. selectors.PronunciationIds, .. selectors.TranslationIds],
                withButtons: true);
            if (condition is null) return LyricSnapshot.Empty;

            AutomationElementCollection found;
            using (LineCache.Activate())
            {
                found = panel.FindAll(TreeScope.Descendants, condition);
            }

            if (found.Count == 0) return LyricSnapshot.Empty;

            var elements = new LyricElement[found.Count];
            for (var i = 0; i < found.Count; i++)
            {
                var element = found[i];
                elements[i] = new LyricElement(
                    element.Cached.AutomationId ?? string.Empty,
                    element.Cached.Name ?? string.Empty,
                    NormalizeRect(element.Cached.BoundingRectangle),
                    element.Cached.ControlType == ControlType.Button,
                    element.Cached.ClassName ?? string.Empty);
            }

            var snapshot = LyricLineAssembler.Assemble(elements, selectors, panelRect, DateTimeOffset.UtcNow, out var issues, out var layout);

            // 只记个数（罗马音也是歌词派生的文字，不进日志）。只在变了的时候记：原来走 WriteDeduped("[采集]")，
            // 而 [采集] 这个通道每拍还要记一行「MainWindow 行数=… 高亮=…」，两条交替着来、永远去不了重 ——
            // 2026-12-06 的日志 20 分钟里「逐字歌词：…」写了上千遍。
            NoteOnChange(ref s_romajiNote, issues > 0 ? $"Apple 罗马音 {issues} 条挂不到行上（顺序或位置对不上），这一拍不用" : null);
            NoteOnChange(ref s_layoutNote, layout == LyricLayout.Buttons
                ? $"逐字歌词：行按钮底下没有 LineContainer，按按钮的名字读 {snapshot.Lines.Count} 行（罗马音={(snapshot.Romaji is null ? "无" : "有")}）"
                : null);

            return snapshot.HasLyrics ? snapshot : LyricSnapshot.Empty;
        }
        catch (Exception ex) when (IsTransientUiaFailure(ex))
        {
            return LyricSnapshot.Empty;
        }
    }


    private static UiaCondition? BuildIdCondition(IReadOnlyList<string> ids) => BuildCondition(ids, withButtons: false);

    private static UiaCondition? BuildCondition(IReadOnlyList<string> ids, bool withButtons)
    {
        var conditions = new List<UiaCondition>(ids.Count + 1);
        foreach (var id in ids)
        {
            if (string.IsNullOrEmpty(id)) continue;
            conditions.Add(new PropertyCondition(AutomationElement.AutomationIdProperty, id));
        }

        if (withButtons && conditions.Count > 0)
        {
            conditions.Add(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
        }

        return conditions.Count switch
        {
            0 => null,
            1 => conditions[0],
            _ => new OrCondition([.. conditions]),
        };
    }

    /// <summary>
    /// UIA 对屏幕外的元素返回 (0,0,∞,∞) 或空矩形。统一折叠成 <see cref="Rect.Empty"/>，
    /// 让上层用 <see cref="LyricLine.IsVisible"/> 一个判据就能过滤不可见行。
    /// </summary>
    private static Rect NormalizeRect(Rect rect) => IsUsableRect(rect) ? rect : Rect.Empty;

    private static bool IsUsableRect(Rect rect) =>
        !rect.IsEmpty
        && !double.IsInfinity(rect.Width)
        && !double.IsInfinity(rect.Height)
        && !double.IsNaN(rect.Width)
        && !double.IsNaN(rect.Height)
        && rect.Width > 0
        && rect.Height > 0;

    /// <summary>
    /// UIA 跨进程调用在目标窗口关闭、重绘、切歌重建树时会抛这几类异常，
    /// 全部按"本次采集失败"处理，下个周期自然恢复。
    /// </summary>
    internal static bool IsTransientUiaFailure(Exception ex) =>
        ex is ElementNotAvailableException
            or COMException
            or InvalidOperationException
            or TimeoutException
            or UnauthorizedAccessException;
}
