using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 认出新的一句时，Apple Music 换句落在哪个区间里（采集线程上，按 PrintWindow 前后的时刻）。
///
/// 错了不报错：上沿取早了，歌词条的副歌逐字就抢在 Apple Music 前面填（硬约束 3 的精神）；下沿取晚了，
/// 按 TTML 起点对齐时会把好区间判成矛盾、一直从头来，逐字就退回原来那样慢 0.3 秒 —— 两种都只在真机上看得出来。
/// </summary>
public class LineOnsetObserverTests
{
    private const double Nan = double.NaN;

    /// <summary>一拍：采信哪一句、每一句的深度（没列出的是 NaN = 没量）、PrintWindow 前后的时刻。</summary>
    private static LineOnset? Tick(LineOnsetObserver observer, double at, int accepted, bool afterJump = false,
        params (int Line, double Depth)[] depths) =>
        observer.Observe(accepted, line =>
        {
            foreach (var (l, d) in depths) if (l == line) return d;
            return Nan;
        }, afterJump, at, at + 20);

    [Fact]
    public void 接着上一句唱下去_区间是上一句最后亮着那一拍到认出这一句那一拍()
    {
        var observer = new LineOnsetObserver();
        Tick(observer, 1_000, 4, false, (4, 90));
        Tick(observer, 1_250, 4, false, (4, 200));
        Tick(observer, 1_500, 4, false, (4, 205));

        var onset = Tick(observer, 1_750, 5, false, (5, 61), (4, 40));
        Assert.Equal(new LineOnset(5, 1_500, 1_770), onset);

        // 同一句后面每一拍交同一份；判不出的那一拍是 null，之后又认出它照样是那一份。
        Assert.Equal(onset, Tick(observer, 2_000, 5, false, (5, 120)));
        Assert.Null(Tick(observer, 2_250, -1, false, (5, 30)));
        Assert.Equal(onset, Tick(observer, 2_500, 5, false, (5, 150)));
    }

    [Fact]
    public void 上一句先暗下去一拍_上沿取暗下去那一拍()
    {
        // 日志里 2/3 的换句是这样：上一句 206 → 59（Apple Music 已经换句），新的一句还没它深，下一拍才认出来。
        var observer = new LineOnsetObserver();
        Tick(observer, 1_000, 6, false, (6, 200));
        Tick(observer, 1_250, 6, false, (6, 206));
        Tick(observer, 1_500, 6, false, (6, 59));

        var onset = Tick(observer, 1_750, 7, false, (7, 98));
        Assert.Equal(new LineOnset(7, 1_250, 1_520), onset);
    }

    [Fact]
    public void 上一句暗了一拍又亮回来_那一拍不算换句()
    {
        // 急速档 50ms 一拍：某一拍上一句的深度掉下去（渲染抖了一下），下一拍又亮回来 —— 那一拍 Apple Music 并没有换句。
        // 拿它当上沿就比后面那一拍「还亮着」还早，等于抢在换句之前。
        var observer = new LineOnsetObserver();
        Tick(observer, 1_000, 4, false, (4, 200));
        Tick(observer, 1_050, 4, false, (4, 80));
        Tick(observer, 1_100, 4, false, (4, 200));

        var onset = Tick(observer, 1_150, 5, false, (5, 70));
        Assert.Equal(new LineOnset(5, 1_100, 1_170), onset);
    }

    [Fact]
    public void 长间奏前上一句早就暗了_不拿它当上沿也不算接着唱()
    {
        // 间奏前上一句在自己唱完时就暗了（Apple Music 换成了「•••」），十几秒后才是下一句：
        // 拿「暗下去」那一拍当上沿就是抢在 Apple Music 前面十几秒。
        var observer = new LineOnsetObserver();
        Tick(observer, 1_000, 15, false, (15, 187));
        Tick(observer, 1_250, 15, false, (15, 49));
        for (var t = 1_500; t < 16_000; t += 250) Tick(observer, t, -1, false, (15, 32));

        var onset = Tick(observer, 16_000, 16, false, (16, 104));
        Assert.Equal(new LineOnset(16, double.NegativeInfinity, 16_020), onset);
        Assert.False(onset!.Value.HasEarliest);
    }

    [Fact]
    public void 跳转过_不是下一句_都不算接着唱()
    {
        var observer = new LineOnsetObserver();
        Tick(observer, 1_000, 3, false, (3, 200));
        Tick(observer, 1_250, 3, true, (3, 200));     // 同一句上跳过一次（点了正在唱的那一句）
        Tick(observer, 1_500, 3, false, (3, 200));
        Assert.False(Tick(observer, 1_750, 4, false, (4, 70))!.Value.HasEarliest);

        // 认出这一句的那一拍本身是跳转之后的画面：它没有下沿，但下一次换句可以接着它走。
        Tick(observer, 2_000, 4, false, (4, 200));
        Assert.True(Tick(observer, 2_250, 5, false, (5, 70))!.Value.HasEarliest);
        Assert.False(Tick(observer, 2_500, 9, true, (9, 70))!.Value.HasEarliest);
        Tick(observer, 2_750, 9, false, (9, 200));
        Assert.True(Tick(observer, 3_000, 10, false, (10, 70))!.Value.HasEarliest);

        // 跳行（往回 / 隔一句）也不算。
        Tick(observer, 3_250, 10, false, (10, 200));
        Assert.False(Tick(observer, 3_500, 8, false, (8, 90))!.Value.HasEarliest);
        Tick(observer, 3_750, 8, false, (8, 200));
        Assert.False(Tick(observer, 4_000, 10, false, (10, 90))!.Value.HasEarliest);
    }

    [Fact]
    public void 指针压着上一句时不算亮也不算暗()
    {
        // 指针底下那一行 Apple Music 改了样式，深度说明不了它是不是还在唱（检测器不量它，交 NaN）。
        var observer = new LineOnsetObserver();
        Tick(observer, 1_000, 2, false, (2, 200));
        Tick(observer, 1_250, 2);
        Tick(observer, 1_500, 2);
        var onset = Tick(observer, 1_750, 3, false, (3, 80));
        Assert.Equal(new LineOnset(3, 1_000, 1_770), onset);

        // 压着太久（超过 MaxSpanMs 没看见它亮着）就不算接着唱。
        Tick(observer, 2_000, 3, false, (3, 200));
        for (var t = 2_250; t < 3_500; t += 250) Tick(observer, t, 3);
        Assert.False(Tick(observer, 3_500, 4, false, (4, 80))!.Value.HasEarliest);
    }

    [Fact]
    public void 换歌之后从头来()
    {
        var observer = new LineOnsetObserver();
        Tick(observer, 1_000, 2, false, (2, 200));
        observer.Reset();
        Assert.False(Tick(observer, 1_250, 3, false, (3, 80))!.Value.HasEarliest);
    }
}

/// <summary>
/// 把各次换句的区间按 TTML 起点对齐、取交集，估出 Apple Music 开始唱某一句的时刻。
/// 底线：估出的时刻**不早于**真实换句（不抢跑），也不晚于这一次观测自己的上沿（不比原来更慢）。
/// </summary>
public class LineOnsetModelTests
{
    /// <summary>
    /// 合成 Apple Music：第 k 句在 origin + begins[k] 开始；新的一句要过 <paramref name="visibleAfterMs"/> 才比上一句深
    /// （那之前上一句已经暗到 59）；约 250ms 一拍（240–260 之间抖，与日志里的常态档一样），起点由 <paramref name="phase"/> 定。
    /// 返回每一句（第二句起）估出的时刻、认出它那一拍各比真实换句晚多少。
    /// </summary>
    private static List<(double Estimate, double Detected)> Simulate(LineOnsetModel model, double origin, long[] begins, double phase,
        double visibleAfterMs = 150, double pauseAtMs = double.NaN, double pauseMs = 0)
    {
        var observer = new LineOnsetObserver();
        var errors = new List<(double, double)>();
        LineOnset? last = null;
        var end = origin + begins[^1] + 3_000 + pauseMs;
        var tick = 0;
        for (var t = origin + phase; t < end; t += 240 + (tick++ * 7_919 % 21))
        {
            // 暂停：那之后的歌整体往后挪 pauseMs（这首歌的 0 毫秒挪了）。
            var o = double.IsFinite(pauseAtMs) && t >= origin + pauseAtMs + pauseMs ? origin + pauseMs : origin;
            if (double.IsFinite(pauseAtMs) && t >= origin + pauseAtMs && t < origin + pauseAtMs + pauseMs) continue;

            var current = -1;
            for (var k = 0; k < begins.Length; k++) if (t >= o + begins[k]) current = k;
            if (current < 0) continue;

            var sinceStart = t - (o + begins[current]);
            var accepted = current > 0 && sinceStart < visibleAfterMs ? current - 1 : current;
            var onset = observer.Observe(accepted, line =>
                line == current ? 60 + Math.Min(140, sinceStart / 15)
                : line == current - 1 ? (sinceStart < visibleAfterMs ? 59 : 32)
                : 29, false, t, t + 15);

            if (onset is not { } seen || seen == last) continue;
            last = seen;
            var estimate = model.Estimate("FP", seen, begins[seen.Line]);
            Assert.True(estimate <= seen.LatestMs, $"行 {seen.Line} 估出来比观测自己的上沿还晚");
            if (seen.Line > 0) errors.Add((estimate - (o + begins[seen.Line]), t + 15 - (o + begins[seen.Line])));
        }

        return errors;
    }

    private static readonly long[] Begins =
        [15_775, 19_610, 23_431, 27_023, 30_963, 34_744, 38_468, 45_706, 49_718, 53_690, 57_638, 61_081, 65_137, 68_982, 72_871, 73_815];

    [Fact]
    public void 几句之后夹紧_从不早于真实换句()
    {
        foreach (var phase in new[] { 0.0, 37, 101, 180, 249 })
        {
            var errors = Simulate(new LineOnsetModel(), 1_000_000, Begins, phase);
            Assert.All(errors, e => Assert.True(e.Estimate >= 0, $"相位 {phase}：估出的时刻比真实换句早 {-e.Estimate:F0}ms"));

            // 原来（认出那一拍）平均晚 150–400ms；第四句起平均早出来一百多毫秒，剩下的不到半拍。
            var now = errors.Skip(3).Average(e => e.Estimate);
            var before = errors.Skip(3).Average(e => e.Detected);
            Assert.True(before - now > 120 && now < 100, $"相位 {phase}：原来平均晚 {before:F0}ms，现在 {now:F0}ms");
        }
    }

    [Fact]
    public void 暂停过之后不拿暂停前夹出来的去估()
    {
        // 暂停 4 秒：这首歌的 0 毫秒往后挪了 4 秒。没人告诉它的话（SMTC 晚报、没出声没听到），
        // 下一次换句的区间与暂停前的矛盾 —— 必须从头来，不然估出来早 4 秒。
        foreach (var phase in new[] { 0.0, 120, 230 })
        {
            var errors = Simulate(new LineOnsetModel(), 1_000_000, Begins, phase, pauseAtMs: 40_000, pauseMs: 4_000);
            Assert.All(errors, e => Assert.True(e.Estimate >= 0, $"相位 {phase}：暂停之后估早了 {-e.Estimate:F0}ms"));
        }
    }

    [Fact]
    public void 没有下沿的观测_换歌_都从头来()
    {
        var model = new LineOnsetModel();
        model.Estimate("A", new LineOnset(1, 9_700, 10_050), 1_000);
        // 两次的区间按起点对齐取交集：(8900, 9050]，第 2 句 = 9050 + 2000。
        Assert.Equal(11_050, model.Estimate("A", new LineOnset(2, 10_900, 11_200), 2_000), 6);

        // 跳转过：只用这一次的上沿。
        Assert.Equal(20_300, model.Estimate("A", new LineOnset(7, double.NegativeInfinity, 20_300), 5_000), 6);
        Assert.Equal(double.PositiveInfinity, model.Width);

        // 换歌：同样的区间在另一首里不算数 —— 哪怕两首的区间碰巧对得上（C 的 (27000, 27500] 与 B 的 (27100, 27400] 重叠）。
        model.Estimate("A", new LineOnset(8, 21_200, 21_350), 6_000);
        Assert.Equal(30_400, model.Estimate("B", new LineOnset(3, 30_100, 30_400), 3_000), 6);
        Assert.Equal(29_500, model.Estimate("C", new LineOnset(2, 29_000, 29_500), 2_000), 6);
    }

    [Fact]
    public void 不知道这一句的起点时只用观测的上沿_不打乱已经夹出来的()
    {
        var model = new LineOnsetModel();
        model.Estimate("A", new LineOnset(1, 9_700, 10_050), 1_000);
        model.Estimate("A", new LineOnset(2, 10_900, 11_200), 2_000);
        Assert.Equal(12_480, model.Estimate("A", new LineOnset(3, 12_200, 12_480), -1), 6);
        Assert.Equal(13_050, model.Estimate("A", new LineOnset(4, 12_800, 13_300), 4_000), 6);
    }

    [Fact]
    public void 同一份观测连着交只算一次()
    {
        // 采集每一拍都带着这一句的那一份观测。（隔开之后再交的那种由控制器缓存：一句里只算一次。）
        var model = new LineOnsetModel();
        model.Estimate("A", new LineOnset(1, 9_700, 10_050), 1_000);
        var onset = new LineOnset(2, 10_900, 11_200);
        var first = model.Estimate("A", onset, 2_000);
        var width = model.Width;
        Assert.Equal(first, model.Estimate("A", onset, 2_000), 6);
        Assert.Equal(width, model.Width, 6);
    }

    /// <summary>
    /// 真实回放：2026-12-06 那首逐词计时的歌（日志 + 那首 TTML 每一句的起点；只有毫秒、行号、深度），
    /// 第 15 句之后的一段（含一段 15 秒的间奏），按决定结论的那几拍精简过（与完整的 1404 拍逐条结果相同）。
    /// 每一段连续播放里，像素能证明「Apple Music 还没换句」的最晚时刻是真实换句的下界；
    /// 估出的时刻一句都不许早于它，而且（每段第一句之后）平均只晚几十毫秒 —— 原来认出那一拍平均晚约 300ms。
    /// </summary>
    [Fact]
    public void 日志回放_逐字起点比原来早二百多毫秒_一句都不早于真实换句()
    {
        var begins = ReplayBegins.Split(',').Select(long.Parse).ToArray();
        var observer = new LineOnsetObserver();
        var model = new LineOnsetModel();
        var seen = new List<(LineOnset Onset, double Detected, double Estimate)>();
        foreach (var entry in ReplayTicks.Split(';'))
        {
            var v = entry.Split(',').Select(double.Parse).ToArray();
            var (t, accepted, depth, deepest) = (v[0], (int)v[1], v[2], (int)v[3]);
            var onset = observer.Observe(accepted, line => line == deepest ? depth : double.NaN, false, t, t);
            if (onset is not { } o || (seen.Count > 0 && seen[^1].Onset == o)) continue;
            seen.Add((o, t, model.Estimate("FP", o, begins[o.Line])));
        }

        Assert.Equal(31, seen.Count);

        var segments = new List<List<(LineOnset Onset, double Detected, double Estimate)>>();
        foreach (var s in seen)
        {
            if (!s.Onset.HasEarliest || segments.Count == 0) segments.Add([]);
            segments[^1].Add(s);
        }

        Assert.Equal(2, segments.Count);
        var before = new List<double>();
        var after = new List<double>();
        foreach (var segment in segments)
        {
            var floor = segment.Where(s => s.Onset.HasEarliest).Max(s => s.Onset.EarliestMs - begins[s.Onset.Line]);
            foreach (var (onset, detected, estimate) in segment.Skip(1))
            {
                var trueFloor = floor + begins[onset.Line];
                Assert.True(estimate >= trueFloor, $"行 {onset.Line} 估早了 {trueFloor - estimate:F0}ms");
                before.Add(detected - trueFloor);
                after.Add(estimate - trueFloor);
            }
        }

        Assert.True(before.Average() > 250, $"对照：原来平均晚 {before.Average():F0}ms（不然这条测试测不出原来的毛病）");
        Assert.True(after.Average() < 80, $"现在平均还晚 {after.Average():F0}ms");
    }

    private const string ReplayTicks =
        "0,-1,32,23;2755,-1,32,23;3005,-1,32,23;3259,-1,32,23;3555,16,95,24;5922,16,205,16;6681,16,205,16;" +
        "6935,16,32,24;7181,16,205,16;7465,17,89,17;10345,17,202,17;10589,17,202,17;10840,17,202,17;11123,17,60,17;" +
        "11382,18,97,18;13720,18,200,18;14345,-1,32,26;14666,18,200,18;14911,18,200,18;15191,19,61,19;17312,19,203,19;" +
        "18233,19,203,19;18484,19,203,19;18729,19,203,19;18987,20,70,28;21251,20,200,20;22243,20,200,20;" +
        "22488,20,200,20;22735,20,56,20;22985,21,116,21;25477,21,204,21;26002,21,204,21;26243,21,204,21;26502,21,60,21;" +
        "26748,22,72,22;28905,22,202,22;29949,22,202,22;30200,22,202,22;30445,22,55,22;30691,23,84,23;32958,23,205,23;" +
        "33563,23,205,23;33829,23,205,23;34079,23,95,32;34329,24,60,24;35604,24,196,24;37113,24,190,24;37363,24,190,24;" +
        "37609,24,190,24;37872,25,58,33;39618,25,203,25;41123,25,194,25;41373,25,194,25;41464,25,194,25;41710,26,54,26;" +
        "46432,26,207,26;48433,26,207,26;48692,26,207,26;48958,26,54,26;49213,27,49,27;49492,-1,34,26;49751,28,61,28;" +
        "52084,28,200,28;52396,28,200,28;52652,28,200,28;52918,28,151,37;53167,29,58,29;54905,29,191,29;" +
        "55881,29,191,29;56122,29,191,29;56364,29,191,29;56622,30,56,30;59749,30,204,30;60244,30,204,30;" +
        "60485,30,204,30;60752,30,60,30;60999,31,59,31;62719,31,188,31;63716,31,188,31;63957,31,188,31;64199,31,108,40;" +
        "64445,32,62,32;67492,32,205,32;67737,32,205,32;67979,32,205,32;68234,32,60,32;68479,33,60,33;70481,33,195,33;" +
        "71464,33,195,33;71718,33,195,33;71964,33,195,33;72214,34,55,34;75260,34,193,34;75502,34,193,34;" +
        "75748,34,193,34;76010,35,59,35;76256,35,86,35;76502,35,146,35;76744,35,165,35;76990,36,53,36;79932,36,185,36;" +
        "301484,-1,32,44;301746,-1,32,44;302017,-1,33,37;302267,37,60,37;304564,37,203,37;305339,37,203,37;" +
        "305568,37,203,37;305848,37,59,37;306131,38,59,38;307389,38,208,38;309098,38,194,38;309369,38,194,38;" +
        "309623,38,70,47;309877,39,108,47;311395,39,215,39;313104,39,191,39;313345,39,191,39;313583,39,54,39;" +
        "313828,40,70,48;316095,40,200,40;316829,40,200,40;317079,40,200,40;317326,40,58,40;317592,41,95,49;" +
        "319118,41,203,41;320626,41,203,41;320872,41,203,41;321131,41,60,41;321381,42,108,50;323840,42,198,42;" +
        "324569,42,198,42;324810,42,198,42;325057,42,56,42;325302,43,95,51;329815,43,207,43;332287,43,207,43;" +
        "332583,43,207,43;332842,43,55,43;333091,44,95,52;335563,44,200,44;335811,44,200,44;336063,44,202,44;" +
        "336309,45,136,53;338397,45,194,45;339381,45,194,45;339627,45,194,45;339881,45,59,45;340127,46,108,54;" +
        "342407,46,192,46;342690,46,195,46;342936,46,195,46";

    private const string ReplayBegins =
        "15775,19610,23431,27023,30963,34744,38468,45706,49718,53690,57638,61081,65137,68982,72871,73815,92494,96325," +
        "100218,104058,107985,111729,115617,119428,123097,126875,130670,137876,138593,141968,145556,149838,153244," +
        "157347,161139,164925,165935,184549,188373,192179,196029,199837,203657,207549,215269,218638,222401,230053," +
        "234141,237942,241690,245689,249213,261001,268672,276380,280193,281104";
}
