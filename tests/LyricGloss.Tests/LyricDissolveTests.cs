using LyricGloss.Core.Rendering;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 歌词换行的粒子消散：时长与粒子怎么生成。
///
/// 这一批错了都不会报错，只会让效果「看着不对」—— 长句拖拖拉拉压到下一句、
/// 细笔画的字拆出来缺胳膊少腿、右半句凭空消失。那些只有盯着屏幕才发现得了。
/// </summary>
public class LyricDissolveMathTests
{
    [Fact]
    public void 句子越长扫得越快也结束得越早()
    {
        // 用户反馈是「长的句子消失快一点短的慢点」。所以两件事同时成立：
        // 总时长随宽度递减，扫描速度（宽度 / 时长）随宽度递增。
        var previousMs = double.MaxValue;
        var previousSpeed = 0.0;

        for (double width = 20; width <= 1600; width += 10)
        {
            var ms = LyricDissolveMath.SweepMilliseconds(width);
            var speed = width / ms;

            Assert.True(ms <= previousMs + 1e-9, $"{width}px：时长 {ms:F1}ms 比更短的句子还长");
            Assert.True(speed >= previousSpeed - 1e-9, $"{width}px：扫描速度反而变慢了");
            Assert.InRange(ms, LyricDissolveMath.LongSweepMs, LyricDissolveMath.ShortSweepMs);

            previousMs = ms;
            previousSpeed = speed;
        }
    }

    [Fact]
    public void 端点上逐位落在两个常数上()
    {
        Assert.Equal(LyricDissolveMath.ShortSweepMs, LyricDissolveMath.SweepMilliseconds(LyricDissolveMath.ShortWidth));
        Assert.Equal(LyricDissolveMath.LongSweepMs, LyricDissolveMath.SweepMilliseconds(LyricDissolveMath.LongWidth));
        Assert.Equal(LyricDissolveMath.ShortSweepMs, LyricDissolveMath.SweepMilliseconds(double.NaN));
    }

    [Fact]
    public void 全透明的快照拆不出粒子()
    {
        // 上一句是空的（前奏、间奏）时效果必须一声不响地跳过，而不是扫一遍空气。
        var pixels = new byte[40 * 20 * 4];
        Assert.True(LyricDissolveMath.Seed(pixels, 40, 20, 1, 100, 1).IsEmpty);
    }

    [Fact]
    public void 粒子只出在有字的地方而且颜色还原成直通alpha()
    {
        const int w = 60, h = 20;
        var pixels = new byte[w * h * 4];

        // 在 x=30..39、y=4..13 画一块预乘 alpha 的半透明白：alpha 128，颜色分量也是 128。
        for (var y = 4; y < 14; y++)
        {
            for (var x = 30; x < 40; x++)
            {
                var o = ((y * w) + x) * 4;
                pixels[o] = pixels[o + 1] = pixels[o + 2] = 128;
                pixels[o + 3] = 128;
            }
        }

        var seed = LyricDissolveMath.Seed(pixels, w, h, 1, 1000, 1);

        Assert.False(seed.IsEmpty);
        Assert.Equal(30, seed.InkLeft);
        Assert.Equal(40, seed.InkRight);

        foreach (var p in seed.Particles)
        {
            Assert.InRange(p.X, 30, 40);
            Assert.InRange(p.Y, 4, 14);

            // 预乘的 128/128 还原回来是纯白。拿预乘值当颜色的话粒子会越淡越黑。
            Assert.Equal(0xFFFFFFu, p.Argb & 0xFFFFFF);
        }
    }

    [Fact]
    public void 细笔画不会在划格时漏掉()
    {
        // 一条 1px 宽的竖线，恰好不在任何格子的中心。取格心采样的话它整条都拆不出来。
        const int w = 20, h = 20;
        var pixels = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            var o = ((y * w) + 7) * 4;
            pixels[o] = pixels[o + 1] = pixels[o + 2] = pixels[o + 3] = 255;
        }

        var seed = LyricDissolveMath.Seed(pixels, w, h, 1, 1000, 1);
        Assert.Equal(10, seed.Particles.Length);   // 20px 高、2px 一格
    }

    [Fact]
    public void 粒子太多时抽稀而不是截掉右半句()
    {
        // 截断的话只剩左边几个字的粒子，右半句凭空消失。
        const int w = 400, h = 40;
        var pixels = new byte[w * h * 4];
        for (var i = 3; i < pixels.Length; i += 4) pixels[i] = pixels[i - 1] = pixels[i - 2] = pixels[i - 3] = 255;

        var seed = LyricDissolveMath.Seed(pixels, w, h, 1, 300, 7);

        Assert.True(seed.Particles.Length <= 300);
        Assert.True(seed.Particles.Length >= 200, $"只剩 {seed.Particles.Length} 颗，抽得太狠");
        Assert.Contains(seed.Particles, p => p.X > w * 0.8);
    }

    [Fact]
    public void 同一张快照同一个种子给出同一批粒子()
    {
        const int w = 100, h = 10;
        var pixels = new byte[w * h * 4];
        for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 200;

        Assert.Equal(
            LyricDissolveMath.Seed(pixels, w, h, 1, 50, 3).Particles,
            LyricDissolveMath.Seed(pixels, w, h, 1, 50, 3).Particles);
    }

    [Fact]
    public void 扫描线扫到哪粒子就从哪放出来()
    {
        // 擦旧字、揭新字、放粒子共用一条扫描线：粒子提前放出来会在还没被擦掉的字上飘，
        // 放晚了扫描线后面会留一截没化开的空白。
        const double start = 100, end = 500, sweep = 400;

        foreach (var x in new[] { 100.0, 180, 300, 499 })
        {
            var reached = LyricDissolveMath.ReachedAt(x, start, end, sweep);
            Assert.Equal(x, LyricDissolveMath.Front(start, end, sweep, reached), precision: 6);
        }

        var particle = new DissolveParticle(0, 0, 2, 0xFFFFFFFF, Life: 0.3f, VelocityX: 10, VelocityY: -40);
        Assert.False(LyricDissolveMath.Evaluate(particle, releaseMs: 200, elapsedMs: 199, out _, out _, out _, out _));
        Assert.True(LyricDissolveMath.Evaluate(particle, releaseMs: 200, elapsedMs: 201, out _, out _, out _, out var a));
        Assert.True(a > 0.9);
        // 301 而不是 300：寿命 0.3f 转成 double 是 0.30000001…，恰好在 300ms 那一刻还差一丝没死。
        Assert.False(LyricDissolveMath.Evaluate(particle, releaseMs: 200, elapsedMs: 200 + 301, out _, out _, out _, out _));
    }

    /// <summary>
    /// 副歌辉光换行时扫描线两头各外扩 48 DIP。外扩那两截是固定的短时长：扫描线最多晚 60ms 碰到字，
    /// 字那一段的时长就是不外扩时那个数。原来按 (跨度 + 2·bleed) / 跨度 同比拉长 ——
    /// 字上的速度确实没变，但要先以同样的慢速空走 48 DIP 才碰到字：跨度 40 时晚 744ms、整段 2108ms，
    /// 副歌里一串短句时新句还没露出来下一次换行就到了。句子越短越糟，所以把最短的几档都量一遍。
    /// </summary>
    [Fact]
    public void 外扩那两截不拖慢换字()
    {
        const double Bleed = 48, Start = 100;
        foreach (var span in new[] { 20.0, 40, 60, 120, 300, 600, 900 })
        {
            var textMs = LyricDissolveMath.SweepMilliseconds(span);
            var end = Start + span;
            var path = SweepPath.Of(Start, end, textMs, Bleed);

            var reachesText = path.ReachedAt(Start);
            Assert.True(reachesText <= LyricDissolveMath.MaxBleedRollMs, $"跨度 {span}：{reachesText:F0}ms 才碰到字");
            Assert.True(path.TotalMs <= textMs + (2 * LyricDissolveMath.MaxBleedRollMs), $"跨度 {span}：整段 {path.TotalMs:F0}ms");

            // 字那一段：碰到字左端时 front 正好在左端，走满 textMs 正好到右端。
            Assert.Equal(Start, path.FrontAt(path.RollMs), 6);
            Assert.Equal(end, path.FrontAt(path.RollMs + textMs), 6);

            // 两头真的外扩了：起点在字左边 bleed 处，终点在字右边 bleed 处。
            Assert.Equal(Start - Bleed, path.FrontAt(0), 6);
            Assert.Equal(end + Bleed, path.FrontAt(path.TotalMs), 6);
        }
    }

    [Fact]
    public void 外扩时仍是同一条扫描线走到哪就在哪放粒子()
    {
        // 擦旧字、揭新字、放粒子、辉光遮罩共用这一条线：ReachedAt 必须是 FrontAt 的反函数，外扩那两截也一样。
        var path = SweepPath.Of(100, 180, LyricDissolveMath.SweepMilliseconds(80), 48);
        foreach (var x in new[] { 52.0, 70, 100, 130, 180, 200, 228 })
        {
            Assert.Equal(x, path.FrontAt(path.ReachedAt(x)), 6);
        }

        // 单调：front 只往右走。
        var last = double.MinValue;
        for (var t = 0.0; t <= path.TotalMs + 20; t += 5)
        {
            var front = path.FrontAt(t);
            Assert.True(front >= last - 1e-9, $"第 {t}ms 往回走了");
            last = front;
        }
    }

    [Fact]
    public void 不外扩时与原来那一套逐位相同()
    {
        const double Start = 100, End = 500, TextMs = 400;
        var path = SweepPath.Of(Start, End, TextMs, 0);
        Assert.Equal(0, path.RollMs);
        Assert.Equal(TextMs, path.TotalMs);
        foreach (var t in new[] { -10.0, 0, 1, 137.5, 399, 400, 480 })
        {
            Assert.Equal(LyricDissolveMath.Front(Start, End, TextMs, t), path.FrontAt(t));
        }

        foreach (var x in new[] { 80.0, 100, 250, 500, 520 })
        {
            Assert.Equal(LyricDissolveMath.ReachedAt(x, Start, End, TextMs), path.ReachedAt(x));
        }

        // NaN / 负数的 bleed 一律当 0。
        Assert.Equal(0, SweepPath.Of(Start, End, TextMs, double.NaN).RollMs);
        Assert.Equal(0, SweepPath.Of(Start, End, TextMs, -5).RollMs);
    }
}
