using LyricGloss.Core.Interop;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// SMTC 曲目字段的拆分。
///
/// Apple Music for Windows 不填 <c>AlbumTitle</c>，而是把「艺人 — 专辑」拼进 <c>Artist</c>。
/// 实测 2026-08-30（Apple Music 1.1540，UiaProbe --smtc）：
///
///   Title       = "Some Song"
///   Artist      = "ExampleBand — Some Song - Single"      ← U+2014 在下标 12，U+002D 在下标 24
///   AlbumTitle  = ""
///
/// 这不只是"歌词条要显示专辑名"的需要。带着专辑后缀的艺人名会被原样送去 lrclib 查询，
/// 而那个接口是按曲名 + 艺人精确匹配的 —— 预热功能因此从来没真正命中过，
/// 而它的失败形态恰好是"查不到"，与冷门曲查不到完全无法区分，所以一直没人发现。
/// </summary>
public class TrackInfoTests
{
    private const string Dash = " — ";

    [Fact]
    public void 艺人字段里的专辑名会被拆出来()
    {
        var track = TrackInfo.FromSmtc("Some Song", $"ExampleBand{Dash}Some Song - Single", string.Empty);

        Assert.Equal("ExampleBand", track.Artist);
        Assert.Equal("Some Song - Single", track.Album);
    }

    [Fact]
    public void 专辑名自己的连字符不会被当成分隔符()
    {
        // "- Single" / "- EP" / "- Remastered" 是 Apple Music 到处在用的后缀，
        // 用的是普通连字符 U+002D。分隔符必须严格认「空格 + U+2014 + 空格」，
        // 放宽成"任意破折号"就会把专辑名当场切成两半。
        var track = TrackInfo.FromSmtc("t", $"Artist{Dash}Album - Remastered 2011", string.Empty);

        Assert.Equal("Album - Remastered 2011", track.Album);
    }

    [Fact]
    public void 半角连字符不是分隔符()
    {
        var track = TrackInfo.FromSmtc("t", "Artist - Album", string.Empty);

        Assert.Equal("Artist - Album", track.Artist);
        Assert.Equal(string.Empty, track.Album);
    }

    [Fact]
    public void AlbumTitle有值时以它为准不再拆()
    {
        // 哪天 Apple Music 把这个字段填上了，就该信它，而不是继续猜。
        var track = TrackInfo.FromSmtc("t", $"Artist{Dash}猜出来的", "真正的专辑");

        Assert.Equal("真正的专辑", track.Album);
        Assert.Equal($"Artist{Dash}猜出来的", track.Artist);
    }

    [Fact]
    public void 没有分隔符时原样返回且专辑留空()
    {
        // 这一条锁的是"拆不出来时行为与拆分之前一模一样"。
        var track = TrackInfo.FromSmtc("t", "ExampleBand", string.Empty);

        Assert.Equal("ExampleBand", track.Artist);
        Assert.Equal(string.Empty, track.Album);
    }

    [Theory]
    [InlineData("— Album")]        // 分隔符在开头 —— 拆出来艺人是空的
    [InlineData("Artist—")]        // 没有空格，不是分隔符
    public void 拆出空的一半时宁可不拆(string artist)
    {
        // 艺人为空会让 lrclib 查询直接短路、提示词语境缺一半、导出文件名变成裸曲名。
        // 与其得到一个残缺的拆分，不如原样留着。
        var track = TrackInfo.FromSmtc("t", artist, string.Empty);

        Assert.Equal(artist, track.Artist);
        Assert.Equal(string.Empty, track.Album);
    }

    [Fact]
    public void 分隔符结尾时不拆()
    {
        var artist = $"Artist{Dash}";
        var track = TrackInfo.FromSmtc("t", artist, string.Empty);

        Assert.Equal(artist, track.Artist);
        Assert.Equal(string.Empty, track.Album);
    }

    [Fact]
    public void 有多个分隔符时艺人取最前面那一段()
    {
        // 艺人是更要紧的那一半：lrclib 查询、提示词语境、导出文件名都用它。
        // 从前面切能保证艺人完整，多出来的部分留在专辑里 —— 专辑脏一点只是显示难看，
        // 艺人脏了会让整首歌查不到词。
        var track = TrackInfo.FromSmtc("t", $"Artist{Dash}Part One{Dash}Part Two", string.Empty);

        Assert.Equal("Artist", track.Artist);
        Assert.Equal($"Part One{Dash}Part Two", track.Album);
    }

    [Fact]
    public void 三个字段都是null时不抛()
    {
        var track = TrackInfo.FromSmtc(null, null, null);

        Assert.Equal(TrackInfo.Unknown, track);
        Assert.True(track.IsEmpty);
    }

    [Fact]
    public void 同一艺人的同名曲在不同专辑下不算同一首()
    {
        // 拆分之前，专辑名混在 Artist 里，换专辑天然就换了 Artist，SameTrackAs 会返回 false。
        // 拆干净之后如果只比 Title + Artist，单曲版与专辑版的同名曲就会被判成同一首，
        // TrackChanged 不再触发 —— 预热与曲目卡会停在上一版上，而且没有任何报错。
        var single = TrackInfo.FromSmtc("Some Song", $"ExampleBand{Dash}Some Song - Single", string.Empty);
        var album = TrackInfo.FromSmtc("Some Song", $"ExampleBand{Dash}別のアルバム", string.Empty);

        Assert.False(single.SameTrackAs(album));
    }

    [Fact]
    public void 同一首歌重复上报仍判为同一首()
    {
        var a = TrackInfo.FromSmtc("t", $"Artist{Dash}Album", string.Empty);
        var b = TrackInfo.FromSmtc("t", $"Artist{Dash}Album", string.Empty);

        Assert.True(a.SameTrackAs(b));
    }

    [Fact]
    public void 托盘提示里不再带着专辑名()
    {
        // ToString 进的是 NotifyIcon.Text，那里有 63 字符硬上限（超了直接抛）。
        // 拆分之前"艺人"这一段自带专辑后缀，白白吃掉十几个字符。
        var track = TrackInfo.FromSmtc("Some Song", $"ExampleBand{Dash}Some Song - Single", string.Empty);

        Assert.Equal($"Some Song{Dash}ExampleBand", track.ToString());
    }
}
