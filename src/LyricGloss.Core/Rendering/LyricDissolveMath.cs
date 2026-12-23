namespace LyricGloss.Core.Rendering;

/// <summary>
/// 一颗粒子。坐标与尺寸是 DIP（相对快照左上角），速度是 DIP/秒，寿命是秒。
/// 颜色是直通 alpha 的 ARGB。什么时候被放出来不存在这里 —— 那取决于扫描线怎么走，
/// 而扫描线的终点要等新的一句排好版才知道。
/// </summary>
public readonly record struct DissolveParticle(
    float X,
    float Y,
    float Size,
    uint Argb,
    float Life,
    float VelocityX,
    float VelocityY);

/// <summary>从一张快照里拆出来的粒子，以及墨迹（有字的地方）的左右边界。</summary>
public sealed record DissolveSeed(DissolveParticle[] Particles, double InkLeft, double InkRight)
{
    public static readonly DissolveSeed Empty = new([], 0, 0);

    public bool IsEmpty => Particles.Length == 0;
}

/// <summary>
/// 一次换行里扫描线怎么走：字那一段 [<see cref="Start"/>, <see cref="End"/>] 用 <see cref="TextMs"/>，
/// 两头各外扩 <see cref="Bleed"/>（DIP，副歌辉光比字宽出一圈），每截外扩走 <see cref="RollMs"/>。
///
/// **外扩那两截是固定的短时长，不跟字上的速度走。** 第一版按 (跨度 + 2·bleed) / 跨度 同比拉长，
/// 字上的速度确实没变，但扫描线要先以同样的慢速空走 48 DIP 才碰到字 —— 这段时间里新句整块藏着、
/// 旧句原样停着，延迟 = 48 × 扫描时长 / 跨度，句子越短越长（短句本来就用最长的 620ms）：
/// 跨度 120 晚 248ms、60 晚 496ms、40 晚 744ms（整段 2108ms，不带外扩是 620ms）。
/// 副歌里一串短句时下一次换行往往比新句露出来还早，歌词条在副歌段明显慢半拍。
/// 现在每截最多 <see cref="LyricDissolveMath.MaxBleedRollMs"/>，字那一段的起止时刻与不带外扩时最多差这么多。
///
/// 擦旧字、揭新字、放粒子、两层辉光遮罩、频谱那道光全部走这一个映射 —— 仍然只有一条扫描线。
/// </summary>
public readonly record struct SweepPath(double Start, double End, double TextMs, double Bleed, double RollMs)
{
    /// <summary>按两句的跨度与字那一段的时长排出一条路径。<paramref name="bleed"/> 为 0 时与不外扩逐位相同。</summary>
    public static SweepPath Of(double start, double end, double textMs, double bleed)
    {
        var b = double.IsFinite(bleed) && bleed > 0 ? bleed : 0;
        return new SweepPath(start, end, textMs, b, LyricDissolveMath.BleedRollMs(b, end - start, textMs));
    }

    private bool Bleeds => Bleed > 0 && RollMs > 0;

    /// <summary>整段扫完要多久：字那一段 + 两截外扩。</summary>
    public double TotalMs => Bleeds ? TextMs + (2 * RollMs) : TextMs;

    /// <summary>第 <paramref name="elapsedMs"/> 毫秒时扫描线在哪（与 Start/End 同一坐标系）。</summary>
    public double FrontAt(double elapsedMs)
    {
        if (!Bleeds) return LyricDissolveMath.Front(Start, End, TextMs, elapsedMs);

        if (elapsedMs < RollMs) return Start - Bleed + (Bleed * Math.Max(0, elapsedMs) / RollMs);

        var t = elapsedMs - RollMs;
        if (t < TextMs) return LyricDissolveMath.Front(Start, End, TextMs, t);

        return End + (Bleed * Math.Min(1, (t - TextMs) / RollMs));
    }

    /// <summary>扫描线走到 <paramref name="x"/> 是在第几毫秒（<see cref="FrontAt"/> 的反函数）。</summary>
    public double ReachedAt(double x)
    {
        if (!Bleeds) return LyricDissolveMath.ReachedAt(x, Start, End, TextMs);

        if (x <= Start) return Math.Clamp((x - (Start - Bleed)) / Bleed, 0, 1) * RollMs;
        if (x <= End) return RollMs + LyricDissolveMath.ReachedAt(x, Start, End, TextMs);
        return RollMs + TextMs + (Math.Clamp((x - End) / Bleed, 0, 1) * RollMs);
    }
}

/// <summary>
/// 歌词换行时「从左往右化成粒子」的那套数。全部是纯函数，WPF 那一层只管画。
///
/// 效果的构成：换行那一刻给旧的一句拍一张快照；一条竖直的扫描线从墨迹左端走到右端，
/// 扫过的地方旧字消失、变成粒子往右上飘散淡出，扫描线左边同时揭示出新的一句。
/// </summary>
public static class LyricDissolveMath
{
    /// <summary>短句（墨迹宽度不超过这个数）用最长的扫描时长。</summary>
    public const double ShortWidth = 120;

    /// <summary>长句（墨迹宽度达到这个数）用最短的扫描时长。</summary>
    public const double LongWidth = 720;

    /// <summary>
    /// 短句扫完要多久。用户反馈是「长的句子消失快一点短的慢点」——
    /// 所以时长是**随宽度递减**的，不是恒速扫：短句慢慢化掉才看得清，
    /// 长句本来就是唱得快的地方，拖着不走会压到下一句。
    /// </summary>
    public const double ShortSweepMs = 620;

    /// <summary>长句扫完要多久。</summary>
    public const double LongSweepMs = 300;

    /// <summary>粒子被扫描线放出来之后最长活多久。整段效果 = 扫描时长 + 这个。</summary>
    public const double MaxParticleLifeMs = 500;

    /// <summary>
    /// 扫描线外扩（副歌辉光换行时两头各多走 48 DIP）那一截最多走多久。见 <see cref="SweepPath"/>：
    /// 按字上的速度走的话短句要晚好几百毫秒才开始换字。60ms 约 4 帧，够让光晕边缘不是一下子被切掉。
    /// </summary>
    public const double MaxBleedRollMs = 60;

    /// <summary>
    /// 外扩那一截走多久：按字上的速度走完 <paramref name="bleed"/> 要的时间，但不超过 <see cref="MaxBleedRollMs"/>。
    /// 宽句子字上本来就快，外扩那截照原速走；短句夹到上限，不再空等。
    /// </summary>
    public static double BleedRollMs(double bleed, double span, double textMs)
    {
        if (!(bleed > 0) || !(span > 0) || !(textMs > 0) || !double.IsFinite(bleed)) return 0;
        return Math.Min(bleed * textMs / span, MaxBleedRollMs);
    }

    /// <summary>扫描线那道边的软过渡宽度（DIP）。硬边看着像被刀切掉，不像化开。</summary>
    public const double SoftEdge = 18;

    /// <summary>粒子格子的边长（DIP）。2 是「看得出是颗粒、又不至于糊成一片」的位置。</summary>
    public const double CellDip = 2;

    /// <summary>低于这个 alpha 的像素不算墨迹：文字抗锯齿的那一圈淡边拆出来只会是一层雾。</summary>
    public const byte InkAlphaThreshold = 48;

    /// <summary>
    /// 扫描线从墨迹左端走到右端要多久（毫秒）。
    /// 在 <see cref="ShortWidth"/> 与 <see cref="LongWidth"/> 之间线性过渡，两头夹住。
    /// </summary>
    public static double SweepMilliseconds(double inkWidth)
    {
        if (!double.IsFinite(inkWidth) || inkWidth <= ShortWidth) return ShortSweepMs;
        if (inkWidth >= LongWidth) return LongSweepMs;

        // 先乘后除，端点上逐位落在两个常数上。
        return ShortSweepMs + ((inkWidth - ShortWidth) * (LongSweepMs - ShortSweepMs) / (LongWidth - ShortWidth));
    }

    /// <summary>
    /// 从一张 <c>Pbgra32</c>（预乘 alpha）快照里拆粒子。
    ///
    /// 按 <see cref="CellDip"/> 划格，每格取 alpha 最大的那个像素：
    /// 取格心的话，细笔画（1px 的横）会大面积漏掉，拆出来的字缺胳膊少腿。
    /// 超过 <paramref name="maxParticles"/> 时随机抽稀而不是截断 ——
    /// 截断会只留下左边那几个字的粒子，右半句直接凭空消失。
    /// </summary>
    /// <param name="pixels">快照像素，逐行、每像素 4 字节 BGRA，预乘 alpha。</param>
    /// <param name="dpiScale">快照的像素 / DIP 比例。粒子坐标全部换算回 DIP。</param>
    /// <param name="seed">随机种子。同一张快照同一个种子给出同一批粒子，便于测试。</param>
    public static DissolveSeed Seed(
        ReadOnlySpan<byte> pixels, int pixelWidth, int pixelHeight,
        double dpiScale, int maxParticles, int seed)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0 || maxParticles <= 0) return DissolveSeed.Empty;
        if (pixels.Length < pixelWidth * pixelHeight * 4) return DissolveSeed.Empty;

        var scale = dpiScale > 0 && double.IsFinite(dpiScale) ? dpiScale : 1.0;
        var cell = Math.Max(1, (int)Math.Round(CellDip * scale));

        var candidates = new List<(float X, float Y, uint Argb)>();
        double inkLeft = double.MaxValue, inkRight = double.MinValue;

        for (var cy = 0; cy < pixelHeight; cy += cell)
        {
            for (var cx = 0; cx < pixelWidth; cx += cell)
            {
                var bestAlpha = 0;
                var bestOffset = -1;

                var yEnd = Math.Min(cy + cell, pixelHeight);
                var xEnd = Math.Min(cx + cell, pixelWidth);
                for (var y = cy; y < yEnd; y++)
                {
                    for (var x = cx; x < xEnd; x++)
                    {
                        var offset = ((y * pixelWidth) + x) * 4;
                        if (pixels[offset + 3] > bestAlpha)
                        {
                            bestAlpha = pixels[offset + 3];
                            bestOffset = offset;
                        }
                    }
                }

                if (bestAlpha < InkAlphaThreshold) continue;

                // 预乘 → 直通。粒子会以各自的 alpha 淡出，拿预乘值当颜色会越淡越黑。
                var b = (byte)Math.Min(255, pixels[bestOffset] * 255 / bestAlpha);
                var g = (byte)Math.Min(255, pixels[bestOffset + 1] * 255 / bestAlpha);
                var r = (byte)Math.Min(255, pixels[bestOffset + 2] * 255 / bestAlpha);
                var argb = ((uint)bestAlpha << 24) | ((uint)r << 16) | ((uint)g << 8) | b;

                var xDip = (cx + (cell / 2.0)) / scale;
                var yDip = (cy + (cell / 2.0)) / scale;
                candidates.Add(((float)xDip, (float)yDip, argb));

                inkLeft = Math.Min(inkLeft, cx / scale);
                inkRight = Math.Max(inkRight, xEnd / scale);
            }
        }

        if (candidates.Count == 0) return DissolveSeed.Empty;

        var random = new Random(seed);
        var keep = Math.Min(1.0, maxParticles / (double)candidates.Count);
        var particles = new List<DissolveParticle>(Math.Min(candidates.Count, maxParticles));

        foreach (var (x, y, argb) in candidates)
        {
            if (keep < 1.0 && random.NextDouble() > keep) continue;
            if (particles.Count >= maxParticles) break;

            particles.Add(new DissolveParticle(
                X: x,
                Y: y,
                Size: (float)(CellDip * (0.8 + (random.NextDouble() * 0.6))),
                Argb: argb,
                Life: (float)((MaxParticleLifeMs / 1000.0) * (0.5 + (random.NextDouble() * 0.5))),
                // 往右上飘。往上要比往右明显：第一版往右给得多，粒子顺着扫描方向堆在扫描线上，
                // 离屏目检里看着是一条沙带，而不是从字上剥下来。
                VelocityX: (float)(10 + (random.NextDouble() * 46)),
                VelocityY: (float)-(22 + (random.NextDouble() * 70))));
        }

        return new DissolveSeed([.. particles], inkLeft, inkRight);
    }

    /// <summary>
    /// 扫描线此刻在哪（与 <paramref name="start"/>、<paramref name="end"/> 同一坐标系）。
    ///
    /// **擦旧字、揭新字、放粒子必须共用这一条线。** 第一版三者各按各的尺子走 ——
    /// 擦除按旧句墨迹宽度、揭示按歌词区整列宽度 —— 离屏目检里揭示线跑在擦除线前面，
    /// 中间一段新旧两句叠在一起，一眼就看得出来。
    /// </summary>
    public static double Front(double start, double end, double sweepMs, double elapsedMs)
    {
        var progress = sweepMs > 0 ? Math.Clamp(elapsedMs / sweepMs, 0, 1) : 1;
        return start + (progress * (end - start));
    }

    /// <summary>
    /// 扫描线走到绝对位置 <paramref name="x"/> 是在第几毫秒。
    /// </summary>
    public static double ReachedAt(double x, double start, double end, double sweepMs)
    {
        var span = end - start;
        if (span <= 0) return 0;
        return Math.Clamp((x - start) / span, 0, 1) * sweepMs;
    }

    /// <summary>
    /// 一颗粒子在效果开始 <paramref name="elapsedMs"/> 毫秒之后的样子。
    /// <paramref name="releaseMs"/> 是扫描线扫到它的时刻（见 <see cref="ReachedAt"/>）。
    /// 还没被扫到、或者已经死了，返回 false。
    /// </summary>
    public static bool Evaluate(
        in DissolveParticle particle, double releaseMs, double elapsedMs,
        out double x, out double y, out double size, out double alpha)
    {
        x = y = size = alpha = 0;

        if (elapsedMs < releaseMs) return false;

        var age = (elapsedMs - releaseMs) / 1000.0;
        if (age >= particle.Life) return false;

        var k = age / particle.Life;

        // 往上的速度随年龄衰减一半：一直匀速往上飘看着像被吹走，不像化开。
        x = particle.X + (particle.VelocityX * age);
        y = particle.Y + (particle.VelocityY * age * (1 - (0.5 * k)));
        size = particle.Size * (1 - (0.45 * k));
        alpha = (((particle.Argb >> 24) & 0xFF) / 255.0) * Math.Pow(1 - k, 1.6);
        return true;
    }
}
