namespace LyricGloss.Core.Rendering;

/// <summary>
/// 一行字上「每个字唱到了多少」的横向分布，折成横向渐变的色标（副歌灯管跟着逐字走，见 <see cref="ChorusNeon.WordL"/>）。
///
/// 一行里每个字是一个盒子 [X0, X1] 带一个值；相邻两个字以它们之间的中点为界，第一个字往左、最后一个字往右一直延伸
/// （渐变画刷的 Pad 正好就是这个样子）。字的颜色用硬边（<c>half</c> = 0，一个字一个颜色，画布上就是这样）；
/// 光的遮罩用柔边：把这个阶梯函数用宽 2·half 的方框平均一遍（结果是分段线性的，色标落在每个分界 ± half 上，
/// 每个色标的值是精确的平均值）。光本来就是模糊过的，遮罩一刀切下去的话，唱过的字那圈光会在分界上被齐齐切断。
///
/// 纯函数、不分配（输出写进调用方给的列表），每帧调。
/// </summary>
public static class WordFillProfile
{
    /// <param name="boxes">一行里的字，按 X0 从左到右排好。</param>
    /// <param name="half">柔边半宽（DIP）；0 或负数 = 硬边（每个分界上两个同位置的色标）。</param>
    /// <param name="output">(x, 值)，按 x 不减；同一个 x 上两个点 = 那里是硬边（先左后右）。</param>
    public static void Build(ReadOnlySpan<(double X0, double X1, double V)> boxes, double half, List<(double X, double V)> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        output.Clear();
        if (boxes.Length == 0) return;

        if (boxes.Length == 1)
        {
            output.Add((boxes[0].X0, boxes[0].V));
            return;
        }

        // 分界：相邻两个字之间的中点，保证不减（字盒偶尔重叠，比如带修饰符的字形）。
        Span<double> bounds = boxes.Length <= 256 ? stackalloc double[boxes.Length] : new double[boxes.Length];
        bounds[0] = double.NegativeInfinity;
        for (var k = 1; k < boxes.Length; k++)
        {
            var b = (boxes[k - 1].X1 + boxes[k].X0) / 2;
            bounds[k] = k > 1 && b < bounds[k - 1] ? bounds[k - 1] : b;
        }

        if (!(half > 0) || !double.IsFinite(half))
        {
            for (var k = 1; k < boxes.Length; k++)
            {
                output.Add((bounds[k], boxes[k - 1].V));
                output.Add((bounds[k], boxes[k].V));
            }

            return;
        }

        // 柔边：每个分界 ± half 是折点。按 x 排好之后逐个精确求方框平均。
        var start = output.Count;
        for (var k = 1; k < boxes.Length; k++)
        {
            output.Add((bounds[k] - half, 0));
            output.Add((bounds[k] + half, 0));
        }

        output.Sort(start, output.Count - start, XComparer.Instance);
        for (var i = start; i < output.Count; i++)
        {
            output[i] = (output[i].X, Average(boxes, bounds, output[i].X - half, output[i].X + half));
        }

        // 同一个 x 上的重复点（两个分界正好相距 2·half）是同一个值，去掉一个。
        for (var i = output.Count - 1; i > start; i--)
        {
            if (output[i].X == output[i - 1].X) output.RemoveAt(i);
        }
    }

    /// <summary>阶梯函数在 [lo, hi] 上的平均。</summary>
    private static double Average(ReadOnlySpan<(double X0, double X1, double V)> boxes, ReadOnlySpan<double> bounds, double lo, double hi)
    {
        var sum = 0.0;
        for (var k = 0; k < boxes.Length; k++)
        {
            var segLo = bounds[k];
            var segHi = k + 1 < boxes.Length ? bounds[k + 1] : double.PositiveInfinity;
            var overlap = Math.Min(hi, segHi) - Math.Max(lo, segLo);
            if (overlap > 0) sum += overlap * boxes[k].V;
        }

        return sum / (hi - lo);
    }

    /// <summary>
    /// 在 <paramref name="x"/> 处取值：折点之间线性插值，两端之外取端点的值。硬边上 <paramref name="right"/> 决定取右边还是左边。
    /// 一个点都没有时是 1（没有遮罩 = 全亮）。
    /// </summary>
    public static double Evaluate(IReadOnlyList<(double X, double V)> points, double x, bool right = true)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (points.Count == 0) return 1;
        if (x < points[0].X || (!right && x == points[0].X)) return points[0].V;
        if (x > points[^1].X || (right && x == points[^1].X)) return points[^1].V;

        if (right)
        {
            // 最后一个 X <= x 的点（硬边上取后一个 = 右边的值）。
            var i = points.Count - 1;
            while (points[i].X > x) i--;
            if (i == points.Count - 1) return points[i].V;
            return Lerp(points[i], points[i + 1], x);
        }

        // 第一个 X >= x 的点（硬边上取前一个 = 左边的值）。
        var j = 0;
        while (points[j].X < x) j++;
        if (points[j].X == x || j == 0) return points[j].V;
        return Lerp(points[j - 1], points[j], x);
    }

    /// <summary>
    /// 在 x0、x0 + step、x0 + 2·step … 处依次取值，写进 <paramref name="output"/>（一个位置一个）。逐位等于对每个位置调
    /// <see cref="Evaluate"/>（硬边取右边），但一趟扫过去：折行的副歌，光的遮罩每帧按像素列整行取一遍（见 ChorusGlowLayer）。
    /// </summary>
    /// <param name="step">必须为正。</param>
    public static void Sample(IReadOnlyList<(double X, double V)> points, double x0, double step, Span<double> output)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (!(step > 0)) throw new ArgumentOutOfRangeException(nameof(step));
        if (points.Count == 0)
        {
            output.Fill(1);
            return;
        }

        // j = 第一个 X > x 的点（之前那个就是最后一个 X <= x 的点）。x 只增不减，所以 j 只往前走。
        var j = 0;
        for (var i = 0; i < output.Length; i++)
        {
            var x = x0 + (i * step);
            while (j < points.Count && points[j].X <= x) j++;
            output[i] = j == 0 ? points[0].V
                : j == points.Count ? points[^1].V
                : Lerp(points[j - 1], points[j], x);
        }
    }

    /// <summary>
    /// 两个分布逐点相乘（字在滚时那一行两端的渐隐 × 逐字的遮罩）。折点取两边的并集，硬边保留成两个点；
    /// 折点之间按线性近似（两段线性相乘本是二次的，误差在一两个色阶以内）。
    /// </summary>
    public static void Multiply(
        IReadOnlyList<(double X, double V)> a, IReadOnlyList<(double X, double V)> b, List<(double X, double V)> output)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        ArgumentNullException.ThrowIfNull(output);
        output.Clear();

        int i = 0, j = 0;
        var last = double.NaN;
        while (i < a.Count || j < b.Count)
        {
            var x = j >= b.Count || (i < a.Count && a[i].X <= b[j].X) ? a[i].X : b[j].X;
            while (i < a.Count && a[i].X == x) i++;
            while (j < b.Count && b[j].X == x) j++;
            if (x == last) continue;
            last = x;

            var left = Evaluate(a, x, right: false) * Evaluate(b, x, right: false);
            var rightValue = Evaluate(a, x) * Evaluate(b, x);
            output.Add((x, left));
            if (Math.Abs(rightValue - left) > 1e-9) output.Add((x, rightValue));
        }
    }

    private static double Lerp((double X, double V) a, (double X, double V) b, double x) =>
        b.X <= a.X ? b.V : a.V + ((b.V - a.V) * (x - a.X) / (b.X - a.X));

    private sealed class XComparer : IComparer<(double X, double V)>
    {
        public static readonly XComparer Instance = new();

        public int Compare((double X, double V) a, (double X, double V) b) => a.X.CompareTo(b.X);
    }
}
