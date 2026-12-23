using LyricGloss.Core.Rendering;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 从专辑封面取歌词条的配色。
///
/// 这一批钉的是"看起来还行但读不出字"这一类问题 —— 它不会抛异常、不会进日志，
/// 只会让某些专辑下的歌词条变成一坨糊的东西，而用户多半只会觉得"这软件有时候挺难看"。
/// </summary>
public class CoverPaletteTests
{
    private const int Side = 64;

    /// <summary>造一张纯色的 BGRA32 封面。</summary>
    private static byte[] Solid(byte r, byte g, byte b, byte a = 255)
    {
        var buffer = new byte[Side * Side * 4];
        for (var i = 0; i < buffer.Length; i += 4)
        {
            buffer[i] = b;
            buffer[i + 1] = g;
            buffer[i + 2] = r;
            buffer[i + 3] = a;
        }

        return buffer;
    }

    /// <summary>上半是一个颜色、下半是另一个。</summary>
    private static byte[] Halves(Rgb top, Rgb bottom)
    {
        var buffer = new byte[Side * Side * 4];
        for (var y = 0; y < Side; y++)
        {
            var color = y < Side / 2 ? top : bottom;
            for (var x = 0; x < Side; x++)
            {
                var at = (y * Side * 4) + (x * 4);
                buffer[at] = color.B;
                buffer[at + 1] = color.G;
                buffer[at + 2] = color.R;
                buffer[at + 3] = 255;
            }
        }

        return buffer;
    }

    private static CoverColors Extract(byte[] bgra) => CoverPalette.Extract(bgra, Side, Side, Side * 4);

    [Fact]
    public void 纯色封面的渐变保留它的色相()
    {
        // 深红 #DC143C，色相约 348 度。压暗是往黑混，各通道等比缩放，色相不该漂。
        var colors = Extract(Solid(0xDC, 0x14, 0x3C));

        Assert.NotEqual(CoverColors.Neutral, colors);
        Assert.True(
            ColorMath.HueDistance(ColorMath.Hue(colors.GradientFrom), 348) < 12,
            $"色相漂了：{colors.GradientFrom} → {ColorMath.Hue(colors.GradientFrom):F0} 度");
    }

    [Fact]
    public void 灰度封面退回中性而不是从噪声里挑一个假主色()
    {
        // 黑白封面很常见。从近乎无饱和的像素里"选"出一个主色，
        // 结果是整个歌词条莫名其妙泛着一层说不清的颜色。
        Assert.Equal(CoverColors.Neutral, Extract(Solid(0x80, 0x80, 0x80)));
        Assert.Equal(CoverColors.Neutral, Extract(Solid(0x20, 0x22, 0x21)));
        Assert.Equal(CoverColors.Neutral, Extract(Solid(0xF0, 0xF0, 0xF2)));
    }

    [Theory]
    [InlineData(0xDC, 0x14, 0x3C)]   // 深红
    [InlineData(0x1E, 0x90, 0xFF)]   // 亮蓝
    [InlineData(0xFF, 0xD7, 0x00)]   // 金
    [InlineData(0x0A, 0x0A, 0x2A)]   // 近黑的深蓝
    [InlineData(0xFF, 0xF0, 0xE0)]   // 近白的暖色
    [InlineData(0x2E, 0x8B, 0x57)]   // 森林绿
    public void 任何封面下正文都读得清(byte r, byte g, byte b)
    {
        // 这个程序存在的全部理由就是让人看清那一行字。渐变两端都要过 WCAG AA。
        var colors = Extract(Solid(r, g, b));

        Assert.True(
            ColorMath.ContrastRatio(colors.Text, colors.GradientFrom) >= ColorMath.MinContrastRatio,
            $"起点对比度不够：{ColorMath.ContrastRatio(colors.Text, colors.GradientFrom):F2}");
        Assert.True(
            ColorMath.ContrastRatio(colors.Text, colors.GradientTo) >= ColorMath.MinContrastRatio,
            $"终点对比度不够：{ColorMath.ContrastRatio(colors.Text, colors.GradientTo):F2}");
    }

    [Theory]
    [InlineData(0xDC, 0x14, 0x3C)]
    [InlineData(0xFF, 0xD7, 0x00)]
    [InlineData(0x1E, 0x90, 0xFF)]
    public void 次要文字压一档但仍然读得出(byte r, byte g, byte b)
    {
        // 艺人与专辑名比歌名淡一档是刻意的层次，但淡过头就等于没有。
        // 3:1 是 WCAG 对大字号的下限。
        var colors = Extract(Solid(r, g, b));

        Assert.True(
            ColorMath.ContrastRatio(colors.TextSecondary, colors.GradientFrom) >= 3.0,
            $"次要文字太淡：{ColorMath.ContrastRatio(colors.TextSecondary, colors.GradientFrom):F2}");

        // 而且它必须真的比正文淡，否则层次就没了。
        Assert.NotEqual(colors.Text, colors.TextSecondary);
    }

    [Fact]
    public void 深色封面配浅字浅色封面配深字()
    {
        var dark = Extract(Solid(0x14, 0x0A, 0x28));
        var light = Extract(Solid(0xFF, 0xE4, 0xC4));

        Assert.True(dark.IsDark);
        Assert.Equal(Rgb.White, dark.Text);

        Assert.False(light.IsDark);
        Assert.True(ColorMath.RelativeLuminance(light.Text) < 0.1, "浅底上必须是深字");
    }

    [Fact]
    public void 双色封面的渐变两端不是同一个颜色()
    {
        // 渐变两端撞成一个色，那就是一块纯色底，"跟着封面走"这句话也就落空了。
        var colors = Extract(Halves(new Rgb(0xDC, 0x14, 0x3C), new Rgb(0x1E, 0x50, 0xFF)));

        Assert.NotEqual(colors.GradientFrom, colors.GradientTo);
    }

    [Fact]
    public void 全透明的像素不参与统计()
    {
        // 有些封面带圆角，四角是透明的。把它们算进去会让主色被稀释成一片灰。
        var buffer = Solid(0xDC, 0x14, 0x3C);

        // 把上半张全部置成透明的亮绿 —— 如果它参与统计，主色一定会偏绿。
        for (var y = 0; y < Side / 2; y++)
        {
            for (var x = 0; x < Side; x++)
            {
                var at = (y * Side * 4) + (x * 4);
                buffer[at] = 0x00;
                buffer[at + 1] = 0xFF;
                buffer[at + 2] = 0x00;
                buffer[at + 3] = 0x00;
            }
        }

        var colors = CoverPalette.Extract(buffer, Side, Side, Side * 4);

        Assert.True(
            ColorMath.HueDistance(ColorMath.Hue(colors.GradientFrom), 348) < 20,
            $"透明像素混进来了：{colors.GradientFrom}");
    }

    [Fact]
    public void 同一张封面每次算出同一套颜色()
    {
        // 得分并列时如果靠 Dictionary 的枚举顺序决定主色，就会出现"偶尔换一个色"的飘忽，
        // 那是最难查的一类问题 —— 用户说"有时候颜色不一样"，而你复现不出来。
        var buffer = Halves(new Rgb(0xDC, 0x14, 0x3C), new Rgb(0x1E, 0x50, 0xFF));

        var first = CoverPalette.Extract(buffer, Side, Side, Side * 4);
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(first, CoverPalette.Extract(buffer, Side, Side, Side * 4));
        }
    }

    [Theory]
    [InlineData(0, 64, 256)]      // 宽度为 0
    [InlineData(64, 0, 256)]      // 高度为 0
    [InlineData(64, 64, 100)]     // 跨距比一行还短
    [InlineData(64, 999, 256)]    // 高度超出缓冲区
    public void 尺寸不合法时安全退回中性(int width, int height, int stride)
    {
        // 这条路径跑在渲染层，抛异常等于歌词条当场消失。
        var buffer = Solid(0xDC, 0x14, 0x3C);

        Assert.Equal(CoverColors.Neutral, CoverPalette.Extract(buffer, width, height, stride));
    }

    [Fact]
    public void 整张封面都透明时退回中性()
    {
        Assert.Equal(CoverColors.Neutral, Extract(Solid(0xDC, 0x14, 0x3C, a: 0)));
    }

    // ==================== 亚克力 ====================

    [Fact]
    public void 亚克力上的文字明暗跟着系统主题而不是封面()
    {
        // 这一条是亚克力与封面渐变**判据不同**的核心。
        // 渐变那边的背景是自己画的、完全可控，所以文字跟着封面亮度翻；
        // 亚克力背后是桌面，应用根本拿不到那些像素 —— 拿封面亮度去定黑白字是没有依据的。
        var darkCover = Extract(Solid(0x14, 0x0A, 0x28));

        var onLight = CoverPalette.ForAcrylic(darkCover, systemDark: false);
        var onDark = CoverPalette.ForAcrylic(darkCover, systemDark: true);

        Assert.False(onLight.IsDark);
        Assert.True(ColorMath.RelativeLuminance(onLight.Text) < 0.15, "浅色主题下必须是深字");

        Assert.True(onDark.IsDark);
        Assert.Equal(Rgb.White, onDark.Text);
    }

    [Theory]
    [InlineData(0xDC, 0x14, 0x3C, true)]
    [InlineData(0xDC, 0x14, 0x3C, false)]
    [InlineData(0xFF, 0xD7, 0x00, true)]
    [InlineData(0xFF, 0xD7, 0x00, false)]
    [InlineData(0x0A, 0x0A, 0x2A, true)]
    [InlineData(0x0A, 0x0A, 0x2A, false)]
    public void 亚克力上正文也要读得清(byte r, byte g, byte b, bool systemDark)
    {
        // 亚克力是半透的，实际对比度会随桌面背景浮动，所以这里按系统亚克力的基色估算。
        // 估算达不到 4.5:1 的话，实际只会更糟。
        var acrylic = CoverPalette.ForAcrylic(Extract(Solid(r, g, b)), systemDark);

        Assert.True(
            ColorMath.ContrastRatio(acrylic.Text, acrylic.GradientFrom) >= ColorMath.MinContrastRatio,
            $"对比度只有 {ColorMath.ContrastRatio(acrylic.Text, acrylic.GradientFrom):F2}");
        Assert.True(
            ColorMath.ContrastRatio(acrylic.TextSecondary, acrylic.GradientFrom) >= 3.0,
            "次要文字太淡");
    }

    [Fact]
    public void 灰封面在亚克力上不洒色()
    {
        // 从灰封面"选"出来的主色本来就是中性兜底色，再拿它去染玻璃，
        // 会给亚克力平白加上一层说不清的色偏。
        var gray = Extract(Solid(0x80, 0x80, 0x80));
        Assert.Equal(CoverColors.Neutral, gray);

        var acrylic = CoverPalette.ForAcrylic(gray, systemDark: true);

        // 着色之后仍然是中性的：三个通道彼此相差无几。
        var c = acrylic.GradientFrom;
        var spread = Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B));
        Assert.True(spread <= 4, $"玻璃被染上了色偏：{c}");
    }

    [Fact]
    public void 有色封面在亚克力上认得出是哪张专辑()
    {
        // 反过来的那一半：着色不能淡到完全看不出。
        var acrylic = CoverPalette.ForAcrylic(Extract(Solid(0xDC, 0x14, 0x3C)), systemDark: true);

        var c = acrylic.GradientFrom;
        Assert.True(c.R > c.B && c.R > c.G, $"红色封面下玻璃应当偏红：{c}");
    }

    [Fact]
    public void 亚克力返回的渐变两端同色供降级用()
    {
        // 挂不上亚克力（Win10、22H2 之前的 Win11）时窗口就画这个颜色。
        // 两端必须同色，否则降级之后会莫名其妙出现一道渐变。
        var acrylic = CoverPalette.ForAcrylic(Extract(Solid(0x1E, 0x90, 0xFF)), systemDark: true);

        Assert.Equal(acrylic.GradientFrom, acrylic.GradientTo);
    }
}
