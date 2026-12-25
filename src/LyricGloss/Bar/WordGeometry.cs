using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using LyricGloss.Core.Lyrics;
using Rect = System.Windows.Rect;

namespace LyricGloss.Bar;

/// <summary>
/// 副歌灯管跟着逐字走时，原文每个字（<see cref="LineWordTiming"/> 的文本元素）画在哪儿：按行分好、每行从左到右。
/// 坐标是那段字自己的（<see cref="TextBlock"/> 或 <see cref="RubyLineView"/> 的本地 DIP，**一律从左边量起**，见 <see cref="LeftBased"/>）——
/// 字在滚（<see cref="MarqueeLane"/>）时平移挂在外面那层，这里的坐标不变，所以只在排版之后算一次，不是每帧。
/// 从右到左的句子先唱的字在右边：字盒照样从左到右排好，每个盒子带着自己是第几个字，亮起来自然是从右往左。
/// </summary>
internal sealed class WordGeometry
{
    private WordGeometry(object key, IReadOnlyList<WordRow> rows, int elementCount)
    {
        Key = key;
        Rows = rows;
        ElementCount = elementCount;
    }

    /// <summary>按什么算的（字、尺寸、哪一种画法）。变了就重算。</summary>
    public object Key { get; }

    public IReadOnlyList<WordRow> Rows { get; }

    public int ElementCount { get; }

    /// <summary>
    /// 量一段字。字与 <paramref name="words"/> 对不上（长度不同）、还没排过版、一个字都没量到时返回 null —— 那就整句一起亮，与原来一样。
    /// </summary>
    public static WordGeometry? Measure(FrameworkElement source, LineWordTiming words, object key)
    {
        var boxes = source switch
        {
            TextBlock text => ElementBoxes(text, words),
            RubyLineView ruby => ElementBoxes(ruby.CharacterBoxes(words.TextLength), words),
            _ => null,
        };

        if (boxes is null) return null;

        // 按行分：先按上沿排，中线落在当前这一行里的归这一行。
        var order = Enumerable.Range(0, boxes.Length).Where(e => !boxes[e].IsEmpty).OrderBy(e => boxes[e].Top).ThenBy(e => boxes[e].Left).ToList();
        if (order.Count == 0) return null;

        var rows = new List<WordRow>();
        var current = new List<int>();
        double top = 0, bottom = 0;
        foreach (var e in order)
        {
            var box = boxes[e];
            var middle = box.Top + (box.Height / 2);
            if (current.Count > 0 && middle > bottom)
            {
                rows.Add(Row(current, boxes, top, bottom, LeftBased.IsMirrored(source)));
                current.Clear();
            }

            if (current.Count == 0)
            {
                top = box.Top;
                bottom = box.Bottom;
            }
            else
            {
                top = Math.Min(top, box.Top);
                bottom = Math.Max(bottom, box.Bottom);
            }

            current.Add(e);
        }

        rows.Add(Row(current, boxes, top, bottom, LeftBased.IsMirrored(source)));
        return new WordGeometry(key, rows, words.ElementCount);
    }

    private static WordRow Row(List<int> elements, Rect[] boxes, double top, double bottom, bool rightToLeft)
    {
        // 左边一样的（连字里不占宽的那个）按读的次序：从右到左的句子后面的字在左。
        var sorted = elements.OrderBy(e => boxes[e].Left).ThenBy(e => rightToLeft ? -e : 0).ToArray();
        return new WordRow(top, bottom, sorted, [.. sorted.Select(e => (boxes[e].Left, boxes[e].Right))]);
    }

    /// <summary>
    /// TextBlock：每个文本元素起点那个位置往前看、终点那个位置往后看（<see cref="TextPointer.GetCharacterRect"/>）。
    /// 往后看保证折行处的字还算在上一行。只认 <c>Text</c> 赋进去的那一个 Run。
    /// </summary>
    private static Rect[]? ElementBoxes(TextBlock text, LineWordTiming words)
    {
        if (text.Text.Length != words.TextLength || text.Inlines.Count != 1 || text.Inlines.FirstInline is not Run run
            || run.Text.Length != words.TextLength)
        {
            return null;
        }

        var boxes = new Rect[words.ElementCount];
        try
        {
            for (var e = 0; e < words.ElementCount; e++)
            {
                var start = run.ContentStart.GetPositionAtOffset(words.ElementStart(e), LogicalDirection.Forward);
                var end = run.ContentStart.GetPositionAtOffset(words.ElementStart(e) + words.ElementLength(e), LogicalDirection.Backward);
                if (start is null || end is null)
                {
                    boxes[e] = Rect.Empty;
                    continue;
                }

                var a = start.GetCharacterRect(LogicalDirection.Forward);
                var b = end.GetCharacterRect(LogicalDirection.Backward);
                if (a.IsEmpty || b.IsEmpty || !double.IsFinite(a.X) || !double.IsFinite(b.X))
                {
                    boxes[e] = Rect.Empty;
                    continue;
                }

                // 同一行：两个插入点之间就是这个字。不在同一行（不该发生）：只留起点那一侧的一条细线。
                boxes[e] = LeftBased.Of(text, Math.Abs(a.Top - b.Top) < 0.5
                    ? new Rect(Math.Min(a.X, b.X), Math.Min(a.Top, b.Top), Math.Abs(b.X - a.X), Math.Max(a.Height, b.Height))
                    : new Rect(a.X, a.Top, 0, a.Height));
            }
        }
        catch (InvalidOperationException)
        {
            // 还没排过版、或者正被拆下来。下一轮排版再来。
            return null;
        }

        return boxes;
    }

    /// <summary>RubyLineView：逐个 UTF-16 字的框并成文本元素的框。</summary>
    private static Rect[]? ElementBoxes(Rect[]? characters, LineWordTiming words)
    {
        if (characters is null || characters.Length != words.TextLength) return null;

        var boxes = new Rect[words.ElementCount];
        for (var e = 0; e < words.ElementCount; e++)
        {
            var box = Rect.Empty;
            for (var i = words.ElementStart(e); i < words.ElementStart(e) + words.ElementLength(e); i++)
            {
                if (!characters[i].IsEmpty) box.Union(characters[i]);
            }

            boxes[e] = box;
        }

        return boxes;
    }
}

/// <summary>一行字：上下沿、这一行里的文本元素（从左到右）与它们的左右边。</summary>
internal sealed record WordRow(double Top, double Bottom, int[] Elements, (double X0, double X1)[] Boxes);
