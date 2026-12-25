using LyricGloss.Core.Interop;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 判高亮按行号的连续性挑（<see cref="HighlightContinuity"/>）。
///
/// 起因（用户反馈）：「每次歌词是白色的时候，下一句歌词之前都会显示一遍红色的本歌曲内的随机歌词，高潮部分也是，
/// 但是是显示白色的歌词」。日志里是像素判高亮在换句那一拍判到「新的一句 + 8」（7 → 15 → 7、8 → 16 → 8 …），歌词条照着显示了一拍；
/// 那一句恰好是另一种段落，所以颜色正好反过来。错了不报错：可信度照样是 Anchored，时间轴学习器还把那一拍记成那一行的起点。
/// </summary>
public class HighlightContinuityTests
{
    private const int Tick = 250;

    private static readonly Func<int, bool> OnlyBest = _ => false;

    /// <summary>依次喂 (毫秒, 最深那一行)，返回每一拍采信的行。<paramref name="passes"/> 为 null 时只有最深那一行自己够格。</summary>
    private static int[] Run(
        HighlightContinuity continuity, IEnumerable<(long Ms, int Best)> ticks,
        Func<long, int, bool>? passes = null, bool pointerInPanel = false, Func<long, bool>? afterJump = null)
    {
        var output = new List<int>();
        foreach (var (ms, best) in ticks)
        {
            var at = ms;
            output.Add(continuity.Choose(
                best, i => i == best || (passes?.Invoke(at, i) ?? false), afterJump?.Invoke(at) ?? false, pointerInPanel, at, out _));
        }

        return [.. output];
    }

    private static IEnumerable<(long, int)> Steady(long fromMs, int line, int ticks) =>
        Enumerable.Range(0, ticks).Select(i => (fromMs + (i * Tick), line));

    /// <summary>正常唱下去（同一行、下一行、句间判不出）：输出与输入逐位相同 —— 加这一层之前的行为一点不变。</summary>
    [Fact]
    public void 正常往下唱逐位不变()
    {
        int[] input = [0, 0, 1, 1, -1, -1, 2, 2, 2, 3, -1, 4, 5, 5];
        var ticks = input.Select((best, i) => ((long)i * Tick, best)).ToArray();
        Assert.Equal(input, Run(new HighlightContinuity(), ticks));
    }

    /// <summary>
    /// 换句那一拍判到「新的一句 + 8」：下一行自己也够格就取下一行，上一次那一行还够格就留着，都不够格就这一拍判不出 ——
    /// 三种情况那一句「+ 8」都不上屏。
    /// </summary>
    [Fact]
    public void 换句那一拍判到远处_取下一行或留着或判不出_远处那一行不上屏()
    {
        // 下一行（8）够格。
        var a = new HighlightContinuity();
        Run(a, Steady(0, 7, 4));
        Assert.Equal(8, a.Choose(16, i => i is 16 or 8, false, false, 1000, out var note));
        Assert.Contains("取下一行 8", note);

        // 上一次那一行（7）还够格。
        var b = new HighlightContinuity();
        Run(b, Steady(0, 7, 4));
        Assert.Equal(7, b.Choose(16, i => i is 16 or 7, false, false, 1000, out _));

        // 都不够格：这一拍判不出，下一拍真的下一行出来照收。
        var c = new HighlightContinuity();
        Run(c, Steady(0, 7, 4));
        Assert.Equal(-1, c.Choose(16, i => i == 16, false, false, 1000, out _));
        Assert.Equal(8, c.Choose(8, i => i == 8, false, false, 1250, out _));
    }

    /// <summary>
    /// 这次日志里的真实序列（逐字歌词，2026-12-05 20:19:40–20:21:46，指针不在面板上的 473 拍，只有毫秒与行号；
    /// 去重掉的拍不在里面）。错判的那些拍（「新的一句 + 8」，最长三拍 791ms）一拍都不上屏，采信的行只往下走、每次最多一行之外不跳，
    /// 最后停在真正唱到的第 30 行。只知道最深那一行，所以这里当作别的行都不够格（最保守的那种：错判那一拍全是「判不出」）。
    /// </summary>
    [Fact]
    public void 日志回放_逐字歌词换句时的错判一拍都不上屏()
    {
        var output = Run(new HighlightContinuity(), Replay);

        // 错判：紧接着上一拍（不到一秒，日志去重吞掉的空档不算）跳出「上一个真行」往后两行以外或往回、一秒之内又回到那一带的那些拍。
        // 参照是上一个**不是错判**的行（26 → 35 → 26 → 27 → 36 → 28 这种连着两次的，拿原始的上一拍当参照会把真的 26 算成错判）。
        var blips = new HashSet<(long, int)>();
        var anchor = -1;
        for (var i = 0; i < Replay.Length; i++)
        {
            var (ms, best) = Replay[i];
            if (best < 0) continue;

            var near = anchor < 0 || (best >= anchor && best <= anchor + 2) || (i > 0 && ms - Replay[i - 1].Ms > 1000);
            var back = !near && Replay.Skip(i + 1).TakeWhile(r => r.Ms - ms <= 1000).Any(r => r.Best >= anchor && r.Best <= anchor + 2);
            if (back) blips.Add((ms, best));
            else anchor = best;
        }

        Assert.True(blips.Count >= 10, $"回放里应该有那批错判，实际 {blips.Count}");
        for (var i = 0; i < Replay.Length; i++)
        {
            Assert.False(blips.Contains(Replay[i]) && output[i] == Replay[i].Best, $"{Replay[i].Ms}ms 的错判 {Replay[i].Best} 上屏了");
        }

        var shown = output.Where(o => o >= 0).ToArray();
        for (var i = 1; i < shown.Length; i++)
        {
            Assert.True(shown[i] >= shown[i - 1], $"采信的行往回跳了：{shown[i - 1]} → {shown[i]}");
        }

        Assert.Equal(30, shown[^1]);
    }

    /// <summary>
    /// 一上来就错到右下角按钮压着的那一行上（2026-12-24 日志，51 行的歌，只有毫秒与行号；去重吞掉的拍按 240ms 补上）：
    /// 真的在唱 2、3、4……，按钮压着的「真的那句 + 8」每一拍也够格。原来「下一行也够格」让它一路 11、12……18 错了 25 秒，
    /// 歌词条上就是一直显示后面第八句。最深的一直是真的那一句，站满 1.5 秒就得换过来，之后不再错回去。
    /// </summary>
    [Fact]
    public void 日志回放_参照错到按钮压着的那一行_一秒半就换回来()
    {
        (long Ms, int Best)[] seen =
        [
            (19_677, 8), (21_569, 9), (21_822, 10), (22_115, 2), (24_294, 3), (25_973, 4), (30_044, 5), (32_086, 6),
            (34_221, 7), (37_814, 8), (41_016, 9), (42_983, 10), (45_367, 11), (47_675, 12), (51_370, 13), (51_619, 13),
        ];
        var ticks = seen.Zip(seen.Skip(1))
            .SelectMany(p => Enumerable.Range(0, (int)((p.Second.Ms - p.First.Ms + 239) / 240)).Select(i => (p.First.Ms + (i * 240), p.First.Best)))
            .ToArray();
        var truth = ticks.ToDictionary(t => t.Item1, t => t.Best);

        var output = Run(new HighlightContinuity(), ticks, (ms, i) => ms >= 22_115 && i == truth[ms] + 8);

        var firstTruth = Array.FindIndex(ticks, t => t.Item1 >= 22_115);
        Assert.Equal(10, output[firstTruth]); // 对照：参照确实错在按钮压着的那一行上
        for (var i = firstTruth; i < ticks.Length; i++)
        {
            if (ticks[i].Item1 - 22_115 < HighlightContinuity.ConfirmMs + 240) continue;
            Assert.Equal(ticks[i].Best, output[i]);
        }
    }

    /// <summary>
    /// 长间奏一开始闪了一拍下一句（2026-12-24 15:06:47 的日志，毫秒与行号原样）：21 唱完，一拍判成 22，下一拍又是正在变淡的 21，
    /// 然后 19 秒什么都没有。不退回去的话歌词条整段间奏挂着还没唱的 22。
    /// </summary>
    [Fact]
    public void 刚走到下一行又回到上一行_退回去()
    {
        (long, int)[] ticks = [(0, 21), (240, 21), (480, 22), (716, 21), (960, -1), (1200, -1), (1440, -1), (1680, 22), (1920, 22)];
        Assert.Equal([21, 21, 22, 21, -1, -1, -1, 22, 22], Run(new HighlightContinuity(), ticks));

        // 换句的渐变里两行都够格：新的那行是真的，不退。
        var fade = new HighlightContinuity();
        Run(fade, [(0, 21), (240, 22)]);
        Assert.Equal(22, fade.Choose(21, i => i is 21 or 22, false, false, 480, out _));

        // 新的那行已经唱了一阵才回来：不是走早了，照旧要站稳才认。
        var late = new HighlightContinuity();
        Run(late, Steady(0, 21, 2).Concat(Steady(500, 22, 8)));
        Assert.Equal(-1, late.Choose(21, i => i == 21, false, false, 2500, out _));
    }

    /// <summary>上一次那一行、下一行够格而最深的只在别处闪一下（不到 1.5 秒）：照旧不跳。指针在面板里时站多久都不跳。</summary>
    [Fact]
    public void 手上那一行还够格时_闪一下不跳_指针在面板里站多久都不跳()
    {
        var blip = Steady(0, 7, 4).Concat(Steady(1000, 16, 5)).Concat(Steady(2250, 7, 2)).ToArray();
        Assert.DoesNotContain(16, Run(new HighlightContinuity(), blip, (_, i) => i == 7));

        var browsing = Steady(0, 7, 4).Concat(Steady(1000, 16, 20)).ToArray();
        Assert.All(Run(new HighlightContinuity(), browsing, (_, i) => i == 7, pointerInPanel: true), o => Assert.Equal(7, o));
    }

    /// <summary>下一行一直够格也一样有上限；换过来之后，错的那一带再冒出来一拍也不许把它拉回去（手上那一行够格却不是最深的，错的就是它）。</summary>
    [Fact]
    public void 下一行一直够格也只等一秒半_换过来之后不被拉回去()
    {
        var continuity = new HighlightContinuity();
        var ticks = Steady(0, 10, 4).Concat(Steady(1000, 2, 12)).ToArray();
        var output = Run(continuity, ticks, (_, i) => i >= 10);

        Assert.DoesNotContain(2, output[..^6]);
        Assert.All(output[^5..], o => Assert.Equal(2, o));

        var wrong = output[..^6].Max();
        Assert.NotEqual(wrong, continuity.Choose(wrong, i => i == wrong || i == 2, false, false, 4000, out _));
        Assert.Equal(2, continuity.Accepted);
    }

    /// <summary>
    /// 逐行歌词的间奏（旧日志 2026-12-05 01:34）：第 28 句唱完之后十几秒一直判成 36（比值 2.00，和真高亮一样），
    /// 第 29 句开唱那一拍判成 37，下一拍才是 29。站得稳的错判挡不住（站满 1.5 秒就认了），但下一句开唱、最深的回到 29 时要**立刻**改回来 ——
    /// 不然按跳转又要等 1.5 秒，错的那句多挂一会儿。
    /// </summary>
    [Fact]
    public void 间奏整段停在远处_认下之后回到原来那一带立刻改回()
    {
        var continuity = new HighlightContinuity();
        var ticks = Steady(0, 28, 20).Concat(Steady(5000, 36, 56)).Append((19000, 37)).Concat(Steady(19250, 29, 4)).ToArray();
        var output = Run(continuity, ticks);

        var firstAt36 = Array.IndexOf(output, 36);
        Assert.True(firstAt36 > 0);
        Assert.True(ticks[firstAt36].Item1 - 5000 >= HighlightContinuity.ConfirmMs);

        // 29 一出来就是 29（37 那一拍算「36 的下一行」照收，没办法 —— 那时 36 已经认下了）。
        Assert.Equal(29, output[^4]);
        Assert.All(output[^4..], o => Assert.Equal(29, o));
    }

    /// <summary>有跳转信号（拖进度条、点歌词、单曲循环回开头）：当场认，往回跳也认 —— 这不是「只能前进」的棘轮。</summary>
    [Fact]
    public void 有跳转信号时当场认_往回跳也认()
    {
        var continuity = new HighlightContinuity();
        Run(continuity, Steady(0, 40, 4));
        Assert.Equal(0, continuity.Choose(0, OnlyBest, afterJump: true, pointerInPanel: false, 1000, out _));

        // 跳过去之后的头一两拍又判到别处（没有信号了，但还在宽限期里）：照原来的办法，马上能改回来。
        Assert.Equal(8, continuity.Choose(8, OnlyBest, false, false, 1250, out _));
        Assert.Equal(0, continuity.Choose(0, OnlyBest, false, false, 1500, out _));
    }

    /// <summary>
    /// SMTC 没报出来的跳转：晚 1.5 秒跟上（滞后的一侧）。跳过去之后照常一句句往下唱，也算站稳 ——
    /// 不然一首行很短的歌里每一行都不满 1.5 秒，永远跟不上。
    /// </summary>
    [Fact]
    public void 没有信号的跳转站稳之后认_顺着往下走也算站稳()
    {
        var continuity = new HighlightContinuity();
        Run(continuity, Steady(0, 5, 4));

        var ticks = new List<(long, int)>();
        for (var i = 0; i < 10; i++) ticks.Add((1000 + (i * Tick), 20 + (i / 3)));
        var output = Run(continuity, ticks);

        var first = Array.FindIndex(output, o => o >= 0);
        Assert.True(first > 0);
        Assert.True(ticks[first].Item1 - 1000 >= HighlightContinuity.ConfirmMs);
        Assert.Equal(ticks[^1].Item2, output[^1]);
    }

    /// <summary>
    /// 指针在歌词面板里时不认跳行：滚动浏览时比值 1.6 上下、判到哪一行都有（日志 20:22:10–18 判出过 42、36、33、21、29、13），
    /// 一站就是好几秒。点歌词跳转走的是跳转信号，不靠站稳。
    /// </summary>
    [Fact]
    public void 指针在歌词面板里时不认跳行()
    {
        var continuity = new HighlightContinuity();
        Run(continuity, Steady(0, 36, 4));
        var output = Run(continuity, Steady(1000, 33, 20), pointerInPanel: true);
        Assert.All(output, o => Assert.Equal(-1, o));

        // 正常往下走照收。
        Assert.Equal(37, continuity.Choose(37, OnlyBest, false, true, 7000, out _));
    }

    /// <summary>歌词页关了一阵（3 秒以上没判过高亮）再打开：已经唱到别处，关掉之前那一行不能当参照 —— 当场认。换歌（Reset）同样。</summary>
    [Fact]
    public void 隔了一阵没判过高亮就不拿旧的那一行当参照()
    {
        var continuity = new HighlightContinuity();
        Run(continuity, Steady(0, 10, 4));
        Assert.Equal(30, continuity.Choose(30, OnlyBest, false, false, 1000 + HighlightContinuity.ForgetAfterMs + 1, out _));

        continuity.Reset();
        Assert.Equal(3, continuity.Choose(3, OnlyBest, false, false, 9000, out _));
    }

    private static readonly (long Ms, int Best)[] Replay =
    [
        (0, 1), (242, 1), (644, 1), (908, 1), (5734, 3), (5984, 3), (6244, 3), (6502, 3), (6785, 3), (7122, 3),
        (7376, 3), (7635, 3), (7911, 3), (8169, 3), (8480, 3), (8722, 3), (8972, 3), (9218, 3), (9485, 12), (9735, 4),
        (9985, 4), (10235, 4), (10482, 4), (10732, 4), (10977, 4), (11222, 4), (11611, 4), (11882, 4), (12132, 4), (12373, 4),
        (12620, 4), (12874, 4), (13265, 13), (13515, 13), (13761, 5), (14011, 5), (14257, 5), (14503, 5), (14749, 5), (14995, 5),
        (15257, 5), (15507, 5), (15749, 5), (15999, 5), (16240, 5), (16487, 5), (16733, 5), (16982, 14), (17233, 14), (17307, 6),
        (17559, 6), (17808, 6), (18058, 6), (18308, 6), (18554, 6), (18805, 6), (19059, 6), (19340, 6), (19479, 6), (19733, 6),
        (19984, 6), (20233, 6), (20479, 6), (20729, 6), (20980, 6), (21233, 6), (21504, 6), (21755, 6), (22005, 6), (22259, 6),
        (22504, 6), (22754, 6), (22997, 6), (23247, 6), (23518, 6), (23769, 6), (24023, 6), (24280, 15), (24531, 7), (24781, 7),
        (25031, 7), (25282, 7), (25577, 7), (25832, 7), (26082, 7), (26332, 7), (26581, 7), (26827, 7), (27077, 7), (27323, 7),
        (27477, 7), (27757, 7), (28012, 7), (28279, 16), (28537, 16), (28799, 16), (29070, 8), (29315, 8), (29570, 8), (29849, 8),
        (30113, 8), (30424, 8), (30708, 8), (30957, 8), (31207, 8), (31453, 8), (31703, 8), (32108, 17), (32361, 17), (32630, 9),
        (32890, 9), (33466, 9), (33565, 9), (33675, 9), (33788, 9), (33889, 9), (34010, 9), (34272, 9), (34523, 9), (34781, 9),
        (35036, 9), (35288, 9), (35481, 9), (35729, 9), (35979, 18), (36250, 10), (36497, 10), (36752, 10), (37001, 10), (37255, 10),
        (37501, 10), (37756, 10), (38010, 10), (38286, 10), (38538, 10), (38783, 10), (39039, 10), (39290, 10), (39549, 11), (39794, 11),
        (40048, 11), (40330, 11), (40592, 11), (40850, 11), (41104, 11), (41356, 11), (41605, 11), (41853, 11), (42100, 11), (42391, 11),
        (42649, 11), (42911, 11), (43164, 11), (43415, 20), (43516, 12), (43583, 12), (43849, 12), (44109, 12), (44375, 12), (44638, 12),
        (44882, 12), (45145, 12), (45403, 12), (45651, 12), (45909, 12), (46159, 12), (46438, 12), (46691, 12), (46945, 12), (47196, 12),
        (47454, 13), (47707, 13), (47958, 13), (48206, 13), (48476, 13), (48721, 13), (48968, 13), (49225, 13), (49478, 13), (49734, 13),
        (49981, 13), (50228, 13), (50508, 13), (50766, 13), (51016, 13), (51274, 14), (51493, 14), (51764, 14), (52025, 14), (52271, 15),
        (52548, 15), (52817, 15), (53078, 15), (53343, 15), (53602, 15), (53851, 15), (54100, 15), (54358, 15), (54635, 15), (54891, 15),
        (55150, 15), (55414, 15), (55671, -1), (55921, -1), (56174, -1), (56430, -1), (56707, -1), (56960, -1), (57210, -1), (57458, -1),
        (57708, -1), (57964, -1), (58213, -1), (58469, -1), (58742, -1), (58996, -1), (59253, -1), (59502, -1), (59758, -1), (60014, -1),
        (60280, -1), (60544, -1), (60860, -1), (61114, -1), (61379, -1), (61629, -1), (61875, -1), (62135, -1), (62391, -1), (62646, -1),
        (62919, -1), (63186, -1), (63439, -1), (63700, -1), (63957, -1), (64216, -1), (64475, -1), (64738, -1), (65017, -1), (65272, -1),
        (65525, -1), (65782, -1), (66038, -1), (66309, -1), (66566, -1), (66818, -1), (67131, -1), (67380, -1), (67497, -1), (67744, -1),
        (68009, -1), (68269, -1), (68529, -1), (68783, -1), (69036, -1), (69310, -1), (69567, -1), (69827, -1), (70079, -1), (70335, -1),
        (70590, -1), (70861, 16), (71117, 16), (71409, 16), (71660, 16), (71926, 16), (72172, 16), (72434, 16), (72685, 16), (72958, 16),
        (73218, 16), (73492, 16), (73748, 16), (74008, 16), (74264, 16), (74538, 16), (74792, 17), (75046, 17), (75300, 17), (75495, 17),
        (75760, 17), (76010, 17), (76260, 17), (76520, 17), (76773, 17), (77031, 17), (77288, 17), (77554, 17), (77819, 17), (78084, 17),
        (78336, 17), (78590, 18), (78850, 18), (79109, 18), (79367, 18), (79644, 18), (79933, 18), (80199, 18), (80456, 18), (80716, 18),
        (80980, 18), (81234, 18), (81500, 18), (81757, 18), (82050, 18), (82318, 27), (82580, 19), (82839, 19), (83094, 19), (83342, 19),
        (83489, 19), (83742, 19), (83995, 19), (84270, 19), (84517, 19), (84767, 19), (85028, 19), (85289, 19), (85543, 19), (85796, 19),
        (86049, 19), (86336, 20), (86594, 20), (86867, 20), (87116, 20), (87380, 20), (87633, 20), (87882, 20), (88145, 20), (88422, 20),
        (88677, 20), (88924, 20), (89171, 20), (89425, 20), (89694, 20), (90686, 21), (90796, 21), (90907, 21), (91006, 21), (91113, 21),
        (91368, 21), (91500, 21), (91753, 21), (92007, 21), (92263, 21), (92534, 21), (92788, 21), (93049, 21), (93298, 21), (93544, 21),
        (93810, 22), (94067, 22), (94323, 22), (94597, 22), (94853, 22), (95107, 22), (95357, 22), (95607, 22), (95849, 22), (96101, 22),
        (96356, 22), (96644, 22), (96898, 22), (97146, 22), (97399, 22), (97660, 31), (97908, 23), (98170, 23), (98426, 23), (98718, 23),
        (98966, 23), (99216, 23), (99525, 23), (99580, 23), (99834, 23), (100097, 23), (100351, 23), (100611, 23), (100884, 23), (101138, 23),
        (101393, 32), (101645, 24), (101900, 24), (102160, 24), (102411, 24), (102662, 24), (102936, 24), (103191, 24), (103440, 24), (103688, 24),
        (103945, 24), (104207, 24), (104456, 24), (104709, 24), (104979, 24), (105240, 25), (105500, 25), (105764, 25), (106017, 25), (106269, 25),
        (106522, 25), (106786, 25), (107059, 25), (107322, 25), (107497, 25), (107754, 25), (108007, 25), (108272, 25), (108522, 25), (108781, 25),
        (109031, 26), (109302, 26), (109553, 26), (109804, 26), (110057, 26), (110307, 26), (110557, 26), (110811, 26), (111064, 26), (111345, 26),
        (111610, 26), (111865, 26), (112128, 26), (112383, 26), (112650, 26), (112906, 26), (113158, 26), (113436, 26), (113699, 26), (113950, 26),
        (114219, 26), (114472, 26), (115241, 26), (115613, 26), (115760, 26), (115838, 26), (116112, 35), (116373, 26), (116628, 27), (116886, 36),
        (117147, 28), (117398, 28), (117732, 28), (117986, 28), (118252, 28), (118509, 28), (118799, 28), (119073, 28), (119344, 28), (119598, 28),
        (119930, 28), (120194, 29), (120447, 29), (120710, 29), (120968, 29), (121223, 29), (121482, 29), (121743, 29), (122029, 29), (122281, 29),
        (122541, 29), (122794, 29), (123045, 29), (123325, 29), (123515, 29), (123784, 38), (124074, 30), (124344, 30), (124605, 30), (124875, 30),
        (125195, 30), (125446, 30), (125660, 30),
    ];
}
