using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;
using LyricGloss.Overlay;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 没有歌词的歌：歌词条把「这首还没听过」换成 Apple Music 自己那句「此歌曲的歌词不可用。」。
///
/// 错了都不报错：上一首的结论安到这一首头上，有词的歌开头就挂着一句「歌词不可用」；
/// 记住了不放，Apple Music 后来补了歌词这边还一直说没有。
/// </summary>
public class NoLyricsMemoryTests
{
    private const string Notice = "此歌曲的歌词不可用。";
    private static readonly TrackInfo SongA = new("Song A", "Artist A", "Album A");
    private static readonly TrackInfo SongB = new("Song B", "Artist B", "Album B");

    [Fact]
    public void 切歌之后亲眼看到的才算这一首的()
    {
        var memory = new NoLyricsMemory();
        memory.Track(SongA, 10_000);

        Assert.True(memory.Observe(Notice, 10_000 + NoLyricsMemory.SettleMs));
        Assert.Equal(Notice, memory.CurrentNotice);
    }

    [Fact]
    public void 切歌之前看到的结论不会安到新歌头上()
    {
        // 面板搜索有退避：手上那句「没有歌词」可能是上一首时看的。
        var memory = new NoLyricsMemory();
        memory.Track(SongA, 0);
        memory.Observe(Notice, 5_000);

        memory.Track(SongB, 20_000);
        Assert.False(memory.Observe(Notice, 19_000));
        Assert.False(memory.Observe(Notice, 20_000 + NoLyricsMemory.SettleMs - 1));
        Assert.Equal(string.Empty, memory.CurrentNotice);
    }

    [Fact]
    public void 切回来还记得那首没有歌词()
    {
        var memory = new NoLyricsMemory();
        memory.Track(SongA, 0);
        memory.Observe(Notice, 2_000);

        memory.Track(SongB, 10_000);
        Assert.Equal(string.Empty, memory.CurrentNotice);

        // 歌词页没开的时候切回来：照样知道它没词，不会又说「这首还没听过」。
        memory.Track(SongA, 20_000);
        Assert.Equal(Notice, memory.CurrentNotice);
    }

    [Fact]
    public void 读到歌词行就忘掉()
    {
        // Apple Music 后来给这首补了歌词。
        var memory = new NoLyricsMemory();
        memory.Track(SongA, 0);
        memory.Observe(Notice, 2_000);

        memory.ForgetCurrent();
        Assert.Equal(string.Empty, memory.CurrentNotice);
    }

    [Fact]
    public void 同一首反复看到只报一次新记下()
    {
        // 返回值用来写日志；每秒看一次，不能每秒记一条。
        var memory = new NoLyricsMemory();
        memory.Track(SongA, 0);

        Assert.True(memory.Observe(Notice, 2_000));
        Assert.False(memory.Observe(Notice, 3_000));
    }

    [Fact]
    public void 没有曲目时什么都不记()
    {
        var memory = new NoLyricsMemory();
        memory.Track(TrackInfo.Unknown, 0);

        Assert.False(memory.Observe(Notice, 5_000));
    }

    [Fact]
    public void 提示的控件号走选择器()
    {
        // 实测 2026-09-18：NotAvailableTextBlock，与 TimeBasedLyrics 同层。放进选择器，Apple Music 改名时不用重编。
        var selectors = LyricSelectors.Default;
        Assert.True(selectors.IsUnavailableId("NotAvailableTextBlock"));
        Assert.False(selectors.IsUnavailableId("TimeBasedLyrics"));
        Assert.False(selectors.IsUnavailableId(null));
    }
}
