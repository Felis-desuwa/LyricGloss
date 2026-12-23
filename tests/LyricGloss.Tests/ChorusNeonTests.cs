using LyricGloss.Core.Rendering;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 副歌霓虹灯管的式子（<see cref="ChorusNeon"/>），逐点对 Design 画布「歌词条 · 副歌红光跟着鼓点闪」第三版
/// 「B 鼓点涌亮」里的 JS（<c>IGNITE</c> / <c>keyed</c> / <c>swell</c> / <c>tubeAt('surge')</c> / <c>tubeRgb</c> /
/// <c>fillCss</c> / <c>tubeShadow</c> / <c>wallShadow</c>）。用户是看着那张画布选的 B，这里错了不报错，
/// 只会让灯管「看着跟演示不一样」：闪的节奏不对、涌得太猛、颜色偏了一档。
///
/// 期望值全部按画布上的式子手算写死，不调实现里的任何辅助函数。
/// </summary>
public class ChorusNeonTests
{
    // ==================== 通电 / 余温 ====================

    /// <summary>画布上的 <c>IGNITE</c>：闪两下再亮稳，290ms。</summary>
    [Fact]
    public void 通电的关键帧与画布逐位相同()
    {
        Assert.Equal(
            [(0.0, 0.0), (45.0, 0.7), (90.0, 0.1), (150.0, 0.85), (200.0, 0.3), (290.0, 1.0)],
            ChorusNeon.Ignite);
        Assert.Equal(290, ChorusNeon.IgniteMs);
        Assert.Equal(700, ChorusNeon.AfterglowMs);
    }

    /// <summary>
    /// 关键帧上正好是那个值，两帧中间按余弦缓动走一半（(1 − cos π/2) / 2 = 0.5）。
    /// 过了最后一帧停在 1；没开始（负数、NaN）是第一帧的 0。
    /// </summary>
    [Theory]
    [InlineData(0, 0)]
    [InlineData(45, 0.7)]
    [InlineData(90, 0.1)]
    [InlineData(150, 0.85)]
    [InlineData(200, 0.3)]
    [InlineData(290, 1)]
    [InlineData(22.5, 0.35)]     // 0 → 0.7 的一半
    [InlineData(67.5, 0.4)]      // 0.7 → 0.1 的一半
    [InlineData(245, 0.65)]      // 0.3 → 1 的一半
    [InlineData(100, 0.15024047358083548)]  // 0.1 → 0.85 那段的 1/6：0.1 + 0.75 × (1 − cos π/6) / 2（线性是 0.225）—— 中点分不出余弦与线性
    [InlineData(55, 0.6298133329356934)]    // 0.7 → 0.1 那段的 10/45：0.7 − 0.6 × (1 − cos 2π/9) / 2（线性是 0.567）
    [InlineData(5000, 1)]
    [InlineData(-10, 0)]
    public void 通电按关键帧余弦缓动(double ms, double expected)
    {
        Assert.Equal(expected, ChorusNeon.Keyed(ms, ChorusNeon.Ignite), 12);
        Assert.Equal(expected, ChorusNeon.IgniteAt(ms, 0), 12);
    }

    [Fact]
    public void 通电时刻是NaN当没开始()
    {
        Assert.Equal(0, ChorusNeon.Keyed(double.NaN, ChorusNeon.Ignite));
        Assert.Equal(0, ChorusNeon.IgniteAt(double.NaN, 0));
    }

    /// <summary>
    /// 一共闪两下：on 的曲线上有两个「先亮后暗」的谷（90ms 的 0.1、200ms 的 0.3），之后单调走到 1 停住。
    /// 用 1ms 一步数出来，不看关键帧表 —— 哪天改成三下或一下，这条会红。
    /// </summary>
    [Fact]
    public void 通电闪两下再亮稳()
    {
        var dips = 0;
        var previous = ChorusNeon.IgniteAt(0, 0);
        var falling = false;
        for (var ms = 1; ms <= 400; ms++)
        {
            var value = ChorusNeon.IgniteAt(ms, 0);
            if (value < previous - 1e-9) falling = true;
            else if (value > previous + 1e-9 && falling)
            {
                dips++;
                falling = false;
            }

            if (ms >= 290) Assert.Equal(1, value);
            previous = value;
        }

        Assert.Equal(2, dips);
    }

    /// <summary>
    /// 余温还没熄完又回到副歌：从此刻的亮度起、按同样的形状闪着走到 1 —— **不许先跳回 0**
    /// （那是灯在副歌开头整个灭一下，比不闪还难看）。
    /// </summary>
    [Theory]
    [InlineData(0.3)]
    [InlineData(0.6)]
    [InlineData(0.95)]
    public void 从余温里重新通电不先跳回零(double from)
    {
        for (var ms = 0; ms <= 300; ms++)
        {
            var value = ChorusNeon.IgniteAt(ms, from);
            Assert.True(value >= from - 1e-12, $"{ms}ms 时 {value} 低于起点 {from}");
            Assert.True(value <= 1 + 1e-12);
        }

        Assert.Equal(from, ChorusNeon.IgniteAt(0, from), 12);
        Assert.Equal(from + ((1 - from) * 0.1), ChorusNeon.IgniteAt(90, from), 12);   // 第一个谷照样在 90ms
        Assert.Equal(1, ChorusNeon.IgniteAt(290, from));
    }

    /// <summary>画布 <c>onAt</c> 主歌那一支：(1 − u)²，u = ms / 700。</summary>
    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(350, 1, 0.25)]
    [InlineData(175, 0.8, 0.45)]       // 0.8 × 0.75²
    [InlineData(700, 1, 0)]
    [InlineData(5000, 1, 0)]
    [InlineData(-5, 0.6, 0.6)]
    public void 余温按平方曲线熄(double ms, double from, double expected)
    {
        Assert.Equal(expected, ChorusNeon.AfterglowAt(ms, from), 12);
    }

    [Fact]
    public void 起点越界或是NaN时夹住()
    {
        Assert.Equal(1, ChorusNeon.AfterglowAt(0, 3));
        Assert.Equal(0, ChorusNeon.AfterglowAt(0, double.NaN));
        Assert.Equal(0, ChorusNeon.IgniteAt(0, -1));
        Assert.Equal(1, ChorusNeon.IgniteAt(1000, double.NaN));
    }

    // ==================== 底鼓上涌亮 ====================

    /// <summary>画布上的 <c>swell</c>：easeOutQuad 涌上去，到顶之后 e^(−(a − attack) / τ) 落回来。</summary>
    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 0)]
    [InlineData(25, 0.75)]           // 1 − 0.5²
    [InlineData(50, 1)]
    [InlineData(370, 0.36787944117144233)]   // e^-1
    public void 涌亮先快后慢(double ageMs, double expected)
    {
        Assert.Equal(expected, ChorusNeon.Swell(ageMs, 50, 320), 12);
    }

    [Fact]
    public void 涌亮的参数与画布相同()
    {
        Assert.Equal(0.72, ChorusNeon.TubeRest);
        Assert.Equal(50, ChorusNeon.TubeAttackMs);
        Assert.Equal(320, ChorusNeon.TubeDecayMs);
        Assert.Equal(0.5, ChorusNeon.WallRest);
        Assert.Equal(80, ChorusNeon.WallAttackMs);
        Assert.Equal(450, ChorusNeon.WallDecayMs);
        Assert.Equal(0, ChorusNeon.Swell(double.NaN, 50, 320));
    }

    /// <summary>没有底鼓时灯管 0.72、墙 0.5；系统关了动画（intensity 0）时只亮着不颤 —— 1 / 1。</summary>
    [Fact]
    public void 没有底鼓时停在平时的亮度()
    {
        Assert.Equal((0.72, 0.5), ChorusNeon.Surge([], 1));
        Assert.Equal((1.0, 1.0), ChorusNeon.Surge([], 0));
        Assert.Equal((1.0, 1.0), ChorusNeon.Surge([new KickPulse(0.05, 1)], 0));

        var (l, w) = ChorusNeon.Surge([], 0.5);
        Assert.Equal(0.86, l, 12);   // 1 − 0.5 × 0.28
        Assert.Equal(0.75, w, 12);   // 1 − 0.5 × 0.5
    }

    /// <summary>
    /// 一下满强度的底鼓过了 50ms：灯管正好到顶（1），墙上那一路慢半拍 —— 80ms 才到顶，这时
    /// 0.5 + 0.5 × (1 − (1 − 50/80)²) = 0.9296875。
    /// </summary>
    [Fact]
    public void 底鼓上灯管先到顶墙上慢半拍()
    {
        var (l, w) = ChorusNeon.Surge([new KickPulse(0.05, 1)], 1);
        Assert.Equal(1, l, 12);
        Assert.Equal(0.9296875, w, 12);

        // 到了墙的顶（80ms）：灯管已经在往回落了。
        (l, w) = ChorusNeon.Surge([new KickPulse(0.08, 1)], 1);
        Assert.Equal(0.72 + (0.28 * Math.Exp(-30.0 / 320)), l, 12);
        Assert.Equal(1, w, 12);
    }

    /// <summary>
    /// 几下挨着取**最大**，不叠加：两下各 0.5 强度的底鼓同时到顶，灯管是 0.72 + 0.28 × 0.5 = 0.86，不是 1。
    /// 叠加的话一串快鼓越涌越亮，最后整首副歌钉在最亮那一档，看不出鼓点。
    /// </summary>
    [Fact]
    public void 几下挨着取最大不叠加()
    {
        var (l, w) = ChorusNeon.Surge([new KickPulse(0.05, 0.5), new KickPulse(0.05, 0.5)], 1);
        Assert.Equal(0.86, l, 12);
        Assert.Equal(0.5 + (0.5 * 0.5 * 0.859375), w, 12);

        // 强度按比例：0.5 强度到顶时只涌一半。
        (l, _) = ChorusNeon.Surge([new KickPulse(0.05, 0.5)], 1);
        Assert.Equal(0.86, l, 12);
    }

    /// <summary>
    /// 过了 <see cref="ChorusNeon.KickLifeMs"/> 的那一下已经不值得为它要帧：墙上那一路（落得最慢）只剩不到半个色阶。
    /// 这个常量决定定时器什么时候停 —— 太短了涌亮会在半路被截成一个台阶，太长了只是白画几帧。
    /// </summary>
    [Fact]
    public void 底鼓过了寿命就落回平时亮度()
    {
        var (l, w) = ChorusNeon.Surge([new KickPulse(ChorusNeon.KickLifeMs / 1000, 1)], 1);
        Assert.InRange((w - 0.5) * 255, 0, 0.5);
        Assert.InRange((l - 0.72) * 255, 0, 0.05);

        // 还没起音（负的年龄）不算。
        Assert.Equal((0.72, 0.5), ChorusNeon.Surge([new KickPulse(-0.01, 1)], 1));
    }

    [Fact]
    public void 强度越界或是NaN时夹住()
    {
        Assert.Equal(ChorusNeon.Surge([new KickPulse(0.05, 1)], 1), ChorusNeon.Surge([new KickPulse(0.05, 7)], 1));
        Assert.Equal((0.72, 0.5), ChorusNeon.Surge([new KickPulse(0.05, double.NaN)], 1));
        Assert.Equal((0.72, 0.5), ChorusNeon.Surge([new KickPulse(double.NaN, 1)], 1));

        // intensity 是 NaN 当 0：只亮着不颤（不会因为一个坏数把灯管整个弄暗）。
        Assert.Equal((1.0, 1.0), ChorusNeon.Surge([], double.NaN));
    }

    // ==================== 颜色 ====================

    /// <summary>画布 <c>tubeRgb</c> / <c>tTubeRgb</c>：亮时近乎粉白、暗时偏深红；平时（L 0.72）按 JS 的 Math.round 取整。</summary>
    [Fact]
    public void 灯管色与画布逐位相同()
    {
        Assert.Equal(new Rgb(208, 86, 84), ChorusNeon.TubeRgb(0));
        Assert.Equal(new Rgb(255, 228, 224), ChorusNeon.TubeRgb(1));
        Assert.Equal(new Rgb(242, 188, 185), ChorusNeon.TubeRgb(0.72));   // 241.84 / 188.24 / 184.8

        Assert.Equal(new Rgb(170, 92, 92), ChorusNeon.TranslationTubeRgb(0));
        Assert.Equal(new Rgb(242, 204, 200), ChorusNeon.TranslationTubeRgb(1));
        Assert.Equal(new Rgb(222, 173, 170), ChorusNeon.TranslationTubeRgb(0.72));   // 221.84 / 172.64 / 169.76
    }

    /// <summary>
    /// 取整按 JS 的 Math.round（.5 往上），不是 C# 默认的银行家舍入（.5 往偶数）。
    /// 2.5 在 JS 里是 3，在 Math.Round 里是 2 —— 差一个色阶，逐位对画布时就对不上了。
    /// </summary>
    [Fact]
    public void 混色按JS的四舍五入取整()
    {
        Assert.Equal(new Rgb(1, 3, 5), ChorusNeon.Mix(new Rgb(0, 2, 4), new Rgb(1, 3, 5), 0.5));
        Assert.Equal(new Rgb(0, 0, 0), ChorusNeon.Mix(new Rgb(0, 0, 0), new Rgb(255, 255, 255), double.NaN));
        Assert.Equal(new Rgb(255, 255, 255), ChorusNeon.Mix(new Rgb(0, 0, 0), new Rgb(255, 255, 255), 4));
    }

    /// <summary>
    /// 字的颜色：on = 0 时**逐位**就是平时的字色 —— 主歌的字一个色阶都不许变（用户反馈
    /// 「这个文字不发光的时候就是非高潮的时候的样子」）；on = 1 时就是灯管色。
    /// </summary>
    [Fact]
    public void 灯管没通时字就是平时的颜色()
    {
        var white = new Rgb(255, 255, 255);
        var grey = new Rgb(201, 195, 209);
        var tube = ChorusNeon.TubeRgb(0.72);

        Assert.Equal(white, ChorusNeon.Fill(white, tube, 0));
        Assert.Equal(tube, ChorusNeon.Fill(white, tube, 1));
        Assert.Equal(grey, ChorusNeon.Fill(grey, ChorusNeon.TranslationTubeRgb(1), 0));

        // 一半：(255 + 242) / 2 = 248.5 → 249（JS 往上）。
        Assert.Equal(new Rgb(249, 222, 220), ChorusNeon.Fill(white, tube, 0.5));
    }

    /// <summary>
    /// 浅色配色的灯管**没有设计稿**（画布只画了深色），实现时定的：不往白里走，从深红到亮红。
    /// 钉住它是为了改它时有人看得见 —— 改之前先在画布上给用户看浅色那一版。
    /// </summary>
    [Fact]
    public void 浅色配色的灯管不往白里走()
    {
        Assert.Equal(new Rgb(190, 52, 50), ChorusNeon.TubeRgb(0, dark: false));
        Assert.Equal(new Rgb(232, 72, 70), ChorusNeon.TubeRgb(1, dark: false));
        Assert.Equal(new Rgb(168, 58, 56), ChorusNeon.TranslationTubeRgb(0, dark: false));
        Assert.Equal(new Rgb(214, 82, 78), ChorusNeon.TranslationTubeRgb(1, dark: false));

        // 最亮那一头也要比浅底（约 #D0D0D0 往上）深得多：每个通道都不许过 235，绿蓝两个通道压在 90 以下。
        for (var l = 0.0; l <= 1; l += 0.05)
        {
            var c = ChorusNeon.TubeRgb(l, dark: false);
            Assert.True(c.R <= 235 && c.G < 90 && c.B < 90, $"L={l:F2} 时 {c}");
        }
    }

    // ==================== 光的层 ====================

    /// <summary>
    /// 画布 <c>tubeShadow</c> / <c>wallShadow</c> / <c>tTubeShadow</c> / <c>tWallShadow</c>：模糊半径（CSS px）、alpha、颜色、往下落多少。
    /// CSS 先列的在上面，所以 near 两层在 far 三层之上（拆成两张图只为算得快）。
    /// </summary>
    [Fact]
    public void 光的层与画布逐位相同()
    {
        Assert.Equal([new GlowLayer(1, 0.9, 0xFFF4F2), new GlowLayer(3, 1.0, 0xFF8C86)], ChorusNeon.OriginalTubeNear);
        Assert.Equal(
            [new GlowLayer(7, 0.95, 0xFF5A54), new GlowLayer(14, 0.8, 0xF0504F), new GlowLayer(26, 0.5, 0xF0504F)],
            ChorusNeon.OriginalTubeFar);
        Assert.Equal([new GlowLayer(40, 0.5, 0xF0504F, 3), new GlowLayer(80, 0.28, 0xF0504F, 6)], ChorusNeon.OriginalWall);

        Assert.Equal([new GlowLayer(1, 0.7, 0xFFEBE8), new GlowLayer(3, 0.8, 0xFF7872)], ChorusNeon.TranslationTubeNear);
        Assert.Equal([new GlowLayer(8, 0.55, 0xF0504F)], ChorusNeon.TranslationTubeFar);
        Assert.Equal([new GlowLayer(24, 0.3, 0xF0504F, 2)], ChorusNeon.TranslationWall);

        Assert.Equal(0xF0504Fu, ChorusNeon.Red);
        Assert.Equal(ChorusNeon.Red, TextGlowMath.GlowRgb);
    }
}
