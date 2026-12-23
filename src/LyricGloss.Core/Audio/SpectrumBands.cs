namespace LyricGloss.Core.Audio;

/// <summary>频率轴怎么切成一根根柱子。</summary>
public enum SpectrumProfile
{
    /// <summary>40Hz–14kHz 按八度均分。最早那一版，Legacy 样式沿用它。</summary>
    Legacy = 0,

    /// <summary>
    /// 只铺 40Hz–9kHz，按「低频 / 人声 / 器乐」三段分格，9kHz 以上并进最后一格。
    /// </summary>
    Focused,
}

/// <summary>
/// 频段边界。纯函数，给 <see cref="SpectrumAnalyzer"/> 用，也让测试不接声卡就能验「哪个频率落在第几根」。
///
/// 压缩那一档存在的理由是用户反馈：「稍微压缩一下，低频和人声以及稍微高频一点的器乐占比更大」。
/// 按八度均分时 9kHz 以上那一截（镲片的空气感）占了约 8% 的宽度，而它大部分时间几乎不动 ——
/// 于是整条最右边总是一截死区。压缩后三段的占比（28 根时）：
///
/// <code>
///              按八度均分    压缩后
/// 40–250Hz        31%        32%（9 根）
/// 250Hz–3kHz      42%        43%（12 根）
/// 3–9kHz          19%        25%（7 根）
/// 9kHz 以上        8%        并进最后一根
/// </code>
///
/// **9kHz 以上是并进来，不是扔掉。** 分析器在段内取峰值，最后一根的上沿开到 14kHz，
/// 镲片一响它照样跳 —— 丢掉的只是它单独占的那几根柱子，节奏感不丢。
/// </summary>
public static class SpectrumBands
{
    /// <summary>不指定根数时用这个。28 根是最早那一版的根数，Legacy 与示波轮廓仍然用它。</summary>
    public const int DefaultBandCount = 28;

    public const double MinHz = 40;

    /// <summary>Legacy 的上沿，也是压缩档最后一根的上沿（空气声并进来）。</summary>
    public const double TopHz = 14_000;

    public const double BassTopHz = 250;
    public const double VocalTopHz = 3_000;
    public const double InstrumentTopHz = 9_000;

    /// <summary>28 根时三段各几根。其他根数按比例分。</summary>
    private const int BassShare = 9;
    private const int VocalShare = 12;
    private const int ShareTotal = 28;

    /// <summary>
    /// 返回 <paramref name="bandCount"/> + 1 个边界（Hz），严格递增，全部夹在奈奎斯特频率以内。
    /// </summary>
    public static double[] Edges(SpectrumProfile layout, int bandCount, double nyquistHz)
    {
        if (bandCount <= 0) throw new ArgumentOutOfRangeException(nameof(bandCount));

        var top = Math.Min(TopHz, nyquistHz);

        var bass = (int)Math.Round(bandCount * BassShare / (double)ShareTotal);
        var vocal = (int)Math.Round(bandCount * VocalShare / (double)ShareTotal);
        var instrument = bandCount - bass - vocal;

        // 根数太少分不出三段（或者奈奎斯特低到 9kHz 以下），就按八度均分 —— 那样至少不倒挂。
        if (layout == SpectrumProfile.Legacy || bass < 1 || vocal < 1 || instrument < 1
            || InstrumentTopHz >= nyquistHz)
        {
            return Logarithmic(bandCount, top);
        }

        var edges = new double[bandCount + 1];
        var index = 0;

        Fill(edges, ref index, MinHz, BassTopHz, bass);
        Fill(edges, ref index, BassTopHz, VocalTopHz, vocal);
        Fill(edges, ref index, VocalTopHz, InstrumentTopHz, instrument);

        // 最后一根的上沿开到顶：9kHz 以上的空气声并进来（段内取峰值 = 取最大值）。
        edges[bandCount] = Math.Max(top, edges[bandCount - 1]);
        return edges;
    }

    /// <summary>
    /// 按八度均分。**表达式与最早那一版的 BuildBands 逐字相同** ——
    /// Legacy 样式承诺的是「和原来一模一样」，差最后一位也会让某个边界上的 bin 换到隔壁那根。
    /// </summary>
    private static double[] Logarithmic(int bandCount, double top)
    {
        var minLog = Math.Log(MinHz);
        var maxLog = Math.Log(top);

        var edges = new double[bandCount + 1];
        for (var band = 0; band <= bandCount; band++)
        {
            edges[band] = Math.Exp(minLog + ((maxLog - minLog) * band / bandCount));
        }

        return edges;
    }

    /// <summary>从 <paramref name="low"/> 到 <paramref name="high"/> 等比切 <paramref name="count"/> 段，写入起点。</summary>
    private static void Fill(double[] edges, ref int index, double low, double high, int count)
    {
        var ratio = high / low;
        for (var i = 0; i < count; i++)
        {
            edges[index++] = low * Math.Pow(ratio, i / (double)count);
        }

        edges[index] = high;
    }
}
