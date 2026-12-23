using LyricGloss.Core.Lyrics;
using LyricGloss.Core.Translation;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 「只借 lrclib 的时间戳」这道闸。
///
/// 它是整个程序里唯一一处让第三方数据影响显示时机的地方，所以判据必须严到没有中间状态：
/// 差一行、差一个字、时刻倒挂，一律整份作废。放宽任何一条都能提高"命中率"，
/// 代价是整首歌的时间戳系统性错位 —— 而那种错误在界面上看起来完全正常，
/// 只是"歌词老是慢半句"，几周后才会以"这个功能不太准"的形态被含糊地报上来。
/// </summary>
public class LrcSeedTests
{
    private static readonly string[] Snapshot = ["first line", "second line", "third line"];

    private static LrcLyrics Synced(
        IReadOnlyList<string>? lines = null, IReadOnlyList<TimeSpan>? offsets = null) =>
        new(
            lines ?? Snapshot,
            offsets ?? [TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)],
            Synced: true);

    [Fact]
    public void 逐行相符时采纳全部时间戳()
    {
        var verdict = LrcTimelineSeed.Evaluate(Synced(), Snapshot);

        Assert.True(verdict.Accepted);
        Assert.Equal([0L, 10_000L, 20_000L], verdict.Offsets!);
    }

    [Fact]
    public void 只允许去掉首尾空白()
    {
        // UIA 取到的文本偶尔带一个尾随空格，那不是内容差异。
        var verdict = LrcTimelineSeed.Evaluate(Synced(), ["first line ", " second line", "third line"]);

        Assert.True(verdict.Accepted);
    }

    [Fact]
    public void 差一个字就整份作废()
    {
        // 同名不同版本（现场版、重录版、翻唱）的歌词常常只差一两个字。
        // 放过它就是拿另一首歌的时间戳去驱动这一首。
        var verdict = LrcTimelineSeed.Evaluate(
            Synced(["first line", "second lines", "third line"]), Snapshot);

        Assert.False(verdict.Accepted);
        Assert.Contains("不符", verdict.Reason);
    }

    [Fact]
    public void 行数不同就整份作废()
    {
        // 这正是"抓到的词行数不匹配怎么处理"的答案：什么都不发生。
        // 不存在"用一部分"这种中间状态 —— 有的话，对齐点选在哪里就成了一个没人能验证的猜测。
        var verdict = LrcTimelineSeed.Evaluate(
            Synced(["first line", "second line"], [TimeSpan.Zero, TimeSpan.FromSeconds(10)]),
            Snapshot);

        Assert.False(verdict.Accepted);
    }

    [Fact]
    public void 没有时间戳的那份不采纳()
    {
        // lrclib 上很多歌只有纯文本歌词。那种拿来当时间轴等于全是 0。
        var verdict = LrcTimelineSeed.Evaluate(
            new LrcLyrics(Snapshot, [], Synced: false), Snapshot);

        Assert.False(verdict.Accepted);
        Assert.Contains("没有时间戳", verdict.Reason);
    }

    [Fact]
    public void 时刻倒挂的那份不采纳()
    {
        // 下游的 KeepLongestNonDecreasing 会把倒挂的丢掉，但那是给"库里可能是任何东西"兜底的。
        // 一份新采纳的种子不该先天带伤 —— 丢掉一半之后剩下那半对不对，没有任何东西能保证。
        var verdict = LrcTimelineSeed.Evaluate(
            Synced(offsets: [TimeSpan.Zero, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(10)]),
            Snapshot);

        Assert.False(verdict.Accepted);
        Assert.Contains("倒挂", verdict.Reason);
    }

    [Fact]
    public void 负数时刻不采纳()
    {
        // 播放位置永远 ≥ 0，负值只会留下一个永远命中不了的锚点。
        var verdict = LrcTimelineSeed.Evaluate(
            Synced(offsets: [TimeSpan.FromSeconds(-1), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)]),
            Snapshot);

        Assert.False(verdict.Accepted);
        Assert.Contains("负数", verdict.Reason);
    }

    [Fact]
    public void 时间戳与行数不等长时不采纳()
    {
        var verdict = LrcTimelineSeed.Evaluate(
            new LrcLyrics(Snapshot, [TimeSpan.Zero, TimeSpan.FromSeconds(10)], Synced: true),
            Snapshot);

        Assert.False(verdict.Accepted);
    }

    [Fact]
    public void 查不到时安静地不采纳()
    {
        // 冷门曲、区域版本、现场版在 lrclib 上大量缺失，404 是常态而不是错误。
        var verdict = LrcTimelineSeed.Evaluate(null, Snapshot);

        Assert.False(verdict.Accepted);
        Assert.Contains("没有这首", verdict.Reason);
    }

    [Fact]
    public void 只有一行的不采纳()
    {
        // TimelineIndex 至少要两个锚点，采纳了也造不出索引。
        var verdict = LrcTimelineSeed.Evaluate(
            new LrcLyrics(["only"], [TimeSpan.Zero], Synced: true), ["only"]);

        Assert.False(verdict.Accepted);
    }

    [Fact]
    public void 空快照不采纳()
    {
        // 快照为空时逐行比对会"平凡成立"。判不匹配，免得拿一份空结果去写时间轴。
        var verdict = LrcTimelineSeed.Evaluate(Synced(), []);

        Assert.False(verdict.Accepted);
    }
}
