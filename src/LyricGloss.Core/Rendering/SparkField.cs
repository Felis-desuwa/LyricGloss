using LyricGloss.Core.Audio;

namespace LyricGloss.Core.Rendering;

/// <summary>一粒火星。坐标与频谱同一个坐标系（歌词条的 Root）。</summary>
public struct Spark
{
    public double X;
    public double Y;
    public double Vx;
    public double Vy;
    public double Life;
    public double Age;
    public double Size;
    public bool White;

    /// <summary>此刻的不透明度（出生 1，死时 0；前快后慢）。</summary>
    public readonly double Alpha => Math.Pow(Math.Max(0, 1 - (Age / Life)), 1.2);
}

/// <summary>
/// C1「节拍火星」：每个鼓点从对应那几根柱子的顶上迸出一小撮，往上飘、渐暗。
/// 底鼓在左、军鼓在中间、镲在右边 —— 与频谱「低频在最左」同一条轴。
///
/// 数字逐位照抄设计画布（见 <see cref="InstrumentalMotion"/>）。纯模拟，不碰 WPF，
/// 画法（方块 + 大一点的垫一圈淡光）在渲染层。
/// </summary>
public sealed class SparkField
{
    /// <summary>同屏上限。超了就挤掉最老的 —— 鼓点密的段落里宁可早死几粒，也不让每帧的方块数失控。</summary>
    public const int Capacity = 260;

    /// <summary>比这个大的粒子在渲染层多垫一圈淡光。</summary>
    public const double GlowSize = 2.4;

    private readonly Spark[] _items = new Spark[Capacity];
    private readonly Random _random;
    private int _start;
    private int _count;

    public SparkField(Random? random = null) => _random = random ?? new Random();

    public int Count => _count;

    /// <summary>第 <paramref name="i"/> 粒（0 = 最老）。</summary>
    public ref readonly Spark this[int i] => ref _items[(_start + i) % Capacity];

    public void Clear()
    {
        _start = 0;
        _count = 0;
    }

    /// <summary>
    /// 一次起音迸出一撮。
    /// </summary>
    /// <param name="laneLeft">频谱那一条的左端。</param>
    /// <param name="laneWidth">那一条有多宽。</param>
    /// <param name="tipY">那一条上横向位置 xn（0–1）处柱子顶端的纵坐标 —— 粒子从柱子顶上出来。</param>
    /// <param name="scale">
    /// 速度倍数：歌词栏越高飘得越快，否则三区档里火星飘不出频谱那一截。
    /// 画布上是 <c>max(0.8, 舞台高 / 97)</c>，97 是 641×134 上那一栏的高度。
    /// </param>
    public void Emit(Onset onset, double laneLeft, double laneWidth, Func<double, double> tipY, double scale)
    {
        ArgumentNullException.ThrowIfNull(tipY);
        if (!(laneWidth > 1) || !double.IsFinite(laneLeft)) return;

        var s = Math.Clamp(onset.Strength, 0, 1);
        double from;
        double to;
        int count;
        switch (onset.Band)
        {
            case OnsetBand.Low:
                from = 0;
                to = 0.28;
                count = (int)Math.Round(12 + (12 * s));
                break;
            case OnsetBand.Mid:
                from = 0.18;
                to = 0.78;
                count = (int)Math.Round(6 + (6 * s));
                break;
            default:
                from = 0.7;
                to = 1;
                count = _random.NextDouble() < 0.5 ? 1 : 0;
                break;
        }

        var lift = onset.Band == OnsetBand.Low ? 1.2 : 1;
        for (var i = 0; i < count; i++)
        {
            var xn = from + (_random.NextDouble() * (to - from));
            var y = tipY(xn);
            if (!double.IsFinite(y)) continue;

            Push(new Spark
            {
                X = laneLeft + (xn * laneWidth),
                Y = y,
                Vx = ((_random.NextDouble() - 0.5) * 18) + 4,
                Vy = -(30 + (_random.NextDouble() * 50)) * lift * scale,
                Life = 0.8 + (_random.NextDouble() * 0.7),
                Age = 0,
                Size = 1.6 + (_random.NextDouble() * 1.6),
                White = _random.NextDouble() < 0.45,
            });
        }
    }

    /// <summary>走一步：往上飘、越飘越慢、老死的出列。按墙钟走 —— 暂停时照样落完。</summary>
    public void Step(double seconds)
    {
        if (!(seconds > 0) || !double.IsFinite(seconds)) return;

        var dragX = Math.Exp(-seconds * 1.1);
        var dragY = Math.Exp(-seconds * 0.9);
        var kept = 0;
        for (var i = 0; i < _count; i++)
        {
            var p = _items[(_start + i) % Capacity];
            p.Age += seconds;
            if (p.Age >= p.Life) continue;

            p.Vx *= dragX;
            p.Vy *= dragY;
            p.Vy -= 4 * seconds;
            p.X += p.Vx * seconds;
            p.Y += p.Vy * seconds;
            _items[(_start + kept) % Capacity] = p;
            kept++;
        }

        _count = kept;
    }

    private void Push(Spark spark)
    {
        if (_count == Capacity)
        {
            _start = (_start + 1) % Capacity;
            _count--;
        }

        _items[(_start + _count) % Capacity] = spark;
        _count++;
    }
}
