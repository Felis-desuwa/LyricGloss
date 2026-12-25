using LyricGloss.Core.Lyrics;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 时间轴学习。
///
/// 它是只写旁路，学错了不会当场报错 —— 只会在几周后某次导出的 LRC 里表现为歌词整体偏移，
/// 那时已经无从追查。所以边界要在这里钉死。
/// </summary>
public class TimelineLearnerTests
{
    /// <summary>
    /// 长间奏一开始会把下一句认早一拍（2026-12-24：早了 19 秒，下一拍退回）。记下的那个时刻要跟着作废，
    /// 不然等它真的开唱时「已经有值就不覆盖」，库里留的就是早 19 秒的那个。
    /// </summary>
    [Fact]
    public void 走早一拍又退回去_那个时刻不算_等它真的开唱再记()
    {
        var learner = new TimelineLearner();
        learner.Reset("FP", 5);
        void At(int line, double seconds) => learner.Observe(line, TimeSpan.FromSeconds(seconds), TimeSpan.Zero, afterJump: false);

        At(0, 1);
        At(1, 5);
        At(2, 118.9);
        At(1, 119.1);
        Assert.Equal(1, learner.ObservedCount);
        At(-1, 119.4);
        At(2, 138.3);
        At(3, 142);
        Assert.Equal([-1, 5_000, 138_300, 142_000, -1], learner.BuildSnapshot());

        // 隔了几秒才往回走（没报出来的跳转、滚动浏览）：原来记的是对的，留着。
        At(2, 146);
        Assert.Equal(3, learner.ObservedCount);
    }

    private const int Lines = 6;

    private static TimelineLearner New()
    {
        var learner = new TimelineLearner();
        learner.Reset("FP", Lines);
        return learner;
    }

    private static void Observe(TimelineLearner learner, int index, int seconds, bool afterJump = false) =>
        learner.Observe(index, TimeSpan.FromSeconds(seconds), TimeSpan.Zero, afterJump);

    [Fact]
    public void 首次观测只播种不记录()
    {
        // 程序可能是在歌唱到一半时才接上的，那一行的起点早就过去了，
        // 拿此刻的位置当它的起点会偏晚很多。
        var learner = New();
        Observe(learner, 2, 40);

        Assert.Equal(0, learner.ObservedCount);
    }

    [Fact]
    public void 同一行连续观测只记第一次()
    {
        var learner = New();
        Observe(learner, 0, 0);      // 播种
        Observe(learner, 1, 10);     // 移动到第 1 行 —— 这一拍才是它的起点
        Observe(learner, 1, 11);
        Observe(learner, 1, 12);

        var offsets = ObserveThrough(learner, [(2, 20), (3, 30)]);
        Assert.Equal(10_000, offsets[1]);
    }

    [Fact]
    public void 跳转期间的观测完全不算数()
    {
        var learner = New();
        Observe(learner, 0, 0);
        Observe(learner, 3, 99, afterJump: true);   // 跳到第 3 行，位置乱的
        Observe(learner, 1, 10);                    // 跳转结束后的第一次真实切换
        Observe(learner, 2, 20);
        Observe(learner, 3, 30);

        var offsets = learner.BuildSnapshot()!;
        Assert.Equal(10_000, offsets[1]);
        // 跳转那一拍不能把第 3 行钉在 99 秒上。
        Assert.Equal(30_000, offsets[3]);
    }

    [Fact]
    public void 观测太少时不产出时间轴()
    {
        // 存一份几乎全是 -1 的表毫无意义，还会让导出误以为有时间轴可用。
        var learner = New();
        Observe(learner, 0, 0);
        Observe(learner, 1, 10);

        Assert.Null(learner.BuildSnapshot());
    }

    [Fact]
    public void 未观测到的行留空而不是编一个()
    {
        var offsets = ObserveThrough(New(), [(0, 0), (1, 10), (2, 20), (3, 30)]);

        Assert.Equal(-1, offsets[4]);
        Assert.Equal(-1, offsets[5]);
    }

    [Fact]
    public void 倒挂的观测会被剔除而不是掰成单调()
    {
        // 掰出来的是假数据。宁可这一行留空。
        var learner = New();
        Observe(learner, 0, 0);
        Observe(learner, 1, 10);
        Observe(learner, 2, 20);
        Observe(learner, 3, 5);      // 倒挂
        Observe(learner, 4, 40);
        Observe(learner, 5, 50);

        var offsets = learner.BuildSnapshot()!;
        var kept = offsets.Where(o => o >= 0).ToArray();

        Assert.Equal(kept.OrderBy(o => o), kept);
        Assert.DoesNotContain(5_000L, kept);
    }

    private static IReadOnlyList<long> ObserveThrough(TimelineLearner learner, (int Index, int Seconds)[] steps)
    {
        foreach (var (index, seconds) in steps) Observe(learner, index, seconds);
        return learner.BuildSnapshot()!;
    }
}

/// <summary>
/// 译文 LRC 导出。这份文件会离开程序、被别的播放器读，格式错了没人回来报错。
/// 导出请求里根本没有原文的位置，所以「不含原文」由类型保证，不靠某个开关记得关。
/// </summary>
public class LrcExporterTests
{
    private static LrcExportRequest Request(IReadOnlyList<long>? offsets) => new(
        "歌名", "艺人", "专辑",
        ["第一行", string.Empty, "第三行"],
        offsets,
        "Ollama");

    [Fact]
    public void 译文带正确的时间戳()
    {
        var result = LrcExporter.Build(Request([0, 12_340, 20_000]));

        Assert.True(result.Synced);
        Assert.Contains("[00:00.00]第一行", result.Content);
        Assert.Contains("[00:20.00]第三行", result.Content);

        // TimedLines 是"实际写出去的带时间戳行数"，不是原始行数。
        Assert.Equal(2, result.TranslatedLines);
        Assert.Equal(2, result.TimedLines);
    }

    [Fact]
    public void 文件里写明只有译文() =>
        Assert.Contains("[note:仅译文稿（不含原文歌词）]", LrcExporter.Build(Request([0, 12_340, 20_000])).Content);

    [Fact]
    public void 没有译文的行整行消失()
    {
        // 留一个"只有时间戳、没有文字"的行，播放器会当成一句空歌词：
        // 唱到这儿字幕突然清空，比干脆没有这一行更难看。
        var result = LrcExporter.Build(Request([0, 12_340, 20_000]));
        Assert.DoesNotContain("[00:12.34]", result.Content);

        // 元数据标签是 [ti: / [ar: 这样的字母开头，"[0" 只会命中时间戳行。
        var stamped = result.Content
            .Split('\n')
            .Where(l => l.StartsWith("[0", StringComparison.Ordinal))
            .ToArray();

        Assert.Equal(2, stamped.Length);
        Assert.All(stamped, l =>
            Assert.True(l.Length > "[00:00.00]".Length, $"只有时间戳没有文字的空行：{l}"));
    }

    [Fact]
    public void 完全没有时间轴就退化成纯文本()
    {
        // 把没有时间戳的稿子写成 .lrc，播放器会一行都不显示 —— 调用方必须能看出区别。
        foreach (var offsets in new IReadOnlyList<long>?[] { null, [-1, -1, -1] })
        {
            var result = LrcExporter.Build(Request(offsets));

            Assert.False(result.Synced);
            Assert.Equal(0, result.TimedLines);
            Assert.DoesNotContain("[00:", result.Content);
            Assert.Contains("第一行", result.Content);
        }
    }

    [Fact]
    public void 缺失的行在锚点之间插值()
    {
        var request = Request([0, -1, 20_000]) with { TranslatedLines = ["一", "二", "三"] };
        var result = LrcExporter.Build(request);

        Assert.True(result.Synced);
        Assert.Contains("[00:10.00]二", result.Content);
    }

    [Fact]
    public void 超过一小时不回绕()
    {
        var result = LrcExporter.Build(Request([3_600_000, 3_660_000, 3_720_000]));

        Assert.Contains("[60:00.00]", result.Content);
        Assert.DoesNotContain("[00:00.00]", result.Content);
    }

    [Fact]
    public void 时间戳向下取整而不是四舍五入()
    {
        // 宁可早一厘秒也不要晚：晚了会让这一行在播放器里错过它该出现的瞬间。
        var request = Request([999, 1_005, 2_000]) with { TranslatedLines = ["一", "二", "三"] };
        var result = LrcExporter.Build(request);

        Assert.Contains("[00:00.99]", result.Content);
        Assert.Contains("[00:01.00]", result.Content);
    }

    [Fact]
    public void 行内换行会被压平()
    {
        var result = LrcExporter.Build(new LrcExportRequest("T", "A", string.Empty, ["一\r\n二"], [0], "Ollama"));
        Assert.Contains("[00:00.00]一  二\n", result.Content);
        Assert.DoesNotContain("\r", result.Content);
    }

    [Fact]
    public void 空的元数据不输出空标签()
    {
        var result = LrcExporter.Build(new LrcExportRequest(
            "歌名", string.Empty, string.Empty, [string.Empty], [0], string.Empty));

        Assert.Contains("[ti:歌名]", result.Content);
        Assert.DoesNotContain("[ar:]", result.Content);
        Assert.DoesNotContain("[al:]", result.Content);
    }

    [Fact]
    public void 一行译文都没有时输出里没有任何歌词行()
    {
        // 调用方要靠 TranslatedLines == 0 拦下这份稿子。
        var result = LrcExporter.Build(Request([0, 10_000, 20_000]) with { TranslatedLines = ["", "", ""] });

        Assert.Equal(0, result.TranslatedLines);
        Assert.Equal(0, result.TimedLines);

        // 剩下的非空行必须全是 [xx:yyy] 形式的元数据标签。
        Assert.DoesNotContain(result.Content.Split('\n'), l => l.Length > 0 && !(l.StartsWith('[') && l.EndsWith(']')));
    }

    [Theory]
    [InlineData("AC/DC", "x")]
    [InlineData("CON", "x")]
    [InlineData("结尾有点.", "x")]
    [InlineData("", "")]
    public void 文件名是安全的(string title, string artist)
    {
        var name = LrcExporter.SuggestFileName(title, artist);

        Assert.NotEmpty(name);
        Assert.Equal(-1, name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()));
        Assert.False(name.EndsWith('.'), $"结尾的点会被 Windows 悄悄吃掉：{name}");
    }
}
