namespace LyricGloss.Core.Rendering;

/// <summary>
/// 歌词条上一行放不下时的横向滚动（跑马灯）。设计稿 Design 画布「歌词条 · 放不下时滚动」，
/// 在三种滚法里选了 **A 读完停住**，参数取画布的默认值：
/// 句首停 <see cref="LeadSeconds"/> 秒，每秒 <see cref="Speed"/> DIP 匀速往左走，走到句尾就停在那儿，**不回头、不循环**；
/// 被遮住的那一侧渐隐 <see cref="Fade"/> DIP；原文与译文各走各的（同样的速度，谁短谁先停）。
/// 从右到左的句子（阿拉伯语、希伯来语）整个镜像：句首在右端，先露右端，往右走着把左边的后半句露出来。
///
/// 纯函数：只吃「还差多少没露出来」与「这一句开始滚了多久」。渲染层（<c>MarqueeLane</c>）每帧问一次。
/// 不看歌唱进度、不知道这一句要唱多久 —— 拿时间轴去定速度就是在预测下一句什么时候来（硬约束 3）。
/// </summary>
public static class MarqueeMath
{
    /// <summary>句首停多久再开始走（秒）。先让人读到句首。</summary>
    public const double LeadSeconds = 1.0;

    /// <summary>走多快（DIP / 秒）。画布上的「中 45」。</summary>
    public const double Speed = 45;

    /// <summary>被遮住的那一侧渐隐多宽（DIP）。画布上的「20」。</summary>
    public const double Fade = 20;

    /// <summary>
    /// 比这还少的溢出当作放得下：布局取整、字形外伸会造成零点几 DIP 的「放不下」，为它滚一下只会让字抖一下。
    /// </summary>
    public const double MinOverflow = 0.5;

    /// <summary>这一行要不要滚。</summary>
    public static bool Scrolls(double overflow) => double.IsFinite(overflow) && overflow > MinOverflow;

    /// <summary>
    /// 已经走了多少（≥ 0，从句首那一头算起，不分方向）。放得下时恒为 0；句首停够之后按 <see cref="Speed"/> 走，
    /// 到 <paramref name="overflow"/> 为止。
    /// </summary>
    /// <param name="overflow">字的全宽减去这一行的宽（DIP）。</param>
    /// <param name="elapsedSeconds">这一句开始显示之后过了多久（只在出帧时累加，见 <c>MarqueeLane.Advance</c>）。</param>
    public static double Offset(double overflow, double elapsedSeconds)
    {
        if (!Scrolls(overflow) || !double.IsFinite(elapsedSeconds)) return 0;
        var moving = Math.Max(0, elapsedSeconds - LeadSeconds) * Speed;
        return Math.Min(overflow, moving);
    }

    /// <summary>还在动（句首停着也算）。走完了就不再要帧。</summary>
    public static bool Moving(double overflow, double elapsedSeconds) =>
        Scrolls(overflow) && double.IsFinite(elapsedSeconds) && elapsedSeconds < LeadSeconds + (overflow / Speed);

    /// <summary>
    /// 左边遮住了多少（= 字往左挪了多少）：从左到右的句子就是走过的 <paramref name="offset"/>；
    /// 从右到左的句子一开始左边遮着全部溢出（右端的句首露着），走多少露多少。两端的渐隐、光的边界都按它算。
    /// </summary>
    public static double HiddenLeft(double overflow, double offset, bool rightToLeft)
    {
        if (!rightToLeft) return offset;
        return Scrolls(overflow) ? overflow - Math.Clamp(double.IsFinite(offset) ? offset : 0, 0, overflow) : 0;
    }

    /// <summary>
    /// 两端各渐隐多宽。只在那一侧真有字被遮住时才隐：没开始走时左边是句首、一点不隐；
    /// 走到头时右边是句尾、一点不隐。宽度随遮住的量从 0 长到 <see cref="Fade"/>，开始走和走到头那一下没有台阶。
    /// </summary>
    /// <param name="offset">左边遮住了多少，见 <see cref="HiddenLeft"/>。</param>
    public static (double Left, double Right) Fades(double overflow, double offset)
    {
        if (!Scrolls(overflow)) return (0, 0);
        offset = Math.Clamp(double.IsFinite(offset) ? offset : 0, 0, overflow);
        return (Math.Min(Fade, offset), Math.Min(Fade, overflow - offset));
    }

    /// <summary>
    /// 副歌光在这一行里可以亮到哪（相对这一行的左右边，DIP；负数 = 往行外伸出去）。
    ///
    /// 光是照着整句字（连没露出来的那截）算的，跟着字平移。被遮住的字周围不该有光，
    /// 所以光在被遮住的那一侧也要收到行边、跟字一起渐隐；没有字被遮住的那一侧照旧往外晕开 <paramref name="reach"/>。
    /// 从「整圈光晕都露着」到「收到行边」随遮住的量连续过渡（遮住多少、光就往里收多少），不会在开始走的那一刻整截切掉。
    /// </summary>
    /// <param name="width">这一行的宽（DIP）。</param>
    /// <param name="offset">左边遮住了多少，见 <see cref="HiddenLeft"/>。</param>
    /// <param name="reach">光晕往字外伸出去多远（DIP）。</param>
    /// <returns>可见区间的左右端与两端各渐隐多宽；放得下时左右端就是整圈光晕的范围。</returns>
    public static (double Left, double Right, double FadeLeft, double FadeRight) GlowWindow(
        double width, double overflow, double offset, double reach)
    {
        reach = Math.Max(0, double.IsFinite(reach) ? reach : 0);
        if (!Scrolls(overflow)) return (-reach, width + reach, 0, 0);

        offset = Math.Clamp(double.IsFinite(offset) ? offset : 0, 0, overflow);
        var (fadeLeft, fadeRight) = Fades(overflow, offset);
        var left = -Math.Max(0, reach - offset);
        var right = width + Math.Max(0, reach - (overflow - offset));
        return (left, right, fadeLeft, fadeRight);
    }
}
