using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using Windows.Media.Control;

namespace UiaProbe;

/// <summary>
/// 探测「拖动进度条之后能不能立刻读到高亮行」。
///
/// 存在的理由：离线歌词需要一条时间轴，而时间轴目前只能靠**完整听一遍**慢慢学 ——
/// 那恰恰是「收起 Apple Music 也能看词」这个功能想让人不必做的事。
///
/// 如果 SMTC 拖动之后 Apple Music 会把对应那一行高亮出来，我们就拿到了一对
/// (时间, 行号)，几十次就能扫出整条时间轴，几十秒完事。而且如果**暂停状态下**
/// 拖完仍然读得到高亮，整个过程还是静音的 —— 那才是可以真正拿来用的方案。
///
/// 这个子命令会拖动你的播放位置，跑完会拖回原处。
/// </summary>
internal static class SeekScanProbe
{
    /// <summary>拖完等多久再看。太短 Apple Music 还没重排歌词，太长就白等。</summary>
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(600);

    /// <summary>探几个点就够判断可行性了，不必真扫一整首。</summary>
    private const int Samples = 6;

    public static void Run(LyricSelectors selectors)
    {
        Console.WriteLine("--- 拖动后能否读到高亮 ---");

        try
        {
            RunAsync(selectors).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  探测失败：{ex.GetType().Name} {ex.Message}");
        }

        Console.WriteLine();
    }

    private static async Task RunAsync(LyricSelectors selectors)
    {
        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();

        GlobalSystemMediaTransportControlsSession? session = null;
        foreach (var candidate in manager.GetSessions())
        {
            if (!candidate.SourceAppUserModelId.StartsWith(
                    "AppleInc.AppleMusicWin", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            session = candidate;
            break;
        }

        if (session is null)
        {
            Console.WriteLine("  没有 Apple Music 会话。先放一首歌。");
            return;
        }

        var timeline = session.GetTimelineProperties();
        var duration = timeline.EndTime - timeline.StartTime;
        var original = timeline.Position;
        var playing = session.GetPlaybackInfo().PlaybackStatus
                      == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

        if (duration <= TimeSpan.FromSeconds(10))
        {
            Console.WriteLine($"  时长拿不到或太短（{duration}），没法扫。");
            return;
        }

        Console.WriteLine($"  时长 {duration}，当前 {original}，状态 {(playing ? "播放中" : "已暂停")}");
        Console.WriteLine($"  会拖动 {Samples} 次，每次等 {SettleDelay.TotalMilliseconds:F0}ms 再读，跑完拖回 {original}");
        Console.WriteLine();

        var arbiter = new HostArbiter(selectors);
        var hits = 0;

        for (var i = 1; i <= Samples; i++)
        {
            var target = TimeSpan.FromTicks(duration.Ticks * i / (Samples + 1));

            var seeked = await session.TryChangePlaybackPositionAsync(target.Ticks);
            if (!seeked)
            {
                Console.WriteLine($"  [{i}] 拖到 {target:mm\\:ss} —— **拖不动**（TryChangePlaybackPosition 返回 false）");
                continue;
            }

            await Task.Delay(SettleDelay);

            var host = arbiter.Tick();
            if (host is null)
            {
                Console.WriteLine($"  [{i}] 拖到 {target:mm\\:ss} —— 没有合格宿主（歌词页开着吗？）");
                continue;
            }

            // 必须真的采一次：Tick() 只做仲裁，像素判高亮是 Capture() 里跑的。
            // 少了这一行，下面读到的 CurrentIndex 永远是 -1，诊断永远是"尚未运行" ——
            // 那会让人误以为"拖完读不到高亮"，而其实是根本没读。
            host.Capture();
            var snapshot = host.Snapshot;
            var actual = session.GetTimelineProperties().Position;
            var ok = snapshot.CurrentIndex >= 0;
            if (ok) hits++;

            Console.WriteLine(
                $"  [{i}] 拖到 {target:mm\\:ss} 实到 {actual:mm\\:ss} → " +
                $"高亮={(ok ? snapshot.CurrentIndex.ToString() : "读不到")}  " +
                $"｜{host.HighlightDiagnostic}");
        }

        Console.WriteLine();
        Console.WriteLine($"  命中 {hits}/{Samples}");
        Console.WriteLine(hits >= Samples - 1
            ? "  【可行】拖动之后能稳定读到高亮，可以做成「扫描时间轴」。"
            : hits == 0
                ? "  【不可行】拖完读不到高亮，这条路走不通。"
                : "  【勉强】命中不稳，得加长等待时间或多试几次再判断。");

        await session.TryChangePlaybackPositionAsync(original.Ticks);
        Console.WriteLine($"  已拖回 {original}");
    }
}
