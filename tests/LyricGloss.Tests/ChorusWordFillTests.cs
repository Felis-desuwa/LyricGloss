using LyricGloss.Core.Rendering;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 副歌灯管跟着逐字走（「B 先亮一半，唱到全亮」）的两样纯函数：每个字的颜色 / 光的比例（<see cref="ChorusNeon"/> 里的 Word*），
/// 以及一行上「每个字唱到了多少」折成渐变色标（<see cref="WordFillProfile"/>）。
///
/// 最要紧的一条：**f = 1 时与不分字时逐位相同**。没有逐字时刻的歌（大多数）、唱完的字，样子必须与原来一模一样 ——
/// 差一个色阶的话，副歌里每唱完一句字都会轻轻跳一下，而且只有盯着看才看得出来。
/// </summary>
public class ChorusWordFillTests
{
    private static readonly Rgb White = new(255, 255, 255);

    [Fact]
    public void 唱完的字与不分字时逐位相同()
    {
        foreach (var dark in new[] { true, false })
        {
            for (var l = 0.72; l <= 1.0001; l += 0.01)
            {
                Assert.Equal(l, ChorusNeon.WordL(l, 1));
                Assert.Equal(1, ChorusNeon.WordTubeMask(l, 1));
                for (var on = 0.0; on <= 1.0001; on += 0.05)
                {
                    Assert.Equal(ChorusNeon.Fill(White, ChorusNeon.TubeRgb(l, dark), on), ChorusNeon.WordFill(White, l, on, 1, dark));
                }
            }
        }

        Assert.Equal(1, ChorusNeon.WordWallMask(1));
        Assert.Equal(1, ChorusNeon.WordWallMask(7));   // 越界夹住
    }

    /// <summary>还没唱到的字：灯管亮度 0.3、周围的灯管光 0.35 × 0.3 / L、墙上 0.4 —— 逐位照抄画布。</summary>
    [Fact]
    public void 还没唱到的字压暗但不灭()
    {
        Assert.Equal(0.3, ChorusNeon.WordL(0.72, 0), 12);
        Assert.Equal(0.51, ChorusNeon.WordL(0.72, 0.5), 12);
        Assert.Equal(0.35 * 0.3 / 0.72, ChorusNeon.WordTubeMask(0.72, 0), 12);
        Assert.Equal(0.51 * 0.675 / 0.72, ChorusNeon.WordTubeMask(0.72, 0.5), 12);
        Assert.Equal(0.4, ChorusNeon.WordWallMask(0), 12);
        Assert.Equal(0.7, ChorusNeon.WordWallMask(0.5), 12);
        Assert.Equal(0, ChorusNeon.WordTubeMask(0, 0.5));
        Assert.Equal(0.4, ChorusNeon.WordWallMask(double.NaN), 12);

        // 没通电（on = 0）时字就是平时的颜色，唱没唱到都一样 —— 主歌不会因为有逐字时刻而变色。
        Assert.Equal(White, ChorusNeon.WordFill(White, 0.72, 0, 0));
        Assert.Equal(White, ChorusNeon.WordFill(White, 0.72, 0, 0.6));

        // 唱到的比没唱到的亮（深色灯管色随 L 变亮）。
        var dim = ChorusNeon.WordFill(White, 0.72, 1, 0);
        var lit = ChorusNeon.WordFill(White, 0.72, 1, 1);
        Assert.True(lit.R + lit.G + lit.B > dim.R + dim.G + dim.B + 100, $"{dim} vs {lit}");
    }

    // ==================== WordFillProfile ====================

    private static readonly (double, double, double)[] ThreeWords = [(0, 10, 1), (12, 22, 0.5), (24, 34, 0)];

    /// <summary>字的颜色用硬边：相邻两个字以中点为界，一个字一种颜色；两头之外取端点的值（渐变画刷的 Pad）。</summary>
    [Fact]
    public void 硬边每个字一种颜色分界在两字中间()
    {
        var points = new List<(double X, double V)>();
        WordFillProfile.Build(ThreeWords, 0, points);

        Assert.Equal([(11, 1), (11, 0.5), (23, 0.5), (23, 0)], points);
        Assert.Equal(1, WordFillProfile.Evaluate(points, -50));
        Assert.Equal(1, WordFillProfile.Evaluate(points, 10.9));
        Assert.Equal(0.5, WordFillProfile.Evaluate(points, 11));
        Assert.Equal(1, WordFillProfile.Evaluate(points, 11, right: false));
        Assert.Equal(0.5, WordFillProfile.Evaluate(points, 17));
        Assert.Equal(0, WordFillProfile.Evaluate(points, 500));
    }

    /// <summary>
    /// 光的遮罩用柔边：阶梯函数按宽 2·half 的方框平均一遍。色标落在分界 ± half 上，值是精确的平均；
    /// 分界上正好是两边的平均。光本来就是糊的，一刀切下去的话唱过的字那圈光会在分界上被齐齐切断。
    /// </summary>
    [Fact]
    public void 柔边按方框平均分界上是两边的平均()
    {
        var points = new List<(double X, double V)>();
        WordFillProfile.Build(ThreeWords, 2, points);

        Assert.Equal([(9, 1), (13, 0.5), (21, 0.5), (25, 0)], points);
        Assert.Equal(0.75, WordFillProfile.Evaluate(points, 11), 12);
        Assert.Equal(0.25, WordFillProfile.Evaluate(points, 23), 12);
        Assert.Equal(1, WordFillProfile.Evaluate(points, 0));
        Assert.Equal(0, WordFillProfile.Evaluate(points, 40));
    }

    /// <summary>
    /// 柔边比字还宽（墙上那层 half = 20，一个字 10 来个 DIP）：好几个分界的方框叠在一起。色标仍然按 x 不减，
    /// 每一个都是那个位置上精确的方框平均 —— 与逐点暴力积分对拍。
    /// </summary>
    [Fact]
    public void 柔边比字宽时与暴力积分一致()
    {
        (double, double, double)[] boxes = [(0, 8, 1), (9, 17, 1), (18, 26, 0.3), (27, 35, 0), (36, 44, 0)];
        var points = new List<(double X, double V)>();
        WordFillProfile.Build(boxes, 20, points);

        for (var i = 1; i < points.Count; i++) Assert.True(points[i].X > points[i - 1].X);

        double Step(double x)
        {
            for (var k = boxes.Length - 1; k > 0; k--)
            {
                if (x >= (boxes[k - 1].Item2 + boxes[k].Item1) / 2) return boxes[k].Item3;
            }

            return boxes[0].Item3;
        }

        double Brute(double x)
        {
            const int N = 40_000;
            var sum = 0.0;
            for (var i = 0; i < N; i++) sum += Step(x - 20 + (40.0 * (i + 0.5) / N));
            return sum / N;
        }

        // 暴力积分用中点法，方框两头正好落在台阶上时差 1/N 量级：容差 0.002。
        foreach (var (x, v) in points) Assert.InRange(Math.Abs(Brute(x) - v), 0, 0.002);

        // 折点之间分段线性：抽几个中间点也对得上。
        foreach (var x in new[] { -3.0, 5.5, 13.2, 22.0, 30.7, 47.9 }) Assert.InRange(Math.Abs(Brute(x) - WordFillProfile.Evaluate(points, x)), 0, 0.002);
    }

    [Fact]
    public void 只有一个字时是一个点_没有点时全亮()
    {
        var points = new List<(double X, double V)>();
        WordFillProfile.Build([(3, 9, 0.4)], 2, points);
        Assert.Equal([(3, 0.4)], points);
        Assert.Equal(0.4, WordFillProfile.Evaluate(points, 100));

        WordFillProfile.Build([], 2, points);
        Assert.Empty(points);
        Assert.Equal(1, WordFillProfile.Evaluate(points, 5));
    }

    /// <summary>按像素列一趟扫过去取值（折行那句的光遮罩每帧整行取一遍）：逐位等于逐个调 Evaluate，硬边、柔边、端点之外都一样。</summary>
    [Fact]
    public void 一趟扫过去取值与逐个取值逐位相同()
    {
        var hard = new List<(double X, double V)>();
        WordFillProfile.Build(ThreeWords, 0, hard);
        var soft = new List<(double X, double V)>();
        WordFillProfile.Build([(0, 8, 1), (9, 17, 1), (18, 26, 0.3), (27, 35, 0), (36, 44, 0)], 20, soft);
        List<(double X, double V)> single = [(3, 0.4)];

        foreach (var points in new[] { hard, soft, single, new List<(double X, double V)>() })
        {
            foreach (var (x0, step) in new[] { (-30.5, 1.0), (-0.25, 0.5), (11.0, 1.0), (10.9, 0.05) })
            {
                var output = new double[160];
                WordFillProfile.Sample(points, x0, step, output);
                for (var i = 0; i < output.Length; i++)
                {
                    Assert.Equal(WordFillProfile.Evaluate(points, x0 + (i * step)), output[i]);
                }
            }
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => WordFillProfile.Sample(hard, 0, 0, new double[3]));
    }

    /// <summary>
    /// 字在滚（放不下的那一行）时，光的遮罩 = 行边的渐隐 × 逐字的明暗。相乘保留两边的硬边，
    /// 每个折点上逐位等于两边各自取值之积（左右两侧都对）。
    /// </summary>
    [Fact]
    public void 行边渐隐与逐字明暗相乘()
    {
        var words = new List<(double X, double V)>();
        WordFillProfile.Build(ThreeWords, 0, words);
        List<(double X, double V)> lane = [(0, 0), (5, 1), (30, 1), (34, 0)];
        var product = new List<(double X, double V)>();
        WordFillProfile.Multiply(words, lane, product);

        for (var i = 1; i < product.Count; i++) Assert.True(product[i].X >= product[i - 1].X);
        foreach (var x in new[] { -5.0, 0, 2, 5, 8, 11, 15, 23, 29, 30, 32, 34, 40 })
        {
            Assert.Equal(WordFillProfile.Evaluate(words, x) * WordFillProfile.Evaluate(lane, x), WordFillProfile.Evaluate(product, x), 9);
            Assert.Equal(
                WordFillProfile.Evaluate(words, x, right: false) * WordFillProfile.Evaluate(lane, x, right: false),
                WordFillProfile.Evaluate(product, x, right: false), 9);
        }

        // 硬边上留成两个点。
        Assert.Equal(2, product.Count(p => p.X == 11));
    }
}
