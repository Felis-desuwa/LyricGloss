using System.Text.Json;
using LyricGloss.Settings;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 配置的读写往返。
///
/// `settings.json` 是明文的，而且**渲染层直接读这个对象** —— 坏值不会在读盘那一刻报错，
/// 会一路走到画面上。这一批钉的就是那些"存进去/读回来"路上会悄悄变形的值。
/// </summary>
public class AppSettingsTests
{
    /// <summary>与 <c>Save()</c> / <c>Load()</c> 用的是同一份选项，不是另配一套。</summary>
    private static string Serialize(AppSettings settings) =>
        JsonSerializer.Serialize(settings, AppSettings.JsonOptions);

    private static AppSettings Deserialize(string json)
    {
        var loaded = JsonSerializer.Deserialize<AppSettings>(json, AppSettings.JsonOptions);
        Assert.NotNull(loaded);
        loaded.Normalize();
        return loaded;
    }

    [Fact]
    public void 默认配置存得下来()
    {
        // 位置的哨兵一度是 double.NaN。System.Text.Json 默认**写不出** NaN（抛 ArgumentException），
        // 而 Save() 只 catch 了 IO 类异常 —— 用户第一次改设置就会崩在托盘菜单的回调里，
        // 连个错误提示都没有。现在改成了 double?，这一条守着别再换回去。
        var json = Serialize(new AppSettings());

        Assert.Contains("barLeft", json);
    }

    /// <summary>
    /// 旧配置里没有「副歌红光」这个键：读出来必须是开着的（默认开）。
    /// 反过来的话，所有升级上来的用户都看不到这个功能，也不会知道它存在。
    /// </summary>
    [Fact]
    public void 旧配置没有副歌红光这个键时默认开()
    {
        Assert.True(Deserialize("{}").BarChorusGlow);
        Assert.True(Deserialize("""{"barSpectrum":true,"barSpectrumStyle":"Horizon"}""").BarChorusGlow);

        var off = Deserialize(Serialize(new AppSettings { BarChorusGlow = false }));
        Assert.False(off.BarChorusGlow);
        Assert.Contains("barChorusGlow", Serialize(new AppSettings()));
    }

    /// <summary>
    /// 「纯音乐时的动效」同理：旧配置里没有这个键，读出来必须是开着的，关掉之后存得住。
    /// </summary>
    [Fact]
    public void 旧配置没有纯音乐动效这个键时默认开()
    {
        Assert.True(new AppSettings().BarInstrumentalShow);
        Assert.True(Deserialize("{}").BarInstrumentalShow);

        var off = Deserialize(Serialize(new AppSettings { BarInstrumentalShow = false }));
        Assert.False(off.BarInstrumentalShow);
        Assert.Contains("barInstrumentalShow", Serialize(new AppSettings()));
    }

    /// <summary>
    /// 「读取 Apple Music 的段落标注」默认关：读别的应用的私有缓存要由使用者自己打开。打开之后要存得住。
    /// 键名是 readAppleLyricCache，改名等于把所有人的选择清零。
    /// </summary>
    [Fact]
    public void 读取Apple段落标注默认关而且打开存得住()
    {
        Assert.False(new AppSettings().ReadAppleLyricCache);
        Assert.False(Deserialize("{}").ReadAppleLyricCache);

        var on = Deserialize(Serialize(new AppSettings { ReadAppleLyricCache = true }));
        Assert.True(on.ReadAppleLyricCache);
        Assert.Contains("readAppleLyricCache", Serialize(new AppSettings()));
    }

    /// <summary>
    /// 「用段落标注里的时刻补时间轴」默认开，但只在上面那一项也打开时才生效；关掉之后要存得住。
    /// 键名 barAppleLineTiming，改名等于把所有人的选择清零。
    /// </summary>
    [Fact]
    public void 用段落标注补时间轴默认开而且关掉存得住()
    {
        Assert.True(new AppSettings().BarAppleLineTiming);
        Assert.True(Deserialize("{}").BarAppleLineTiming);

        var off = Deserialize(Serialize(new AppSettings { BarAppleLineTiming = false }));
        Assert.False(off.BarAppleLineTiming);
        Assert.Contains("barAppleLineTiming", Serialize(new AppSettings()));
    }

    /// <summary>
    /// 「边听边记住歌曲结构」默认关：分析正在放的声音要由使用者自己打开。
    /// 键名 learnSongStructure，改名等于把所有人的选择清零。
    /// </summary>
    [Fact]
    public void 边听边记住歌曲结构默认关而且打开存得住()
    {
        Assert.False(new AppSettings().LearnSongStructure);
        Assert.False(Deserialize("{}").LearnSongStructure);

        var on = Deserialize(Serialize(new AppSettings { LearnSongStructure = true }));
        Assert.True(on.LearnSongStructure);
        Assert.Contains("\"learnSongStructure\"", Serialize(new AppSettings()));
    }

    [Fact]
    public void 没摆过的位置往返之后仍然是没摆过()
    {
        // 变成 0 的话歌词条会被摆到主屏左上角，而不是它该去的右下角。
        var loaded = Deserialize(Serialize(new AppSettings()));

        Assert.Null(loaded.BarLeft);
        Assert.Null(loaded.BarTop);
    }

    [Fact]
    public void 摆过的位置往返之后一分不差()
    {
        var saved = new AppSettings { BarLeft = 1234.5, BarTop = -67.25, BarWidth = 512, BarHeight = 200 };

        var loaded = Deserialize(Serialize(saved));

        Assert.Equal(1234.5, loaded.BarLeft);
        Assert.Equal(-67.25, loaded.BarTop);
        Assert.Equal(512, loaded.BarWidth);
        Assert.Equal(200, loaded.BarHeight);
    }

    [Fact]
    public void 认不出来的显示形态落回叠加层()
    {
        // 默认的 JsonStringEnumConverter 遇到不认识的字符串是**抛异常**，不是落回默认值；
        // 而 Load() 兜住那个异常之后返回的是一份全新配置 —— 手改坏一个字段，整份设置全没。
        // TolerantEnumConverter 把它改成落回 0 值，所以 0 必须是安全的那个默认。
        var loaded = Deserialize("""{"displayMode":"NotAMode","barBackdrop":"AlsoNot"}""");

        Assert.Equal(DisplayMode.Overlay, loaded.DisplayMode);
        Assert.Equal(BarBackdrop.CoverGradient, loaded.BarBackdrop);
    }

    [Fact]
    public void 手改坏的几何值被规整掉()
    {
        var loaded = Deserialize(
            """{"barWidth":-999,"barHeight":99999,"barOpacity":5,"barTimelineOffsetMs":999999}""");

        Assert.True(loaded.BarWidth >= AppSettings.MinBarWidth);
        Assert.True(loaded.BarHeight <= AppSettings.MaxBarSide);
        Assert.InRange(loaded.BarOpacity, 0.3, 1.0);
        Assert.InRange(loaded.BarTimelineOffsetMs, -2000, 2000);
    }

    [Fact]
    public void 位置里混进非有限值时整对作废()
    {
        // 只有一个坐标是坏的，另一个也不能留 —— 半个坐标没有意义，
        // 拿它去摆窗口会得到一个横竖只对了一半的位置。
        var loaded = new AppSettings { BarLeft = 100, BarTop = double.PositiveInfinity };
        loaded.Normalize();

        Assert.Null(loaded.BarLeft);
        Assert.Null(loaded.BarTop);
    }

    [Fact]
    public void 写成null的字符串不会变成null()
    {
        // settings.json 里写成 null 的字符串会原样反序列化成 null，绕过属性初值。
        // 空串在各处都有明确含义（不绑定 / 用内置模板），null 则会在赋给 TextBox.Text 时直接抛。
        var loaded = Deserialize("""{"hotkeyToggleBar":null,"hotkeyLockBar":null,"systemPrompt":null}""");

        Assert.Equal(string.Empty, loaded.HotkeyToggleBar);
        Assert.Equal(string.Empty, loaded.HotkeyLockBar);
        Assert.Equal(string.Empty, loaded.SystemPrompt);
    }
}
