namespace LyricGloss.Core.Rendering;

/// <summary>E1「流动封面」里的一份模糊封面：多大、中心在哪、绕不绕圈、转多快、多透明。</summary>
/// <param name="Scale">边长 = 卡片宽 × 它。</param>
/// <param name="CenterX">中心横坐标（占卡片宽的比例）。</param>
/// <param name="CenterY">中心纵坐标（占卡片高的比例）。</param>
/// <param name="Orbit">绕圈半径（占卡片宽的比例；纵向再 ×高 ×1.4）。0 = 原地转。</param>
/// <param name="SpinPerSecond">自转，圈 / 秒。负数反转。</param>
/// <param name="OrbitSeconds">绕一圈多少秒。</param>
/// <param name="Alpha">不透明度。</param>
public readonly record struct FlowCopy(
    double Scale, double CenterX, double CenterY, double Orbit, double SpinPerSecond, double OrbitSeconds, double Alpha);

/// <summary>一下底鼓：起音到现在过了多久（秒）、多强（0–1）。</summary>
public readonly record struct KickPulse(double Age, double Strength);

/// <summary>
/// 纯音乐动效（歌词条歌词栏空着、在放歌时）的全部运动参数：E1 流动封面、E2 封面脉动、C1 节拍火星。
///
/// **每个数都逐位照抄设计画布「纯音乐动效演出」里 Bar.dc.html 的 JS**（选定「E1 + E2 + C1」，后来把 E2 换成了「Q2 往下踩」，只跟底鼓）。
///
/// 调研结论落在这几个数上（报告不在仓库里，要紧的放在这里）：
/// <list type="bullet">
///   <item>流动封面的思路与 Apple Music 网页版歌词背景那一类相同：几份模糊封面叠着，大的原地转、小的绕圈走，**不随音频动**；
///         这里只让低频调亮度与转速 ±8%。</item>
///   <item>AMLL / projectM 都用「此刻 ÷ 最近几秒均值」的相对量：任何响度的歌都在 1 附近摆，
///         不用按歌调参数。<see cref="BassMeanSeconds"/> 就是那几秒。</item>
///   <item>Apple 与 Spotify 的动态封面规范都禁止频闪 —— 所以没有任何整面的闪光，
///         最亮的一下是封面身后那圈光在底鼓上闪到 0.48 与一圈细线。</item>
/// </list>
/// </summary>
public static class InstrumentalMotion
{
    /// <summary>E1 的四份封面，从大到小画（先画的在底下）。</summary>
    public static readonly FlowCopy[] Copies =
    [
        new(1.25, 0.5, 0.5, 0, 1 / 48.0, 1, 0.55),
        new(0.8, 0.3, 0.5, 0, -1 / 34.0, 1, 0.5),
        new(0.5, 0.62, 0.5, 0.2, 1 / 26.0, 29, 0.45),
        new(0.25, 0.82, 0.5, 0.14, -1 / 18.0, 23, 0.45),
    ];

    /// <summary>整套动效进出场的时间常数（秒）。有词歌的第一句一出现，约 0.25 秒内退场。</summary>
    public const double FadeSeconds = 0.12;

    /// <summary>暂停 / 继续时收起、展开的时间常数（秒）。</summary>
    public const double DimSeconds = 0.2;

    /// <summary>低频相对量的分母：最近这么久的均值（秒）。</summary>
    public const double BassMeanSeconds = 4;

    /// <summary>低频相对量本身的平滑（秒）。</summary>
    public const double BassRelSeconds = 0.12;

    /// <summary>
    /// E2「往下踩」：底鼓那一帧封面直接缩到最小，停这么久（秒）…
    /// 第一轮画板上的几种（放大 8%、弹簧、往上蹦、跟低音、闪光）反馈是「太 Q 弹了没有动感」，
    /// 第二轮全改成「一下顶满、停 30ms、利落收回、不过头」，挑了往下踩。
    /// </summary>
    public const double PunchHoldSeconds = 0.03;

    /// <summary>…再按这个时间常数（秒）回到原大小，不过头、不回弹。</summary>
    public const double PunchSeconds = 0.09;

    /// <summary>最多缩多少（0.08 = 缩到 92%）。</summary>
    public const double PunchDepth = 0.08;

    /// <summary>过了这么久（秒）的一下已经小到 e^-6 以下，丢掉。</summary>
    public const double PunchLifeSeconds = 0.6;

    /// <summary>封面身后那圈光的半径（相对封面边长）。</summary>
    public const double HaloRadius = 1.05;

    /// <summary>E2 那圈细线走完要多久（秒）。</summary>
    public const double RingSeconds = 0.8;

    /// <summary>
    /// 两圈细线之间至少隔多久（秒）。画布上是「每小节第一拍」（合成音乐知道小节线）；
    /// 真的音频不知道小节在哪，按「够强的底鼓、且离上一圈至少这么久」近似 —— 100 BPM 时约一小节。
    /// </summary>
    public const double RingMinGapSeconds = 2.0;

    /// <summary>底鼓强到这个程度才荡一圈。</summary>
    public const double RingStrength = 0.7;

    /// <summary>E1 第 <paramref name="index"/> 份封面此刻的中心、边长、转角（度）。</summary>
    /// <param name="t">流动的钟（秒）：只在放歌、且系统没关动画时走。</param>
    public static (double X, double Y, double Size, double AngleDegrees) Place(int index, double t, double width, double height)
    {
        var c = Copies[index];
        var ox = 0.0;
        var oy = 0.0;
        if (c.Orbit > 0)
        {
            var phase = (2 * Math.PI * t / c.OrbitSeconds) + index;
            ox = c.Orbit * width * Math.Cos(phase);
            oy = c.Orbit * height * 1.4 * Math.Sin(phase);
        }

        return ((c.CenterX * width) + ox, (c.CenterY * height) + oy, c.Scale * width, 360 * c.SpinPerSecond * t);
    }

    /// <summary>E1 一份封面的不透明度。暂停时不撤掉，压到 55% 定住。</summary>
    public static double CopyAlpha(int index, double fade, double dim) =>
        Copies[index].Alpha * fade * (0.55 + (0.45 * dim));

    /// <summary>
    /// 盖在四份封面上的那层压暗（颜色是卡片渐变的终点色）：字要站得住。
    /// 低频上来时少压一点，最多 ±8%；系统关了动画时不跟着动。
    /// </summary>
    public static double VeilAlpha(double bassRel, double fade, bool reduced)
    {
        var rel = Math.Clamp(Finite(bassRel), 0, 2);
        var extra = reduced ? 0 : 0.08 * (rel - 1);
        return Math.Clamp((0.46 - extra) * fade, 0, 1);
    }

    /// <summary>E2：一下底鼓此刻还剩多少（0–1）：停 <see cref="PunchHoldSeconds"/>，再按 <see cref="PunchSeconds"/> 收掉。</summary>
    public static double Punch(double age, double strength)
    {
        var a = Math.Max(0, Finite(age));
        return Unit(strength) * (a < PunchHoldSeconds ? 1 : Math.Exp(-(a - PunchHoldSeconds) / PunchSeconds));
    }

    /// <summary>几下挨着时取最大，不叠加 —— 叠加的话一串快鼓会越踩越深。</summary>
    public static double Punch(IReadOnlyList<KickPulse> kicks)
    {
        var e = 0.0;
        for (var i = 0; i < kicks.Count; i++) e = Math.Max(e, Punch(kicks[i].Age, kicks[i].Strength));
        return e;
    }

    /// <summary>E2：封面此刻的缩放（底鼓上往下踩，最小 92%；没有底鼓时纹丝不动）。</summary>
    public static double CoverScale(double punch, double dim, double pulse) =>
        1 - (PunchDepth * Unit(punch) * dim * pulse);

    /// <summary>E2：封面身后那圈光的不透明度。平时一层很淡的底，只在底鼓上闪 —— 不再跟着低频起落。</summary>
    public static double HaloAlpha(double punch, double dim, double pulse) =>
        Math.Min(1, (0.08 + (0.4 * Unit(punch))) * dim * pulse);

    /// <summary>E2 那圈细线走到 <paramref name="u"/>（0–1）时向外扩了多少、多透明。</summary>
    public static (double Grow, double Alpha) Ring(double u)
    {
        var p = Math.Clamp(Finite(u), 0, 1);
        return (3 + (16 * (1 - Math.Pow(1 - p, 3))), 0.45 * Math.Pow(1 - p, 2));
    }

    /// <summary>按时间常数往目标走一步（一阶平滑）。</summary>
    public static double Approach(double current, double target, double seconds, double timeConstant) =>
        timeConstant <= 0 ? target : current + ((target - current) * (1 - Math.Exp(-seconds / timeConstant)));

    private static double Finite(double x) => double.IsFinite(x) ? x : 0;

    private static double Unit(double x) => Math.Clamp(Finite(x), 0, 1);
}

/// <summary>
/// 低频的相对量：此刻 ÷ 最近 <see cref="InstrumentalMotion.BassMeanSeconds"/> 秒的均值。
/// 暂停时均值不动（静音不该把分母拉到零、恢复播放那一下被放大成一记重拳），相对量归零。
/// </summary>
public sealed class RelativeLevel
{
    private double _mean = 0.25;

    public double Value { get; private set; } = 1;

    public void Update(double level, double seconds, bool playing)
    {
        var x = double.IsFinite(level) ? Math.Max(0, level) : 0;
        if (playing) _mean = InstrumentalMotion.Approach(_mean, x, seconds, InstrumentalMotion.BassMeanSeconds);
        var target = playing ? x / (_mean + 0.05) : 0;
        Value = InstrumentalMotion.Approach(Value, target, seconds, InstrumentalMotion.BassRelSeconds);
    }

    public void Reset()
    {
        _mean = 0.25;
        Value = 1;
    }
}
