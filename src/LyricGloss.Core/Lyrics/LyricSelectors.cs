using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LyricGloss.Core.Lyrics;

/// <summary>
/// Apple Music UI 的 AutomationId 选择器表。
/// 全部走配置，是为了在 Apple Music 更新改动控件 id 时无需重新编译即可修复；
/// 全部候选都失配时就是找不到 —— 原来会退化到几何嗅探，那会遍历整个窗口、
/// 实测把 Apple Music 拖进死循环，已经删掉。改结构之后用 <c>UiaProbe --panelpath</c> 重新量路径。
/// </summary>
public sealed class LyricSelectors
{
    /// <summary>实测于 Apple Music 1.1540.23042.0（2026-08）。</summary>
    public static LyricSelectors Default => new();

    /// <summary>歌词面板容器（ScrollViewer）的 AutomationId 候选。</summary>
    [JsonPropertyName("panelIds")]
    public string[] PanelIds { get; set; } = ["TimeBasedLyrics"];

    /// <summary>
    /// 普通歌词行的 AutomationId 候选。
    ///
    /// <c>Line</c>：1.1540 起每一行是面板下一个 <c>TextBlock id=Line</c>。
    /// <c>LineContainer</c>：Apple Music 1.1792.39942.0（2026-11-08 自动更新）把每一行包进了一个没有 id 的
    /// <c>Button</c>（点它跳到那一句），行文本挪到它唯一的孩子 <c>TextBlock id=LineContainer</c> 上，名字逐字相同；
    /// 面板下第一个按钮是前奏的「•••」（孩子是 <c>InstrumentalTextBlock1..3</c>，不是行），最后是 <c>WritersTextBlock</c>（作词作曲，不是行）。
    /// 那次更新之后日志一直是「MainWindow 行数=0 高亮=-1 指纹=」—— 面板找得到、一行都读不出来，歌词条只剩曲名，没有任何报错。
    /// 实测 2026-11-21（<c>UiaProbe --custody --custody-lyrics</c>，只打印类型 / id / 名字长度与哈希）。两个都留着：老版本照样认得。
    /// </summary>
    [JsonPropertyName("lineIds")]
    public string[] LineIds { get; set; } = ["Line", "LineContainer"];

    /// <summary>当前高亮行的 AutomationId 候选。</summary>
    [JsonPropertyName("currentLineIds")]
    public string[] CurrentLineIds { get; set; } = ["CurrentLine"];

    /// <summary>
    /// 一行下面 Apple 自己给的罗马音（整句一条）的 AutomationId 候选。
    /// Apple Music 1.1792 每一行的按钮下面，<c>LineContainer</c>（原文）之后还有一个 <c>TextBlock id=LinePronunciationTextBlock</c>，
    /// 就是歌词页上原文底下那一行小字；实测 2026-11-24 与本机缓存 TTML 里 <c>ja-Latn</c> 的 transliteration 逐行完全相同（56/56）。
    /// **它不是歌词行**：不算行数、不进指纹、不送去翻译，只挂在它前面那一行上（<see cref="LyricLineAssembler"/>）。
    /// </summary>
    [JsonPropertyName("pronunciationIds")]
    public string[] PronunciationIds { get; set; } = ["LinePronunciationTextBlock"];

    /// <summary>
    /// 逐字歌词（唱到哪个字哪个字变深的那种）一行按钮下面的那个孩子的 AutomationId 候选。
    ///
    /// 实测 2026-12-05（Apple Music 1.1792，<c>UiaProbe --custody --custody-lyrics</c>，只看类型 / id / 名字长度与字符类别）：
    /// 这类歌每一行仍是面板下一个没有 id 的 <c>Button</c>，**名字就是这一行的原文**，但按钮底下没有 <c>LineContainer</c>
    /// （原文是逐字画出来的，不是一个 TextBlock），只有一个 <c>TextBlock id=TranslationContainer</c>。
    /// 按 <see cref="LineIds"/> 一个都找不到 —— 日志又是「行数=0 高亮=-1 指纹=」，与 1.1792 那次一模一样地一声不吭。
    /// **它装的是 Apple 的翻译，不是罗马音**：那首日文歌里它全是拉丁字母，与本机缓存里同一首 <c>en-US</c> 翻译逐行 MD5 相同
    /// （缓存里还见过 <c>zh-Hans</c>、<c>ja-JP</c> 的翻译）。所以**只有整首看起来是日文罗马字时才当罗马音用**
    /// （<see cref="AppleRomaji.LooksLikeJapaneseRomaji"/>；真实缓存上拉丁字母的翻译 5 份过闸 0），
    /// 不像就不用 —— 绝不把一份英文翻译当成罗马音标在原文头上。
    /// 它和 <see cref="PronunciationIds"/> 一样：不是行、不进指纹、不送去翻译。只在没有 <see cref="LineIds"/> 的那种结构里看它（<see cref="LyricLineAssembler"/>）。
    /// </summary>
    [JsonPropertyName("translationIds")]
    public string[] TranslationIds { get; set; } = ["TranslationContainer"];

    /// <summary>宿主窗口的 Win32 类名。主窗口与迷你播放器共用同一个类名。</summary>
    [JsonPropertyName("hostWindowClass")]
    public string HostWindowClass { get; set; } = "WinUIDesktopWin32WindowClass";

    /// <summary>Apple Music 进程名（不含扩展名）。</summary>
    [JsonPropertyName("processName")]
    public string ProcessName { get; set; } = "AppleMusic";

    /// <summary>
    /// 迷你播放器窗口标题的候选（多语言）。主窗口以外的宿主一律按迷你播放器处理，
    /// 这里的列表只用于给宿主起一个可读名字，不参与功能判定。
    /// </summary>
    [JsonPropertyName("miniPlayerTitles")]
    public string[] MiniPlayerTitles { get; set; } = ["迷你播放程序", "Mini Player", "MiniPlayer"];

    /// <summary>主窗口标题候选。</summary>
    [JsonPropertyName("mainWindowTitles")]
    public string[] MainWindowTitles { get; set; } = ["Apple Music"];

    /// <summary>
    /// 这首歌没有歌词时，Apple Music 在歌词面板那个位置放的提示（「此歌曲的歌词不可用。」）。
    /// 实测 2026-09-18（<c>UiaProbe --custody --custody-pane</c>）：它是右侧栏 <c>PaneRoot</c> 的直接子节点，
    /// 与 <c>TimeBasedLyrics</c> 同层、同一个位置，类型 Text。
    /// </summary>
    [JsonPropertyName("unavailableIds")]
    public string[] UnavailableIds { get; set; } = ["NotAvailableTextBlock"];

    public bool IsPanelId(string? id) => id is not null && PanelIds.Contains(id, StringComparer.Ordinal);
    public bool IsLineId(string? id) => id is not null && LineIds.Contains(id, StringComparer.Ordinal);
    public bool IsCurrentLineId(string? id) => id is not null && CurrentLineIds.Contains(id, StringComparer.Ordinal);
    public bool IsAnyLineId(string? id) => IsLineId(id) || IsCurrentLineId(id);
    public bool IsPronunciationId(string? id) => id is not null && PronunciationIds.Contains(id, StringComparer.Ordinal);
    public bool IsTranslationId(string? id) => id is not null && TranslationIds.Contains(id, StringComparer.Ordinal);
    public bool IsUnavailableId(string? id) => id is not null && UnavailableIds.Contains(id, StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>从磁盘加载覆盖配置；文件不存在或解析失败时回退到内置默认值。</summary>
    public static LyricSelectors LoadOrDefault(string path)
    {
        try
        {
            if (!File.Exists(path)) return Default;
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<LyricSelectors>(json, JsonOptions) ?? Default;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return Default;
        }
    }

    public void Save(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }
}
