using LyricGloss.Core.Lyrics;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 时间轴偏移表的合并。
///
/// 这里钉的是一个真实存在过的缺陷：<see cref="TimelineLearner"/> 每次运行都从全 -1 开始学，
/// 而 <c>TranslationCache.PutTimeline</c> 原本是整行覆盖。于是
/// "昨天完整听完一首、库里 58 个锚点；今天听了 20 秒就切走"，
/// 会让 3 个锚点把 58 个盖掉。
///
/// 它此刻只让导出的 LRC 变差，没人会注意到；一旦歌词条要靠这张表在离线时推进歌词，
/// 同一个缺陷就变成"歌词播到第 4 行永久卡住"。
/// </summary>
public class TimelineOffsetsTests
{
    [Fact]
    public void 听半首歌不会把已经学全的时间轴覆盖掉()
    {
        // 昨天：整首六行都学到了。今天：只听到第 2 行就切走。
        long[] complete = [0, 10_000, 20_000, 30_000, 40_000, 50_000];
        long[] partial = [0, 10_000, -1, -1, -1, -1];

        var merged = TimelineOffsets.Merge(complete, partial);

        Assert.Equal(complete, merged);
    }

    [Fact]
    public void 合并只填旧表里的空洞()
    {
        long[] existing = [0, -1, 20_000, -1];
        long[] incoming = [999, 10_000, 999, 30_000];

        var merged = TimelineOffsets.Merge(existing, incoming);

        // 旧值优先：已经有值的位置一个都不动。
        Assert.Equal(0, merged[0]);
        Assert.Equal(20_000, merged[2]);
        // 空洞被新观测填上。
        Assert.Equal(10_000, merged[1]);
        Assert.Equal(30_000, merged[3]);
    }

    [Fact]
    public void 旧值优先而不是新值优先()
    {
        // 与 TimelineLearner.Observe 里"已经有值就不覆盖"同源：
        // 最早那次观测最可能落在行首，后来的要么等价、要么更差
        // （跳走再跳回来那一下未必落在行首）。
        long[] existing = [1_000, 2_000];
        long[] incoming = [8_000, 9_000];

        Assert.Equal(existing, TimelineOffsets.Merge(existing, incoming));
    }

    [Fact]
    public void 合并出来的表仍然是非递减的()
    {
        // 两份各自单调，拼在一起未必还单调。
        // 这里旧表第 2 行是 20s，新表第 3 行只有 15s —— 直接并起来就倒挂了，
        // 而倒挂的时间轴喂给二分查找会让行号来回跳。
        long[] existing = [0, -1, 20_000, -1];
        long[] incoming = [-1, 10_000, -1, 15_000];

        var merged = TimelineOffsets.Merge(existing, incoming);
        var kept = merged.Where(o => o >= 0).ToArray();

        Assert.Equal(kept.OrderBy(o => o), kept);
    }

    [Fact]
    public void 长度对不上时整份换成新的()
    {
        // 长度不同说明这两份属于两个版本的歌词（实测主窗口 58 行 vs 迷你播放器 57 行）。
        // 逐项合并只会造出一份两边都不是的东西，而它看起来完全正常。
        long[] existing = [0, 10_000, 20_000];
        long[] incoming = [0, 5_000];

        Assert.Equal(incoming, TimelineOffsets.Merge(existing, incoming));
    }

    [Fact]
    public void 旧表不存在时原样收下()
    {
        long[] incoming = [0, 10_000];

        Assert.Equal(incoming, TimelineOffsets.Merge(null, incoming));
    }

    [Fact]
    public void 合并不会就地改动传进来的数组()
    {
        // 调用方（PutTimeline）拿到的 offsets 可能来自学习器内部的缓冲区，
        // 就地改会把学习器的状态改坏，而那是个只在下一次落库才暴露的错。
        long[] existing = [0, -1];
        long[] incoming = [-1, 10_000];
        var snapshot = (long[])incoming.Clone();

        TimelineOffsets.Merge(existing, incoming);

        Assert.Equal(snapshot, incoming);
    }
}

/// <summary>
/// 按播放时间反查行号。
///
/// 这是整个程序里唯一一处"由时间推断当前是第几行"的地方，也是三条硬约束里
/// 唯一被弯折的那一条的落点。它错了不会当场报错 —— 用户能给出的描述只会是
/// "歌词条有时候不太准"，而那句话对定位毫无帮助。所以每一条边界都要在这里钉死。
/// </summary>
public class TimelineIndexTests
{
    private static TimelineIndex Build(long[] offsets, int lineCount)
    {
        var index = TimelineIndex.Build(offsets, lineCount);
        Assert.NotNull(index);
        return index;
    }

    private static TimeSpan Sec(double seconds) => TimeSpan.FromSeconds(seconds);

    [Fact]
    public void 位置早于第一个锚点时不显示任何行()
    {
        // 前奏可能有二十秒。这时候显示第 0 行不是"差不多对"，是纯预测 ——
        // 用户会看到歌还没开口，歌词条已经在唱第一句了。
        var index = Build([10_000, 20_000, 30_000], 3);

        Assert.False(index.Locate(Sec(0)).HasLine);
        Assert.False(index.Locate(Sec(9.9)).HasLine);
        Assert.Equal(TimelineConfidence.Unknown, index.Locate(Sec(3)).Confidence);
    }

    [Fact]
    public void 恰好落在锚点上时取这一个而不是前一个()
    {
        var index = Build([0, 10_000, 20_000], 3);

        Assert.Equal(1, index.Locate(Sec(10)).Index);
    }

    [Fact]
    public void 落在两个相邻锚点之间时判为已确认()
    {
        // 两端都被实际观测过，中间没有任何未知的行 ——
        // 这不是推算，是把一次已观测的事实回放一遍。界面上不该标「≈」。
        var index = Build([0, 10_000, 20_000], 3);

        var hit = index.Locate(Sec(15));
        Assert.Equal(1, hit.Index);
        Assert.Equal(TimelineConfidence.Anchored, hit.Confidence);
    }

    [Fact]
    public void 锚点之间有未观测的行时停在锚点上而不是插值()
    {
        // **这一条最容易被后人"优化"掉。** 插值看起来更平滑，但插出来的换行时刻
        // 是凭空捏造的，而且它的误差方向是"提前" —— 提前跳到下一行正是硬约束要挡的那一侧。
        // 宁可滞后，不可抢跑。
        //
        // 四行歌，只观测到第 0 行和第 3 行。插值会在 10 秒时给出第 1 行、20 秒给出第 2 行。
        var index = Build([0, -1, -1, 30_000], 4);

        Assert.Equal(0, index.Locate(Sec(10)).Index);
        Assert.Equal(0, index.Locate(Sec(20)).Index);
        Assert.Equal(TimelineConfidence.Stale, index.Locate(Sec(10)).Confidence);
    }

    [Fact]
    public void 停在最后一行时不算过期()
    {
        // 时间轴覆盖到了最后一行，那么"位置在最后一个锚点之后"就等于"正在唱最后一句"，
        // 一直显示它是对的。不能因为超时就把它抹掉 —— 歌尾往往有很长的尾奏。
        var index = Build([0, 10_000, 20_000, 30_000], 4);

        var hit = index.Locate(Sec(300));
        Assert.Equal(3, hit.Index);
        Assert.Equal(TimelineConfidence.Anchored, hit.Confidence);
    }

    [Fact]
    public void 只覆盖开头的残档过一会儿就承认不知道()
    {
        // "上次只听了前 15 秒就切走"留下的表。到了第 3 分钟它仍然会笃定地返回第 2 行 ——
        // 一个完全错误但看起来很确定的答案。这种表必须在超时后退回"不知道"。
        var index = Build([0, 5_000, 10_000, -1, -1, -1, -1, -1, -1, -1], 10);

        Assert.Equal(2, index.Locate(Sec(12)).Index);
        Assert.False(index.Locate(Sec(180)).HasLine);
    }

    [Fact]
    public void 过期阈值跟着这首歌自己的节奏走()
    {
        // 阈值 = 3 倍中位行距，夹在 8–45 秒之间。用数据推出来，不是拍一个魔数。
        var fast = Build([0, 2_000, 4_000, -1, -1, -1, -1, -1], 8);
        var slow = Build([0, 20_000, 40_000, -1, -1, -1, -1, -1], 8);

        Assert.True(slow.StaleLimit > fast.StaleLimit);
        Assert.True(fast.StaleLimit >= TimeSpan.FromSeconds(8), "密集的歌也不该低于下界");
        Assert.True(slow.StaleLimit <= TimeSpan.FromSeconds(45), "稀疏的歌也不该高于上界");
    }

    [Fact]
    public void 时间轴长度与行数不符时整份拒绝()
    {
        // 实测同一首歌主窗口 58 行、迷你播放器 57 行。拿 58 行的时间轴配 57 行的文本，
        // 前面几行是对的，从某一行开始永久差一位 —— 这是最典型的"错了不当场报错"。
        Assert.Null(TimelineIndex.Build([0, 10_000, 20_000], lineCount: 4));
        Assert.Null(TimelineIndex.Build([0, 10_000, 20_000], lineCount: 2));
    }

    [Theory]
    [InlineData(new long[] { -1, -1, -1 })]
    [InlineData(new long[] { 0, -1, -1 })]
    public void 锚点少于两个时造不出索引(long[] offsets)
    {
        // 一两个点连"这首歌大概什么节奏"都推不出来，过期阈值也就无从算起。
        Assert.Null(TimelineIndex.Build(offsets, offsets.Length));
    }

    [Fact]
    public void 造索引时会再剔一遍倒挂的锚点()
    {
        // 写入端已经过滤过，但库里可能是任何东西：旧版本写的、用户手改的、迁移半途中断的。
        // 倒挂的锚点会让二分查出来的行号来回跳，那种抖动比没有歌词更难看。
        var index = Build([0, 10_000, 5_000, 20_000], 4);

        Assert.Equal(3, index.AnchorCount);
        Assert.Equal(1, index.Locate(Sec(12)).Index);
    }

    [Fact]
    public void 单曲循环时行号可以退回去()
    {
        // **不要给行号加"只能前进"的棘轮。** 那是个很容易被顺手加上的"防抖动"，
        // 加上之后单曲循环第二遍开始整首歌都停在最后一行，
        // 而没有人会为了测试去循环播放同一首歌，所以几周之内不会有人发现。
        var index = Build([0, 10_000, 20_000, 30_000], 4);

        Assert.Equal(3, index.Locate(Sec(35)).Index);
        Assert.Equal(0, index.Locate(Sec(0)).Index);
        Assert.Equal(1, index.Locate(Sec(12)).Index);
    }

    [Fact]
    public void 反查不改变任何状态()
    {
        // Locate 是纯函数：同样的位置查一百次结果必须一样。
        // 一旦它记住了"上次查到哪"，上面那条单曲循环的保证就没了。
        var index = Build([0, 10_000, 20_000, 30_000], 4);

        var first = index.Locate(Sec(15));
        index.Locate(Sec(35));
        index.Locate(Sec(0));

        Assert.Equal(first, index.Locate(Sec(15)));
    }

    [Fact]
    public void 覆盖率反映的是真实观测到的行数()
    {
        var index = Build([0, -1, 20_000, -1, 40_000], 5);

        Assert.Equal(3, index.AnchorCount);
        Assert.Equal(0.6, index.Coverage, precision: 3);
    }
}

/// <summary>
/// 「还差多少」这个计数。它是用户判断"能不能关歌词页了"的唯一依据，
/// 而它唯一的失败形态是**安静地报小**，用户只会以为自己听得还不够久。
/// </summary>
public class TimelineProgressTests
{
    [Fact]
    public void 进度要把库里已有的锚点一起算进来()
    {
        // 时间轴跨会话累积：这一遍没学到的行，上一遍可能已经学到了。
        // 只报本次会话的观测数，"听了两遍"看起来就跟"白听了一遍"一样。
        var learner = new TimelineLearner();
        learner.Reset("FP", 4);

        Assert.Equal(0, learner.CountMergedAnchors(null));
        Assert.Equal(2, learner.CountMergedAnchors([0, -1, 20_000, -1]));
    }

    [Fact]
    public void 库里那份长度对不上时整份不采信()
    {
        // 长度不同说明那是另一版排版的时间轴（实测主窗口 58 行 vs 迷你播放器 57 行）。
        // 把它的锚点数算进来，进度会显示成一个虚高的、永远追不平的数。
        var learner = new TimelineLearner();
        learner.Reset("FP", 4);

        Assert.Equal(0, learner.CountMergedAnchors([0, 10_000]));
    }

    [Fact]
    public void 还没接上任何一份歌词时进度是零()
    {
        Assert.Equal(0, new TimelineLearner().CountMergedAnchors([0, 10_000, 20_000]));
    }

    [Fact]
    public void 学习进度只在实时来源时显示()
    {
        // 离线时这个数字不会动，摆着只是噪音 —— 那种情况下该说的是"为什么没有词"，
        // 那句话在 Notice 里。
        var progress = new TimelineProgress(3, 4);

        var live = LyricFrame.Idle with { Source = LyricSourceKind.Live, Progress = progress };
        var archive = LyricFrame.Idle with { Source = LyricSourceKind.Archive, Progress = progress };

        Assert.True(live.ShowsProgress);
        Assert.False(archive.ShowsProgress);
        Assert.False(LyricFrame.Idle.ShowsProgress);
    }

    [Fact]
    public void 总行数为零时进度无意义()
    {
        // 快照还没到手时 Total 是 0。此时显示"0/0"比什么都不显示更糟。
        Assert.False(new TimelineProgress(0, 0).HasValue);
        Assert.False(TimelineProgress.None.IsComplete);
    }
}
