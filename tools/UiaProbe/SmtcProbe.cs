using System.IO;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace UiaProbe;

/// <summary>
/// SMTC 字段探测。
///
/// 存在的唯一理由：歌词条模式要显示专辑封面，而封面的来源是
/// <c>MediaProperties.Thumbnail</c> —— 它是一个 <see cref="IRandomAccessStreamReference"/>，
/// **完全由播放器决定给不给**。Apple Music for Windows 到底给不给、给多大、什么时候给，
/// 只能实测，不能靠读文档假设。拿不到的话整条封面链路要换退路，
/// 那是一个完全不同的设计，必须在动 UI 之前就知道答案。
///
/// 顺带把时长（<c>TimelineProperties.EndTime</c>）也打出来：现在预热查 lrclib 传的是
/// TimeSpan.Zero，有真实时长能显著提高命中率。
///
/// 这个子命令**不需要歌词页打开**，甚至不需要 Apple Music 的窗口可见 ——
/// 只要它在放歌、在系统媒体控件里有会话就行。所以它在 Program 里排在"找不到窗口就退出"之前。
/// </summary>
internal static class SmtcProbe
{
    public static void Run(bool showText)
    {
        Console.WriteLine("--- SMTC 会话 ---");

        try
        {
            RunAsync(showText).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  探测失败：{ex.GetType().Name} {ex.Message}");
        }

        Console.WriteLine();
    }

    private static async Task RunAsync(bool showText)
    {
        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        var sessions = manager.GetSessions();

        Console.WriteLine($"  会话数：{sessions.Count}");
        foreach (var session in sessions)
        {
            Console.WriteLine($"    AUMID: {session.SourceAppUserModelId}");
        }

        // 与 SmtcWatcher 里的 AppleMusicAumidPrefix 保持一致。
        GlobalSystemMediaTransportControlsSession? target = null;
        foreach (var session in sessions)
        {
            if (!session.SourceAppUserModelId.StartsWith(
                    "AppleInc.AppleMusicWin", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            target = session;
            break;
        }

        if (target is null)
        {
            Console.WriteLine("  没有 Apple Music 的会话。请先播放一首歌再跑。");
            return;
        }

        Console.WriteLine();
        ReportPlayback(target);
        ReportTimeline(target);
        await ReportMediaPropertiesAsync(target, showText);
    }

    private static void ReportPlayback(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            var info = session.GetPlaybackInfo();
            Console.WriteLine($"  播放状态：{info.PlaybackStatus}  速率：{Describe(info.PlaybackRate)}");
            Console.WriteLine($"  类型：{Describe(info.PlaybackType)}  " +
                              $"随机：{Describe(info.IsShuffleActive)}  " +
                              $"循环：{Describe(info.AutoRepeatMode)}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  PlaybackInfo 读取失败：{ex.GetType().Name}");
        }
    }

    private static void ReportTimeline(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            var t = session.GetTimelineProperties();
            Console.WriteLine($"  位置：{t.Position}  起：{t.StartTime}  止：{t.EndTime}");
            Console.WriteLine($"  可跳转区间：{t.MinSeekTime} - {t.MaxSeekTime}  更新于：{t.LastUpdatedTime:HH:mm:ss.fff}");

            // 这是歌词条与 lrclib 查询要用的那个值。
            var duration = t.EndTime - t.StartTime;
            var verdict = duration <= TimeSpan.Zero
                ? "【拿不到，lrclib 查询只能不带时长】"
                : "【可用】";
            Console.WriteLine($"  -> 时长：{duration}  {verdict}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  TimelineProperties 读取失败：{ex.GetType().Name}");
        }
    }

    private static async Task ReportMediaPropertiesAsync(
        GlobalSystemMediaTransportControlsSession session, bool showText)
    {
        GlobalSystemMediaTransportControlsSessionMediaProperties properties;
        try
        {
            properties = await session.TryGetMediaPropertiesAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  MediaProperties 读取失败：{ex.GetType().Name} {ex.Message}");
            return;
        }

        Console.WriteLine();
        Console.WriteLine("  --- MediaProperties ---");
        Console.WriteLine($"  Title       : {Describe(properties.Title, showText)}");
        Console.WriteLine($"  Artist      : {Describe(properties.Artist, showText)}");
        Console.WriteLine($"  AlbumTitle  : {Describe(properties.AlbumTitle, showText)}");
        Console.WriteLine($"  AlbumArtist : {Describe(properties.AlbumArtist, showText)}");
        Console.WriteLine($"  TrackNumber : {properties.TrackNumber} / {properties.AlbumTrackCount}");
        Console.WriteLine($"  Subtitle    : {Describe(properties.Subtitle, showText)}");
        Console.WriteLine($"  PlaybackType: {Describe(properties.PlaybackType)}");
        Console.WriteLine($"  Genres      : {string.Join(", ", properties.Genres)}");

        ReportTrackSplit(properties);
        await ReportThumbnailAsync(properties);
    }

    /// <summary>
    /// Apple Music 把「艺人 — 专辑」拼进 Artist、AlbumTitle 留空。
    /// 这一段把 Artist 的**码点**逐个打出来自证分隔符到底是什么字符，
    /// 再打印 <c>TrackInfo.FromSmtc</c> 实际拆出来的结果 ——
    /// 哪天 Apple Music 改了格式，这里会当场看出来，不必去猜。
    /// </summary>
    private static void ReportTrackSplit(
        GlobalSystemMediaTransportControlsSessionMediaProperties properties)
    {
        Console.WriteLine();
        Console.WriteLine("  --- 艺人/专辑拆分 ---");

        var artist = properties.Artist ?? string.Empty;
        var marks = artist
            .Select((ch, i) => (ch, i))
            .Where(p => !char.IsLetterOrDigit(p.ch) && p.ch != ' ')
            .Select(p => $"[{p.i}] U+{(int)p.ch:X4}")
            .ToArray();

        Console.WriteLine($"  Artist 里的非字母数字字符：{(marks.Length == 0 ? "<无>" : string.Join("  ", marks))}");

        var track = LyricGloss.Core.Interop.TrackInfo.FromSmtc(
            properties.Title, properties.Artist, properties.AlbumTitle);

        Console.WriteLine($"  拆出 艺人：{Describe(track.Artist, true)}");
        Console.WriteLine($"  拆出 专辑：{Describe(track.Album, true)}");
        Console.WriteLine(track.Album.Length == 0
            ? "  【没拆出专辑 —— 要么这首本来就没有，要么分隔符变了】"
            : "  【拆分成功】");
    }

    /// <summary>整个 B0 阶段就为了这一段的输出。</summary>
    private static async Task ReportThumbnailAsync(
        GlobalSystemMediaTransportControlsSessionMediaProperties properties)
    {
        Console.WriteLine();
        Console.WriteLine("  --- Thumbnail（歌词条封面的来源）---");

        var reference = properties.Thumbnail;
        if (reference is null)
        {
            Console.WriteLine("  [X] Thumbnail 为 null —— Apple Music 不提供封面，必须走退路。");
            return;
        }

        byte[] bytes;
        try
        {
            using var stream = await reference.OpenReadAsync();
            var size = stream.Size;
            if (size == 0)
            {
                Console.WriteLine("  [X] 流长度为 0 —— 引用给了但没有内容。");
                return;
            }

            // 用 DataReader 而不是 AsStreamForRead()：后者依赖的扩展方法在不同投影下时有时无，
            // DataReader 是 WinRT 自带的，不会因为引用方式变化而编译不过。
            using var reader = new DataReader(stream);
            await reader.LoadAsync((uint)size);
            bytes = new byte[size];
            reader.ReadBytes(bytes);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [X] 读取失败：{ex.GetType().Name} {ex.Message}");
            return;
        }

        Console.WriteLine($"  [OK] 拿到 {bytes.Length} 字节");
        Console.WriteLine($"    格式：{SniffFormat(bytes)}");

        var path = Path.Combine(Path.GetTempPath(), "lyricglosscn-cover.bin");
        try
        {
            // 原样落盘，真实格式看上面那行嗅探结果。
            File.WriteAllBytes(path, bytes);
            Console.WriteLine($"    已存到：{path}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"    存盘失败：{ex.GetType().Name} {ex.Message}");
        }

        ReportPixelSize(bytes);
    }

    /// <summary>看魔数。封面可能是 PNG / JPEG / BMP，解码前先知道拿到的是什么。</summary>
    private static string SniffFormat(byte[] bytes)
    {
        if (bytes.Length >= 4
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            return "PNG";
        }

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return "JPEG";
        if (bytes.Length >= 2 && bytes[0] == 0x42 && bytes[1] == 0x4D) return "BMP";
        if (bytes.Length >= 12 && bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42) return "WEBP";

        var head = string.Join(" ", bytes.Take(4).Select(b => b.ToString("X2")));
        return $"未知（前 4 字节 {head}）";
    }

    /// <summary>
    /// 像素尺寸决定 BitmapImage 的 DecodePixelWidth 该设多少。
    /// SMTC 缩略图常常只有 200-300px，比歌词条上 88px 的显示尺寸只大一点点；
    /// 太小的话拉大会糊，这一行会告诉我们要不要另找高清封面。
    /// </summary>
    private static void ReportPixelSize(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            using var image = System.Drawing.Image.FromStream(
                stream, useEmbeddedColorManagement: false, validateImageData: false);

            Console.WriteLine($"    像素尺寸：{image.Width} x {image.Height}");
            Console.WriteLine(image.Width < 160
                ? "    【偏小，放到 88px 以上会糊，考虑另找高清封面】"
                : "    【够用】");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"    解码失败：{ex.GetType().Name} —— 拿到的字节不是常规图片格式");
        }
    }

    private static string Describe(string? value, bool showText)
    {
        if (string.IsNullOrEmpty(value)) return "<空>";
        return showText ? value : $"<{value.Length} 字>";
    }

    private static string Describe<T>(T? value) where T : struct =>
        value?.ToString() ?? "<null>";
}
