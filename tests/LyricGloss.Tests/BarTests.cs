using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LyricGloss.Bar;
using LyricGloss.Settings;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 歌词条的响应式排版。
///
/// 「可以调大调小」这个要求全落在这一个纯函数上。它错了不会抛异常，
/// 只会让某个尺寸下的歌词条缺一样东西或者把字截掉半句 —— 而那种尺寸未必是开发时试过的那些。
/// </summary>
public class BarLayoutTests
{
    private const double Font = 17;

    [Fact]
    public void 宽的那一档才显示专辑名()
    {
        // 窄条上"艺人 · 专辑"会立刻被省略号截断，截断之后两个信息都读不全，不如只留艺人。
        var wide = BarLayout.For(600, 160, Font);
        var medium = BarLayout.For(420, 160, Font);
        var narrow = BarLayout.For(300, 160, Font);

        Assert.True(wide.ShowAlbum);
        Assert.False(medium.ShowAlbum);
        Assert.False(narrow.ShowAlbum);

        Assert.True(medium.ShowMeta, "中等宽度仍然要有艺人");
    }

    [Fact]
    public void 封面在每个门槛上的取值一个没变()
    {
        // 封面上限原来是按档取的五个常数，现在改成了随宽度连续的折线 ——
        // 但**折线的拐点就是原来那五个数**。这条钉住这一点：换成连续之后，
        // 每个门槛上仍然是原来那个值，变的只是门槛之间（原来是平的，现在是斜的）。
        //
        // 高度给足，让上限本身成为约束（否则量到的是 available，测不到上限）。
        const double Tall = 500;

        Assert.Equal(64, BarLayout.For(BarLayout.MediumWidth, Tall, Font).CoverSize);
        Assert.Equal(88, BarLayout.For(BarLayout.WideWidth, Tall, Font).CoverSize);
        Assert.Equal(102, BarLayout.For(BarLayout.BandWidth, Tall, Font).CoverSize);
        Assert.Equal(132, BarLayout.For(BarLayout.UltraWidth, Tall, Font).CoverSize);
    }

    /// <summary>
    /// 封面随宽度**连续**变大，不许出现台阶。
    ///
    /// 这条是真机反馈钉下来的：原来五档之间是三次跳变（88→102 跳 14、102→132 跳 30），
    /// 拖动时肉眼一眼看得出来 —— 用户反馈「这个封面的缩放不够平滑一格一格的」。
    /// 跳变不会报错、不会有任何测试变红，只会让人觉得这个窗口做得糙。
    ///
    /// 顺带钉住**单调**：封面只能越拖越大，中途缩一下比台阶更刺眼。
    /// </summary>
    [Fact]
    public void 封面随宽度连续变大不跳台阶()
    {
        const double Tall = 500;
        var previous = BarLayout.For(260, Tall, Font).CoverSize;

        for (double width = 261; width <= 2600; width += 1)
        {
            var cover = BarLayout.For(width, Tall, Font).CoverSize;

            Assert.True(cover >= previous - 0.001, $"{width}：封面从 {previous:F2} 缩到了 {cover:F2}");
            Assert.True(cover - previous <= 0.25, $"{width}：封面一步跳了 {cover - previous:F2}");

            previous = cover;
        }
    }

    /// <summary>
    /// 上下 padding 与列间距同样不许跳 —— 它们都进 available，
    /// 而封面是 <c>Min(上限, available)</c>。只把上限改成连续、
    /// 让 padding 继续按档跳的话，封面照样会在门槛上一格一格地动。
    /// </summary>
    [Fact]
    public void 内边距与列间距也不跳台阶()
    {
        var padding = BarLayout.For(260, 200, Font).Padding;
        var gap = BarLayout.For(260, 200, Font).ColumnGap;

        for (double width = 261; width <= 2600; width += 1)
        {
            var layout = BarLayout.For(width, 200, Font);

            Assert.True(Math.Abs(layout.Padding - padding) <= 0.05, $"{width}：padding 跳了");
            Assert.True(Math.Abs(layout.ColumnGap - gap) <= 0.05, $"{width}：列间距跳了");

            padding = layout.Padding;
            gap = layout.ColumnGap;
        }
    }

    [Fact]
    public void 封面不会高过内容区()
    {
        // 拉得又宽又扁时，88px 的封面会顶破上下内边距，把整块排版撑歪。
        var layout = BarLayout.For(600, 100, Font);

        Assert.True(
            layout.CoverSize <= 100 - (layout.Padding * 2) + 0.01,
            $"封面 {layout.CoverSize} 超出了内容区 {100 - layout.Padding * 2}");
    }

    [Fact]
    public void 高度不够时最后被砍的是译文()
    {
        // 让位顺序：艺人/专辑 → 歌名 → 原文 → （译文永远留着）。
        // 译文是这个程序存在的理由，一个没有译文的歌词条还不如没有。
        var tall = BarLayout.For(600, 220, Font);
        var medium = BarLayout.For(600, 120, Font);
        var tiny = BarLayout.For(600, 50, Font);

        Assert.True(tall.ShowMeta && tall.ShowTitle && tall.ShowOriginal);
        Assert.True(medium.ShowTitle || medium.ShowOriginal, "中等高度不该什么都不剩");

        Assert.False(tiny.ShowMeta);
        Assert.False(tiny.ShowTitle);
        Assert.False(tiny.ShowOriginal);

        // 但译文的字号在任何高度下都是正数 —— 它总是被排进去的第一个。
        Assert.True(tiny.TranslationSize > 0);
    }

    [Fact]
    public void 不会出现只有艺人没有歌名的样子()
    {
        // 艺人那一行比歌名便宜，不加"跟在歌名后面"这个前提的话，
        // 矮到某个区间就会只剩艺人，看起来像是程序出错了。
        foreach (var height in new double[] { 48, 60, 72, 84, 96, 110, 130, 160, 200 })
        {
            var layout = BarLayout.For(600, height, Font);
            Assert.False(layout.ShowMeta && !layout.ShowTitle, $"高度 {height} 下只剩了艺人");
        }
    }

    [Fact]
    public void 有余量时才允许折行()
    {
        Assert.Equal(1, BarLayout.For(600, 96, Font).TranslationMaxLines);
        Assert.Equal(2, BarLayout.For(600, 260, Font).TranslationMaxLines);
    }

    [Theory]
    [InlineData(double.NaN, 160, 17)]
    [InlineData(600, double.NaN, 17)]
    [InlineData(600, 160, double.NaN)]
    [InlineData(0, 0, 0)]
    [InlineData(-100, -100, -5)]
    public void 尺寸非法时不产出负数或非有限值(double width, double height, double fontSize)
    {
        // 这条路径跑在 SizeChanged 里。给 WPF 一个负的 FontSize 会当场抛，
        // 而那个异常发生在渲染路径上，等于整个歌词条失灵。
        var layout = BarLayout.For(width, height, fontSize);

        Assert.True(layout.CoverSize >= 0 && double.IsFinite(layout.CoverSize));
        Assert.True(layout.Padding > 0 && double.IsFinite(layout.Padding));
        Assert.True(layout.TitleSize > 0 && double.IsFinite(layout.TitleSize));
        Assert.True(layout.OriginalSize > 0 && double.IsFinite(layout.OriginalSize));
        Assert.True(layout.TranslationSize > 0 && double.IsFinite(layout.TranslationSize));
        Assert.True(layout.OriginalMaxLines >= 1 && layout.TranslationMaxLines >= 1);
    }

    [Theory]
    [InlineData(600, 220)]
    [InlineData(600, 160)]
    [InlineData(600, 120)]
    [InlineData(420, 140)]
    [InlineData(300, 110)]
    [InlineData(260, 96)]
    [InlineData(900, 300)]
    public void 排进去的行加起来一定放得下(double width, double height)
    {
        // 这一条是离屏目检抓出来的真问题沉淀下来的：BarLayout 原本按 1.35 估行高，
        // 而实际渲染用的是字体的自然行盒（中日文更高），XAML 里还另有几个固定 Margin ——
        // 于是算出来放得下、画出来译文被切掉半行。
        //
        // 现在渲染层显式写 TextBlock.LineHeight = BarLayout.Line(size)，
        // 估算变成了精确值。这条守住那个等式：一旦有人在 XAML 里加回一个固定 Margin，
        // 或者改了 LineHeightFactor 却没同步渲染层，这里会当场红。
        var layout = BarLayout.For(width, height, Font);

        var used = BarLayout.Line(layout.TranslationSize) * layout.TranslationMaxLines;
        if (layout.ShowOriginal)
        {
            used += BarLayout.Line(layout.OriginalSize) * layout.OriginalMaxLines + layout.RowGap;
        }

        if (layout.ShowTitle) used += BarLayout.Line(layout.TitleSize) + layout.RowGap;
        if (layout.ShowMeta) used += BarLayout.Line(layout.MetaSize) + layout.RowGap;

        // 卡片四周那圈投影留白不是内容区。上一版这里跟实现犯的是同一个错 ——
        // 两边都漏掉它，于是这条测试永远绿，而 380x120 上译文实际被切掉半行。
        // **测试不能照抄实现的算法**，尤其是这种"算出来放得下"的等式。
        var available = height - (BarLayout.PlateInset * 2) - (layout.Padding * 2);
        Assert.True(used <= available + 0.001, $"{width}x{height}：要 {used:F1}，只有 {available:F1}");
    }

    [Theory]
    [InlineData(600, 160, true)]
    [InlineData(420, 140, true)]
    [InlineData(300, 110, false)]   // 太窄
    [InlineData(600, 100, false)]   // 太矮
    [InlineData(260, 96, false)]    // 最小尺寸
    public void 小到一定程度就不出传输控制(double width, double height, bool expected)
    {
        // 那三个按钮浮在内容上方。离屏目检 300x110 那一档时它们正好压在译文上，
        // 按钮和字两样都读不出来。宁可没有按钮 —— 托盘和键盘都还能控制播放，
        // 而译文是这个程序存在的理由。
        Assert.Equal(expected, BarLayout.For(width, height, Font).ShowMediaControls);
    }

    [Theory]
    [InlineData(600, 160)]
    [InlineData(420, 140)]
    [InlineData(300, 110)]
    public void 没有歌词时歌名更大(double width, double height)
    {
        // 没有歌词的卡片上，歌名就是唯一的主角，而歌词让出来的位置正好给它。
        var withLyric = BarLayout.For(width, height, Font, hasLyric: true);
        var without = BarLayout.For(width, height, Font, hasLyric: false);

        Assert.True(
            without.TitleSize > withLyric.TitleSize,
            $"{width}x{height}：没歌词时歌名反而没变大（{without.TitleSize} vs {withLyric.TitleSize}）");
    }

    [Fact]
    public void 没有歌词时提示排在艺人前面()
    {
        // 提示说的是"为什么没有歌词、下一步该做什么"，比专辑名有用得多。
        // 高度只够一行副文时，留下的必须是提示。
        for (var height = 60.0; height <= 200; height += 4)
        {
            var layout = BarLayout.For(600, height, Font, hasLyric: false);
            Assert.False(layout.ShowMeta && !layout.ShowNotice, $"高度 {height} 下只剩了艺人");
        }
    }

    [Theory]
    [InlineData(600, 220)]
    [InlineData(600, 120)]
    [InlineData(300, 96)]
    [InlineData(260, 60)]
    public void 没有歌词时排进去的行也放得下(double width, double height)
    {
        var layout = BarLayout.For(width, height, Font, hasLyric: false);

        double used = 0;
        if (layout.ShowTitle) used += BarLayout.Line(layout.TitleSize);
        if (layout.ShowNotice) used += (BarLayout.Line(layout.MetaSize) * layout.NoticeMaxLines) + layout.RowGap;
        if (layout.ShowMeta) used += BarLayout.Line(layout.MetaSize) + layout.RowGap;

        var available = height - (BarLayout.PlateInset * 2) - (layout.Padding * 2);
        Assert.True(used <= available + 0.001, $"{width}x{height}：要 {used:F1}，只有 {available:F1}");
    }

    [Fact]
    public void 译文永远比原文小一档()
    {
        // 译文不抢主角 —— 这个层次和叠加层那边的取舍一致。
        var layout = BarLayout.For(600, 200, Font);

        Assert.True(layout.TranslationSize < layout.OriginalSize);
        Assert.True(layout.MetaSize < layout.TitleSize);
    }

    /// <summary>
    /// 加宽档是**接在后面**的，不是改现有的。原来那三档的每一个数都是对用户的承诺：
    /// 谁的歌词条正好是 460 宽，升级之后不该看到任何变化。
    ///
    /// 最容易被破坏的是字号 —— 加宽档引入了一个 scale 系数，它在低三档只要不是
    /// 精确的 1.0，四个字号就会一起漂，而漂 3% 没人看得出来、只会觉得"哪里不一样了"。
    /// </summary>
    [Theory]
    [InlineData(300, 110)]
    [InlineData(420, 140)]
    [InlineData(600, 160)]
    [InlineData(1099, 200)]  // 差一像素就进三区档，这一侧仍然是老样子
    public void 加宽档不许改动原来那三档(double width, double height)
    {
        var layout = BarLayout.For(width, height, Font);

        Assert.False(layout.ThreeZone);
        Assert.False(layout.SideBySide);
        Assert.False(layout.ShowPrevious);
        Assert.Equal(0, layout.PreviousSize);
        Assert.Equal(24, layout.WindowButtonSize);
        Assert.Equal(26, layout.MediaButtonSize);

        // 逐位相等，不是"接近" —— scale 只要不是 1.0 这里就会红。
        Assert.Equal(Font, layout.OriginalSize);
        Assert.Equal(Font * 0.86, layout.TranslationSize);
    }

    /// <summary>
    /// 三区分栏原来一过 1100 就分；现在要等居中的中列追上堆叠档在 1100 处给歌词的宽度（2026-11-24）。
    /// 高 200 时那个宽度是 1703 —— 1100、1600 这两个原来的「分三区」样例现在都还是堆叠档。
    /// </summary>
    [Theory]
    [InlineData(1099, false)]
    [InlineData(1100, false)]  // 原来是 true：中列只剩 443，而 1099 的堆叠档给 927
    [InlineData(1600, false)]
    [InlineData(1702, false)]
    [InlineData(1703, true)]
    [InlineData(2000, true)]
    public void 够宽才分三区(double width, bool expected)
    {
        var layout = BarLayout.For(width, 200, Font);

        Assert.Equal(expected, layout.ThreeZone);
        // 控制带与三区是同一件事：宽到要分栏，那几颗按钮就该收进右栏。
        // 拆成两个独立开关的话，迟早会出现"分了栏但按钮还压在歌词上"。
        Assert.Equal(layout.ThreeZone, layout.ControlBand);
    }

    /// <summary>
    /// **门槛两侧给歌词的宽度必须接得上，而且拉宽只会变宽。**
    ///
    /// 实际碰到问题的歌词条 1122×134：刚过 1100 进了三区档，歌词被放进中间一列，
    /// 那一列只剩 491，「…more or le…」截掉半句，左右两区空着一大片；拉到 1099 反而给 947。
    /// 用户反馈「显示区域自适应怎么失效了」。
    ///
    /// 逐 1 DIP 扫 260→2600、七种高度：每一步都不许变窄，也不许一步跳出去太多
    /// （拉宽 1 DIP，歌词最多跟着宽 1 DIP 多一点 —— 分三区那一下也一样）。
    /// 不照抄实现里的算式：只比 <see cref="BarLayout.LyricWidth"/> 相邻两步的差。
    /// </summary>
    [Theory]
    [InlineData(96)]
    [InlineData(108)]
    [InlineData(120)]
    [InlineData(134)]
    [InlineData(148)]
    [InlineData(190)]
    [InlineData(200)]
    public void 门槛两侧给歌词的宽度连续且不减(double height)
    {
        var previous = BarLayout.For(260, height, Font).LyricWidth;
        var splits = 0;
        var wasThree = false;

        for (var width = 261.0; width <= 2600; width++)
        {
            var layout = BarLayout.For(width, height, Font);
            var lyric = layout.LyricWidth;

            Assert.True(double.IsFinite(lyric) && lyric > 0, $"{width}x{height}：{lyric}");
            Assert.True(lyric >= previous - 1e-9, $"{width}x{height}：拉宽 1 DIP，歌词从 {previous:F2} 缩到 {lyric:F2}");
            Assert.True(lyric - previous <= 1.0 + 1e-9, $"{width}x{height}：拉宽 1 DIP，歌词一下宽了 {lyric - previous:F2}");

            if (layout.ThreeZone != wasThree) splits++;
            wasThree = layout.ThreeZone;
            previous = lyric;
        }

        // 只分一次、不来回翻：翻来翻去的话拖动时歌词会在中轴与封面旁边之间跳。
        Assert.Equal(1, splits);
    }

    /// <summary>
    /// 1100 以下给歌词的就是封面右边那一整列，一个数没变；过了 1100 停在 1100 那一刻的宽度，
    /// 直到三区档的中列追上来。两头用排版自己报的边距、封面、列间距独立算一遍，不照抄实现。
    /// </summary>
    [Theory]
    [InlineData(600, 134)]
    [InlineData(1099, 134)]
    [InlineData(1099, 200)]
    public void 门槛以下给歌词的是封面右边那一整列(double width, double height)
    {
        var layout = BarLayout.For(width, height, Font);
        var column = width - (BarLayout.PlateInset * 2) - (layout.Padding * 2) - layout.CoverSize - layout.ColumnGap;

        Assert.False(layout.LyricHeld);
        Assert.Equal(column, layout.LyricWidth, 6);
    }

    [Theory]
    [InlineData(1122, 134)]
    [InlineData(1400, 134)]
    [InlineData(1590, 134)]
    [InlineData(1600, 200)]
    public void 过了门槛还没分三区时歌词列停在门槛那一刻的宽度(double width, double height)
    {
        var atThreshold = BarLayout.For(BarLayout.BandWidth, height, Font);
        var expected = BarLayout.BandWidth - (BarLayout.PlateInset * 2) - (atThreshold.Padding * 2)
            - atThreshold.CoverSize - atThreshold.ColumnGap;

        var layout = BarLayout.For(width, height, Font);
        var column = width - (BarLayout.PlateInset * 2) - (layout.Padding * 2) - layout.CoverSize - layout.ColumnGap;

        Assert.False(layout.ThreeZone);
        Assert.True(layout.LyricHeld);
        Assert.Equal(expected, layout.LyricWidth, 6);
        Assert.True(layout.LyricWidth < column);

        // 用户那一条：原来中列只剩 491，现在给的不比 1099 宽时少。
        Assert.True(layout.LyricWidth >= BarLayout.For(1099, height, Font).LyricWidth);
    }

    /// <summary>
    /// 分三区从哪里起跟着高度走（封面随高度变，两侧要让的地方跟着变）。高 96–200 落在 1591–1703。
    /// 这几个数写死，是为了 docs/DEVELOPMENT.md 与注释里引用的数字一变就有人知道。
    /// </summary>
    [Theory]
    [InlineData(96, 1629)]
    [InlineData(134, 1591)]
    [InlineData(148, 1605)]
    [InlineData(200, 1703)]
    public void 分三区的宽度跟着高度走(double height, double expected) =>
        Assert.Equal(expected, BarLayout.SplitsAt(height));

    /// <summary>
    /// 并排是**宽度富余时的省高度手段**，不是"无论多矮都硬留原文"。
    /// 窄条上矮到放不下就砍原文，这条老规矩在并排档里也照旧 —— 译文永远最后被砍。
    /// </summary>
    [Theory]
    [InlineData(2000, 96, true)]
    [InlineData(2000, 119, true)]
    [InlineData(2000, 120, false)]  // 够高了就竖着排，读起来更像歌词
    [InlineData(600, 96, false)]    // 不够宽，并排会把两句都挤成省略号
    [InlineData(1600, 96, false)]   // 还没分三区（高 96 时 1629 起），堆叠档照旧砍原文
    public void 又宽又矮时原文与译文并排(double width, double height, bool expected)
    {
        var layout = BarLayout.For(width, height, Font);

        Assert.Equal(expected, layout.SideBySide);

        // 并排那一行的余量只够给一样东西折行，而那一样永远是译文。
        if (expected) Assert.Equal(1, layout.OriginalMaxLines);
    }

    /// <summary>
    /// 「上一句」只在又宽又高的那一档出现，而且**只往回看**。
    /// 这条测试守的其实是硬约束：这个位置一旦被改成"下一句"，
    /// 整个程序就从"跟着唱"变成了"猜着唱"，而那正是 README 第三条禁止的东西。
    /// 编译期拦不住这种改动，只能靠这里的名字提醒。
    /// </summary>
    [Theory]
    [InlineData(2000, 189, false)]
    [InlineData(2000, 190, true)]
    [InlineData(600, 260, false)]   // 高但不宽：那一档的地方要留给折行
    [InlineData(1600, 190, false)]  // 还没分三区（高 190 时 1683 起）
    public void 又宽又高才显示上一句(double width, double height, bool expected)
    {
        var layout = BarLayout.For(width, height, Font);

        Assert.Equal(expected, layout.ShowPrevious);

        if (expected)
        {
            // 比原文小一档：它是背景信息，不该和正在唱的那一句一样重。
            Assert.True(layout.PreviousSize < layout.OriginalSize);
            Assert.True(layout.PreviousSize > 0);
        }
        else
        {
            Assert.Equal(0, layout.PreviousSize);
        }
    }

    /// <summary>
    /// 封面的公式是 <c>Min(档位上限, 可用高度)</c> —— 那个 Min **只会让它变小**。
    /// 上限表不跟着加档的话，1600x220 这种窗口里封面还是 88，
    /// 上下白白空掉四十多像素，而那看起来就是"这个程序不会用宽窗口"。
    /// </summary>
    [Fact]
    public void 宽档的封面能长大而不是卡在标准档()
    {
        // 公式是 Min(上限, 可用高度)，那个 Min **只会让封面变小**。
        // 上限不跟着宽度长的话，很宽的窗口里封面还是标准档那么大，上下白白空掉一片 ——
        // 那不是"高度不够"，是这张表压根没为宽窗口准备过更大的一档。
        var standard = BarLayout.For(600, 500, Font).CoverSize;
        var wide = BarLayout.For(1200, 500, Font).CoverSize;
        var ultra = BarLayout.For(1600, 500, Font).CoverSize;
        var huge = BarLayout.For(2400, 500, Font).CoverSize;

        Assert.True(standard < wide, $"{standard} !< {wide}");
        Assert.True(wide < ultra, $"{wide} !< {ultra}");
        Assert.True(ultra < huge, $"{ultra} !< {huge}");

        // 但**高度仍然是硬上限**：宽不代表高。
        Assert.True(BarLayout.For(2400, 120, Font).CoverSize < 132);
    }

    [Theory]
    [InlineData(600, 26)]
    [InlineData(1200, 28)]
    [InlineData(1600, 30)]
    public void 传输按钮跟着宽度长一档(double width, double expected) =>
        Assert.Equal(expected, BarLayout.For(width, 200, Font).MediaButtonSize);

    /// <summary>
    /// 窗口按钮（眼睛 / 锁 / 齿轮 / 叉）只在最宽那一档大一号，而传输按钮从宽档就开始长。
    /// 这是刻意的不对称：那四颗是低频且有一颗撤不回来，跟着一路涨只会在右上角
    /// 堆出一片抢眼的图标，把眼睛从歌词上引开。
    /// </summary>
    [Fact]
    public void 窗口按钮比传输按钮涨得晚()
    {
        Assert.Equal(24, BarLayout.For(1200, 200, Font).WindowButtonSize);
        Assert.Equal(26, BarLayout.For(1600, 200, Font).WindowButtonSize);

        foreach (var width in new double[] { 300, 420, 600, 1200, 1600 })
        {
            var layout = BarLayout.For(width, 200, Font);
            Assert.True(layout.WindowButtonSize <= layout.MediaButtonSize);
        }
    }

    /// <summary>
    /// 加宽档的高度预算。<see cref="排进去的行加起来一定放得下"/> 的同一条等式，
    /// 但把并排与「上一句」两件新事算进去 —— 那两样都不走 TryFit：
    /// 并排把两行合成一行，上一句按档位定死后**先**扣预算。任何一处漏算，
    /// 表现都是最底下那一行被切掉半截，而不是当场报错。
    /// </summary>
    [Theory]
    [InlineData(1200, 300)]
    [InlineData(1200, 190)]
    [InlineData(1200, 110)]
    [InlineData(1600, 400)]
    [InlineData(1600, 190)]
    [InlineData(1600, 96)]
    [InlineData(1300, 189)]
    [InlineData(2000, 400)]  // 下面这几个是三区档：并排与「上一句」只在那里出现
    [InlineData(2000, 190)]
    [InlineData(2000, 96)]
    [InlineData(2400, 110)]
    public void 宽档排进去的行也放得下(double width, double height)
    {
        var layout = BarLayout.For(width, height, Font);

        double used;
        if (layout.SideBySide)
        {
            // 原文与译文共占一行，那一行取两者行高的较大者；折行余量只算译文。
            used = layout.ShowOriginal
                ? Math.Max(BarLayout.Line(layout.OriginalSize), BarLayout.Line(layout.TranslationSize))
                : BarLayout.Line(layout.TranslationSize);
            used += BarLayout.Line(layout.TranslationSize) * (layout.TranslationMaxLines - 1);
        }
        else
        {
            used = BarLayout.Line(layout.TranslationSize) * layout.TranslationMaxLines;
            if (layout.ShowOriginal)
            {
                used += BarLayout.Line(layout.OriginalSize) * layout.OriginalMaxLines + layout.RowGap;
            }
        }

        if (layout.ShowPrevious) used += BarLayout.Line(layout.PreviousSize) + layout.RowGap;

        // 三区档里曲名与艺人在左区，和中区的歌词并排，不叠在一列里 —— 两列各算各的。
        // 堆叠档里它们叠在歌词上面，算进同一列。
        var info = 0d;
        if (layout.ThreeZone)
        {
            if (layout.ShowTitle) info += BarLayout.Line(layout.TitleSize);
            if (layout.ShowMeta) info += BarLayout.Line(layout.MetaSize) + layout.RowGap;
        }
        else
        {
            if (layout.ShowTitle) used += BarLayout.Line(layout.TitleSize) + layout.RowGap;
            if (layout.ShowMeta) used += BarLayout.Line(layout.MetaSize) + layout.RowGap;
        }

        var available = height - (BarLayout.PlateInset * 2) - (layout.Padding * 2);
        Assert.True(used <= available + 0.001, $"{width}x{height}：要 {used:F1}，只有 {available:F1}");
        Assert.True(info <= available + 0.001, $"{width}x{height}：左区要 {info:F1}，只有 {available:F1}");
    }

    /// <summary>
    /// 三区档的左区只放封面与曲名、艺人，曲名不该被中区的歌词挤掉。
    /// 原来两边共用一份竖向预算：字号 20、高 134 时左区只剩一张封面，
    /// 旁边按「封面 + 列间距 + 160」给曲名留的那块地方空着（离屏目检 1591×134）。
    /// 对照：同样的高度与字号在堆叠档里曲名照旧让位给歌词 —— 那里它们叠在同一列。
    /// </summary>
    [Fact]
    public void 三区档的曲名不跟歌词抢高度()
    {
        var three = BarLayout.For(2000, 134, 20);
        var stacked = BarLayout.For(1500, 134, 20);

        Assert.True(three.ThreeZone);
        Assert.True(three.ShowTitle);
        Assert.True(three.ShowMeta);
        Assert.True(three.ShowOriginal);

        Assert.False(stacked.ThreeZone);
        Assert.False(stacked.ShowTitle);
    }

    /// <summary>
    /// 三区档下按钮在右栏的控制带里，压根不压着歌词 —— 所以极矮的宽条子上
    /// 没有理由把传输控制收掉。窄条上收掉是因为它会盖住大半句译文，
    /// 这两件事的理由完全不同，判据合并写成一个高度门槛就会把宽条子误伤。
    /// </summary>
    [Fact]
    public void 又宽又矮时传输控制照样留着()
    {
        Assert.True(BarLayout.For(2000, 96, Font).ShowMediaControls);
        Assert.False(BarLayout.For(600, 96, Font).ShowMediaControls);
    }

    /// <summary>
    /// 三区档下，两侧各留 <c>SideZoneMin</c>、中间留给歌词之后**必须还剩得下**。
    ///
    /// 这条守的是那个把三区档门槛从 860 提到 1100 的实测：中列是 Auto，
    /// 它会一直吃到 MaxWidth 为止，两侧的星列被挤到比控制带还窄，
    /// 而右对齐的控制带就朝左溢出、整段压在歌词上（860 处重叠 59px）。
    /// 门槛与 <c>SideZoneMin</c> 是一对，谁被单独调小都会把重叠放回来。
    /// </summary>
    [Theory]
    [InlineData(1703)]
    [InlineData(1800)]
    [InlineData(2000)]
    [InlineData(2400)]
    public void 三区档下两侧和中间加起来放得下(double width)
    {
        var layout = BarLayout.For(width, 200, Font);
        Assert.True(layout.ThreeZone);

        var bodyWidth = width - (BarLayout.PlateInset * 2) - (layout.Padding * 2);
        var centerMargin = layout.ColumnGap * 1.6;
        var left = bodyWidth - (layout.SideZoneMin * 2) - (centerMargin * 2);

        // 420 是"歌词主场"原来的下限；现在分三区本来就要等中列追上门槛处的堆叠档（高 200 时 927）。
        Assert.True(left >= 420, $"{width}：歌词只剩 {left:F0}");
        Assert.Equal(centerMargin, layout.CenterGutter, 9);

        // 中列的上限就是两侧让完之后剩下的那些 —— 渲染层拿它当 CenterZone.MaxWidth，
        // 比 left 大一点控制带就压到歌词上（860 那次的 bug）。
        Assert.True(layout.LyricWidth <= left + 1e-9, $"{width}：上限 {layout.LyricWidth:F1}，两侧让完只剩 {left:F1}");
        Assert.True(layout.LyricWidth >= BarLayout.For(1099, 200, Font).LyricWidth);
    }

    [Fact]
    public void 堆叠档不占两侧的地方()
    {
        // SideZoneMin 只在三区档有意义。堆叠档下它必须是 0 ——
        // 渲染层拿它去设 ColumnDefinition.MinWidth，非零会在窄条上凭空撑出两列。
        Assert.Equal(0, BarLayout.For(600, 160, Font).SideZoneMin);
        Assert.Equal(0, BarLayout.For(1200, 160, Font).SideZoneMin);  // 1100 以上还没分三区时也一样
        Assert.Equal(0, BarLayout.For(1200, 160, Font).CenterGutter);
        Assert.True(BarLayout.For(2000, 160, Font).SideZoneMin > 0);
    }
}

/// <summary>
/// 歌词条的位置校验。
///
/// 坏掉的表现是"歌词条打开了但哪儿都找不到"：窗口确实存在、确实在渲染，
/// 只是落在了一块已经不存在的屏幕上。用户能做的只有删配置文件，而他不会知道要这么做。
/// 这些情况在开发机上几乎不可能复现，只能靠这几条钉住。
/// </summary>
public class BarGeometryTests
{
    private static readonly Rect Primary = new(0, 0, 1920, 1040);
    private static readonly Rect Secondary = new(1920, 0, 2560, 1400);

    private static IReadOnlyList<Rect> Screens => [Primary, Secondary];

    [Fact]
    public void 完全落在已消失的副屏上时拽回主屏()
    {
        // 上次歌词条在副屏，这次开机只接了一块屏。
        var rect = BarGeometry.Resolve(2400, 300, 460, 148, [Primary]);

        Assert.True(Primary.Contains(rect), $"{rect} 不在主屏里");
    }

    [Fact]
    public void 副屏还在时原样保留()
    {
        var rect = BarGeometry.Resolve(2400, 300, 460, 148, Screens);

        Assert.Equal(2400, rect.Left);
        Assert.Equal(300, rect.Top);
    }

    [Fact]
    public void 故意挂在屏幕边上露一半时不强行拽回来()
    {
        // 把歌词条压在屏幕右边只露一截是合理用法，不该被"好心"地摆正。
        var rect = BarGeometry.Resolve(1920 - 260, 500, 460, 148, [Primary]);

        Assert.Equal(1920 - 260, rect.Left);
    }

    [Fact]
    public void 只露出一个角时拽回主屏()
    {
        var rect = BarGeometry.Resolve(1900, 1020, 460, 148, [Primary]);

        Assert.True(Primary.Contains(rect), $"{rect} 不在主屏里");
    }

    [Theory]
    [InlineData(double.NaN, 100)]
    [InlineData(100, double.NaN)]
    [InlineData(double.PositiveInfinity, 100)]
    public void 位置不是有限值时落到主屏右下角(double left, double top)
    {
        // Math.Clamp 对 NaN 原样返回，所以这一步必须自己判有限 ——
        // 把 NaN 赋给 Window.Left 会让窗口彻底不见。
        var rect = BarGeometry.Resolve(left, top, 460, 148, [Primary]);

        Assert.True(double.IsFinite(rect.Left) && double.IsFinite(rect.Top));
        Assert.True(Primary.Contains(rect));
        Assert.True(rect.Right < Primary.Right, "应当留一点边距");
    }

    [Theory]
    [InlineData(10, 10)]
    [InlineData(double.NaN, double.NaN)]
    [InlineData(-50, 0)]
    public void 尺寸小于下限时提到下限(double width, double height)
    {
        var rect = BarGeometry.Resolve(100, 100, width, height, [Primary]);

        Assert.True(rect.Width >= BarGeometry.MinWidth);
        Assert.True(rect.Height >= BarGeometry.MinHeight);
    }

    [Fact]
    public void 一块屏幕都报不上来时也不返回非有限值()
    {
        // 远程会话切换、显卡驱动重启时枚举显示器会短暂返回空。
        var rect = BarGeometry.Resolve(double.NaN, double.NaN, 460, 148, []);

        Assert.True(double.IsFinite(rect.Left) && double.IsFinite(rect.Top));
        Assert.True(rect.Width >= BarGeometry.MinWidth);
    }
}

/// <summary>
/// 歌词条窗口的冒烟测试。
///
/// XAML 是运行时才解析的 —— 打错一个 StaticResource 键、模板里少一个 PART，
/// 编译一路绿灯，直到用户切到歌词条模式才炸。这条把那一刻提前到 CI。
/// </summary>
public class LyricBarWindowTests
{
    [Fact]
    public void 构造歌词条窗口不抛异常()
    {
        var error = RunOnStaThread(() =>
        {
            var window = new LyricBarWindow();

            // 不 Show：Show 会真的弹一个置顶窗口出来，而且要走 OnSourceInitialized 那一套 Win32。
            // 这里只强制走一遍模板展开，触发器与资源引用都在这一步解析。
            window.Measure(new Size(460, 148));
            window.Arrange(new Rect(0, 0, 460, 148));
            window.Close();
        });

        Assert.Null(error);
    }

    [Fact]
    public void 渲染一帧不抛异常()
    {
        var error = RunOnStaThread(() =>
        {
            var window = new LyricBarWindow();
            var settings = new AppSettings();

            window.Measure(new Size(460, 148));
            window.Arrange(new Rect(0, 0, 460, 148));

            window.SetColors(LyricGloss.Core.Rendering.CoverColors.Neutral, animate: false);
            window.SetArtwork(null);
            window.Render(LyricGloss.Core.Lyrics.LyricFrame.Idle, settings);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 锁定 = 除了那把锁，整条点击穿透。那颗眼睛留在原地就是一颗**点不到**的按钮，
    /// 用户只会以为"藏起来这个功能坏了"，而它其实好好的、只是被自己的窗口挡住。
    /// </summary>
    [Fact]
    public void 锁上之后那颗眼睛要收起来()
    {
        var error = RunOnStaThread(() =>
        {
            var window = new LyricBarWindow();
            var settings = new AppSettings();

            window.Measure(new Size(460, 148));
            window.Arrange(new Rect(0, 0, 460, 148));
            window.Render(LyricGloss.Core.Lyrics.LyricFrame.Idle, settings);

            window.ApplyLock(false);
            Assert.Equal(Visibility.Visible, window.HideAppleMusicButton.Visibility);

            window.ApplyLock(true);
            Assert.Equal(Visibility.Collapsed, window.HideAppleMusicButton.Visibility);

            window.Close();
        });

        Assert.Null(error?.ToString());
    }

    /// <summary>
    /// 配色是每换一首歌按封面重算一次的，而那颗眼睛的颜色随"藏没藏"在两支笔之间切。
    /// 重算时不把状态重刷一遍，就会出现：藏着藏着切了一首歌，
    /// 按钮悄悄变回常态样子 —— 而 Apple Music 还停在屏幕外。
    ///
    /// 同一类坑这个窗口上已经踩过一次（<c>_currentBackdrop</c> 被构造时的值拽回去）。
    /// </summary>
    [Fact]
    public void 切歌重算配色不会把藏起来的状态刷掉()
    {
        var error = RunOnStaThread(() =>
        {
            var window = new LyricBarWindow();

            window.Measure(new Size(460, 148));
            window.Arrange(new Rect(0, 0, 460, 148));

            window.ApplyAppleMusicHidden(true);
            var hiddenGlyph = window.HideAppleMusicButton.Tag;
            var hiddenBrush = window.HideAppleMusicButton.Foreground;

            window.SetColors(LyricGloss.Core.Rendering.CoverColors.Neutral, animate: false);

            Assert.Equal(hiddenGlyph, window.HideAppleMusicButton.Tag);

            // 常态与非常态必须真的不一样，否则上面那条等式什么都没证明。
            window.ApplyAppleMusicHidden(false);
            Assert.NotEqual(hiddenGlyph, window.HideAppleMusicButton.Tag);
            Assert.NotEqual(hiddenBrush, window.HideAppleMusicButton.Foreground);

            window.Close();
        });

        Assert.Null(error?.ToString());
    }

    /// <summary>
    /// 窄到连传输控制都放不下时，右上角那一排也不该再多一颗 ——
    /// 它们浮在歌词上方，多一颗就多 24px 压在译文上。
    /// 托盘里那一项永远在，入口不会因此丢掉。
    /// </summary>
    [Fact]
    public void 窄到放不下传输控制时那颗眼睛也不出现()
    {
        var error = RunOnStaThread(() =>
        {
            var window = new LyricBarWindow();
            var settings = new AppSettings();

            // 没 Show 的 Window 的 ActualWidth 是 0，Measure/Arrange 给不出尺寸。
            // ApplyLayout 为首帧留了 Width/Height 兜底，这里走的就是那条路。
            window.Width = 300;
            window.Height = 108;
            window.Measure(new Size(300, 108));
            window.Arrange(new Rect(0, 0, 300, 108));
            window.Render(LyricGloss.Core.Lyrics.LyricFrame.Idle, settings);

            Assert.False(BarLayout.For(300, 108, settings.BarFontSize, hasLyric: false).ShowMediaControls);
            Assert.Equal(Visibility.Collapsed, window.HideAppleMusicButton.Visibility);

            window.Close();
        });

        Assert.Null(error?.ToString());
    }

    /// <summary>WPF 控件只能在 STA 线程上建。xunit 默认是 MTA，所以自己开一条。</summary>
    /// <summary>
    /// 三区档不是"几个 Margin 不一样"，而是同一批元素挂到了别的父节点上：
    /// 歌词搬到中轴、两簇按钮并成右侧控制带。这个搬家动作没有编译期保护 ——
    /// 摘漏一个就会抛"元素已经有逻辑父节点"，而那只在用户把窗口拉到 860 以上时才发生。
    ///
    /// 顺带钉住它**能来回搬**：只搬得过去搬不回来的话，从宽拉回窄就永远留在三区排布里。
    /// </summary>
    [Fact]
    public void 拉宽到三区档时歌词搬到中区再拉窄搬回来()
    {
        var error = RunOnStaThread(() =>
        {
            var window = new LyricBarWindow();
            var settings = new AppSettings();

            // 没 Show 过的窗口 ActualWidth 是 0，ApplyLayout 会退到 Width/Height，
            // 这正是这条测试驱动分档的那个缝。
            window.Width = 2000;
            window.Height = 240;
            window.Render(LyricGloss.Core.Lyrics.LyricFrame.Idle, settings);

            Assert.Same(window.CenterZone, window.LyricZone.Parent);
            Assert.Equal(3, window.RightZone.Children.Count);
            Assert.False(window.TextColumn.Children.Contains(window.LyricZone));

            window.Width = 460;
            window.Height = 148;
            window.Render(LyricGloss.Core.Lyrics.LyricFrame.Idle, settings);

            Assert.Same(window.TextColumn, window.LyricZone.Parent);
            Assert.Empty(window.RightZone.Children);

            // 回到堆叠档之后那两簇必须重新压在歌词上方 ——
            // 顺序反了它们会被歌词盖住，而那在离屏目检里看起来像是"按钮没画出来"。
            var body = window.Body.Children;
            Assert.True(body.IndexOf(window.ControlsScrim) > body.IndexOf(window.LeftZone));
            Assert.True(body.IndexOf(window.MediaScrim) > body.IndexOf(window.LeftZone));

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 三区档下右侧控制带**绝不能压在歌词上**。
    ///
    /// 这条是从真机反馈倒推出来的：用户拖宽窗口时"右边一直在闪烁抽风"。
    /// 离屏扫 820→1700 才看清 —— 中列是 Auto，它一直吃到自己的 MaxWidth 为止，
    /// 两侧星列被挤到 186px 而右对齐的控制带要 242px，差额朝左溢出，
    /// 整段盖在歌词上；重叠量随宽度连续变，看起来就是抽风。
    ///
    /// **纯算术测不出这条**：它是 WPF 星列分配与我们那个上限算式之间的一致性问题，
    /// 只有真的 Measure/Arrange 一遍、量出三个区的实际边界才看得见。
    /// </summary>
    [Theory]
    [InlineData(1703)]  // 高 200 时从这里起分三区
    [InlineData(1800)]
    [InlineData(1990)]
    [InlineData(2400)]
    public void 三区档下控制带不会压在歌词上(double width)
    {
        var error = RunOnStaThread(() =>
        {
            const double height = 200;
            var window = new LyricBarWindow();
            var settings = new AppSettings();

            window.Width = width;
            window.Height = height;

            // 刻意用一句长歌词：短句怎么排都不会重叠，这个 bug 只在中列
            // 真的想吃满 MaxWidth 的时候才现形。
            var frame = new LyricGloss.Core.Lyrics.LyricFrame(
                new LyricGloss.Core.Interop.TrackInfo("窓辺の時計", "試験用の楽団。", "窓辺の時計 - Single"),
                "いつもの道は 街灯さえも静かで 歩き慣れた夜が伸びている",
                "平常走的路 连路灯都很安静 走惯了的夜晚一直延伸着",
                12,
                LyricGloss.Core.Lyrics.LyricSourceKind.Live,
                LyricGloss.Core.Lyrics.TimelineConfidence.Unknown,
                IsPlaying: true);

            window.SetColors(LyricGloss.Core.Rendering.CoverColors.Neutral, animate: false);
            window.Render(frame, settings);

            var root = (FrameworkElement)window.Content;
            root.Measure(new Size(width, height));
            root.Arrange(new Rect(0, 0, width, height));
            root.UpdateLayout();

            var lyricRight = Right(window.LyricZone, root);
            var bandLeft = Left(window.RightZone, root);
            var lyricLeft = Left(window.LyricZone, root);
            var infoRight = Right(window.LeftZone, root);

            Assert.True(bandLeft > lyricRight, $"{width}：控制带从 {bandLeft:F0} 起，歌词到 {lyricRight:F0}");
            Assert.True(lyricLeft > infoRight, $"{width}：歌词从 {lyricLeft:F0} 起，曲目信息到 {infoRight:F0}");

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 用户反馈的那一条（2026-11-24，1122×134、字号 20）：原来刚过 1100 就进三区档，长句被放进 491 宽的中列截掉半句。
    /// 现在过了 1100 还是堆叠档，歌词跟在封面右边、宽度停在 1100 那一刻的值（948），一点不比 1099 时少。
    ///
    /// 要真的 Measure/Arrange 一遍量：歌词区停住时靠左（Stretch 加上限会让它在列里居中），
    /// 而且频谱跟着歌词停，不从歌词右边那一大片空白里穿过去。
    /// </summary>
    [Theory]
    [InlineData(1122, 134)]
    [InlineData(1500, 134)]
    [InlineData(1600, 200)]
    public void 过了门槛还没分三区时歌词跟在封面右边宽度不缩(double width, double height)
    {
        var error = RunOnStaThread(() =>
        {
            var window = new LyricBarWindow();
            var settings = new AppSettings { BarFontSize = 20 };

            window.Width = width;
            window.Height = height;

            // 一句很长的英文：原来在 1122 宽时被截成「…more or le…」那种样子。自己写的句子，不是任何歌的歌词。
            var frame = new LyricGloss.Core.Lyrics.LyricFrame(
                new LyricGloss.Core.Interop.TrackInfo("Porch Light", "示例艺人", "示例专辑"),
                "I kept the porch light burning every single night you said that you would come back home to me again",
                "你说会回家的每一个夜晚，我都让门廊的灯一直亮着",
                3,
                LyricGloss.Core.Lyrics.LyricSourceKind.Live,
                LyricGloss.Core.Lyrics.TimelineConfidence.Unknown,
                IsPlaying: true);

            window.SetColors(LyricGloss.Core.Rendering.CoverColors.Neutral, animate: false);
            window.Render(frame, settings);

            var root = (FrameworkElement)window.Content;
            root.Measure(new Size(width, height));
            root.Arrange(new Rect(0, 0, width, height));
            root.UpdateLayout();

            var layout = BarLayout.For(width, height, 20, hasLyric: true);
            var atThreshold = BarLayout.For(1099, height, 20, hasLyric: true);

            Assert.False(layout.ThreeZone);
            Assert.Same(window.TextColumn, window.LyricZone.Parent);

            var lyricLeft = Left(window.LyricZone, root);
            var lyricWidth = Right(window.LyricZone, root) - lyricLeft;
            var coverRight = Right(window.CoverHost, root);

            Assert.True(lyricLeft >= coverRight, $"{width}：歌词从 {lyricLeft:F0} 起，封面到 {coverRight:F0}");
            Assert.True(lyricLeft - coverRight <= layout.ColumnGap + 1, $"{width}：歌词离封面 {lyricLeft - coverRight:F0}，不是贴着它");
            // 卡住歌词的是那个上限（不是列宽），上限不比 1099 时给的少。
            // 实际宽度是折行后最长那一行的宽，比上限少一个词以内的余量，所以只拿它对上限、对「明显比原来的中列宽」。
            Assert.Equal(layout.LyricWidth, window.LyricZone.MaxWidth);
            Assert.True(layout.LyricWidth >= atThreshold.LyricWidth, $"{width}：上限 {layout.LyricWidth:F1}，1099 宽时给 {atThreshold.LyricWidth:F1}");
            Assert.True(window.TextColumn.ActualWidth >= layout.LyricWidth, $"{width}：列只有 {window.TextColumn.ActualWidth:F1}");
            Assert.True(lyricWidth <= layout.LyricWidth + 0.5, $"{width}：歌词区 {lyricWidth:F1}，上限 {layout.LyricWidth:F1}");
            Assert.True(lyricWidth >= layout.LyricWidth * 0.85, $"{width}：一长句只铺开 {lyricWidth:F1}，上限 {layout.LyricWidth:F1}");

            var lane = window.Spectrum.Lane;
            Assert.True(lane.Right - lane.Left <= layout.LyricWidth + 0.5, $"{width}：频谱 {lane.Right - lane.Left:F0} 宽，歌词只有 {layout.LyricWidth:F0}");

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 缩放期间挂在 HWND 上那个圆角区域的半径。
    ///
    /// 它必须**大于等于**内容画的圆角加上那圈透明留白 —— 小了的话区域会切进 Plate，
    /// 稳态下就把窗口的圆角削掉一块（一个"平时就在的"缺陷，比原来那个只在拖动时闪的还糟）。
    ///
    /// 期望值这里是**手写死的**，不是用实现里那个算式再算一遍。上一次
    /// 「算出来放得下」那条测试就是因为照抄了实现的错公式而一直是绿的。
    /// </summary>
    [Theory]
    [InlineData(14.0, 1.0, 600, 200, 20)]    // 14 + 6
    [InlineData(18.0, 1.0, 600, 200, 24)]    // 用户实际配置的圆角
    [InlineData(18.0, 1.5, 600, 200, 36)]    // 150% DPI：(18+6) 的 1.5 倍
    [InlineData(0.0, 1.0, 600, 200, 6)]      // 圆角关到 0，区域仍要盖住那圈留白
    [InlineData(14.0, 1.0, 600, 24, 12)]     // 短边只有 24：封顶到一半，否则四个角会咬在一起
    public void 缩放期间那个圆角区域不会切进卡片(
        double cornerRadius, double dpiScale, int width, int height, int expected) =>
        Assert.Equal(expected, LyricBarWindow.SizingRegionRadius(cornerRadius, dpiScale, width, height));

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    public void 拿不到DPI时区域半径退回一倍(double dpiScale)
    {
        // _dpiScale 在 OnSourceInitialized 之前是 0。那时候真去挂区域会算出半径 0，
        // 也就是一个**直角**的裁刀 —— 那正是我们要挡的东西，不能让它从这条路溜回来。
        Assert.Equal(24, LyricBarWindow.SizingRegionRadius(18.0, dpiScale, 600, 200));
    }

    /// <summary>
    /// 抖动那一层真的把渐变的带状条纹打散了。
    ///
    /// 默认渐变 #27272B → #17171A 只差 16 个色阶却要铺满整条对角线，
    /// 而分层窗口的表面是 BGRA32（每通道 8 位，10bit 显示器也改变不了这一点）——
    /// 于是平均三四十像素才跳一阶，肉眼看到的就是一条条灰带。
    ///
    /// **这条量的是渲染结果，不是配置。** 光断言 Dither.Visibility 是没用的：
    /// 平铺单元一旦被 DPI 缩放插值抹平，那一层就照样画着、却一点抖动也没有了，
    /// 而那种失效从任何属性上都看不出来。所以这里离屏渲一遍、
    /// 数中间一行「连续相同的 R 值」最长能跑多远 —— 无抖动时那就是一条带的宽度。
    ///
    /// 顺带把关掉抖动的那一次也量了：不比一遍的话，这条测试在
    /// 「WPF 哪天自己不产生条纹了」的时候会变成一条永远绿的空测试。
    /// </summary>
    [Fact]
    public void 抖动把渐变的带状条纹打散了()
    {
        var error = RunOnStaThread(() =>
        {
            var withoutDither = LongestFlatRun(dither: false);
            var withDither = LongestFlatRun(dither: true);

            Assert.True(withoutDither >= 30, $"没抖动时最长平台只有 {withoutDither}px —— 这一行本该量到明显的条纹");
            Assert.True(withDither <= 20, $"抖动之后最长平台还有 {withDither}px");
            Assert.True(withDither * 2 <= withoutDither, $"{withoutDither}px → {withDither}px，改善不够明显");
        });

        Assert.Null(error);
    }

    private static LyricGloss.Core.Lyrics.LyricFrame LyricLine(string original, string translation) => new(
        new LyricGloss.Core.Interop.TrackInfo("Nowhere Elevator", "Artist", "Album"),
        original, translation, 3,
        LyricGloss.Core.Lyrics.LyricSourceKind.Live,
        LyricGloss.Core.Lyrics.TimelineConfidence.Unknown,
        IsPlaying: true);

    private static void LayOut(LyricBarWindow window, double width, double height)
    {
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
    }

    /// <summary>
    /// 换一句歌词要启动粒子消散；第一句出现时（上一句是空的）不播。
    ///
    /// 这条钉的是一个真实踩过的坑：第一版用 VisualBrush 把歌词区画到原点再拍照，
    /// 拍出来是一张白纸（VisualBrush 的内容要等下一轮渲染才生效），
    /// 于是快照里一颗粒子都拆不出来、效果永远不启动 —— 编译、运行、日志全都一声不吭。
    /// </summary>
    [Fact]
    public void 换一句歌词会启动粒子消散()
    {
        var error = RunOnStaThread(() =>
        {
            var window = new LyricBarWindow { Width = 620, Height = 148 };
            var settings = new AppSettings();
            window.SetColors(LyricGloss.Core.Rendering.CoverColors.Neutral, animate: false);

            window.Render(LyricLine("いつもの道は 街灯さえも静かで", "平常走的路 连路灯都很安静"), settings);
            Assert.False(window.Dissolve.IsRunning);   // 第一句：没有旧的可化
            LayOut(window, 620, 148);

            window.Render(LyricLine("あしたは 傘を 持っていこう", "明天 把伞带上吧"), settings);

            // 系统关了「动画效果」时必须不播 —— 那是使用者明确说过不要动的。
            Assert.Equal(SystemParameters.ClientAreaAnimation, window.Dissolve.IsRunning);
            if (window.Dissolve.IsRunning) Assert.NotNull(window.LyricZone.OpacityMask);

            window.Close();

            // 关窗必须把 CompositionTarget.Rendering 退订掉，否则静态事件攥着整个窗口不放。
            Assert.False(window.Dissolve.IsRunning);
            Assert.Null(window.LyricZone.OpacityMask);
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 扫描线两侧该是什么样：**左边旧字已经没了，右边旧字还在。**
    ///
    /// 这里让新的一句是空的，于是左边剩下的只有飘散的粒子、右边是完整的旧字，
    /// 亮度应当差出一大截。擦除遮罩的渐变方向一旦写反，两边会整个对调 ——
    /// 那种错编译不报、运行不报，只有看屏幕才发现。
    /// </summary>
    [Fact]
    public void 消散时扫描线左边的旧字已经擦掉右边还在()
    {
        var error = RunOnStaThread(() =>
        {
            if (!SystemParameters.ClientAreaAnimation) return;

            const int Width = 620, Height = 148;
            var window = new LyricBarWindow { Width = Width, Height = Height };
            var settings = new AppSettings();
            window.SetColors(LyricGloss.Core.Rendering.CoverColors.Neutral, animate: false);

            window.Render(LyricLine("いつもの道は 街灯さえも静かで", "平常走的路 连路灯都很安静"), settings);
            LayOut(window, Width, Height);
            window.Render(LyricLine(string.Empty, string.Empty), settings);
            LayOut(window, Width, Height);

            var dissolve = window.Dissolve;
            Assert.True(dissolve.IsRunning);

            // 同一个窗口量两次：进度 0（旧字完整）与进度 0.6。扫描线定在 0.6 那一刻的位置，
            // 两次都量它左右两侧同样的两段。
            //
            // **不拿左右两边互相比**：扫描线刚扫过的地方粒子正亮着（寿命 250–500ms），
            // 左边的亮度能有右边的一半以上，那不是遮罩反了。跟自己的进度 0 比才稳：
            // 左边应当明显变暗、右边应当基本不变。遮罩一旦写反，两条会同时红。
            var later = dissolve.SweepMilliseconds * 0.6;
            var front = dissolve.FrontAt(later);

            var root = (FrameworkElement)window.Content;
            var rootOffset = VisualTreeHelper.GetOffset(root);
            var toRoot = dissolve.TransformToAncestor(root);
            var frontX = (int)(toRoot.Transform(new Point(front, 0)).X + rootOffset.X);
            var band = toRoot.TransformBounds(dissolve.SnapshotRect);
            var top = (int)(band.Top + rootOffset.Y);
            var bottom = (int)(band.Bottom + rootOffset.Y);
            var inkLeft = (int)(band.Left + rootOffset.X);

            const int Gap = 24, Span = 60;
            var leftFrom = Math.Max(inkLeft, frontX - Gap - Span);

            (double Left, double Right) Measure(double elapsedMs)
            {
                dissolve.ElapsedOverride = elapsedMs;
                dissolve.InvalidateVisual();
                LayOut(window, Width, Height);

                // RenderTargetBitmap.Render(root) 会带上 root 自己在窗口里的那段偏移，上面已经算进去了。
                var bitmap = new RenderTargetBitmap(Width, Height, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(root);
                var pixels = new byte[Width * Height * 4];
                bitmap.CopyPixels(pixels, Width * 4, 0);

                double Sum(int from, int to)
                {
                    double sum = 0;
                    for (var y = Math.Max(0, top); y < Math.Min(Height, bottom); y++)
                    {
                        for (var x = Math.Max(0, from); x < Math.Min(Width, to); x++)
                        {
                            sum += Math.Max(0, pixels[((y * Width) + x) * 4 + 2] - 80);
                        }
                    }

                    return sum;
                }

                return (Sum(leftFrom, frontX - Gap), Sum(frontX + Gap, frontX + Gap + Span));
            }

            var before = Measure(0);
            var during = Measure(later);

            Assert.True(before.Left > 0 && before.Right > 0, "旧的一句在进度 0 时两侧就没有字 —— 取样的位置不对");
            Assert.True(during.Left < before.Left * 0.75,
                $"扫描线左边：进度 0 时 {before.Left:F0}，0.6 时 {during.Left:F0} —— 扫过的旧字没擦掉，或者遮罩方向反了");
            Assert.True(during.Right > before.Right * 0.9,
                $"扫描线右边：进度 0 时 {before.Right:F0}，0.6 时 {during.Right:F0} —— 还没扫到的旧字被提前擦了");

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 离屏渲一张，数中间一行里「连续相同的 R 值」最长跑多少像素。
    /// 96 DPI 是刻意的：噪点的平铺单元按 DPI 换算成绝对尺寸，
    /// 渲染 DPI 一旦对不上就会被插值抹平，那就不是在量抖动了。
    /// </summary>
    private static int LongestFlatRun(bool dither)
    {
        const int Width = 900;
        const int Height = 200;

        var window = new LyricBarWindow { Width = Width, Height = Height };
        window.SetColors(LyricGloss.Core.Rendering.CoverColors.Neutral, animate: false);
        window.Render(LyricGloss.Core.Lyrics.LyricFrame.Idle, new AppSettings());
        window.Dither.Visibility = dither ? Visibility.Visible : Visibility.Collapsed;

        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(Width, Height));
        root.Arrange(new Rect(0, 0, Width, Height));
        root.UpdateLayout();

        var bitmap = new RenderTargetBitmap(Width, Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);

        var stride = Width * 4;
        var pixels = new byte[stride * Height];
        bitmap.CopyPixels(pixels, stride, 0);

        var row = Height / 2;
        var longest = 0;
        var run = 1;

        // 左右各让开 40px：那里是圆角与投影，不是渐变本身。
        for (var x = 41; x < Width - 40; x++)
        {
            var current = pixels[(row * stride) + (x * 4) + 2];
            var previous = pixels[(row * stride) + ((x - 1) * 4) + 2];

            if (current == previous)
            {
                run++;
            }
            else
            {
                longest = Math.Max(longest, run);
                run = 1;
            }
        }

        window.Close();
        return Math.Max(longest, run);
    }

    private static double Left(FrameworkElement el, FrameworkElement root) =>
        el.TransformToAncestor(root).Transform(new System.Windows.Point(0, 0)).X;

    private static double Right(FrameworkElement el, FrameworkElement root) =>
        Left(el, root) + el.ActualWidth;

    // 超时算失败而不是悄悄通过：见 StaThread。
    private static Exception? RunOnStaThread(Action action) => StaThread.Run(action);
}
