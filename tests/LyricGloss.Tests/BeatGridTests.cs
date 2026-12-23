using LyricGloss.Core.Audio;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 边听边估拍子（<see cref="BeatGrid"/>）。认底鼓靠它决定「拍点附近放低门槛、拍与拍之间抬高」，
/// 拍子估错了不报错 —— 只会让拍上的底鼓照样漏、拍间的贝斯照样被当成底鼓，而且错得很有规律，像是「每隔几拍漏一下」。
/// </summary>
public class BeatGridTests
{
    /// <summary>每 <paramref name="periodBins"/> 格一下起音，外加一点底噪。</summary>
    private static BeatGrid Feed(double periodBins, int bins, double noise = 0.3, int seed = 1, double firstAt = 7.3)
    {
        var grid = new BeatGrid();
        var rng = new Random(seed);
        var next = firstAt;
        for (var i = 0; i < bins; i++)
        {
            var onset = noise * rng.NextDouble();
            if (i >= (int)Math.Floor(next))
            {
                onset += 6;
                next += periodBins;
            }

            grid.Push(onset);
        }

        return grid;
    }

    [Theory]
    [InlineData(50.0)]    // 120 BPM
    [InlineData(46.15)]   // 130 BPM：真机那首歌
    [InlineData(64.0)]    // 94 BPM
    public void 四拍的起音锁得住拍长与相位(double period)
    {
        var grid = Feed(period, 700);

        Assert.True(grid.Locked, $"没锁住，可信度 {grid.Confidence:0.00}");
        Assert.InRange(grid.PeriodBins, period - 0.6, period + 0.6);

        // 下一拍（外推出去）离拍点不超过 20ms —— 认底鼓在拍点前后 35ms 里放低门槛。
        var next = 7.3;
        while (next < 700) next += period;
        Assert.InRange(grid.DistanceSeconds(Math.Floor(next) + 0.5), 0, 0.02);

        // 两拍正中间离拍点半拍。
        Assert.InRange(grid.DistanceSeconds(Math.Floor(next - (period / 2)) + 0.5), (period / 2 * 0.01) - 0.02, (period / 2 * 0.01) + 0.01);
    }

    /// <summary>没有规律的起音（只有贝斯、人声乱起）锁不住 —— 锁错了的拍子比没有拍子更糟。</summary>
    [Fact]
    public void 没有规律的起音锁不住()
    {
        var grid = new BeatGrid();
        var rng = new Random(7);
        for (var i = 0; i < 700; i++) grid.Push(rng.NextDouble() < 0.06 ? 6 : 0.3 * rng.NextDouble());

        Assert.False(grid.Locked, $"锁住了，可信度 {grid.Confidence:0.00}、拍长 {grid.PeriodBins:0.0}");
        Assert.Equal(double.PositiveInfinity, grid.DistanceSeconds(650));
    }

    /// <summary>听满 3 秒之前不锁：一两下起音算不出拍子。</summary>
    [Fact]
    public void 听满三秒之前不锁()
    {
        var grid = Feed(50, 290);
        Assert.False(grid.Locked);
    }

    /// <summary>认出一下落在拍点旁边：相位往它那边拉四分之一。</summary>
    [Fact]
    public void 认出的一下把相位往它那边拉一点()
    {
        var grid = Feed(50, 700);
        var beat = 7.3;
        while (beat < 700) beat += 50;
        var at = Math.Floor(beat) + 0.5;
        var before = grid.DistanceSeconds(at + 4);

        grid.Nudge(at + 4);

        Assert.True(grid.DistanceSeconds(at + 4) < before);
    }

    [Fact]
    public void 重来之后什么都不记得()
    {
        var grid = Feed(50, 700);
        grid.Reset();

        Assert.False(grid.Locked);
        Assert.Equal(0, grid.Bins);
    }
}
