using LyricGloss.Bar;
using LyricGloss.Core.Audio;
using LyricGloss.Settings;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 「一根线对应一个频点」（用户反馈）：线有多少根就切多少个频段，不在几段之间插值。
///
/// 这一串每一条错了都不报错，只是柱子看起来不对：
/// 段数不跟着宽度走 → 又回到插值，相邻几根是同一条曲线上的点；
/// FFT 不跟着加长 → 相邻几根读同一个 bin，画出来是一段段台阶；
/// 窗加长了却不重叠 → 出帧间隔跟着窗长变成四倍，柱子一卡一卡的；
/// 时间常数按窗长算 → 起落慢四倍，鼓点像在水里。
/// </summary>
public class SpectrumDensityTests
{
    private const int SampleRate = 48_000;

    [Fact]
    public void 节距就是设计稿上挑的那一档()
    {
        // 设计稿「频谱密集度」里选定的「密一点」：地平线 7px、点阵 8px 网格。
        Assert.Equal(7, SpectrumView.HorizonPitch);
        Assert.Equal(8, SpectrumView.MatrixPitch);
    }

    [Theory]
    [InlineData(BarSpectrumStyle.Horizon, 1054, 152)]   // 1054 / 7 = 151，按 4 取整
    [InlineData(BarSpectrumStyle.Horizon, 292, 40)]     // 窄档
    [InlineData(BarSpectrumStyle.Matrix, 1054, 132)]    // 1054 / 8
    [InlineData(BarSpectrumStyle.Mirror, 1054, 80)]     // 1054 / 13
    public void 段数就是元素个数(BarSpectrumStyle style, double laneWidth, int expected) =>
        Assert.Equal(expected, SpectrumView.BandsFor(style, laneWidth));

    [Theory]
    [InlineData(BarSpectrumStyle.Contour)]
    [InlineData(BarSpectrumStyle.Legacy)]
    public void 轮廓与Legacy还是二十八段(BarSpectrumStyle style)
    {
        // 轮廓是一条平滑曲线，点越多越毛躁；Legacy 承诺的是和最早那一版一模一样。
        Assert.Equal(SpectrumMonitor.BandCount, SpectrumView.BandsFor(style, 1054));
        Assert.Equal(SpectrumMonitor.BandCount, SpectrumView.BandsFor(style, 292));
    }

    [Fact]
    public void 段数按四取整免得拖窗口时一直重建()
    {
        // 换一次段数就要重建一次分析器（归一化的上下沿全部清零）。
        // 不量化的话拖动窗口每过 7 像素就重建一次，柱子会一路闪。
        var at700 = SpectrumView.BandsFor(BarSpectrumStyle.Horizon, 700);
        Assert.Equal(at700, SpectrumView.BandsFor(BarSpectrumStyle.Horizon, 703));
        Assert.Equal(0, at700 % SpectrumView.BandQuantum);
    }

    [Fact]
    public void 宽度荒唐时也给得出一个数()
    {
        Assert.Equal(SpectrumMonitor.BandCount, SpectrumView.BandsFor(BarSpectrumStyle.Horizon, 0));
        Assert.Equal(SpectrumMonitor.BandCount, SpectrumView.BandsFor(BarSpectrumStyle.Horizon, double.NaN));
        Assert.Equal(SpectrumMonitor.MaxBands, SpectrumView.BandsFor(BarSpectrumStyle.Horizon, 20_000));
        Assert.Equal(SpectrumMonitor.MinBands, SpectrumView.BandsFor(BarSpectrumStyle.Horizon, 12));
    }

    [Fact]
    public void 段数一多FFT就跟着加长()
    {
        // 实测 2026-09-20（--spectrum-sim，48kHz，合成鼓点 + 粉红噪声）：
        // 148 段仍用 1024 点时，低频相邻两根平均只差 0.014（28 段时是 0.054）—— 那就是台阶。
        // 4096 点（bin 11.7Hz）把它拉回 0.055，代价是起跳晚 0.8 帧（约 17ms）。
        Assert.Equal(1024, SpectrumAnalyzer.FftSizeFor(SampleRate, SpectrumProfile.Focused, 28));
        Assert.Equal(4096, SpectrumAnalyzer.FftSizeFor(SampleRate, SpectrumProfile.Focused, 148));

        // Legacy 永远是 1024：它承诺的是和最早那一版一模一样。
        Assert.Equal(1024, SpectrumAnalyzer.FftSizeFor(SampleRate, SpectrumProfile.Legacy, 148));

        var bin = SampleRate / (double)SpectrumAnalyzer.FftSizeFor(SampleRate, SpectrumProfile.Focused, 148);
        Assert.True(bin <= SpectrumAnalyzer.FineBinHz, $"bin 宽 {bin:F1}Hz");
    }

    [Fact]
    public void 窗再长出帧的间隔也不变()
    {
        // 88.2kHz 的声卡（这台机器）：8192 点窗 ≈ 93ms，但仍然 23ms 一帧。
        foreach (var rate in new[] { 44_100, 48_000, 88_200, 96_000 })
        {
            var fft = SpectrumAnalyzer.FftSizeFor(rate, SpectrumProfile.Focused, 148);
            var hop = SpectrumAnalyzer.HopFor(rate, SpectrumProfile.Focused, 148);

            Assert.True(hop <= fft, $"{rate}Hz：一跳 {hop} 比窗 {fft} 还长");

            var hopMs = hop * 1000.0 / rate;
            Assert.InRange(hopMs, 10, 30);
        }
    }

    [Fact]
    public void 重叠窗下帧率不掉()
    {
        // 不重叠的话，窗长四倍就是帧率四分之一 —— 柱子肉眼可见地一卡一卡。
        using var monitor = new SpectrumMonitor { Bands = 148 };

        var hop = SpectrumAnalyzer.HopFor(SampleRate, SpectrumProfile.Focused, 148);
        var buffer = new float[SampleRate];       // 一秒
        for (var i = 0; i < buffer.Length; i++) buffer[i] = (float)Math.Sin(2 * Math.PI * 440 * i / SampleRate);

        monitor.OnSamples(buffer, SampleRate);

        var fft = SpectrumAnalyzer.FftSizeFor(SampleRate, SpectrumProfile.Focused, 148);
        var expected = (SampleRate - fft) / hop + 1;
        Assert.InRange(monitor.FrameCount, expected - 2, expected + 2);
        Assert.Equal(148, monitor.Values.Count);
    }

    [Fact]
    public void 涨落按一跳算不按窗长算()
    {
        // 时间常数（上沿回落、下沿跟随）都是按帧给的。拿 93ms 的窗长当帧长的话，
        // 同样的常数就慢了四倍 —— 鼓点像在水里。
        static int FramesToFall(int fftSize, int hop)
        {
            var analyzer = new SpectrumAnalyzer(28, fftSize, SampleRate, SpectrumProfile.Focused, hop);
            var loud = new float[fftSize];
            for (var i = 0; i < loud.Length; i++) loud[i] = (float)(0.8 * Math.Sin(2 * Math.PI * 200 * i / SampleRate));

            for (var i = 0; i < 40; i++) analyzer.Feed(loud);

            var silence = new float[fftSize];
            for (var frame = 1; frame <= 200; frame++)
            {
                analyzer.Feed(silence);
                if (analyzer.Values.Max() < 0.1f) return frame;
            }

            return int.MaxValue;
        }

        var plain = FramesToFall(1024, 1024);
        var overlapped = FramesToFall(4096, 1024);

        Assert.InRange(overlapped, plain - 2, plain + 2);
    }

    [Fact]
    public void 密集档下相邻两根不是同一个bin画出来的()
    {
        // 台阶的直接度量：相邻两根平均差多少。实测（同一段合成信号）：
        // 148 段 / 1024 点 → 低频 0.014；148 段 / 4096 点 → 0.055，与 28 段时的 0.054 相当。
        var coarse = LowBandSpread(148, 1024);
        var fine = LowBandSpread(148, SpectrumAnalyzer.FftSizeFor(SampleRate, SpectrumProfile.Focused, 148));

        Assert.True(fine > coarse * 2,
            $"窗加长之后低频相邻差只有 {fine:F3}（1024 点时 {coarse:F3}），相邻几根还是同一个 bin");
    }

    /// <summary>低频那一段（前三分之一）相邻两根平均差多少。信号固定，可重复。</summary>
    private static double LowBandSpread(int bands, int fftSize)
    {
        const int Hop = 1024;
        var analyzer = new SpectrumAnalyzer(bands, fftSize, SampleRate, SpectrumProfile.Focused, Hop);
        var ring = new float[fftSize];
        var frame = new float[fftSize];
        int write = 0, filled = 0, since = 0;

        uint seed = 12345;
        double p0 = 0, p1 = 0, p2 = 0;
        var total = 0.0;
        var compared = 0;
        var lowEnd = Math.Max(2, bands / 3);

        for (var i = 0; i < SampleRate * 4; i++)
        {
            // 粉红噪声（Paul Kellet 近似）+ 一点低频内容：每个 bin 都有能量。
            seed = (seed * 1664525) + 1013904223;
            var white = ((seed >> 8) / (double)0x00FFFFFF) - 0.5;
            p0 = (0.99765 * p0) + (white * 0.0990460);
            p1 = (0.96300 * p1) + (white * 0.2965164);
            p2 = (0.57000 * p2) + (white * 1.0526913);
            var pink = (p0 + p1 + p2 + (white * 0.1848)) * 0.2;

            var t = i / (double)SampleRate;
            ring[write] = (float)(pink + (0.12 * Math.Sin(2 * Math.PI * 80 * t)) + (0.06 * Math.Sin(2 * Math.PI * 160 * t)));

            write = write + 1 == fftSize ? 0 : write + 1;
            if (filled < fftSize) filled++;
            since++;

            if (since < Hop || filled < fftSize) continue;
            since = 0;

            var tail = fftSize - write;
            Array.Copy(ring, write, frame, 0, tail);
            Array.Copy(ring, 0, frame, tail, write);
            analyzer.Feed(frame);

            // 前 40 帧让归一化的上下沿先稳下来。
            if (analyzer.Values.Count == 0 || i < SampleRate) continue;

            for (var b = 1; b < lowEnd; b++)
            {
                total += Math.Abs(analyzer.Values[b] - analyzer.Values[b - 1]);
                compared++;
            }
        }

        return compared == 0 ? 0 : total / compared;
    }
}
