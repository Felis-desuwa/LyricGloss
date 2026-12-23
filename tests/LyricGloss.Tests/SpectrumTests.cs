using LyricGloss.Core.Audio;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// FFT 与频谱分段。
///
/// 这一整块的失败形态是"柱子跳得不对"——不会抛异常、不会进日志，
/// 而且"不对"到什么程度全凭肉眼，所以边界必须在这里钉死：
/// 频率落在哪一根柱子上、静音时会不会僵住、涨落的快慢关系。
/// </summary>
public class FftTests
{
    [Fact]
    public void 纯音的能量集中在它自己那个频点上()
    {
        // 这是 FFT 正确性的最小验证：256 点里放 8 个完整周期的正弦，
        // 峰值必须出现在第 8 个 bin。差一位就说明位反转或者蝶形写反了。
        const int n = 256;
        const int cycles = 8;

        var real = new double[n];
        var imag = new double[n];
        for (var i = 0; i < n; i++)
        {
            real[i] = Math.Sin(2 * Math.PI * cycles * i / n);
        }

        Fft.Transform(real, imag);

        var peakBin = 0;
        double peak = 0;
        for (var i = 1; i < n / 2; i++)
        {
            var magnitude = Math.Sqrt((real[i] * real[i]) + (imag[i] * imag[i]));
            if (magnitude <= peak) continue;
            peak = magnitude;
            peakBin = i;
        }

        Assert.Equal(cycles, peakBin);
    }

    [Fact]
    public void 直流输入只有零频有能量()
    {
        const int n = 64;
        var real = new double[n];
        var imag = new double[n];
        Array.Fill(real, 1.0);

        Fft.Transform(real, imag);

        Assert.Equal(n, real[0], precision: 6);
        for (var i = 1; i < n; i++)
        {
            var magnitude = Math.Sqrt((real[i] * real[i]) + (imag[i] * imag[i]));
            Assert.True(magnitude < 1e-9, $"bin {i} 不该有能量：{magnitude}");
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void 长度小于二时原样返回(int n)
    {
        var real = new double[n];
        var imag = new double[n];

        Fft.Transform(real, imag);   // 不抛就算过
    }

    [Fact]
    public void 长度不是二的幂时拒绝()
    {
        Assert.Throws<ArgumentException>(() => Fft.Transform(new double[6], new double[6]));
    }

    [Fact]
    public void 加窗之后两端归零()
    {
        // 不加窗直接变换会有严重的频谱泄漏，一个纯音会在整条谱上抹开，
        // 柱子看起来就永远是一片平的。
        var window = Fft.HannWindow(64);

        Assert.Equal(0, window[0], precision: 9);
        Assert.Equal(0, window[^1], precision: 9);
        Assert.Equal(1, window[32], precision: 2);
    }
}

/// <summary>频谱分段与柱子的涨落。</summary>
public class SpectrumAnalyzerTests
{
    private const int SampleRate = 48_000;
    private const int FftSize = 1024;
    private const int Bands = 24;

    private static SpectrumAnalyzer New() => new(Bands, FftSize, SampleRate);

    /// <summary>造一段指定频率的正弦。</summary>
    private static float[] Tone(double hz, float amplitude = 0.5f, int length = FftSize)
    {
        var samples = new float[length];
        for (var i = 0; i < length; i++)
        {
            samples[i] = (float)(amplitude * Math.Sin(2 * Math.PI * hz * i / SampleRate));
        }

        return samples;
    }

    private static int LoudestBand(SpectrumAnalyzer analyzer)
    {
        var best = 0;
        for (var i = 1; i < analyzer.Count; i++)
        {
            if (analyzer.Values[i] > analyzer.Values[best]) best = i;
        }

        return best;
    }

    [Fact]
    public void 低音让左边的柱子跳高音让右边的()
    {
        // 「从低频到高频」是这个功能的全部要求。搞反了或者挤在一起，
        // 看起来仍然"在跳"，但和音乐完全对不上 —— 而那是最难从截图里看出来的。
        var low = New();
        var high = New();

        for (var i = 0; i < 20; i++)
        {
            low.Feed(Tone(80));
            high.Feed(Tone(8000));
        }

        var lowBand = LoudestBand(low);
        var highBand = LoudestBand(high);

        Assert.True(lowBand < Bands / 3, $"80Hz 应当落在左侧，实际第 {lowBand} 根");
        Assert.True(highBand > Bands * 2 / 3, $"8kHz 应当落在右侧，实际第 {highBand} 根");
    }

    [Fact]
    public void 频段按对数切而不是线性切()
    {
        // 线性切的话，前几根柱子全挤在 0–200Hz（那里几乎没有能量差别），
        // 而整个中高频被压进最后一根 —— 表现为"只有最后一根在动"。
        var a = New();
        var b = New();

        for (var i = 0; i < 20; i++)
        {
            a.Feed(Tone(200));
            b.Feed(Tone(2000));
        }

        // 200Hz 与 2kHz 之间隔了十倍频程，对数分段下它们必须落在明显不同的柱子上。
        Assert.True(Math.Abs(LoudestBand(a) - LoudestBand(b)) >= Bands / 4);
    }

    [Fact]
    public void 静音时柱子会落下去而不是僵住()
    {
        // 暂停之后柱子定格在最后一帧上，看起来就是程序卡死了。
        var analyzer = New();
        for (var i = 0; i < 20; i++) analyzer.Feed(Tone(1000));

        var before = analyzer.Values[LoudestBand(analyzer)];
        Assert.True(before > 0.1f, "先得真的跳起来");

        for (var i = 0; i < 60; i++) analyzer.Fade();

        Assert.All(analyzer.Values, v => Assert.True(v < 0.02f, $"没落下去：{v}"));
    }

    [Fact]
    public void 涨得比落得快()
    {
        // 收音机上那种柱子的手感就在这个不对称上。两边一样快会显得神经质。
        var rising = New();
        rising.Feed(Tone(1000));
        var afterOneAttack = rising.Values[LoudestBand(rising)];

        var falling = New();
        for (var i = 0; i < 30; i++) falling.Feed(Tone(1000));
        var settled = falling.Values[LoudestBand(falling)];
        falling.Fade();
        var afterOneDecay = settled - falling.Values[LoudestBand(falling)];

        Assert.True(afterOneAttack > afterOneDecay, "一次上涨要比一次回落走得多");
    }

    [Fact]
    public void 响度差很多的两段素材都能用满高度()
    {
        // **这一条是"没有动感"那个问题的修复本身。**
        //
        // 早先用绝对 dB 区间映射：压得很狠的现代母带整条谱一起撞顶，每根柱子都贴着上限，
        // 看起来齐刷刷一排毫无起伏；而安静的录音又整条趴在底下。
        // 换成相对当前响度的参考电平之后，两种素材都该跳到差不多的高度。
        var loud = New();
        var quiet = New();

        for (var i = 0; i < 40; i++)
        {
            loud.Feed(Tone(1000, amplitude: 0.9f));
            quiet.Feed(Tone(1000, amplitude: 0.01f));   // 差约 39dB
        }

        var loudPeak = loud.Values[LoudestBand(loud)];
        var quietPeak = quiet.Values[LoudestBand(quiet)];

        Assert.True(loudPeak > 0.7f, $"响的那段没跳起来：{loudPeak}");
        Assert.True(quietPeak > 0.7f, $"轻的那段没跳起来：{quietPeak}");
        Assert.True(Math.Abs(loudPeak - quietPeak) < 0.2f, $"两者差太多：{loudPeak} vs {quietPeak}");
    }

    [Fact]
    public void 高频段不会永远趴在底下()
    {
        // 音乐的能量天然随频率滚降，不做补偿的话右半边几乎不动 ——
        // 那不是频谱，那是个低音表。这里用等幅度的低音与高音验补偿有没有生效。
        var low = New();
        var high = New();

        for (var i = 0; i < 40; i++)
        {
            low.Feed(Tone(100));
            high.Feed(Tone(6000));
        }

        var lowPeak = low.Values[LoudestBand(low)];
        var highPeak = high.Values[LoudestBand(high)];

        Assert.True(highPeak > 0.7f, $"高频没跳起来：{highPeak}");
        Assert.True(lowPeak > 0.7f, $"低频没跳起来：{lowPeak}");
    }

    [Fact]
    public void 全零输入不产出任何高度()
    {
        var analyzer = New();
        analyzer.Feed(new float[FftSize]);

        Assert.All(analyzer.Values, v => Assert.Equal(0, v, precision: 4));
    }

    [Fact]
    public void 高度永远夹在零到一之间()
    {
        // 削波的素材（振幅超过 1）不该让柱子冲出画面 —— 那会画到窗口外面去。
        var analyzer = New();
        for (var i = 0; i < 40; i++) analyzer.Feed(Tone(500, amplitude: 40f));

        Assert.All(analyzer.Values, v => Assert.InRange(v, 0f, 1f));
    }

    [Fact]
    public void 样本不够一帧时补零而不是越界()
    {
        // 环回捕获给回来的包大小是不固定的，短包是常态。
        var analyzer = New();
        analyzer.Feed(Tone(1000, length: 100));
        analyzer.Feed([]);

        Assert.All(analyzer.Values, v => Assert.InRange(v, 0f, 1f));
    }

    [Fact]
    public void 采样率变了频段跟着重算()
    {
        // 蓝牙耳机接上去采样率会变。用旧的频段边界去切新的谱，
        // 柱子会整体错位，而且只在换设备之后才发生。
        var at48 = new SpectrumAnalyzer(Bands, FftSize, 48_000);
        var at44 = new SpectrumAnalyzer(Bands, FftSize, 44_100);

        for (var i = 0; i < 20; i++)
        {
            at48.Feed(Tone(1000));

            var samples = new float[FftSize];
            for (var s = 0; s < FftSize; s++)
            {
                samples[s] = (float)(0.5 * Math.Sin(2 * Math.PI * 1000 * s / 44_100));
            }

            at44.Feed(samples);
        }

        Assert.True(Math.Abs(LoudestBand(at48) - LoudestBand(at44)) <= 1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void 柱子数量非法时拒绝(int bandCount)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new SpectrumAnalyzer(bandCount, FftSize, SampleRate));
    }

    [Fact]
    public void FFT长度不是二的幂时拒绝()
    {
        Assert.Throws<ArgumentException>(() => new SpectrumAnalyzer(Bands, 1000, SampleRate));
    }
}

/// <summary>
/// 捕获包 → 分析器之间的那一段（<see cref="SpectrumMonitor.OnSamples"/>）。
///
/// 这里唯一会出错的地方是"这一批到底有多少帧有效"。捕获那边的 mono 缓冲**只扩不缩**，
/// 每次只填前 frames 个，尾部一直留着上一批的旧样本 —— 多取一点不会抛异常、不会进日志，
/// 表现只是柱子一直在嚼陈旧数据（涨落失真，用户的说法是"动效很弱没有动感"），
/// 以及暂停之后柱子挂在半空落不下来。全靠肉眼发现的失败必须钉在测试里。
///
/// <see cref="LoopbackCapture"/> 本身要真实音频设备，测不了；能测的边界全在这一层。
/// </summary>
public class SpectrumMonitorTests
{
    private const int SampleRate = 48_000;

    /// <summary>与 <see cref="SpectrumMonitor"/> 内部的 FFT 长度一致，改那边要跟着改这里。</summary>
    private const int FftSize = 1024;

    private static void FillTone(float[] buffer, double hz = 1000, float amplitude = 0.5f)
    {
        for (var i = 0; i < buffer.Length; i++)
        {
            buffer[i] = (float)(amplitude * Math.Sin(2 * Math.PI * hz * i / SampleRate));
        }
    }

    private static float Peak(SpectrumMonitor monitor)
    {
        var peak = 0f;
        foreach (var value in monitor.Values)
        {
            if (value > peak) peak = value;
        }

        return peak;
    }

    [Fact]
    public void 只取交进来的那几帧而不是整个复用缓冲()
    {
        // "数组有多长"从来不等于"这一批有多少帧有效"。
        // 这里把整块缓冲填成响亮的正弦，再把开头 1024 帧清成静音、只交出这一段：
        // 顺着数组往下读的话，分析器会听见后面那 3072 帧的余音、柱子照跳，
        // 而这一拍真实的内容是静音。FrameCount 也会一起被推快 ——
        // 而 UI 正是拿它判断"这一拍有没有新样本"。
        using var monitor = new SpectrumMonitor();

        var buffer = new float[FftSize * 4];
        FillTone(buffer);
        Array.Clear(buffer, 0, FftSize);

        monitor.OnSamples(buffer.AsSpan(0, FftSize), SampleRate);

        Assert.Equal(1L, monitor.FrameCount);   // 顺着数组读的话这里是 4
        Assert.All(monitor.Values, v => Assert.Equal(0, v, precision: 4));
    }

    [Fact]
    public void 静音包进来之后柱子会真的落下去()
    {
        // 这一条复现的是实际踩到的 bug：捕获对静音包**只清前 frames 个**，
        // 复用缓冲的尾部还留着上一批的响声。把整块缓冲都算进 FFT 的话，
        // 暂停/静音之后柱子会一直挂在半空 —— 而 Fade() 也救不回来，
        // 因为捕获仍在源源不断投递"看起来有能量"的包。
        using var monitor = new SpectrumMonitor();

        // 和捕获线程一样：同一块缓冲反复用。
        var buffer = new float[FftSize * 4];
        FillTone(buffer);

        for (var i = 0; i < 40; i++) monitor.OnSamples(buffer, SampleRate);
        Assert.True(Peak(monitor) > 0.5f, $"先得真的跳起来：{Peak(monitor)}");

        // 静音包比刚才的响包短得多，只有开头这一小段被清掉。
        const int silentFrames = 256;
        Array.Clear(buffer, 0, silentFrames);

        for (var i = 0; i < 200; i++)
        {
            monitor.OnSamples(buffer.AsSpan(0, silentFrames), SampleRate);
        }

        Assert.True(Peak(monitor) < 0.02f, $"静音之后没落下去：{Peak(monitor)}");
    }

    [Fact]
    public void 短包按有效帧数攒够一帧才做一次变换()
    {
        // 包大小不固定是常态，跨包攒帧的偏移算错不会当场报错，
        // 只会让某一帧里混进重复或错位的样本 —— 表现为柱子偶尔抽一下。
        using var monitor = new SpectrumMonitor();

        var buffer = new float[FftSize];
        FillTone(buffer);

        const int packet = 300;
        for (var i = 0; i < 3; i++) monitor.OnSamples(buffer.AsSpan(0, packet), SampleRate);
        Assert.Equal(0L, monitor.FrameCount);   // 900 帧还不够一帧变换

        monitor.OnSamples(buffer.AsSpan(0, packet), SampleRate);
        Assert.Equal(1L, monitor.FrameCount);   // 1200 帧：做一次，余下 176 帧留着
    }

    [Fact]
    public void 空包不做变换也不越界()
    {
        // WASAPI 偶尔会给出 frames == 0 的包；捕获那边挡掉了，这里也得挡得住。
        using var monitor = new SpectrumMonitor();

        monitor.OnSamples(ReadOnlySpan<float>.Empty, SampleRate);

        Assert.Equal(0L, monitor.FrameCount);
    }
}
