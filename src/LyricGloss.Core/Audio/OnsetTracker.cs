namespace LyricGloss.Core.Audio;

/// <summary>频谱上的三个区段。粒子从哪一段柱子顶上迸出来，由它决定。</summary>
public enum OnsetBand
{
    /// <summary>最左边那一截（底鼓）。</summary>
    Low,

    /// <summary>中间（军鼓、人声、大部分乐器的起音）。</summary>
    Mid,

    /// <summary>最右边那一截（镲、沙锤）。</summary>
    High,
}

/// <summary>一次起音：哪一段、有多强（0–1，相对这一段最近的峰）。</summary>
public readonly record struct Onset(OnsetBand Band, double Strength);

/// <summary>
/// 从频谱柱子的高度里认出鼓点 —— 歌词条动效里「火星」的触发源。封面跟底鼓那一下不用它
/// （比鼓声晚 30–70ms、贝斯也会顶起低频那几根），改由 <see cref="KickDetector"/> 直接从样本里认。
///
/// 做法是谱通量（Böck 2012 的在线版思路）：每一拍把每根柱子**只算上升量**
/// （max(0, 这一拍 − 上一拍)），在三个区段里各求平均，超过这一段最近一秒的均值若干倍就算一次起音。
/// 只看过去，不看将来 —— 比鼓点晚一跳（20–30ms），与频谱柱子本身同一个延迟。
///
/// 吃的是 <c>SpectrumMonitor.Values</c>，也就是已经显示在屏幕上的那一排高度，
/// 所以没有给环回样本添新用途：频谱「只拿来算幅度」，这里用的就是那个幅度。
///
/// 那排高度是**每根按自己最近的峰谷归一化过的**（见 SpectrumAnalyzer），
/// 不同时刻之间的绝对值没有意义，但一拍之内的上升量有 —— 这正是谱通量要的。
/// 强度同样按这一段最近的峰算相对量（projectM 的 bass / bass_att 思路），
/// 换一首响度不同的歌不用重新调参数。
/// </summary>
public sealed class OnsetTracker
{
    /// <summary>低频段的右边界（占整排的比例）。与频谱重拍脉冲的「低频前 5 根 / 28」同一个口径。</summary>
    public const double LowSplit = 5.0 / 28;

    /// <summary>高频段的左边界。</summary>
    public const double HighSplit = 0.7;

    /// <summary>超过均值这么多倍才算。</summary>
    public const double Sensitivity = 1.6;

    /// <summary>绝对下限：几乎静止的段落里，均值很小，一点抖动就会超过「均值的若干倍」。</summary>
    public const double Floor = 0.015;

    /// <summary>均值的时间常数（秒）。</summary>
    public const double MeanSeconds = 0.8;

    /// <summary>「最近的峰」的衰减时间常数（秒）。强度按它归一。</summary>
    public const double PeakSeconds = 2.0;

    /// <summary>强度下限：认出来了就至少这么亮，否则一次真的起音可能只迸出一两粒。</summary>
    public const double MinStrength = 0.25;

    /// <summary>
    /// 两拍之间隔得太久（窗口被拖动、定时器被停过）就不拿上一拍比 ——
    /// 否则恢复的第一拍会把整段时间里的变化当成一次起音。
    /// </summary>
    public const double MaxGapSeconds = 0.25;

    /// <summary>同一段两次起音之间至少隔多久。低频最长：一次底鼓的上升常常跨两拍。</summary>
    private static readonly double[] MinGapSeconds = [0.16, 0.12, 0.09];

    private readonly double[] _mean = new double[3];
    private readonly double[] _peak = new double[3];
    private readonly double[] _since = [double.MaxValue, double.MaxValue, double.MaxValue];
    private float[] _previous = [];

    /// <summary>忘掉一切（换歌、暂停之后重新开始）。</summary>
    public void Reset()
    {
        _previous = [];
        Array.Clear(_mean);
        Array.Clear(_peak);
        for (var i = 0; i < 3; i++) _since[i] = double.MaxValue;
    }

    /// <summary>
    /// 喂一拍。认出的起音追加进 <paramref name="output"/>（每段每拍至多一次），返回追加了几个。
    /// </summary>
    /// <param name="values">这一拍的柱子高度（0–1）。长度变了（窗口拉宽、段数跟着变）就从头来。</param>
    /// <param name="seconds">距上一拍多久。</param>
    public int Update(IReadOnlyList<float> values, double seconds, List<Onset> output)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(output);

        var n = values.Count;
        if (n == 0 || !double.IsFinite(seconds) || seconds < 0)
        {
            _previous = [];
            return 0;
        }

        for (var r = 0; r < 3; r++)
        {
            if (_since[r] < double.MaxValue) _since[r] += seconds;
        }

        // 第一拍、段数变了、或者断过一阵：只记下这一拍，不判。
        if (_previous.Length != n || seconds > MaxGapSeconds)
        {
            Remember(values);
            return 0;
        }

        var low = Math.Max(1, (int)Math.Round(n * LowSplit));
        var high = Math.Clamp((int)Math.Round(n * HighSplit), low, n);

        var added = 0;
        added += Judge(OnsetBand.Low, values, 0, low, seconds, output);
        added += Judge(OnsetBand.Mid, values, low, high, seconds, output);
        added += Judge(OnsetBand.High, values, high, n, seconds, output);

        Remember(values);
        return added;
    }

    private int Judge(OnsetBand band, IReadOnlyList<float> values, int from, int to, double seconds, List<Onset> output)
    {
        if (to <= from) return 0;

        var r = (int)band;
        var rise = 0.0;
        for (var i = from; i < to; i++)
        {
            var v = values[i];
            if (!float.IsFinite(v)) continue;
            var d = v - _previous[i];
            if (d > 0) rise += d;
        }

        var flux = rise / (to - from);
        var threshold = (_mean[r] * Sensitivity) + Floor;

        _peak[r] = Math.Max(_peak[r] * Math.Exp(-seconds / PeakSeconds), flux);

        var hit = flux > threshold && _since[r] >= MinGapSeconds[r];
        if (hit)
        {
            var strength = Math.Clamp(flux / Math.Max(_peak[r], 1e-3), MinStrength, 1);
            output.Add(new Onset(band, strength));
            _since[r] = 0;
        }

        // 均值在判完之后才更新：先更新的话，一次很陡的起音会把自己的门槛抬高、把自己判掉。
        var k = 1 - Math.Exp(-seconds / MeanSeconds);
        _mean[r] += (flux - _mean[r]) * k;
        return hit ? 1 : 0;
    }

    private void Remember(IReadOnlyList<float> values)
    {
        if (_previous.Length != values.Count) _previous = new float[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            var v = values[i];
            _previous[i] = float.IsFinite(v) ? v : 0;
        }
    }
}
