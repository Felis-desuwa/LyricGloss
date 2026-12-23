using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LyricGloss.Bar;
using LyricGloss.Core.Audio;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Rendering;
using LyricGloss.Settings;
using Xunit;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace LyricGloss.Tests;

/// <summary>
/// 纯音乐动效（E1 流动封面 + E2 封面脉动 + C1 节拍火星）。
///
/// 这一批守的多半是「错了不报错」的东西：认不出鼓点就是一条永远不迸火星的歌词条，
/// 退不了场就是有词的歌第一句底下还压着一层流动的封面，不停表就是一个暂停着的歌词条以 33fps 重画同一张图。
/// </summary>
public class OnsetTrackerTests
{
    private const int Bands = 72;
    private const double Tick = 0.03;

    /// <summary>静音时一次都不该认出来 —— 否则暂停后恢复、或者曲间的空白里会莫名其妙地迸火星。</summary>
    [Fact]
    public void 静音时不认出任何起音()
    {
        var tracker = new OnsetTracker();
        var found = new List<Onset>();
        var zero = new float[Bands];

        for (var i = 0; i < 200; i++) tracker.Update(zero, Tick, found);

        Assert.Empty(found);
    }

    /// <summary>
    /// 底鼓每 0.6 秒一下（100 BPM），其余各根只有一点抖动：低频段每一下都认得出，高频段一次都不认。
    /// 抖动是刻意加的 —— 没有它，「超过均值的若干倍」在均值为 0 时对任何一点点上升都成立，测不出门槛。
    /// </summary>
    [Fact]
    public void 底鼓每一下都在低频段认出来_高频段不跟着认()
    {
        var tracker = new OnsetTracker();
        var found = new List<Onset>();
        var random = new Random(7);
        var values = new float[Bands];
        var lowCount = (int)Math.Round(Bands * OnsetTracker.LowSplit);

        for (var i = 0; i < 200; i++)
        {
            for (var j = 0; j < Bands; j++) values[j] = 0.3f + (float)(random.NextDouble() * 0.04);

            // 每 20 拍（0.6 秒）一下，从第 10 拍开始：陡升到 0.9，之后每拍掉两成。
            var sincePulse = (i - 10) % 20;
            if (i >= 10)
            {
                var level = 0.9f * MathF.Pow(0.8f, sincePulse);
                for (var j = 0; j < lowCount; j++) values[j] = Math.Max(values[j], level);
            }

            tracker.Update(values, Tick, found);
        }

        var low = found.Count(o => o.Band == OnsetBand.Low);
        Assert.InRange(low, 9, 10);
        Assert.DoesNotContain(found, o => o.Band == OnsetBand.High);
    }

    /// <summary>同一段两次起音至少隔 160ms：一次底鼓的上升常常跨两拍，不挡的话一下鼓迸两撮火星。</summary>
    [Fact]
    public void 挨得太近的两下只算一次()
    {
        var tracker = new OnsetTracker();
        var found = new List<Onset>();
        var values = new float[Bands];

        tracker.Update(values, Tick, found);
        for (var j = 0; j < 12; j++) values[j] = 0.5f;
        tracker.Update(values, Tick, found);
        for (var j = 0; j < 12; j++) values[j] = 1f;
        tracker.Update(values, Tick, found);

        Assert.Single(found, o => o.Band == OnsetBand.Low);
    }

    /// <summary>
    /// 定时器停过一阵（拖动缩放、暂停后恢复）：第一拍不拿很久以前的那一拍比，
    /// 否则整段时间里的变化会被当成一次起音，恢复播放那一下平白迸一撮。
    /// </summary>
    [Fact]
    public void 断过一阵之后第一拍不判()
    {
        var tracker = new OnsetTracker();
        var found = new List<Onset>();

        tracker.Update(new float[Bands], Tick, found);
        var loud = Enumerable.Repeat(1f, Bands).ToArray();
        tracker.Update(loud, 0.5, found);

        Assert.Empty(found);
    }

    /// <summary>窗口拉宽、段数跟着变：不拿长度不同的两排硬比。</summary>
    [Fact]
    public void 段数变了从头来()
    {
        var tracker = new OnsetTracker();
        var found = new List<Onset>();

        tracker.Update(new float[Bands], Tick, found);
        tracker.Update(Enumerable.Repeat(1f, Bands + 4).ToArray(), Tick, found);

        Assert.Empty(found);
    }

    /// <summary>强度按这一段最近的峰算相对量：重的一下比轻的一下强，都在 0–1 之间。</summary>
    [Fact]
    public void 重的一下比轻的一下强()
    {
        var tracker = new OnsetTracker();
        var found = new List<Onset>();
        var values = new float[Bands];

        void Pulse(float level)
        {
            for (var j = 0; j < 12; j++) values[j] = level;
            tracker.Update(values, Tick, found);
            for (var k = 0; k < 15; k++)
            {
                for (var j = 0; j < 12; j++) values[j] *= 0.7f;
                tracker.Update(values, Tick, found);
            }
        }

        tracker.Update(values, Tick, found);
        Pulse(1f);
        Pulse(0.35f);

        var lows = found.Where(o => o.Band == OnsetBand.Low).ToList();
        Assert.Equal(2, lows.Count);
        Assert.True(lows[0].Strength > lows[1].Strength, $"{lows[0].Strength:F2} vs {lows[1].Strength:F2}");
        Assert.All(lows, o => Assert.InRange(o.Strength, OnsetTracker.MinStrength, 1));
    }
}

public class SparkFieldTests
{
    /// <summary>底鼓的火星出在左边那 28%（低频在最左），从柱子顶上出来、往上走。</summary>
    [Fact]
    public void 底鼓的火星从左边那一截的柱子顶上出来()
    {
        var field = new SparkField(new Random(1));
        field.Emit(new Onset(OnsetBand.Low, 1), 100, 500, _ => 80, 1);

        Assert.Equal(24, field.Count);
        for (var i = 0; i < field.Count; i++)
        {
            var p = field[i];
            Assert.InRange(p.X, 100, 100 + (0.28 * 500));
            Assert.Equal(80, p.Y);
            Assert.True(p.Vy < 0);
        }
    }

    /// <summary>镲的火星在右边，而且一次至多一粒（镲一秒十几下，每下一撮就糊成一片了）。</summary>
    [Fact]
    public void 镲的火星在右边且一次至多一粒()
    {
        var field = new SparkField(new Random(2));
        for (var i = 0; i < 40; i++) field.Emit(new Onset(OnsetBand.High, 1), 0, 500, _ => 50, 1);

        Assert.InRange(field.Count, 1, 40);
        for (var i = 0; i < field.Count; i++) Assert.True(field[i].X >= 0.7 * 500);
    }

    /// <summary>同屏有上限，挤掉的是最老的。鼓点密的段落里宁可早死几粒，也不让每帧的方块数失控。</summary>
    [Fact]
    public void 同屏不超过上限()
    {
        var field = new SparkField(new Random(3));
        for (var i = 0; i < 40; i++) field.Emit(new Onset(OnsetBand.Low, 1), 0, 500, _ => 50, 1);

        Assert.Equal(SparkField.Capacity, field.Count);
    }

    /// <summary>往上飘、越来越淡，到寿命就出列（最长 1.5 秒）。</summary>
    [Fact]
    public void 往上飘并在寿命到了之后出列()
    {
        var field = new SparkField(new Random(4));
        field.Emit(new Onset(OnsetBand.Mid, 1), 0, 500, _ => 100, 1);
        var before = field[0].Y;

        field.Step(0.2);
        Assert.True(field[0].Y < before);
        Assert.True(field[0].Alpha < 1);

        for (var i = 0; i < 60; i++) field.Step(0.03);
        Assert.Equal(0, field.Count);
    }
}

public class CoverBlurTests
{
    private static byte[] Solid(int side, byte b, byte g, byte r)
    {
        var bytes = new byte[side * side * 4];
        for (var i = 0; i < bytes.Length; i += 4)
        {
            bytes[i] = b;
            bytes[i + 1] = g;
            bytes[i + 2] = r;
            bytes[i + 3] = 255;
        }

        return bytes;
    }

    /// <summary>
    /// 四周必须渐隐成透明：不渐隐的话，旋转时方块的边会露出来（画布的第一版就是这样，离屏一看就是四条硬边）。
    /// </summary>
    [Fact]
    public void 四角全透明中心不透明()
    {
        var output = CoverBlur.Build(Solid(24, 40, 120, 200), 24, 24, 96);

        Assert.Equal(CoverBlur.Size * CoverBlur.Size * 4, output.Length);
        int Alpha(int x, int y) => output[((y * CoverBlur.Size) + x) * 4 + 3];
        Assert.Equal(0, Alpha(0, 0));
        Assert.Equal(0, Alpha(CoverBlur.Size - 1, 0));
        Assert.Equal(0, Alpha(0, CoverBlur.Size - 1));
        // 遮罩从中心起就在缓缓往下走（半径 0.55 处 0.85），正中那一格是 254 而不是 255。
        Assert.InRange(Alpha(CoverBlur.Size / 2, CoverBlur.Size / 2), 250, 255);
    }

    /// <summary>
    /// 预乘格式：每个颜色通道都不能超过 alpha。提饱和会把通道推出 [0, 1]，
    /// 不在预乘之前夹住的话，WPF 合成时透明边缘上会发白发亮。
    /// </summary>
    [Fact]
    public void 预乘之后每个通道都不超过alpha()
    {
        var random = new Random(9);
        var input = new byte[24 * 24 * 4];
        random.NextBytes(input);

        var output = CoverBlur.Build(input, 24, 24, 96);
        for (var i = 0; i < output.Length; i += 4)
        {
            Assert.True(output[i] <= output[i + 3] && output[i + 1] <= output[i + 3] && output[i + 2] <= output[i + 3]);
        }
    }

    /// <summary>糊过、提过饱和，颜色还是封面的颜色：红封面出来的是红的。</summary>
    [Fact]
    public void 红封面糊出来还是红的()
    {
        var output = CoverBlur.Build(Solid(24, 30, 30, 200), 24, 24, 96);
        var center = ((CoverBlur.Size / 2 * CoverBlur.Size) + (CoverBlur.Size / 2)) * 4;

        Assert.True(output[center + 2] > output[center + 1] + 100);
        Assert.True(output[center + 2] > output[center] + 100);
    }

    [Fact]
    public void 输入不像样时返回空()
    {
        Assert.Empty(CoverBlur.Build([], 0, 0, 0));
        Assert.Empty(CoverBlur.Build(new byte[10], 24, 24, 96));
    }
}

public class InstrumentalMotionTests
{
    /// <summary>
    /// 四份封面的参数逐位照抄设计画布（Bar.dc.html 里 drawCoverFlow 的 copies）。
    /// 用户是看着画布挑的，这里的数一改，观感就不是他选的那个了。
    /// </summary>
    [Fact]
    public void 四份封面的参数与设计画布相同()
    {
        FlowCopy[] canvas =
        [
            new(1.25, 0.5, 0.5, 0, 1 / 48.0, 1, 0.55),
            new(0.8, 0.3, 0.5, 0, -1 / 34.0, 1, 0.5),
            new(0.5, 0.62, 0.5, 0.2, 1 / 26.0, 29, 0.45),
            new(0.25, 0.82, 0.5, 0.14, -1 / 18.0, 23, 0.45),
        ];

        Assert.Equal(canvas, InstrumentalMotion.Copies);
    }

    /// <summary>位置公式与画布上的 JS 逐点相同：绕圈的两份，横向按宽、纵向按高 ×1.4。</summary>
    [Fact]
    public void 绕圈那两份的位置与画布上的式子相同()
    {
        const double w = 629;
        const double h = 122;
        const double t = 17.3;

        var (x, y, size, angle) = InstrumentalMotion.Place(2, t, w, h);

        var phase = (2 * Math.PI * t / 29) + 2;
        Assert.Equal((0.62 * w) + (0.2 * w * Math.Cos(phase)), x, 9);
        Assert.Equal((0.5 * h) + (0.2 * h * 1.4 * Math.Sin(phase)), y, 9);
        Assert.Equal(0.5 * w, size, 9);
        Assert.Equal(360 * t / 26, angle, 9);
    }

    /// <summary>压暗那层：平时 0.46，低频上来最多少压 8%；系统关了动画时不跟着动。</summary>
    [Fact]
    public void 压暗随低频起落最多八个百分点()
    {
        Assert.Equal(0.46, InstrumentalMotion.VeilAlpha(1, 1, reduced: false), 9);
        Assert.Equal(0.38, InstrumentalMotion.VeilAlpha(2, 1, reduced: false), 9);
        Assert.Equal(0.38, InstrumentalMotion.VeilAlpha(9, 1, reduced: false), 9);
        Assert.Equal(0.54, InstrumentalMotion.VeilAlpha(0, 1, reduced: false), 9);
        Assert.Equal(0.46, InstrumentalMotion.VeilAlpha(2, 1, reduced: true), 9);
        Assert.Equal(0, InstrumentalMotion.VeilAlpha(1, 0, reduced: false), 9);
    }

    /// <summary>
    /// E2「往下踩」（画布第二轮 Q2）：底鼓那一帧直接缩到 92%，停 30ms，按 90ms 的时间常数回来，不过头。
    /// 数逐位照画布上的 JS：<c>k.s * (k.age &lt; 0.03 ? 1 : exp(-(k.age - 0.03) / 0.09))</c>、<c>1 - 0.08·e·on</c>。
    /// 没有底鼓时纹丝不动 —— 不是一直在呼吸。
    /// </summary>
    [Fact]
    public void 往下踩最深到九成二_停三十毫秒再收回_不过头()
    {
        Assert.Equal(1, InstrumentalMotion.Punch(0, 1));
        Assert.Equal(1, InstrumentalMotion.Punch(0.029, 1));
        Assert.Equal(Math.Exp(-1), InstrumentalMotion.Punch(0.12, 1), 9);
        Assert.Equal(0.5, InstrumentalMotion.Punch(0.01, 0.5), 9);
        Assert.Equal(1, InstrumentalMotion.Punch(0, 7));

        Assert.Equal(1, InstrumentalMotion.CoverScale(0, 1, 1));
        Assert.Equal(0.92, InstrumentalMotion.CoverScale(1, 1, 1), 9);
        Assert.Equal(0.92, InstrumentalMotion.CoverScale(5, 1, 1), 9);
        Assert.Equal(1, InstrumentalMotion.CoverScale(1, 0, 1));
        Assert.Equal(1, InstrumentalMotion.CoverScale(double.NaN, 1, 1));

        // 从踩下去到回来，一路只往 1 走，从不超过 1。
        var previous = 0.0;
        for (var age = 0.0; age < 0.6; age += 0.005)
        {
            var scale = InstrumentalMotion.CoverScale(InstrumentalMotion.Punch(age, 1), 1, 1);
            Assert.InRange(scale, previous, 1);
            previous = scale;
        }
    }

    /// <summary>几下挨着时取最大，不叠加 —— 叠加的话一串快鼓会越踩越深。</summary>
    [Fact]
    public void 几下挨着时取最大不叠加()
    {
        KickPulse[] kicks = [new(0.01, 1), new(0.02, 1), new(0.2, 0.9)];
        Assert.Equal(1, InstrumentalMotion.Punch(kicks));
    }

    /// <summary>身后那圈光只跟底鼓闪：平时 0.08，底鼓上 0.48；半径 1.05 倍封面（画布 Q2）。</summary>
    [Fact]
    public void 光圈平时很淡只在底鼓上闪()
    {
        Assert.Equal(0.08, InstrumentalMotion.HaloAlpha(0, 1, 1), 9);
        Assert.Equal(0.48, InstrumentalMotion.HaloAlpha(1, 1, 1), 9);
        Assert.Equal(0, InstrumentalMotion.HaloAlpha(1, 0, 1), 9);
        Assert.Equal(1.05, InstrumentalMotion.HaloRadius);
    }

    [Fact]
    public void 细线从封面边上三像素荡到十九像素并淡掉()
    {
        Assert.Equal((3.0, 0.45), InstrumentalMotion.Ring(0));
        var (grow, alpha) = InstrumentalMotion.Ring(1);
        Assert.Equal(19, grow, 9);
        Assert.Equal(0, alpha, 9);
    }

    /// <summary>
    /// 低频按「此刻 ÷ 最近 4 秒均值」取相对量：稳定的低频在 1 附近（不管绝对音量多大），
    /// 暂停时归零 —— 但均值不动，恢复播放那一下不会被放大成一记重拳。
    /// </summary>
    [Fact]
    public void 低频相对量与绝对音量无关_暂停归零()
    {
        var quiet = new RelativeLevel();
        var loud = new RelativeLevel();
        for (var i = 0; i < 1000; i++)
        {
            quiet.Update(0.3, 0.03, playing: true);
            loud.Update(0.9, 0.03, playing: true);
        }

        Assert.InRange(quiet.Value, 0.8, 1.0);
        Assert.InRange(loud.Value, 0.9, 1.0);

        for (var i = 0; i < 100; i++) loud.Update(0, 0.03, playing: false);
        Assert.True(loud.Value < 0.01);

        loud.Update(0.9, 0.03, playing: true);
        Assert.True(loud.Value < 0.5, $"恢复第一拍 {loud.Value:F2}");
    }
}

public class InstrumentalStageTests
{
    private static readonly TrackInfo Track = new("Lantern Drift", "Placeholder Artist", "Placeholder Album");

    private static LyricFrame Silent(bool playing = true) => new(
        Track, string.Empty, string.Empty, -1, LyricSourceKind.None, TimelineConfidence.Unknown, playing,
        Notice: "此歌曲的歌词不可用。");

    private static LyricFrame Line() => new(
        Track, "Morning leaks in through the blinds", "晨光从百叶窗的缝里漏进来", 0,
        LyricSourceKind.Live, TimelineConfidence.Unknown, IsPlaying: true);

    /// <summary>建一个歌词条，系统「动画效果」按参数给定，不取决于跑测试那台机器。</summary>
    private static LyricBarWindow NewBar(bool animations = true, double width = 641, double height = 134)
    {
        var window = new LyricBarWindow { Width = width, Height = height };
        window.Stage.AnimationsEnabled = () => animations;
        return window;
    }

    private static void LayOut(LyricBarWindow window, double width, double height)
    {
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
    }

    private static BitmapSource OrangeCover()
    {
        const int side = 64;
        var pixels = new byte[side * side * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 0x30;
            pixels[i + 1] = 0x80;
            pixels[i + 2] = 0xF0;
            pixels[i + 3] = 0xFF;
        }

        var bitmap = BitmapSource.Create(side, side, 96, 96, PixelFormats.Bgra32, null, pixels, side * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static CoverColors Palette() => new(
        new Rgb(0x2E, 0x23, 0x1C), new Rgb(0x1A, 0x14, 0x10), Rgb.White, new Rgb(0xB4, 0xB4, 0xBA), IsDark: true);

    /// <summary>
    /// 什么时候上场：有曲目就演，**有没有歌词都一样**（用户反馈「不要有歌词的一个动效没歌词的另一个动效」）。
    /// 没有曲目（什么都没在放）不演；设置关着不演。
    /// </summary>
    [Fact]
    public void 有曲目就上场_有没有歌词都一样()
    {
        var error = StaThread.Run(() =>
        {
            var window = new LyricBarWindow { Width = 641, Height = 134 };
            var settings = new AppSettings();

            window.Render(Silent(), settings);
            Assert.True(window.Stage.Active);

            window.Render(Line(), settings);
            Assert.True(window.Stage.Active);

            window.Render(LyricFrame.Idle, settings);
            Assert.False(window.Stage.Active);

            window.Render(Silent(), settings);
            Assert.True(window.Stage.Active);

            // 拨开关不换帧：必须在 ApplySettings 这一步就生效（控制器帧不变时只调它）。
            settings.BarInstrumentalShow = false;
            window.ApplySettings(settings);
            Assert.False(window.Stage.Active);

            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 流动封面真的画出来了：同一张橙色封面、同一套配色，开着与关着各离屏渲一张，
    /// 歌词栏那一块开着的要明显偏暖。不量像素的话，「位图没算出来」「压暗盖死了」「没裁进圆角里」
    /// 都只是一条安静的空白。
    /// </summary>
    [Fact]
    public void 流动封面真的画在歌词栏底下()
    {
        var error = StaThread.Run(() =>
        {
            var on = Warmth(show: true);
            var off = Warmth(show: false);
            Assert.True(on > off + 20, $"开着 {on:F1}，关着 {off:F1}");
        });

        Assert.Null(error);
    }

    private static double Warmth(bool show)
    {
        const int width = 641;
        const int height = 134;
        var window = NewBar();
        var settings = new AppSettings { BarInstrumentalShow = show, BarSpectrum = false };

        window.SetColors(Palette(), animate: false);
        window.SetArtwork(OrangeCover());
        window.Render(Silent(), settings);
        LayOut(window, width, height);

        // 走 1.5 秒：淡入（时间常数 0.12 秒）早就走完了。
        for (var i = 0; i < 50; i++) window.Stage.Advance(0.03, null, window.Spectrum, Rect.Empty, 8, 18, 18);
        LayOut(window, width, height);

        var root = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        window.Close();

        // 歌词栏右半边、竖直居中那一条：那里既没有字也没有频谱。
        var sum = 0.0;
        var count = 0;
        for (var y = 55; y < 80; y++)
        {
            for (var x = 420; x < 600; x++)
            {
                var o = ((y * width) + x) * 4;
                sum += pixels[o + 2] - pixels[o];
                count++;
            }
        }

        return sum / count;
    }

    /// <summary>
    /// 鼓点真的迸出火星，而且从柱子顶上出来：底鼓的那一撮落在频谱这一条的左边 28%。
    /// 频谱那一条的位置由排版给（ApplySpectrumLane），这里走真实的排版而不是手写一个。
    /// </summary>
    [Fact]
    public void 底鼓从频谱左边那一截迸出火星()
    {
        var error = StaThread.Run(() =>
        {
            const int width = 641;
            const int height = 134;
            var window = NewBar();
            var settings = new AppSettings();
            window.SetColors(Palette(), animate: false);
            window.Render(Silent(), settings);
            LayOut(window, width, height);

            var lane = window.Spectrum.Lane;
            Assert.False(lane.IsEmpty);

            var values = new float[72];
            var seen = 0;
            for (var i = 0; i < 60; i++)
            {
                var pulse = i % 20 == 5;
                for (var j = 0; j < values.Length; j++) values[j] = 0.3f;
                if (pulse) for (var j = 0; j < 12; j++) values[j] = 0.95f;

                window.Spectrum.Update(values);
                window.Stage.Advance(0.03, values, window.Spectrum, new Rect(24, 24, 85, 85), 7, 18, 18);
                if (!pulse) continue;

                // 刚迸出来的这一撮（只走了一拍）：每一粒都在频谱这一条的左边 28%、柱子顶那一带。
                // 上一下鼓迸的那些已经飘上去了，不在此列。
                var sparks = window.Stage.Sparks;
                for (var k = 0; k < sparks.Count; k++)
                {
                    var p = sparks[k];
                    if (p.Age > 0.031) continue;
                    seen++;
                    Assert.InRange(p.X, lane.Left - 1, lane.Left + (0.28 * lane.Width) + 1);
                    Assert.InRange(p.Y, lane.Baseline - lane.MaxHeight - 6, lane.Baseline);
                }
            }

            Assert.True(seen > 0, "三下底鼓，一粒火星都没有");
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 底鼓一到封面往下踩：这一拍直接缩到 92%，之后一路回到原大小，从不超过 1。
    /// </summary>
    [Fact]
    public void 底鼓一到封面往下踩_回来时不过头()
    {
        var error = StaThread.Run(() =>
        {
            var window = NewBar();
            window.Render(Silent(), new AppSettings());
            for (var i = 0; i < 30; i++) window.Stage.Advance(0.03, null, window.Spectrum, new Rect(24, 24, 85, 85), 7, 18, 18);
            Assert.Equal(1, window.Stage.CoverScale);

            window.Stage.Advance(0.03, null, window.Spectrum, new Rect(24, 24, 85, 85), 7, 18, 18, [new KickPulse(0.01, 1)]);
            Assert.Equal(0.92, window.Stage.CoverScale, 6);

            var previous = window.Stage.CoverScale;
            for (var i = 0; i < 30; i++)
            {
                window.Stage.Advance(0.03, null, window.Spectrum, new Rect(24, 24, 85, 85), 7, 18, 18);
                Assert.InRange(window.Stage.CoverScale, previous, 1);
                previous = window.Stage.CoverScale;
            }

            Assert.Equal(1, window.Stage.CoverScale);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 晚拿到的那一下（UI 线程被拖住、或者拿到时已经过了 0.2 秒）踩得浅：年龄按起音时刻算，
    /// 画面上是它此刻该在的位置，而不是从头踩一遍 —— 那样封面就总是踩在鼓点之后。
    /// </summary>
    [Fact]
    public void 晚拿到的那一下按起音时刻算_踩得浅()
    {
        var error = StaThread.Run(() =>
        {
            var window = NewBar();
            window.Render(Silent(), new AppSettings());
            for (var i = 0; i < 30; i++) window.Stage.Advance(0.03, null, window.Spectrum, new Rect(24, 24, 85, 85), 7, 18, 18);

            window.Stage.Advance(0.03, null, window.Spectrum, new Rect(24, 24, 85, 85), 7, 18, 18, [new KickPulse(0.2, 1)]);

            Assert.Equal(1 - (0.08 * Math.Exp(-(0.2 - 0.03) / 0.09)), window.Stage.CoverScale, 6);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 只跟底鼓：频谱低频那几根猛涨（原来靠它认鼓点，贝斯也会顶起来）不再让封面动，光圈也不跟着起落。
    /// 火星照旧从频谱里迸（那是 C1，本来就从柱子顶上出来）。
    /// </summary>
    [Fact]
    public void 封面与光圈不再跟频谱低频走_只跟底鼓()
    {
        var error = StaThread.Run(() =>
        {
            const int width = 641;
            const int height = 134;
            var window = NewBar();
            window.Render(Silent(), new AppSettings());
            LayOut(window, width, height);

            var values = new float[72];
            for (var i = 0; i < 60; i++)
            {
                for (var j = 0; j < values.Length; j++) values[j] = 0.3f;
                if (i % 20 == 5) for (var j = 0; j < 12; j++) values[j] = 0.95f;
                window.Spectrum.Update(values);
                window.Stage.Advance(0.03, values, window.Spectrum, new Rect(24, 24, 85, 85), 7, 18, 18);
                Assert.Equal(1, window.Stage.CoverScale);
                Assert.Equal(0, window.Stage.Punch);
            }

            Assert.True(window.Stage.SparkCount > 0, "频谱里的鼓点照样该迸火星");
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>够强的底鼓荡一圈细线，两秒内只荡一圈（真音频不知道小节线，按这个近似「每小节一圈」）。</summary>
    [Fact]
    public void 够强的底鼓荡一圈细线_两秒内只一圈()
    {
        var error = StaThread.Run(() =>
        {
            var window = NewBar();
            window.Render(Silent(), new AppSettings());
            var cover = new Rect(24, 24, 85, 85);
            for (var i = 0; i < 30; i++) window.Stage.Advance(0.03, null, window.Spectrum, cover, 7, 18, 18);

            window.Stage.Advance(0.03, null, window.Spectrum, cover, 7, 18, 18, [new KickPulse(0, 0.5)]);
            Assert.Equal(0, window.Stage.RingCount);

            window.Stage.Advance(0.03, null, window.Spectrum, cover, 7, 18, 18, [new KickPulse(0, 1)]);
            Assert.Equal(1, window.Stage.RingCount);

            // 0.5 秒后又一下：第一圈还在荡，也不许再起一圈。
            for (var i = 0; i < 16; i++) window.Stage.Advance(0.03, null, window.Spectrum, cover, 7, 18, 18);
            window.Stage.Advance(0.03, null, window.Spectrum, cover, 7, 18, 18, [new KickPulse(0, 1)]);
            Assert.Equal(1, window.Stage.RingCount);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 整条链：捕获线程上认出一下底鼓 → 窗口不等下一拍定时器、马上出一帧 → 封面踩下去。
    /// 少了哪一环都不报错，只是封面不动（或者晚半拍才动）。
    /// </summary>
    [Fact]
    public void 认出底鼓之后窗口马上出一帧封面踩下去()
    {
        var error = StaThread.Run(() =>
        {
            var window = NewBar();
            window.Render(Silent(), new AppSettings());
            for (var i = 0; i < 30; i++) window.Stage.Advance(0.03, null, window.Spectrum, new Rect(24, 24, 85, 85), 7, 18, 18);
            var feed = new KickFeed();
            window.AttachKicks(feed);

            var (samples, _) = KickSynth.FourOnTheFloor(48_000, 1.2, first: 0.6);
            var events = 0;
            feed.Kicked += () => events++;
            for (var start = 0; start < samples.Length && events == 0; start += 480)
            {
                feed.OnSamples(samples.AsSpan(start, Math.Min(480, samples.Length - start)), 48_000, discontinuity: false);
            }

            Assert.Equal(1, events);

            // 捕获线程投的是一个 Render 优先级的活：让 Dispatcher 跑到比它低的优先级，它就跑过了。
            Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.Background);

            Assert.True(window.Stage.Punch > 0.6, $"封面该正踩着，实际 {window.Stage.Punch}");
            Assert.True(window.Stage.CoverScale < 0.96, $"封面该缩下去，实际 {window.Stage.CoverScale}");
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 暂停：收起、定住，然后**不再要帧** —— 否则一个暂停着的歌词条会一直以 33fps 重画同一张图。
    /// 封面也要落回原大小，不能停在跳起来的那一下。
    /// </summary>
    [Fact]
    public void 暂停之后收起并不再要帧()
    {
        var error = StaThread.Run(() =>
        {
            var window = NewBar();
            var settings = new AppSettings();
            window.Render(Silent(), settings);

            var values = new float[72];
            for (var i = 0; i < 20; i++)
            {
                for (var j = 0; j < 12; j++) values[j] = i % 10 == 0 ? 1f : 0.2f;
                KickPulse[]? kicks = i % 10 == 0 ? [new KickPulse(0.01, 1)] : null;
                window.Stage.Advance(0.03, values, window.Spectrum, new Rect(24, 24, 85, 85), 7, 18, 18, kicks);
            }

            Assert.True(window.Stage.NeedsFrames);

            window.Render(Silent(playing: false), settings);
            for (var i = 0; i < 100; i++) window.Stage.Advance(0.03, null, window.Spectrum, new Rect(24, 24, 85, 85), 7, 18, 18);

            Assert.False(window.Stage.NeedsFrames);
            Assert.Equal(1, window.Stage.CoverScale);
            Assert.Equal(0, window.Stage.SparkCount);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 前奏里演着，第一句歌词出来也不退场（原来会退，后来统一成一套）。
    /// </summary>
    [Fact]
    public void 歌词出来了也不退场()
    {
        var error = StaThread.Run(() =>
        {
            var window = NewBar();
            var settings = new AppSettings();
            window.Render(Silent(), settings);
            for (var i = 0; i < 30; i++) window.Stage.Advance(0.03, null, window.Spectrum, Rect.Empty, 7, 18, 18);
            Assert.True(window.Stage.Fade > 0.99);

            window.Render(Line(), settings);
            for (var i = 0; i < 30; i++) window.Stage.Advance(0.03, null, window.Spectrum, Rect.Empty, 7, 18, 18);

            Assert.Equal(1, window.Stage.Fade);
            Assert.True(window.Stage.NeedsFrames);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 关掉开关：约 0.25 秒内退场，退完就不再要帧 —— 否则关了动效的歌词条还在 33fps 重画。
    /// </summary>
    [Fact]
    public void 关掉开关之后退场并不再要帧()
    {
        var error = StaThread.Run(() =>
        {
            var window = NewBar();
            var settings = new AppSettings();
            window.Render(Line(), settings);
            for (var i = 0; i < 30; i++) window.Stage.Advance(0.03, null, window.Spectrum, Rect.Empty, 7, 18, 18);
            Assert.True(window.Stage.Fade > 0.99);

            settings.BarInstrumentalShow = false;
            window.ApplySettings(settings);

            // 时间常数 0.12 秒：0.25 秒时已经掉到一成多，0.9 秒时只剩 e^-7.5 ≈ 0.06%，被夹到 0。
            for (var i = 0; i < 8; i++) window.Stage.Advance(0.03, null, window.Spectrum, Rect.Empty, 7, 18, 18);
            Assert.InRange(window.Stage.Fade, 0, 0.15);
            for (var i = 0; i < 22; i++) window.Stage.Advance(0.03, null, window.Spectrum, Rect.Empty, 7, 18, 18);
            Assert.Equal(0, window.Stage.Fade);
            Assert.False(window.Stage.NeedsFrames);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 关窗必须把那条定时器停掉 —— 纯音乐动效也挂在它上面了。DispatcherTimer 挂在 Dispatcher 上而不是窗口上，
    /// 漏停就是一个已关闭的窗口 + 一条 33fps 的 tick 永远跑下去（见 OnClosed 上的说明）。
    /// </summary>
    [Fact]
    public void 关窗之后定时器停了()
    {
        var error = StaThread.Run(() =>
        {
            var window = NewBar();
            window.Render(Silent(), new AppSettings());

            var field = typeof(LyricBarWindow).GetField("_spectrumTimer", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var timer = (DispatcherTimer?)field.GetValue(window);
            Assert.NotNull(timer);
            Assert.True(timer!.IsEnabled);

            window.Close();
            Assert.False(timer.IsEnabled);
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 系统关了「动画效果」：不迸火星、封面不跳、流动封面的钟不走；站定之后也不再要帧。
    /// 那是用户在系统里明说过不要动的（与换行的粒子消散同一个判据）。
    /// </summary>
    [Fact]
    public void 系统关了动画时不迸不跳不飘()
    {
        var error = StaThread.Run(() =>
        {
            const int width = 641;
            const int height = 134;
            var window = NewBar(animations: false);
            window.Render(Silent(), new AppSettings());
            LayOut(window, width, height);

            var values = new float[72];
            for (var i = 0; i < 60; i++)
            {
                for (var j = 0; j < values.Length; j++) values[j] = 0.3f;
                if (i % 20 == 5) for (var j = 0; j < 12; j++) values[j] = 0.95f;
                window.Spectrum.Update(values);
                window.Stage.Advance(0.03, values, window.Spectrum, new Rect(24, 24, 85, 85), 7, 18, 18, [new KickPulse(0.01, 1)]);
                Assert.Equal(1, window.Stage.CoverScale);
            }

            Assert.Equal(0, window.Stage.SparkCount);
            Assert.Equal(0, window.Stage.Drift);
            Assert.False(window.Stage.NeedsFrames);
            window.Close();
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 换封面时那张糊掉的小图当场算好；没有封面时不画流动封面（而不是拿上一首的接着转）。
    /// </summary>
    [Fact]
    public void 换封面时算好糊掉的小图()
    {
        var error = StaThread.Run(() =>
        {
            var window = new LyricBarWindow { Width = 641, Height = 134 };

            window.SetArtwork(OrangeCover());
            Assert.NotNull(window.Stage.FlowImage);
            Assert.Equal(CoverBlur.Size, window.Stage.FlowImage!.PixelWidth);

            window.SetArtwork(null);
            Assert.Null(window.Stage.FlowImage);
            window.Close();
        });

        Assert.Null(error);
    }
}
