namespace LyricGloss.Core.Rendering;

/// <summary>
/// 副歌的霓虹灯管 —— 用户在 Design 画布「歌词条 · 副歌红光跟着鼓点闪」第三版上选定的「B 鼓点涌亮」（2026-12-05）。
///
/// <para>
/// 取代原来的「B 灯丝」（2026-09-22）。那一版是在白字底下垫一圈红光，按固定曲线点亮 / 熄灭。用户要的是
/// 「跟着鼓点来」，看了前两版演示之后的原话：「把文字想象成霓虹灯管，背后是漫反射的管线光。这个文字不发光的时候
/// 就是非高潮的时候的样子，发光就像灯管那样，而不是就像盖上去一层东西一样」。所以现在**字本身就是灯管**：
/// 字的颜色从平时的字色变成灯管色，光从笔画往外发，后面的底板上有一圈漫开的反光。
/// </para>
///
/// <para>三个量，全部 0–1：</para>
/// <list type="bullet">
///   <item><b>on</b>：灯管通着没有。副歌第一句出来时通电 —— 闪两下再亮稳（<see cref="IgniteAt"/>，290ms）；
///         回到主歌时带着余温熄掉（<see cref="AfterglowAt"/>，(1 − u)²，700ms）。</item>
///   <item><b>L</b>：灯管此刻多亮。平时 <see cref="TubeRest"/>，每下底鼓涌到 1（50ms 起、320ms 时间常数落）。</item>
///   <item><b>W</b>：墙上的漫光多亮。平时 <see cref="WallRest"/>，底鼓上涌到 1（80ms 起、450ms 落，比管子迟钝）。</item>
/// </list>
/// <para>
/// 字的颜色 = mix(平时的字色, 灯管色(L), on)；灯管光的不透明度 = on × L；墙上漫光 = on × W。
/// 每个式子、每个数都逐位照抄画布上的 JS（<c>ChorusNeonTests</c> 逐点比）。想改观感先改画布给用户看。
/// </para>
/// </summary>
public static class ChorusNeon
{
    // ==================== on：通电 / 熄灭 ====================

    /// <summary>
    /// 灯管通电：副歌第一句出来时闪两下再亮稳。(毫秒, on)，关键帧之间余弦缓动（画布上的 <c>IGNITE</c>）。
    /// </summary>
    private static readonly (double Ms, double Value)[] IgniteFrames =
        [(0, 0), (45, 0.7), (90, 0.1), (150, 0.85), (200, 0.3), (290, 1)];

    /// <summary>通电要多久：最后一个关键帧。</summary>
    public const double IgniteMs = 290;

    /// <summary>回到主歌时余温熄完要多久（画布 <c>onAt</c> 里的 700）。</summary>
    public const double AfterglowMs = 700;

    /// <summary>通电的关键帧（只读副本）。测试用。</summary>
    public static IReadOnlyList<(double Ms, double Value)> Ignite => IgniteFrames;

    /// <summary>
    /// 画布上的 <c>keyed</c>：关键帧之间余弦缓动 (1 − cos πu) / 2，没有台阶；过了最后一帧停在最后那个值。
    /// 余弦缓动正好是 WPF 的 <c>SineEase{EaseInOut}</c>，不过这里不用 WPF 的动画 —— 见 <c>ChorusGlowLayer</c>。
    /// </summary>
    public static double Keyed(double ms, IReadOnlyList<(double Ms, double Value)> frames)
    {
        if (frames.Count == 0) return 0;
        if (!(ms > 0)) return frames[0].Value;   // NaN 也落在这里

        for (var i = 1; i < frames.Count; i++)
        {
            if (ms < frames[i].Ms)
            {
                var (t0, v0) = frames[i - 1];
                var (t1, v1) = frames[i];
                var u = (ms - t0) / (t1 - t0);
                return v0 + ((v1 - v0) * (1 - Math.Cos(Math.PI * u)) / 2);
            }
        }

        return frames[^1].Value;
    }

    /// <summary>
    /// 通电走到 <paramref name="ms"/> 时 on 是多少。<paramref name="from"/> 是开始通电那一刻的 on：
    /// 从 0 起（主歌 → 副歌）就是画布那条曲线本身；余温还没熄完又回到副歌时从此刻的亮度起、
    /// 按同样的形状闪着走到 1（from + (1 − from) × 曲线），不会先跳回 0。
    /// </summary>
    public static double IgniteAt(double ms, double from)
    {
        var start = Unit(from);
        if (!(ms > 0)) return start;   // 没开始（NaN 也算）：与 Keyed 一致，停在起点
        if (ms >= IgniteMs) return 1;
        return start + ((1 - start) * Keyed(ms, IgniteFrames));
    }

    /// <summary>
    /// 余温走到 <paramref name="ms"/> 时 on 是多少：from × (1 − u)²，u = ms / 700（画布 <c>onAt</c> 主歌那一支）。
    /// </summary>
    public static double AfterglowAt(double ms, double from)
    {
        var start = Unit(from);
        if (!(ms > 0)) return start;
        var u = ms / AfterglowMs;
        return u >= 1 ? 0 : start * (1 - u) * (1 - u);
    }

    // ==================== L / W：底鼓上涌亮 ====================

    /// <summary>灯管平时的亮度（没有底鼓时）。</summary>
    public const double TubeRest = 0.72;

    /// <summary>一下底鼓让灯管涌上去多快（毫秒，easeOutQuad）。</summary>
    public const double TubeAttackMs = 50;

    /// <summary>涌上去之后按多大的时间常数落回来（毫秒）。</summary>
    public const double TubeDecayMs = 320;

    /// <summary>墙上漫光平时的亮度。</summary>
    public const double WallRest = 0.5;

    /// <summary>墙上漫光涌上去多快（比管子慢）。</summary>
    public const double WallAttackMs = 80;

    /// <summary>墙上漫光落回来的时间常数（比管子拖得长）。</summary>
    public const double WallDecayMs = 450;

    /// <summary>
    /// 一下底鼓过了多久就不再算数（毫秒）。墙上那一路落得最慢：80 + 450 × ln 250 ≈ 2565ms 时
    /// 它对 W 的贡献只剩 0.5 × 0.004 = 0.002，乘到不透明度上不到半个色阶。过了这一刻就不再为它要帧。
    /// </summary>
    public const double KickLifeMs = 2600;

    /// <summary>
    /// 画布上的 <c>swell</c>：一下底鼓过了 <paramref name="ageMs"/> 之后还剩多少（0–1）。
    /// 先用 easeOutQuad 涌上去，再按指数落回来。没到起音（负数）、NaN 一律 0。
    /// </summary>
    public static double Swell(double ageMs, double attackMs, double tauMs)
    {
        if (!(ageMs >= 0)) return 0;
        if (ageMs < attackMs)
        {
            var u = ageMs / attackMs;
            return 1 - ((1 - u) * (1 - u));
        }

        return tauMs > 0 ? Math.Exp(-(ageMs - attackMs) / tauMs) : 0;
    }

    /// <summary>
    /// 画布上的 <c>tubeAt('surge')</c>：此刻灯管多亮（L）、墙上多亮（W）。几下挨着时各取最大，不叠加 ——
    /// 叠加的话一串快鼓会越涌越亮、压不住。
    /// </summary>
    /// <param name="kicks">最近的底鼓：年龄（秒，按起音时刻算）与强度（0–1）。</param>
    /// <param name="intensity">
    /// 跟鼓点动多少（画布上的 intensity）：1 = 平时 0.72 / 0.5、底鼓上涌到 1；0 = 只亮着不颤（L = W = 1）。
    /// 程序里只用这两档：系统关了「动画效果」时 0，否则 1。
    /// </param>
    public static (double L, double W) Surge(IReadOnlyList<KickPulse> kicks, double intensity)
    {
        double up = 0, wallUp = 0;
        for (var i = 0; i < kicks.Count; i++)
        {
            var s = Unit(kicks[i].Strength);
            var ageMs = kicks[i].Age * 1000;
            up = Math.Max(up, s * Swell(ageMs, TubeAttackMs, TubeDecayMs));
            wallUp = Math.Max(wallUp, s * Swell(ageMs, WallAttackMs, WallDecayMs));
        }

        var k = Unit(intensity);
        var l = TubeRest + ((1 - TubeRest) * up);
        var w = WallRest + ((1 - WallRest) * wallUp);
        return (Unit(1 - (k * (1 - l))), Unit(1 - (k * (1 - w))));
    }

    // ==================== 颜色 ====================

    /// <summary>
    /// 原文灯管本身的颜色（画布 <c>tubeRgb</c>）：亮时近乎粉白，暗下去时偏深红 —— 字本身就是光源。
    /// </summary>
    /// <param name="dark">
    /// 深色配色（画布只画了这一种）。浅色配色上粉白的灯管等于白字写在浅底上，读不清：
    /// 改成从深红到亮红，不往白里走（<see cref="LightTube"/>）。浅色那一套**没有设计稿**，是实现时定的，要人看。
    /// </param>
    public static Rgb TubeRgb(double l, bool dark = true) =>
        dark ? Mix(DarkTubeFrom, DarkTubeTo, l) : Mix(LightTubeFrom, LightTubeTo, l);

    /// <summary>译文灯管的颜色（画布 <c>tTubeRgb</c>）：比原文暗一档、灰一点。</summary>
    public static Rgb TranslationTubeRgb(double l, bool dark = true) =>
        dark ? Mix(DarkTranslationFrom, DarkTranslationTo, l) : Mix(LightTranslationFrom, LightTranslationTo, l);

    private static readonly Rgb DarkTubeFrom = new(208, 86, 84);
    private static readonly Rgb DarkTubeTo = new(255, 228, 224);
    private static readonly Rgb DarkTranslationFrom = new(170, 92, 92);
    private static readonly Rgb DarkTranslationTo = new(242, 204, 200);

    /// <summary>
    /// 浅色配色的灯管：L = 0 时 #BE3432、L = 1 时 #E84846。最亮那一头对浅底（L ≈ 0.82）的对比度约 3.2:1，
    /// 平时（L 0.72）约 3.4:1 —— 低于正文的 4.5，但它是 17–20px 的粗字、而且只在副歌里，可以接受。
    /// </summary>
    internal static readonly (Rgb From, Rgb To) LightTube = (new Rgb(190, 52, 50), new Rgb(232, 72, 70));

    private static readonly Rgb LightTubeFrom = LightTube.From;
    private static readonly Rgb LightTubeTo = LightTube.To;
    private static readonly Rgb LightTranslationFrom = new(168, 58, 56);
    private static readonly Rgb LightTranslationTo = new(214, 82, 78);

    /// <summary>
    /// 画布上的 <c>fillCss</c>：字此刻的颜色 = 平时的字色与灯管色按 on 混。on = 0 时逐位就是平时的字色。
    /// </summary>
    public static Rgb Fill(Rgb rest, Rgb tube, double on) => Mix(rest, tube, on);

    /// <summary>画布上的 <c>mix</c>：逐通道线性插值，再按 JS 的 <c>Math.round</c>（.5 往上）取整。</summary>
    public static Rgb Mix(Rgb a, Rgb b, double t)
    {
        var u = Unit(t);
        return new Rgb(Channel(a.R, b.R, u), Channel(a.G, b.G, u), Channel(a.B, b.B, u));

        // JS 的 Math.round 是 floor(x + 0.5)；C# 的 Math.Round 默认是银行家舍入，.5 会往偶数走，逐位就对不上了。
        static byte Channel(byte from, byte to, double u) =>
            (byte)Math.Clamp(Math.Floor(from + ((to - from) * u) + 0.5), 0, 255);
    }

    // ==================== 逐字：先亮一半，唱到全亮 ====================
    //
    // Design 画布「歌词条 · 副歌灯管跟着逐字走」，选定的「B 先亮一半，唱到全亮」：
    // 副歌一到整句照样通电（闪两下再亮稳），但还没唱到的字压暗；唱到的字涌到全亮，底鼓照样涌。
    // f 是这个字唱到了多少（0–1，见 LineWordTiming.Fill）。f = 1 时三个式子逐位等于不分字时的那一套 ——
    // 没有逐字时刻的歌（大多数）、唱完的字，样子与原来一样。逐位照抄画布 Dim.dc.html 的 JS。

    /// <summary>还没唱到的字的灯管亮度（画布 <c>0.3 + (t.L − 0.3) · f</c> 里的 0.3）。</summary>
    public const double WordDimL = 0.3;

    /// <summary>还没唱到的字周围灯管光的比例（画布 <c>0.35 + 0.65 · f</c>）。</summary>
    public const double WordTubeFloor = 0.35;

    /// <summary>还没唱到的字墙上漫光的比例（画布 <c>0.4 + 0.6 · f</c>）。</summary>
    public const double WordWallFloor = 0.4;

    /// <summary>
    /// 这个字此刻的灯管亮度 Lj = 0.3 + (L − 0.3) · f。f = 1 时直接给 L：0.3 + (L − 0.3) 在浮点里可能差最后一位，
    /// 「唱完的字与不分字时逐位相同」就不成立了。
    /// </summary>
    public static double WordL(double l, double f)
    {
        var u = Unit(f);
        return u >= 1 ? l : WordDimL + ((l - WordDimL) * u);
    }

    /// <summary>这个字的颜色：mix(平时的字色, 灯管色(Lj), on)。</summary>
    public static Rgb WordFill(Rgb rest, double l, double on, double f, bool dark = true) =>
        Fill(rest, TubeRgb(WordL(l, f), dark), on);

    /// <summary>
    /// 这个字周围灯管光的强度，**相对整句不分字时的 on × L**（贴图的 Opacity 已经是 on × L，这里给遮罩用）：
    /// 画布上是 on × Lj × (0.35 + 0.65 f)，除以 on × L。f = 1 时是 1。
    /// </summary>
    public static double WordTubeMask(double l, double f)
    {
        if (!(l > 0)) return 0;
        var u = Unit(f);
        if (u >= 1) return 1;
        return Unit(WordL(l, u) * (WordTubeFloor + ((1 - WordTubeFloor) * u)) / l);
    }

    /// <summary>这个字墙上漫光的强度，相对 on × W：0.4 + 0.6 f。f = 1 时正好是 1。</summary>
    public static double WordWallMask(double f)
    {
        var u = Unit(f);
        return u >= 1 ? 1 : WordWallFloor + ((1 - WordWallFloor) * u);
    }

    // ==================== 光：从笔画往外发 + 墙上的漫光 ====================

    /// <summary>光的主色 #F0504F（与原来那圈红光同一个红；与「≈」的朱红 #C8402C 是两件事）。</summary>
    public const uint Red = 0xF0504F;

    /// <summary>
    /// 原文灯管贴着笔画的那两层（画布 <c>tubeShadow</c> 的前两项）：1px 热芯近乎白、3px 管壁的粉红。
    /// 与外面那三层拆成两张图，只为了算得快：这两层 σ 只有 0.5 / 1.5 DIP，必须按原分辨率算；
    /// 外面三层 σ 3.5–13，按原分辨率算是白白多出好几倍的活。CSS 里先列的在上面，所以这一张贴在上面。
    /// </summary>
    public static readonly GlowLayer[] OriginalTubeNear =
    [
        new(1, 0.9, 0xFFF4F2),
        new(3, 1.0, 0xFF8C86),
    ];

    /// <summary>原文灯管周围的光（<c>tubeShadow</c> 后三项）：7 / 14 / 26px。</summary>
    public static readonly GlowLayer[] OriginalTubeFar =
    [
        new(7, 0.95, 0xFF5A54),
        new(14, 0.8, Red),
        new(26, 0.5, Red),
    ];

    /// <summary>
    /// 原文后面墙上的漫光（<c>wallShadow</c>）：字形糊得很开、略往下落（3px / 6px）。
    /// 3σ 要往外扩 120 DIP，比歌词条还高 —— 光层按卡片圆角裁，落在整块底板上，这正是「墙」。
    /// </summary>
    public static readonly GlowLayer[] OriginalWall =
    [
        new(40, 0.5, Red, 3),
        new(80, 0.28, Red, 6),
    ];

    /// <summary>译文灯管贴着笔画的两层（<c>tTubeShadow</c> 前两项）。</summary>
    public static readonly GlowLayer[] TranslationTubeNear =
    [
        new(1, 0.7, 0xFFEBE8),
        new(3, 0.8, 0xFF7872),
    ];

    /// <summary>译文灯管周围的光（<c>tTubeShadow</c> 第三项）。</summary>
    public static readonly GlowLayer[] TranslationTubeFar =
    [
        new(8, 0.55, Red),
    ];

    /// <summary>译文后面墙上的漫光（<c>tWallShadow</c>）。</summary>
    public static readonly GlowLayer[] TranslationWall =
    [
        new(24, 0.3, Red, 2),
    ];

    private static double Unit(double x) => double.IsFinite(x) ? Math.Clamp(x, 0, 1) : 0;
}
