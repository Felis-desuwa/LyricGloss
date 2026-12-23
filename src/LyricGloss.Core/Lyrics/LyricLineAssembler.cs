using System.Windows;

namespace LyricGloss.Core.Lyrics;

/// <summary>
/// 一次 FindAll 拿回来的一个元素（已经取好缓存的几个属性）。矩形已经按 <see cref="LyricLine.IsVisible"/> 的口径规整过。
/// <paramref name="IsButton"/>：控件类型是 Button（Apple Music 1.1792 起每一行外面那个没有 id 的按钮，名字就是这一行的原文）。
/// <paramref name="ClassName"/>：UIA 的类名（只给按钮读法挑「哪些按钮不是行」用，见 <see cref="LyricLineAssembler.IsLineButton"/>）。
/// </summary>
public readonly record struct LyricElement(string AutomationId, string Name, Rect Rect, bool IsButton = false, string ClassName = "");

/// <summary>这一份快照的行是从哪种结构里读出来的。只给日志与诊断用。</summary>
public enum LyricLayout
{
    /// <summary>一行都没读出来。</summary>
    None,

    /// <summary>按行的 id 读（<c>Line</c> / <c>LineContainer</c>）：1.1540 与 1.1792 的逐行歌词。</summary>
    LineIds,

    /// <summary>按行按钮的名字读：逐字歌词，按钮底下没有 <c>LineContainer</c>（见 <see cref="LyricSelectors.TranslationIds"/>）。</summary>
    Buttons,
}

/// <summary>
/// 把歌词面板里一次 FindAll 的结果（按文档顺序）拼成快照：哪些是行、哪些是挂在行上的 Apple 罗马音。纯函数，测试直接喂元素表。
///
/// Apple Music 1.1792 每一行是一个按钮，孩子依次是 <c>LineContainer</c>（原文）与 <c>LinePronunciationTextBlock</c>（罗马音，
/// 歌词页上原文底下那一行小字）。两样放进**同一次** FindAll（条件里多一个 id），按文档顺序把罗马音挂到它前面那一行上 ——
/// **不为它另开一次遍历**：每一次跨进程遍历都是在 Apple Music 的界面线程上走它的树（见 docs/DEVELOPMENT.md「每一次跨进程调用」）。
///
/// 逐字歌词（2026-12-05 实测）的按钮底下没有 <c>LineContainer</c>，只有一个 <c>TranslationContainer</c>，原文只在按钮的名字上。
/// 所以同一次 FindAll 里也取按钮（条件里多一个「控件类型 = Button」），两种结构这样分：
/// <list type="bullet">
///   <item>**结果里有任何一个行 id**（<see cref="LyricSelectors.IsAnyLineId"/>）→ 按原来的读法，按钮与 <c>TranslationContainer</c> 一律跳过。
///         逐行歌词的行、指纹、罗马音与加按钮之前**逐位相同**（档案、译文表、时间轴都按指纹认，不许因为这次改动换指纹）；</item>
///   <item>一个行 id 都没有 → 每个名字非空的按钮是一行（名字是空的那个是前奏 / 间奏的「•••」，不是行，它之后的孩子也不往前一行上挂）；
///         按钮底下的 <c>LinePronunciationTextBlock</c> 当罗马音，没有它时 <c>TranslationContainer</c> 只在整首看起来是日文罗马字时才当罗马音
///         （<see cref="AppleRomaji.LooksLikeJapaneseRomaji"/>，它也可能装着一份英文翻译）。
///         按钮的矩形连着底下那行小字，把它裁到小字上沿为止（像素判高亮与叠加层贴位置都按原文那一截量）。</item>
/// </list>
///
/// 三条不变式：
/// <list type="bullet">
///   <item>**罗马音不是行**：行号只按原文那几个元素数，指纹只由原文算（<see cref="LyricSnapshot.ComputeFingerprint(IReadOnlyList{LyricLine})"/>），
///         <see cref="LyricSnapshot.ToTextArray"/>（送去翻译的那一份）里没有它。挂错了就是行号整体错位、译文贴错行，而且不报错；</item>
///   <item>出现在第一行之前的、同一行出现第二个的，一律丢掉（不往别的行上挪）；</item>
///   <item>**顺序对不上就整份不要**：Apple Music 把罗马音画在原文**底下**。两者都在屏幕上的那几对里，只要有一对罗马音的中线在原文中线上方，
///         说明「挂到前一行」这个假设错了（哪次更新把顺序反过来了）—— 那时挂上去的每一条都是下一行的，宁可这一拍不要罗马音。</item>
/// </list>
/// </summary>
public static class LyricLineAssembler
{
    /// <param name="pronunciationIssues">丢掉的罗马音元素个数（第一行之前的、重复的），顺序对不上时是整份的个数。只给日志用。</param>
    public static LyricSnapshot Assemble(
        IReadOnlyList<LyricElement> elements,
        LyricSelectors selectors,
        Rect panelRect,
        DateTimeOffset capturedAt,
        out int pronunciationIssues) =>
        Assemble(elements, selectors, panelRect, capturedAt, out pronunciationIssues, out _);

    /// <param name="layout">行是按哪种结构读出来的（一行都没有时是 <see cref="LyricLayout.None"/>）。</param>
    public static LyricSnapshot Assemble(
        IReadOnlyList<LyricElement> elements,
        LyricSelectors selectors,
        Rect panelRect,
        DateTimeOffset capturedAt,
        out int pronunciationIssues,
        out LyricLayout layout)
    {
        ArgumentNullException.ThrowIfNull(elements);
        ArgumentNullException.ThrowIfNull(selectors);

        var byLineIds = false;
        foreach (var element in elements)
        {
            if (!element.IsButton && selectors.IsAnyLineId(element.AutomationId))
            {
                byLineIds = true;
                break;
            }
        }

        var snapshot = byLineIds
            ? ByLineIds(elements, selectors, panelRect, capturedAt, out pronunciationIssues)
            : ByButtons(elements, selectors, panelRect, capturedAt, out pronunciationIssues);
        layout = snapshot.Lines.Count == 0 ? LyricLayout.None : byLineIds ? LyricLayout.LineIds : LyricLayout.Buttons;
        return snapshot;
    }

    /// <summary>原来的读法（逐行歌词）。按钮与 <c>TranslationContainer</c> 是这次才进 FindAll 的，跳过它们之后与原来逐位相同。</summary>
    private static LyricSnapshot ByLineIds(
        IReadOnlyList<LyricElement> elements,
        LyricSelectors selectors,
        Rect panelRect,
        DateTimeOffset capturedAt,
        out int pronunciationIssues)
    {
        pronunciationIssues = 0;
        var lines = new List<LyricLine>(elements.Count);
        List<string?>? pronunciations = null;
        List<Rect>? pronunciationRects = null;

        foreach (var element in elements)
        {
            if (element.IsButton || selectors.IsTranslationId(element.AutomationId)) continue;

            if (selectors.IsPronunciationId(element.AutomationId))
            {
                var owner = lines.Count - 1;
                if (owner < 0 || (pronunciations is not null && pronunciations[owner] is not null))
                {
                    pronunciationIssues++;
                    continue;
                }

                pronunciations ??= Enumerable.Repeat<string?>(null, lines.Count).ToList();
                pronunciationRects ??= Enumerable.Repeat(Rect.Empty, lines.Count).ToList();
                pronunciations[owner] = element.Name;
                pronunciationRects[owner] = element.Rect;
                continue;
            }

            lines.Add(new LyricLine(lines.Count, element.Name, element.Rect, selectors.IsCurrentLineId(element.AutomationId)));
            pronunciations?.Add(null);
            pronunciationRects?.Add(Rect.Empty);
        }

        AppleRomaji? romaji = null;
        if (pronunciations is not null && pronunciationRects is not null)
        {
            if (BelowTheirLines(lines, pronunciationRects))
            {
                romaji = AppleRomaji.Create(pronunciations);
            }
            else
            {
                pronunciationIssues += pronunciations.Count(p => p is not null);
            }
        }

        return new LyricSnapshot(lines, panelRect, capturedAt, romaji: romaji);
    }

    /// <summary>逐字歌词：每个名字非空的按钮是一行，底下的小字挂到它上面。</summary>
    private static LyricSnapshot ByButtons(
        IReadOnlyList<LyricElement> elements,
        LyricSelectors selectors,
        Rect panelRect,
        DateTimeOffset capturedAt,
        out int pronunciationIssues)
    {
        pronunciationIssues = 0;
        var texts = new List<string>();
        var rects = new List<Rect>();
        var pronunciations = new List<string?>();
        var pronunciationRects = new List<Rect>();
        var translations = new List<string?>();
        var translationRects = new List<Rect>();

        // 最近一个按钮是第几行；-1 = 还没有按钮，或者最近那个是「•••」（名字是空的）—— 那之后的孩子不往前一行上挂。
        var owner = -1;
        foreach (var element in elements)
        {
            if (element.IsButton)
            {
                // 「•••」与面板上不是行的按钮（悬停时冒出来的滚动条）都不是行，它们之后的孩子也不往前一行上挂。
                if (string.IsNullOrWhiteSpace(element.Name) || !IsLineButton(element))
                {
                    owner = -1;
                    continue;
                }

                owner = texts.Count;
                texts.Add(ButtonText(element.Name));
                rects.Add(element.Rect);
                pronunciations.Add(null);
                pronunciationRects.Add(Rect.Empty);
                translations.Add(null);
                translationRects.Add(Rect.Empty);
                continue;
            }

            var pronunciation = selectors.IsPronunciationId(element.AutomationId);
            if (!pronunciation && !selectors.IsTranslationId(element.AutomationId)) continue;

            var slot = pronunciation ? pronunciations : translations;
            if (owner < 0 || slot[owner] is not null)
            {
                // TranslationContainer 可能装的是翻译，挂不上不算罗马音的毛病；只数罗马音的。
                if (pronunciation) pronunciationIssues++;
                continue;
            }

            slot[owner] = element.Name;
            (pronunciation ? pronunciationRects : translationRects)[owner] = element.Rect;
        }

        var lines = new List<LyricLine>(texts.Count);
        for (var i = 0; i < texts.Count; i++)
        {
            var under = !pronunciationRects[i].IsEmpty ? pronunciationRects[i] : translationRects[i];
            lines.Add(new LyricLine(i, texts[i], TrimToText(rects[i], under), false) { HitRect = rects[i] });
        }

        AppleRomaji? romaji = null;
        List<string?>? chosen = null;
        List<Rect>? chosenRects = null;
        var pronunciationCount = pronunciations.Count(p => p is not null);
        if (pronunciationCount > 0)
        {
            chosen = pronunciations;
            chosenRects = pronunciationRects;
        }
        else if (translations.Any(t => t is not null) && AppleRomaji.LooksLikeJapaneseRomaji(translations))
        {
            chosen = translations;
            chosenRects = translationRects;
        }

        if (chosen is not null && chosenRects is not null)
        {
            if (BelowTheirLines(lines, chosenRects))
            {
                romaji = AppleRomaji.Create(chosen);
            }
            else
            {
                pronunciationIssues += chosen.Count(p => p is not null);
            }
        }

        return new LyricSnapshot(lines, panelRect, capturedAt, romaji: romaji);
    }

    /// <summary>
    /// 这个按钮是不是歌词的行按钮：**没有 AutomationId、类名不是 RepeatButton**。
    ///
    /// 实测 2026-12-05（日志 + 档案）：鼠标一放到歌词面板上，面板的滚动条就出来了，它的四个 RepeatButton
    /// （名字是本地化的「垂直小幅下降 / 垂直大幅下降 / 垂直大幅增长 / 垂直小幅增长」）也是 Button、也在面板底下，
    /// 原来被当成四行歌词接在最后一行后面：58 行的歌读成 62 行、指纹换成另一份，副歌标注、逐字时刻、罗马音全对不上
    /// （同一句在悬停时红白来回翻），时间轴学习器每次都被重置，还落了一份带着这四个名字的档案。
    /// 一首歌放了 3 分钟，62 行的读数 76 次，其中 70 次是指针在面板上。
    ///
    /// 两个判据各挡一层：行按钮是模板生成的、没有 x:Name，所以 AutomationId 是空的（「•••」同样没有 id，名字也是空的，由调用方挡）；
    /// 滚动条的按钮是 ScrollBar 模板里起了名字的部件（VerticalSmallDecrease…），WinUI 拿 x:Name 当 AutomationId，类名是 RepeatButton。
    /// **滚动条按钮的 id 与类名没在真机上量过**（量的时候锁屏了），量法：悬停在歌词上跑 <c>UiaProbe --custody --custody-lyrics</c>。
    /// 两样都没挡住的话，日志里「按按钮的名字读 N 行」会在悬停时多出 4 行。
    /// </summary>
    internal static bool IsLineButton(LyricElement element) =>
        element.IsButton
        && string.IsNullOrEmpty(element.AutomationId)
        && !string.Equals(element.ClassName, "RepeatButton", StringComparison.Ordinal);

    /// <summary>
    /// 行按钮的名字去掉 Apple Music 插进去的零宽字符，还原成这一行的原文。
    ///
    /// 实测 2026-12-05（一首逐词计时的日文歌，按钮名字只看长度、字符类别与 MD5 前缀，与本机缓存里同一首的 TTML 逐行比）：
    /// 46 个行按钮里只有不含「多字音节」的行与 TTML 的 <c>p</c> 逐字节相同；别的行名字比 TTML 长，多出来的恰好是
    /// 「既不是字母、也不是空白或标点」的字符，个数 = 这一行每个 <c>span</c>（一个音节）的字数减一之和（11 行逐行对上）——
    /// Apple Music 为逐字动画把一个音节拆成单字时，字与字之间插了分隔符。**插的是哪个码位还没在真机上看到**（那时 Apple Music 已经换了歌），
    /// 这里按零宽字符去掉：零宽空格 / 零宽不连字 / 词连接符 / BOM / 软连字符，以及不在表情符号里的零宽连字（表情符号的 ZWJ 序列原样留着）。
    /// **挨着阿拉伯字母、婆罗米系（天城文…僧伽罗）、缅甸、高棉、蒙古文的零宽不连字 / 零宽连字原样留着**：在那些文字里它们是正字法的一部分
    /// （波斯语词中间的 ZWNJ、僧伽罗语 Sri 那个字里的 ZWJ），Apple 的 TTML 里也带着，去掉的话字形连错、指纹也对不上（代码审查查出来的）。
    /// 实测的分隔符插在日文字之间，不受这一条影响。量到确切的码位之后，去除的集合应收窄到那一个。
    /// 去不干净的话指纹对不上 Apple 缓存里那份（段落标注、罗马音、TTML 补时间轴都按指纹认），行照样读得出来、照样能翻译。
    /// 只用在按钮读法上：逐行歌词的 <c>LineContainer</c> 名字原样用，与 1.1792 以来的档案、译文表逐位一致。
    /// </summary>
    internal static string ButtonText(string name)
    {
        var strip = false;
        foreach (var c in name)
        {
            if (IsZeroWidth(c))
            {
                strip = true;
                break;
            }
        }

        if (!strip) return name;

        var text = new System.Text.StringBuilder(name.Length);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if ((c == '\u200D' && InEmoji(name, i)) || (c is '\u200C' or '\u200D' && NextToJoiningScript(name, i)))
            {
                text.Append(c);
                continue;
            }

            if (!IsZeroWidth(c)) text.Append(c);
        }

        return text.ToString();
    }

    private static bool IsZeroWidth(char c) => c is '\u200B' or '\u200C' or '\u200D' or '\u2060' or '\uFEFF' or '\u00AD';

    /// <summary>
    /// 零宽不连字 / 零宽连字紧挨着把它们当正字法用的文字：阿拉伯字母（含叙利亚、它拿、补充与表现形式）、
    /// 婆罗米系（天城文到僧伽罗）、缅甸、高棉、蒙古。
    /// </summary>
    private static bool NextToJoiningScript(string text, int index)
    {
        static bool Joining(char c) => c is (>= '\u0600' and <= '\u08FF') or (>= '\u0900' and <= '\u0DFF')
            or (>= '\u1000' and <= '\u109F') or (>= '\u1780' and <= '\u18AF')
            or (>= '\uFB50' and <= '\uFDFF') or (>= '\uFE70' and <= '\uFEFC');
        return (index > 0 && Joining(text[index - 1])) || (index + 1 < text.Length && Joining(text[index + 1]));
    }

    /// <summary>零宽连字两侧有代理对或变体选择符：表情符号的 ZWJ 序列（👨‍👩‍👧），去掉会拆成几个表情。</summary>
    private static bool InEmoji(string text, int index)
    {
        static bool Emojiish(char c) => char.IsSurrogate(c) || c is '\uFE0F' or '\u20E3';
        return (index > 0 && Emojiish(text[index - 1])) || (index + 1 < text.Length && Emojiish(text[index + 1]));
    }

    /// <summary>
    /// 按钮的矩形连着底下那行小字（罗马音或翻译）。小字的上沿落在按钮下半截里时，把行裁到小字上沿为止；
    /// 别的情形（看不见、小字在上面、对不上）原样不动 —— 小字在上面的话下面那道「顺序对不上」会把罗马音整份丢掉。
    /// </summary>
    private static Rect TrimToText(Rect line, Rect under)
    {
        if (line.IsEmpty || under.IsEmpty) return line;
        if (under.Top <= line.Top + (line.Height * 0.3) || under.Top >= line.Bottom) return line;
        return new Rect(line.Left, line.Top, line.Width, under.Top - line.Top);
    }

    private static bool BelowTheirLines(IReadOnlyList<LyricLine> lines, IReadOnlyList<Rect> pronunciationRects)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            var below = pronunciationRects[i];
            if (below.IsEmpty || !lines[i].IsVisible) continue;

            var line = lines[i].Rect;
            if (below.Top + (below.Height / 2) < line.Top + (line.Height / 2)) return false;
        }

        return true;
    }
}
