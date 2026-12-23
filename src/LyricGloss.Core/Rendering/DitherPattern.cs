namespace LyricGloss.Core.Rendering;

/// <summary>
/// 抖动噪点：一张平铺用的小图，用来打散 8bit 渐变的带状条纹。
///
/// **为什么需要它。** 歌词条的非亚克力档是 per-pixel-alpha 分层窗口
/// （<c>AllowsTransparency=True</c> → <c>UpdateLayeredWindow</c>），那张表面是
/// BGRA32 —— 每通道 8 位，10bit 显示器也改变不了这一点。而默认那组渐变
/// <c>#27272B → #17171A</c> 只差 16 个色阶，却要铺满整条对角线：
/// 539x134 的窗口上对角线约 555px，**平均 35 像素才跳一阶**，肉眼一眼看得出来。
/// 真机反馈原话：「默认背景的灰度一格一格的」。
///
/// 加更多渐变节点没有用（量化跟节点数无关），换 <c>ScRgbLinearInterpolation</c>
/// 也没有用（它改的是插值曲线，不是位深）。唯一的解法是抖动：给每个像素加一点
/// 幅度约 ±1 色阶的随机扰动，让硬边界变成一条随机过渡带，眼睛自己会平均掉。
///
/// <para>
/// **两个方向的振幅必须分开算，而且和底色有关。** WPF 是按
/// <c>结果 = a·叠加色 + (1-a)·底色</c> 混的：在很暗的底色上，
/// 一格 alpha 的**白**能把通道抬起将近一个色阶（<c>(255-底)/255</c>），
/// 而一格 alpha 的**黑**只能压下去零点几（<c>底/255</c>）。
/// 两边用同一个振幅的话，噪点的均值就不是零 —— 整个窗口会被整体提亮或压暗，
/// 那比原来的条纹更糟，因为它不显眼却一直在。
/// </para>
/// </summary>
public static class DitherPattern
{
    /// <summary>
    /// 平铺单元的边长。128 足够让重复周期看不出来，一张图 64KB，切歌重算一次可以忽略。
    /// </summary>
    public const int Size = 128;

    /// <summary>目标振幅（色阶）。1.2 是「够打散一阶、又还没到看得见颗粒」的位置。</summary>
    private const double TargetLevels = 1.2;

    /// <summary>
    /// 固定种子。噪点必须**每次都一样** —— 每次重算换一批的话，
    /// 切歌那 800ms 的配色过渡里整面背景会跟着沙沙动一下。
    /// </summary>
    private const int Seed = 20260901;

    /// <summary>
    /// 按底色的明度生成一张 <c>Bgra32</c> 的噪点图（直通 alpha，不是预乘）。
    /// </summary>
    /// <param name="baseLevel">
    /// 底色的代表明度（0-255）。渐变两端取中值即可 —— 振幅在整段上的偏差
    /// 不到半个色阶，而抖动本来就只需要「大致对」。
    /// </param>
    public static byte[] Create(byte baseLevel)
    {
        // 一格 alpha 能挪动 span/255 个色阶，所以要凑够 TargetLevels 需要这么多格。
        var up = AlphaFor(255 - baseLevel);
        var down = AlphaFor(baseLevel);

        var random = new Random(Seed);
        var data = new byte[Size * Size * 4];

        for (var i = 0; i < Size * Size; i++)
        {
            var lighten = random.Next(2) == 0;
            var alpha = (byte)random.Next(0, (lighten ? up : down) + 1);
            var tone = lighten ? (byte)255 : (byte)0;

            var offset = i * 4;
            data[offset] = tone;        // B
            data[offset + 1] = tone;    // G
            data[offset + 2] = tone;    // R
            data[offset + 3] = alpha;
        }

        return data;
    }

    /// <summary>
    /// 要挪动 <see cref="TargetLevels"/> 个色阶需要几格 alpha。
    /// <paramref name="span"/> 是这个方向上还剩多少余量（往亮是 <c>255-底</c>，往暗是 <c>底</c>）。
    ///
    /// 余量为 0 时怎么加都动不了，返回 1 只是为了不产出 0 长度的取值区间。
    /// 上限 64 挡的是纯黑/纯白底色那种极端：那时候另一个方向根本推不动，
    /// 放任它算出几百格只会让噪点在**能动的那一侧**炸开。
    /// </summary>
    private static int AlphaFor(int span) =>
        span <= 0 ? 1 : Math.Clamp((int)Math.Round(TargetLevels * 255.0 / span), 1, 64);
}
