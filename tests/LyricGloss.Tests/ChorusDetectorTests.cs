using LyricGloss.Core.Lyrics;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 副歌检测（<see cref="ChorusDetector"/>）的黄金样例。
///
/// **每一条的期望值都不是手算的**，是把同一份输入喂给评估用的 Python 参考实现
/// （FINAL 规格，与实验引擎在本机档案 81 首 + 合成 3000 首上逐行对拍 0 差异）算出来的，
/// 连诊断数字一起抄进来。所以这里红了只有两种可能：移植偏了，或者有人改了规格 ——
/// 后者要连参考实现与评估一起重跑，不能只改这里的期望值。
///
/// 输入一律是抽象记号（"verse a 1"、"hook 3"），不是任何一首真实歌曲的歌词。
///
/// 这一批钉的东西错了都不报错：平局规则变了，同一首歌两次启动会亮不同的几句；
/// 截前缀判据松了，整首的副歌会被截成后半段；护栏没了，「2 行 × 2 次」这种
/// 基本不是段落的东西会跟着亮。用户只会觉得「红光乱亮」，而那没法复现。
/// </summary>
public class ChorusDetectorTests
{
    private static List<string> Seq(string prefix, int count, int start = 1) =>
        Enumerable.Range(start, count).Select(i => $"{prefix} {i}").ToList();

    private static List<string> V(string tag, int count) => Seq("verse " + tag, count);

    private static readonly List<string> C6 = Seq("hook", 6);
    private static readonly List<string> C4 = Seq("hook", 4);
    private static readonly List<string> H2 = Seq("hook", 2);
    private static readonly List<string> P = Seq("rise", 2);

    private static List<string> Cat(params IEnumerable<string>[] parts) => parts.SelectMany(p => p).ToList();

    private static List<string> One(string line) => [line];

    private static void AssertMap(
        IReadOnlyList<string> lines, ChorusReason reason, int[] marked,
        int block = 0, int fixedCount = 0, int occurrences = 0, int sections = 0, int markedCount = 0, int trimmed = 0)
    {
        var map = ChorusDetector.Detect(lines);

        Assert.Equal(reason, map.Reason);
        Assert.Equal(marked, map.MarkedIndices());
        Assert.Equal(lines.Count, map.LineCount);
        Assert.Equal(block, map.BlockLength);
        Assert.Equal(fixedCount, map.FixedCount);
        Assert.Equal(occurrences, map.Occurrences);
        Assert.Equal(sections, map.Sections);
        Assert.Equal(markedCount, map.MarkedCount);
        Assert.Equal(trimmed, map.TrimmedPrefix);

        // 标记与 IsChorus 逐行一致，被拒时一行都不亮。
        for (var i = 0; i < lines.Count; i++) Assert.Equal(marked.Contains(i), map.IsChorus(i));
    }

    /// <summary>
    /// 两次出现中间换了一行（ABCD x EFG × 2）：并成一个 8 行、带 1 个通配的块，
    /// 换掉的那一行也跟着亮。拆成两块的话，中间那句会在两段红光之间「熄一下」。
    /// </summary>
    [Fact]
    public void 中间换了一行的两次出现并成一块()
    {
        var lines = Cat(V("a", 4), C4, One("swap one"), Seq("hook", 3, 5), V("b", 4), C4, One("swap two"),
            Seq("hook", 3, 5), V("c", 3));

        AssertMap(lines, ChorusReason.Found,
            [4, 5, 6, 7, 8, 9, 10, 11, 16, 17, 18, 19, 20, 21, 22, 23],
            block: 8, fixedCount: 7, occurrences: 2, sections: 2, markedCount: 16);
    }

    /// <summary>
    /// 最后一遍第二行换了词：实行 ≥ 5 的块允许 1 个内部实行不同，这一遍照样整段亮。
    /// 换的是第二行，左边只剩 1 行，凑不成带洞的链 —— 所以这里测的确实是容错那一条。
    /// </summary>
    [Fact]
    public void 末遍改了一行仍算一次出现()
    {
        var last = C6.ToList();
        last[1] = "hook changed";
        var lines = Cat(V("a", 4), C6, V("b", 4), C6, V("c", 3), last, V("d", 2));

        AssertMap(lines, ChorusReason.Found,
            [4, 5, 6, 7, 8, 9, 14, 15, 16, 17, 18, 19, 23, 24, 25, 26, 27, 28],
            block: 6, fixedCount: 6, occurrences: 3, sections: 3, markedCount: 18);
    }

    /// <summary>
    /// 开头先唱半段副歌、最后一遍之后把后半段再唱一遍：两处都是块的切片（部分出现），都要亮。
    /// 这是合成集上贡献最大的一项（召回 +11.2）。
    /// </summary>
    [Fact]
    public void 开头半段副歌与末遍后半段都算部分出现()
    {
        var lines = Cat(C6.Take(3), V("a", 4), C6, V("b", 4), C6, V("c", 3), C6, C6.Skip(3), V("d", 2));

        AssertMap(lines, ChorusReason.Found,
            [0, 1, 2, 7, 8, 9, 10, 11, 12, 17, 18, 19, 20, 21, 22, 26, 27, 28, 29, 30, 31, 32, 33, 34],
            block: 6, fixedCount: 6, occurrences: 5, sections: 4, markedCount: 24);
    }

    /// <summary>
    /// 钉住一个**已知局限**：后半段隔着一段主歌单独唱了一遍，文本上与「前半段是预副歌」
    /// 无法区分，于是块被截成后半段。参考实现就是这么判的 —— 改掉它要连评估一起重跑。
    /// </summary>
    [Fact]
    public void 隔着主歌单唱后半段会把前半段当成预副歌截掉()
    {
        var lines = Cat(C6.Take(3), V("a", 4), C6, V("b", 4), C6, V("c", 3), C6.Skip(3));

        AssertMap(lines, ChorusReason.Found,
            [10, 11, 12, 20, 21, 22, 26, 27, 28],
            block: 3, fixedCount: 3, occurrences: 3, sections: 3, markedCount: 9, trimmed: 3);
    }

    /// <summary>
    /// V P C / V P C / B C：C 单独出现过一次，P 就是预副歌，截掉，只亮 C。
    /// 不截的话每次进副歌前两句就先亮了 —— 那两句还不是副歌。
    /// </summary>
    [Fact]
    public void 预副歌被截掉()
    {
        var lines = Cat(V("a", 4), P, C4, V("b", 4), P, C4, V("c", 3), C4, V("d", 2));

        AssertMap(lines, ChorusReason.Found,
            [6, 7, 8, 9, 16, 17, 18, 19, 23, 24, 25, 26],
            block: 4, fixedCount: 4, occurrences: 3, sections: 3, markedCount: 12, trimmed: 2);
    }

    /// <summary>
    /// 末遍之后把后半段再唱一遍：那个后缀「看起来」是单独出现的，但它紧跟着整块 ——
    /// 往前看两行都已经被标了，不算独立，**不截**。早期判据在这里把整首的块截成了后半段
    /// （合成集上丢的副歌行比去掉的预副歌行还多）。
    /// </summary>
    [Fact]
    public void 末遍后面再唱后半段不截前缀()
    {
        var lines = Cat(V("a", 4), P, C4, V("b", 4), P, C4, V("c", 3), P, C4, C4.Skip(1), V("d", 2));

        AssertMap(lines, ChorusReason.Found,
            [4, 5, 6, 7, 8, 9, 14, 15, 16, 17, 18, 19, 23, 24, 25, 26, 27, 28, 29, 30, 31],
            block: 6, fixedCount: 6, occurrences: 4, sections: 3, markedCount: 21);
    }

    /// <summary>
    /// 末遍在预副歌与副歌之间插了一句语气词：往前看时跳过语气词，看到的是预副歌 —— 不截。
    /// 语气词那一行本身不亮。
    /// </summary>
    [Fact]
    public void 末遍中间插语气词不截前缀()
    {
        var lines = Cat(V("a", 4), P, C4, V("b", 4), P, C4, V("c", 3), P, One("oh oh oh"), C4, V("d", 2));

        AssertMap(lines, ChorusReason.Found,
            [4, 5, 6, 7, 8, 9, 14, 15, 16, 17, 18, 19, 23, 24, 26, 27, 28, 29],
            block: 6, fixedCount: 6, occurrences: 4, sections: 4, markedCount: 18);
    }

    /// <summary>
    /// 「2 行 × 2 次」拒判：时间轴上这种块开头落在停顿处的只有 7%，比随机的 19% 还低。
    /// 诊断里照实填它会标几行，排障时分得清「没算」和「算了被拒」。
    /// </summary>
    [Fact]
    public void 两行出现两次证据太弱不标()
    {
        var lines = Cat(V("a", 4), H2, V("b", 4), H2, V("c", 4));

        AssertMap(lines, ChorusReason.Weak, [],
            block: 2, fixedCount: 2, occurrences: 2, sections: 2, markedCount: 4);
    }

    /// <summary>同样 2 行，出现在 3 个分开的地方就是一个钩子，保留。</summary>
    [Fact]
    public void 两行出现在三段里保留()
    {
        var lines = Cat(V("a", 4), H2, V("b", 4), H2, V("c", 4), H2, V("d", 2));

        AssertMap(lines, ChorusReason.Found, [4, 5, 10, 11, 16, 17],
            block: 2, fixedCount: 2, occurrences: 3, sections: 3, markedCount: 6);
    }

    /// <summary>块只背靠背唱了两遍、之后再没出现：只在一个地方，不是副歌。</summary>
    [Fact]
    public void 只背靠背出现在一处的块被拒()
    {
        var lines = Cat(V("a", 5), C4, C4, V("b", 6));

        AssertMap(lines, ChorusReason.OneSection, [],
            block: 4, fixedCount: 4, occurrences: 2, sections: 1, markedCount: 8);
    }

    /// <summary>150 行同一句：不拦的话整首 100% 亮，那等于没有这个功能。</summary>
    [Fact]
    public void 整首同一句被占比护栏拦下()
    {
        var lines = Enumerable.Repeat("same line again", 150).ToList();

        AssertMap(lines, ChorusReason.Degenerate, [],
            block: 75, fixedCount: 75, occurrences: 2, sections: 1, markedCount: 150);
    }

    /// <summary>
    /// 非空行不到 8 行不判。运行时拿到的可能是文本还没填满的快照（库里有只有 2/3/4 行有字的残份），
    /// 在那上面认出来的「副歌」下一拍就会变。
    /// </summary>
    [Fact]
    public void 不到八行不判()
    {
        var lines = Cat(H2, One("verse x 1"), H2, One(""), One("  "), H2);

        var map = ChorusDetector.Detect(lines);
        Assert.Equal(ChorusReason.Short, map.Reason);
        Assert.Equal(7, map.NonBlankLines);
        Assert.Empty(map.MarkedIndices());
    }

    /// <summary>
    /// 空行先压掉再判（副歌中间夹一个空行照样认得出），结果映射回**原下标**，空行自己永远不亮。
    /// 下标错一位的话，亮的就是副歌的上一句。
    /// </summary>
    [Fact]
    public void 空行永远不标且结果映射回原下标()
    {
        var lines = Cat(V("a", 3), One(""), C4.Take(2), One("  "), C4.Skip(2), One(""), One(""), V("b", 3), One(""),
            C4, V("c", 2), One("\t"), C4.Take(2), One(""), C4.Skip(2), V("d", 1));

        AssertMap(lines, ChorusReason.Found, [4, 5, 7, 8, 15, 16, 17, 18, 22, 23, 25, 26],
            block: 4, fixedCount: 4, occurrences: 3, sections: 3, markedCount: 12);

        foreach (var blank in new[] { 3, 6, 9, 10, 14, 21, 24 }) Assert.False(ChorusDetector.Detect(lines).IsChorus(blank));
    }

    /// <summary>
    /// 两个候选打分完全相同（闭包 21、精确覆盖 10、无通配、长 5、首次出现都在第 0 行）：
    /// 取**先生成的**那个（对角线更近 / 起点更靠前）。两者紧邻扩展吃进去的行不同
    /// （第 5 行 "tie b" 只属于先生成的那个），所以选了谁看得出来。
    /// 平局规则一旦依赖字典遍历顺序之类的东西，同一首歌两次启动会亮不同的句子。
    /// </summary>
    [Fact]
    public void 平局取先生成的候选()
    {
        List<string> a5 = ["tie a", "tie b", "tie c", "tie d", "tie e"];
        List<string> b5 = ["tie a", "tie y", "tie c", "tie d", "tie e"];
        var lines = Cat(a5, One("tie b"), V("a", 3), b5, One("tie y"), V("b", 3), a5, V("c", 4), b5, V("d", 4));

        AssertMap(lines, ChorusReason.Found,
            [0, 1, 2, 3, 4, 5, 9, 10, 11, 12, 13, 18, 19, 20, 21, 22, 27, 28, 29, 30, 31],
            block: 5, fixedCount: 5, occurrences: 4, sections: 4, markedCount: 21);
    }

    /// <summary>
    /// 标点、大小写、全半角、空格不同的是同一句（<c>LyricText.Normalize</c>）。
    /// </summary>
    [Fact]
    public void 只差标点大小写全半角的算同一句()
    {
        List<string> first = ["Hook One!", "hook two,", "HOOK three"];
        List<string> second = ["hook one", "Ｈｏｏｋ　ｔｗｏ", "hook-three..."];
        var lines = Cat(V("a", 4), first, V("b", 4), second, V("c", 3), first, V("d", 2));

        AssertMap(lines, ChorusReason.Found, [4, 5, 6, 11, 12, 13, 17, 18, 19],
            block: 3, fixedCount: 3, occurrences: 3, sections: 3, markedCount: 9);
    }

    /// <summary>
    /// 差一个字就不是同一句。**不做相似度匹配** —— 也别拿这里当先例去放宽 lrclib 那道闸。
    /// </summary>
    [Fact]
    public void 差一个字就不算同一句()
    {
        List<string> x1 = ["hook one", "hook two", "hook three"];
        List<string> x2 = ["hook one", "hook twp", "hook three"];
        List<string> x3 = ["hook ome", "hook two", "hook threa"];
        var lines = Cat(V("a", 4), x1, V("b", 4), x2, V("c", 3), x3, V("d", 2));

        AssertMap(lines, ChorusReason.NoRepeat, []);
    }

    /// <summary>
    /// 语气词行（oh oh oh / la la la）、1–2 个字的行、纯符号行，重复多少遍都不成块：
    /// 它们规范化之后要么为空、要么太短，与任何行都不相等（包括另一个语气词）。
    /// </summary>
    [Fact]
    public void 语气词和纯符号行永远不算副歌()
    {
        List<string> junk = ["oh oh oh", "la la la", "ab", "♪"];
        var lines = Cat(V("a", 3), junk, V("b", 3), junk, V("c", 3), junk, V("d", 2));

        AssertMap(lines, ChorusReason.NoRepeat, []);
    }

    [Fact]
    public void 没有任何重复时一行都不标()
    {
        AssertMap(V("a", 30), ChorusReason.NoRepeat, []);
    }

    /// <summary>
    /// 主窗口与迷你播放器排版不同（实测 58 行 vs 57 行、指纹不同）：各自都认得出，
    /// 标的是同一批句子，只是下标差一位。
    /// </summary>
    [Fact]
    public void 主窗口与迷你播放器行数不同也各自成立()
    {
        var main = Cat(V("a", 4), C4, V("b", 4), C4, V("c", 3), C4, V("d", 2));
        var mini = Cat(One("credits line"), main);

        AssertMap(main, ChorusReason.Found, [4, 5, 6, 7, 12, 13, 14, 15, 19, 20, 21, 22],
            block: 4, fixedCount: 4, occurrences: 3, sections: 3, markedCount: 12);
        AssertMap(mini, ChorusReason.Found, [5, 6, 7, 8, 13, 14, 15, 16, 20, 21, 22, 23],
            block: 4, fixedCount: 4, occurrences: 3, sections: 3, markedCount: 12);
    }

    /// <summary>
    /// 同一份输入两次判定逐位相同，数组与列表两种形状（快照的 ToTextArray 与档案的 IReadOnlyList）也相同。
    /// 实时与推算两条链路共用一份缓存，靠的就是这一点。
    /// </summary>
    [Fact]
    public void 同一份输入结果确定()
    {
        var lines = Cat(V("a", 4), P, C4, V("b", 4), P, C4, V("c", 3), C4, V("d", 2));

        var first = ChorusDetector.Detect(lines);
        var second = ChorusDetector.Detect(lines.ToArray());

        Assert.Equal(first.MarkedIndices(), second.MarkedIndices());
        Assert.Equal(first.Reason, second.Reason);
        Assert.Equal(first.BlockLength, second.BlockLength);
        Assert.Equal(first.TrimmedPrefix, second.TrimmedPrefix);
    }

    /// <summary>越界的行号一律 false（-1 是「没有当前行」，Count 及以上是指纹与行数对不上时的保险）。</summary>
    [Fact]
    public void 越界的行号返回false()
    {
        var lines = Cat(V("a", 4), C4, V("b", 4), C4, V("c", 3), C4, V("d", 2));
        var map = ChorusDetector.Detect(lines);

        Assert.True(map.IsChorus(4));
        Assert.False(map.IsChorus(-1));
        Assert.False(map.IsChorus(int.MinValue));
        Assert.False(map.IsChorus(lines.Count));
        Assert.False(map.IsChorus(lines.Count + 5));

        Assert.False(ChorusMap.Empty.IsChorus(0));
        Assert.Equal(0, ChorusMap.Empty.LineCount);
    }

    [Fact]
    public void 空输入与全空行不抛()
    {
        Assert.Equal(ChorusReason.Short, ChorusDetector.Detect([]).Reason);
        Assert.Equal(ChorusReason.Short, ChorusDetector.Detect(["", " ", "", "　"]).Reason);
        Assert.Throws<ArgumentNullException>(() => ChorusDetector.Detect(null!));
    }
}
