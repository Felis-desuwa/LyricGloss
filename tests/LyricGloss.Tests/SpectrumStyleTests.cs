using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LyricGloss.Bar;
using LyricGloss.Core.Audio;
using LyricGloss.Core.Rendering;
using LyricGloss.Settings;
using Xunit;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace LyricGloss.Tests;

/// <summary>
/// 频率轴怎么切。
///
/// 切错了不报错，只会让柱子「跳得和耳朵听到的对不上」—— 而压缩那一档存在的理由
/// 恰恰是让低频、人声、器乐三段都更宽，这件事肉眼根本量不出来。
/// </summary>
public class SpectrumBandsTests
{
    private const int SampleRate = 48_000;
    private const int FftSize = 1024;
    private const int Bands = 28;

    private static float[] Tone(double hz)
    {
        var samples = new float[FftSize];
        for (var i = 0; i < FftSize; i++)
        {
            samples[i] = (float)(0.5 * Math.Sin(2 * Math.PI * hz * i / SampleRate));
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

    private static int Loudest(SpectrumProfile layout, double hz)
    {
        var analyzer = new SpectrumAnalyzer(Bands, FftSize, SampleRate, layout);
        for (var i = 0; i < 20; i++) analyzer.Feed(Tone(hz));
        return LoudestBand(analyzer);
    }

    [Fact]
    public void Legacy划分与最早那一版逐位相同()
    {
        // Legacy 样式承诺的是「和原来一模一样」。差最后一位，某个边界上的 bin 就会换到隔壁那根柱子。
        var minLog = Math.Log(40);
        var maxLog = Math.Log(Math.Min(14_000, SampleRate / 2.0));

        var edges = SpectrumBands.Edges(SpectrumProfile.Legacy, Bands, SampleRate / 2.0);

        for (var band = 0; band <= Bands; band++)
        {
            Assert.Equal(Math.Exp(minLog + ((maxLog - minLog) * band / Bands)), edges[band]);
        }
    }

    [Fact]
    public void 压缩档里九千赫以上并进最后一根()
    {
        // 并进来，不是扔掉：镲片一响最后一根照样跳，节奏感不丢。
        Assert.Equal(Bands - 1, Loudest(SpectrumProfile.Focused, 11_000));

        // 对照：按八度均分时 11kHz 还不到最后一根 —— 右边那截死区就是这么来的。
        Assert.True(Loudest(SpectrumProfile.Legacy, 11_000) < Bands - 1);
    }

    [Fact]
    public void 低频永远在最左()
    {
        // 不要求落在第 0 根：1024 点在 48kHz 下一个 bin 就是 47Hz，40–250Hz 那 9 根里
        // 好几根共用同一两个 bin（两种划分都一样），高频补偿会让其中靠右的那根略高一点。
        // 要守的是「在低频那一段里」以及「从左到右按频率排」。
        Assert.True(Loudest(SpectrumProfile.Focused, 60) < 9);
        Assert.True(Loudest(SpectrumProfile.Focused, 1_000) > Loudest(SpectrumProfile.Focused, 200));
        Assert.True(Loudest(SpectrumProfile.Focused, 5_000) > Loudest(SpectrumProfile.Focused, 1_000));
    }

    [Fact]
    public void 压缩档里低频人声器乐三段都不比旧档窄()
    {
        // 用户反馈：「低频和人声以及稍微高频一点的器乐占比更大」。三段各数一数起点落在段里的柱子。
        static int Count(double[] edges, double from, double to) =>
            edges.Take(edges.Length - 1).Count(e => e >= from - 1e-6 && e < to - 1e-6);

        var legacy = SpectrumBands.Edges(SpectrumProfile.Legacy, Bands, SampleRate / 2.0);
        var focused = SpectrumBands.Edges(SpectrumProfile.Focused, Bands, SampleRate / 2.0);

        Assert.Equal(9, Count(focused, 40, 250));
        Assert.Equal(12, Count(focused, 250, 3_000));
        Assert.Equal(7, Count(focused, 3_000, 9_000));
        Assert.Equal(0, Count(focused, 9_000, 20_000));

        Assert.True(Count(focused, 40, 250) >= Count(legacy, 40, 250));
        Assert.True(Count(focused, 250, 3_000) >= Count(legacy, 250, 3_000));
        Assert.True(Count(focused, 3_000, 9_000) > Count(legacy, 3_000, 9_000));
    }

    [Theory]
    [InlineData(22_050)]
    [InlineData(44_100)]
    [InlineData(48_000)]
    [InlineData(96_000)]
    public void 边界严格递增而且不出奈奎斯特(int sampleRate)
    {
        // 倒挂的边界会让两根柱子共用同一段 bin、或者某一根一个 bin 都没有 —— 那根永远是零。
        foreach (var layout in new[] { SpectrumProfile.Legacy, SpectrumProfile.Focused })
        {
            foreach (var count in new[] { 1, 2, 3, 7, 24, 28, 64 })
            {
                var edges = SpectrumBands.Edges(layout, count, sampleRate / 2.0);
                Assert.Equal(count + 1, edges.Length);

                for (var i = 1; i < edges.Length; i++)
                {
                    Assert.True(edges[i] > edges[i - 1], $"{layout} {count} 根 @{sampleRate}：第 {i} 个边界倒挂");
                }

                Assert.True(edges[^1] <= sampleRate / 2.0 + 1e-6);
            }
        }
    }

    [Fact]
    public void 换划分之后下一批样本按新划分切()
    {
        // 设置里改样式时捕获多半正跑着。不重建分析器的话，要等到换设备才生效。
        var monitor = new SpectrumMonitor { Profile = SpectrumProfile.Focused };
        var tone = new float[FftSize];
        for (var i = 0; i < FftSize; i++)
        {
            tone[i] = (float)(0.5 * Math.Sin(2 * Math.PI * 11_000 * i / SampleRate));
        }

        int Loudest()
        {
            for (var i = 0; i < 20; i++) monitor.OnSamples(tone, SampleRate);

            var best = 0;
            for (var i = 1; i < monitor.Values.Count; i++)
            {
                if (monitor.Values[i] > monitor.Values[best]) best = i;
            }

            return best;
        }

        Assert.Equal(SpectrumMonitor.BandCount - 1, Loudest());

        monitor.Profile = SpectrumProfile.Legacy;
        Assert.True(Loudest() < SpectrumMonitor.BandCount - 1);

        monitor.Dispose();
    }
}

/// <summary>
/// 峰值点：先停一会儿，再加速往下掉。
///
/// 停得太短等于没有，停得太长会变成一排不动的点；匀速落看起来像滑下去。
/// 这些都只有盯着屏幕才看得出来。
/// </summary>
public class SpectrumPeaksTests
{
    [Fact]
    public void 冲上去之后先停住()
    {
        var peaks = new SpectrumPeaks();
        peaks.Update([0.9f], 0);
        peaks.Update([0.1f], 100);
        peaks.Update([0.1f], SpectrumPeaks.HoldMs - 10);

        Assert.Equal(0.9f, peaks.Values[0]);
    }

    [Fact]
    public void 停够了之后越掉越快而且不会掉到柱子下面()
    {
        var peaks = new SpectrumPeaks();
        peaks.Update([1f], 0);

        // 按 30ms 一帧走过停留期。
        double t = 0;
        while (t < SpectrumPeaks.HoldMs)
        {
            t += 30;
            peaks.Update([0.1f], t);
        }

        var previous = peaks.Values[0];
        var previousStep = 0.0;

        for (var frame = 0; frame < 5; frame++)
        {
            t += 30;
            peaks.Update([0.1f], t);
            var step = previous - peaks.Values[0];

            Assert.True(step > previousStep, $"第 {frame} 帧落得不比上一帧快：{step} <= {previousStep}");
            previous = peaks.Values[0];
            previousStep = step;
        }

        for (var frame = 0; frame < 100; frame++)
        {
            t += 30;
            peaks.Update([0.1f], t);
        }

        Assert.Equal(0.1f, peaks.Values[0]);
    }

    [Fact]
    public void 隔了很久的一帧不会一下子掉到底()
    {
        // 暂停、拖窗口之后的第一帧。按真实时间算的话一下子过去了好几秒。
        var peaks = new SpectrumPeaks();
        peaks.Update([0.9f], 0);
        peaks.Update([0f], 10_000);

        Assert.True(peaks.Values[0] > 0.5f, $"一帧掉到了 {peaks.Values[0]}");
    }

    [Fact]
    public void 非法输入夹在零到一之间()
    {
        var peaks = new SpectrumPeaks();
        peaks.Update([float.NaN, 3f, -1f], 0);

        Assert.Equal(new[] { 0f, 1f, 0f }, peaks.Values);
    }
}

/// <summary>
/// 频谱的强调色。封面是什么颜色，频谱就是那个颜色的一道光 —— 但必须在卡片上看得清。
/// </summary>
public class SpectrumColorsTests
{
    private static CoverColors Palette(Rgb from, Rgb to, bool dark) =>
        new(from, to, dark ? Rgb.White : new Rgb(0x14, 0x14, 0x16), new Rgb(0x90, 0x90, 0x96), dark);

    [Fact]
    public void 蓝封面给出蓝色而且在深底上看得清()
    {
        var palette = Palette(new Rgb(0x11, 0x1A, 0x2C), new Rgb(0x0B, 0x10, 0x1C), dark: true);
        var accent = SpectrumColors.Accent(palette);

        Assert.InRange(ColorMath.Hue(accent), 195, 240);
        Assert.True(ColorMath.Saturation(accent) > 0.2);
        Assert.True(ColorMath.ContrastRatio(accent, palette.GradientFrom) >= 3);
    }

    [Fact]
    public void 灰封面不凭空造一个色相()
    {
        // 从噪声里挑出一个假主色，整条频谱会莫名其妙泛色。
        var accent = SpectrumColors.Accent(CoverColors.Neutral);

        Assert.True(ColorMath.Saturation(accent) < 0.05, $"灰封面给出了 {accent}");
        Assert.True(ColorMath.ContrastRatio(accent, CoverColors.Neutral.GradientFrom) >= 3);
    }

    [Fact]
    public void 浅底上换成深色()
    {
        var palette = Palette(new Rgb(0xF2, 0xE6, 0xD8), new Rgb(0xE8, 0xD2, 0xBC), dark: false);
        var accent = SpectrumColors.Accent(palette);

        Assert.True(ColorMath.RelativeLuminance(accent) < ColorMath.RelativeLuminance(palette.GradientFrom));
        Assert.True(ColorMath.ContrastRatio(accent, palette.GradientFrom) >= 3);
    }
}

/// <summary>
/// 五种画法落在哪里。
///
/// 新样式承诺「只占歌词那一栏」—— 画出界的话会从封面底下穿过去，
/// 那正是这次重新设计要去掉的东西，而它在任何一张截图里都只是「看着有点乱」。
/// </summary>
public class SpectrumViewTests
{
    private const int Width = 600, Height = 100;
    private static readonly SpectrumLane Lane = new(200, 480, 80, 18);

    private static byte[] Render(BarSpectrumStyle style, float level, SpectrumLane lane)
    {
        var view = new SpectrumView { Width = Width, Height = Height, Appearance = style, Lane = lane };
        view.SetBrush(new SolidColorBrush(Color.FromArgb(0x6E, 255, 255, 255)));
        view.SetColors(Colors.White, Color.FromRgb(0x7E, 0xB6, 0xFF));
        view.Measure(new Size(Width, Height));
        view.Arrange(new Rect(0, 0, Width, Height));

        var values = Enumerable.Repeat(level, SpectrumMonitor.BandCount).ToArray();
        for (var i = 0; i < 10; i++) view.Update(values);

        // Update 只是 InvalidateVisual；不再走一遍布局，拍到的是排版那一刻（还没有数据）的空白。
        view.UpdateLayout();

        var bitmap = new RenderTargetBitmap(Width, Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);

        var pixels = new byte[Width * Height * 4];
        bitmap.CopyPixels(pixels, Width * 4, 0);
        return pixels;
    }

    private static int InkInColumns(byte[] pixels, int from, int to)
    {
        var ink = 0;
        for (var y = 0; y < Height; y++)
        {
            for (var x = Math.Max(0, from); x < Math.Min(Width, to); x++)
            {
                if (pixels[((y * Width) + x) * 4 + 3] > 8) ink++;
            }
        }

        return ink;
    }

    [Theory]
    [InlineData(BarSpectrumStyle.Horizon)]
    [InlineData(BarSpectrumStyle.Mirror)]
    [InlineData(BarSpectrumStyle.Matrix)]
    [InlineData(BarSpectrumStyle.Contour)]
    public void 新样式只画在给它的那一条里(BarSpectrumStyle style)
    {
        var error = RunOnStaThread(() =>
        {
            var pixels = Render(style, 0.9f, Lane);

            Assert.Equal(0, InkInColumns(pixels, 0, (int)Lane.Left - 4));
            Assert.Equal(0, InkInColumns(pixels, (int)Lane.Right + 4, Width));
            Assert.True(InkInColumns(pixels, (int)Lane.Left, (int)Lane.Right) > 200, $"{style} 在条里几乎没画东西");
        });

        Assert.Null(error);
    }

    [Fact]
    public void Legacy照旧铺满给它的整条()
    {
        var error = RunOnStaThread(() =>
        {
            var pixels = Render(BarSpectrumStyle.Legacy, 0.9f, new SpectrumLane(14, Width - 14, Height, 30));

            Assert.True(InkInColumns(pixels, 14, 40) > 0, "最左边那几根没画出来");
            Assert.True(InkInColumns(pixels, Width - 40, Width - 14) > 0, "最右边那几根没画出来");
        });

        Assert.Null(error);
    }

    [Fact]
    public void 暂停收拢之后柱子与峰值都落到零()
    {
        // 收不到零的话，定时器永远停不下来 —— 暂停时照样每 30ms 重画一次。
        var error = RunOnStaThread(() =>
        {
            var view = new SpectrumView { Width = Width, Height = Height, Lane = Lane };
            view.Update(Enumerable.Repeat(0.9f, SpectrumMonitor.BandCount).ToArray());

            var frames = 0;
            while (view.Collapse())
            {
                frames++;
                Thread.Sleep(30);
                Assert.True(frames < 200, "收拢一直停不下来");
            }

            Assert.All(view.Peaks, p => Assert.Equal(0f, p));
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 窗口里算出来的那一条：堆叠档是封面右边那一列，三区档是中栏，Legacy 是整条卡片宽。
    ///
    /// 这条要真的走一遍排版再量 —— 那一条是从排版参数反算的，而歌词栏的真实位置由 WPF 定，
    /// 两者之间的一致性纯算术测不出来。
    /// </summary>
    [Fact]
    public void 窗口把频谱放在歌词那一栏()
    {
        var error = RunOnStaThread(() =>
        {
            var settings = new AppSettings { BarSpectrumStyle = BarSpectrumStyle.Horizon };

            var window = new LyricBarWindow { Width = 697, Height = 134 };
            window.SetColors(CoverColors.Neutral, animate: false);
            window.ApplySettings(settings);
            LayOut(window, 697, 134);

            var root = window.Root;
            var column = window.TextColumn.TransformToAncestor(root).Transform(new Point(0, 0)).X;
            var lane = window.Spectrum.Lane;

            Assert.InRange(lane.Left, column - 1, column + 1);
            Assert.InRange(lane.Right, root.ActualWidth - 30, root.ActualWidth);
            Assert.True(lane.Baseline < root.ActualHeight && lane.Baseline > root.ActualHeight - 20);

            settings.BarSpectrumStyle = BarSpectrumStyle.Legacy;
            window.ApplySettings(settings);
            LayOut(window, 697, 134);
            Assert.Equal(window.Plate.CornerRadius.TopLeft, window.Spectrum.Lane.Left);
            Assert.Equal(window.Root.ActualHeight, window.Spectrum.Lane.Baseline, precision: 3);

            window.Close();

            // 三区档：中栏，居中，宽度取中栏的上限而不是它此刻的实际宽度。
            settings.BarSpectrumStyle = BarSpectrumStyle.Horizon;
            // 2000 宽：高 150 时三区档约 1600 起才分（2026-11-24 起要等中列追上门槛处的堆叠档）。
            var wide = new LyricBarWindow { Width = 2000, Height = 150 };
            wide.SetColors(CoverColors.Neutral, animate: false);
            wide.ApplySettings(settings);
            LayOut(wide, 2000, 150);

            var wideLane = wide.Spectrum.Lane;
            Assert.Equal(wide.Root.ActualWidth / 2, (wideLane.Left + wideLane.Right) / 2, precision: 3);
            Assert.Equal(wide.CenterZone.MaxWidth, wideLane.Width, precision: 3);

            wide.Close();
        });

        Assert.Null(error);
    }

    private static void LayOut(LyricBarWindow window, double width, double height)
    {
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
    }

    // 超时算失败而不是悄悄通过：见 StaThread。
    private static Exception? RunOnStaThread(Action action) => StaThread.Run(action);
}

/// <summary>
/// 压缩档的动态：底鼓一来低频顶上去、两拍之间落下来。
///
/// 实测 2026-09-18（88.2kHz、真实音乐）：旧算法下每根柱子的标准差只有 0.11，低频最高 0.7–0.8、
/// 两拍之间也落不下去 —— 用户反馈「少了点动感，kick 之后这个几乎没动」。这批测试用合成的鼓点量同一件事。
/// </summary>
public class SpectrumDynamicsTests
{
    private const int SampleRate = 48_000;
    private const int FftSize = 1024;
    private const int Bands = 28;

    /// <summary>一帧：55Hz 的底鼓（响度 kick）+ 1kHz 的「人声」（固定）。</summary>
    private static float[] Frame(double kick, double voice, int frameIndex)
    {
        var samples = new float[FftSize];
        var offset = frameIndex * FftSize;
        for (var i = 0; i < FftSize; i++)
        {
            var t = (offset + i) / (double)SampleRate;
            samples[i] = (float)((kick * Math.Sin(2 * Math.PI * 55 * t)) + (voice * Math.Sin(2 * Math.PI * 1_000 * t)));
        }

        return samples;
    }

    /// <summary>跑一段 120BPM 的鼓点（每 24 帧 ≈ 0.5 秒一下，鼓点持续 3 帧），返回最后一拍里低频的最高与最低。</summary>
    internal static (double Peak, double Valley) KickSwing(SpectrumProfile profile)
    {
        var analyzer = new SpectrumAnalyzer(Bands, FftSize, SampleRate, profile);
        double peak = 0, valley = 1;

        const int Beats = 10, FramesPerBeat = 24;
        for (var beat = 0; beat < Beats; beat++)
        {
            for (var f = 0; f < FramesPerBeat; f++)
            {
                var kick = f < 3 ? 0.8 : 0.03;
                analyzer.Feed(Frame(kick, 0.2, (beat * FramesPerBeat) + f));

                if (beat != Beats - 1) continue;
                var bass = analyzer.Values.Take(5).Max();
                peak = Math.Max(peak, bass);
                if (f > 12) valley = Math.Min(valley, bass);
            }
        }

        return (peak, valley);
    }

    [Fact]
    public void 鼓点让低频顶上去两拍之间落下来()
    {
        var (peak, valley) = KickSwing(SpectrumProfile.Focused);

        Assert.True(peak > 0.8, $"鼓点那一下只到 {peak:F2}");
        Assert.True(valley < 0.3, $"两拍之间只落到 {valley:F2}");
    }

    [Fact]
    public void 新算法的起伏比旧算法大()
    {
        // 同一段鼓点，旧算法的起伏就是用户说的「几乎没动」。量出来写在失败信息里，改参数时有个对照。
        var legacy = KickSwing(SpectrumProfile.Legacy);
        var focused = KickSwing(SpectrumProfile.Focused);

        var legacySwing = legacy.Peak - legacy.Valley;
        var focusedSwing = focused.Peak - focused.Valley;
        Assert.True(focusedSwing > legacySwing + 0.15,
            $"旧 {legacy.Valley:F2}→{legacy.Peak:F2}（{legacySwing:F2}），新 {focused.Valley:F2}→{focused.Peak:F2}（{focusedSwing:F2}）");
    }

    [Fact]
    public void 静音时什么都不画()
    {
        // 每根按自己的起伏归一化，最怕的就是把底噪撑成满格。
        var analyzer = new SpectrumAnalyzer(Bands, FftSize, SampleRate, SpectrumProfile.Focused);
        for (var i = 0; i < 40; i++) analyzer.Feed(new float[FftSize]);

        Assert.All(analyzer.Values, v => Assert.Equal(0, v, precision: 3));
    }

    [Fact]
    public void 很轻的那一段不会被撑到和最响的一样高()
    {
        // 没有「离最响那根有多远」这道封顶的话，每根都归一化到满格，整条谱一样高，看不出哪一段在响。
        var analyzer = new SpectrumAnalyzer(Bands, FftSize, SampleRate, SpectrumProfile.Focused);
        for (var frame = 0; frame < 60; frame++)
        {
            var samples = new float[FftSize];
            for (var i = 0; i < FftSize; i++)
            {
                var t = ((frame * FftSize) + i) / (double)SampleRate;

                // 1kHz 很响，5kHz 低 60dB，而且两个都在起伏（否则上下沿会重合）。
                var wobble = 0.6 + (0.4 * Math.Sin(frame * 0.7));
                samples[i] = (float)((0.5 * wobble * Math.Sin(2 * Math.PI * 1_000 * t))
                                     + (0.0005 * wobble * Math.Sin(2 * Math.PI * 5_000 * t)));
            }

            analyzer.Feed(samples);
        }

        var edges = SpectrumBands.Edges(SpectrumProfile.Focused, Bands, SampleRate / 2.0);
        var quiet = Array.FindLastIndex(edges, e => e <= 5_000);

        Assert.True(analyzer.Values[quiet] < 0.4, $"低 60dB 的那一根到了 {analyzer.Values[quiet]:F2}");
    }

    [Theory]
    [InlineData(22_050, 512)]
    [InlineData(44_100, 1024)]
    [InlineData(48_000, 1024)]
    [InlineData(88_200, 2048)]
    [InlineData(96_000, 2048)]
    [InlineData(192_000, 4096)]
    public void 采样率越高FFT越长(int sampleRate, int expected)
    {
        // 88.2kHz 下 1024 点一个 bin 是 86Hz，底鼓的基频直接掉在第一个 bin 下面 —— 那正是实测里低频「几乎没动」的一半原因。
        Assert.Equal(expected, SpectrumAnalyzer.FftSizeFor(sampleRate, SpectrumProfile.Focused));

        // Legacy 承诺和原来一模一样，固定 1024。
        Assert.Equal(1024, SpectrumAnalyzer.FftSizeFor(sampleRate, SpectrumProfile.Legacy));
    }
}
