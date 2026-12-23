using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LyricGloss.Bar;
using LyricGloss.Settings;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 离屏目检用：把密集档渲成 PNG 写到 <c>%TEMP%\lyricgloss-spectrum</c>，人眼看一眼。
///
/// 只在设了环境变量 <c>LYRICGLOSS_SHOT=1</c> 时才画 —— 平时跑测试不该往盘上写文件。
/// 写法照 docs/DEVELOPMENT.md 那条：离屏 RenderTargetBitmap、192 DPI、渲染元素本身（不是未 Show 的 Window）。
/// </summary>
public class SpectrumDensityShot
{
    [Fact]
    public void 画一张密集档的图()
    {
        // 平时跑测试不该往盘上写文件。
        if (Environment.GetEnvironmentVariable("LYRICGLOSS_SHOT") != "1") return;

        var directory = Path.Combine(Path.GetTempPath(), "lyricgloss-spectrum");
        Directory.CreateDirectory(directory);

        var error = RunOnStaThread(() =>
        {
            Shoot(directory, "horizon-dense", BarSpectrumStyle.Horizon, 1054);
            Shoot(directory, "horizon-narrow", BarSpectrumStyle.Horizon, 292);
            Shoot(directory, "matrix-dense", BarSpectrumStyle.Matrix, 1054);
            Shoot(directory, "matrix-narrow", BarSpectrumStyle.Matrix, 292);
        });

        Assert.Null(error);
    }

    /// <summary>
    /// 走 <see cref="StaThread"/>：它那把全进程的锁让这里与别的窗口测试不会同时读 BAML（见那边的注释）。
    /// 截图一次要画好几张，超时给宽一些；原来这里是不带超时的 <c>Join()</c>，卡住就永远等下去。
    /// </summary>
    private static Exception? RunOnStaThread(Action action) => StaThread.Run(action, timeoutSeconds: 300);

    private static void Shoot(string directory, string name, BarSpectrumStyle style, int laneWidth)
    {
        const int Margin = 20;
        var width = laneWidth + (Margin * 2);
        const int Height = 64;

        var bands = SpectrumView.BandsFor(style, laneWidth);
        var lane = new SpectrumLane(Margin, Margin + laneWidth, Height - 16, 18);

        var view = new SpectrumView
        {
            Width = width,
            Height = Height,
            Appearance = style,
            Lane = lane,
        };

        view.SetColors(Colors.White, Color.FromRgb(0x3F, 0x96, 0xC4));
        view.Measure(new Size(width, Height));
        view.Arrange(new Rect(0, 0, width, Height));

        // 一帧像样的谱：低频高、往上走低，再叠两条慢波。
        var values = new float[bands];
        for (var i = 0; i < bands; i++)
        {
            var t = i / (double)(bands - 1);
            var shape = 0.94 - (0.56 * t);
            var wob = (Math.Sin(i * 0.9) * 0.18) + (Math.Sin(i * 0.31) * 0.14);
            values[i] = (float)Math.Clamp(shape + wob, 0.03, 1);
        }

        for (var i = 0; i < 12; i++) view.Update(values);
        view.UpdateLayout();

        var bitmap = new RenderTargetBitmap(width * 2, Height * 2, 192, 192, PixelFormats.Pbgra32);
        bitmap.Render(view);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));

        using var stream = File.Create(Path.Combine(directory, name + ".png"));
        encoder.Save(stream);
    }
}
