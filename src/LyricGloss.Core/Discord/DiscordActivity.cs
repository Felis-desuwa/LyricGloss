using System.Buffers;
using System.Text;
using System.Text.Json;

namespace LyricGloss.Core.Discord;

/// <summary>Discord 状态卡上的一颗按钮（别人看得见，自己看不见 —— Discord 的规矩）。</summary>
public sealed record DiscordButton(string Label, string Url);

/// <summary>
/// 发给 Discord 的一份「正在听」（IPC 的 <c>SET_ACTIVITY</c>）。
///
/// 版式：卡片上第一行歌名（<see cref="Details"/>）、第二行艺人（<see cref="State"/>），
/// 下面是进度条（<see cref="StartMs"/> / <see cref="EndMs"/>）；当前这句歌词放在封面的悬停文字里（<see cref="LargeText"/>），
/// 没有在唱的那一句时放专辑名；成员列表里那一小行是「正在听 艺人」（<c>status_display_type = 1</c>，显示 state）。
/// 歌词只放原文，不放译文。
///
/// 只能放值类型与字符串：记录相等就是「这一份与上次发出去的一样不一样」的判据。
/// </summary>
/// <param name="StartMs">进度条起点（Unix 毫秒）。暂停时为 null：Discord 上不走进度。</param>
/// <param name="EndMs">进度条终点（Unix 毫秒）。时长不知道时为 null（只显示已经听了多久）。</param>
public sealed record DiscordActivity(
    string? Details,
    string? State,
    string? LargeImage,
    string? LargeText,
    string? SmallImage,
    string? SmallText,
    long? StartMs,
    long? EndMs,
    DiscordButton? Button)
{
    /// <summary>Listening（「正在听」）。</summary>
    public const int ActivityTypeListening = 2;

    /// <summary>成员列表那一小行显示 state（= 艺人）。0 = 应用名、1 = state、2 = details。</summary>
    public const int StatusDisplayState = 1;

    /// <summary>
    /// 进度条的起止差多少以内不算变了。每一拍都按 SMTC 外推重算一次起点，几百毫秒的抖动不该引出一次发送 ——
    /// Discord 限着频率（见 <see cref="DiscordRateLimiter"/>）。拖进度条、跳句是秒级的，照样认得出。
    /// </summary>
    public const long TimestampToleranceMs = 2000;

    /// <summary>
    /// 与上次发出去的那一份比，变了什么。
    ///
    /// 只有封面悬停文字（歌词）变了是 <see cref="DiscordChange.Text"/>：一句一句换得很勤，按节流慢慢发，跟不上就跳过中间几句 —— 只滞后。
    /// 其余（换歌、暂停 / 继续、拖进度、封面晚到、清空）都是 <see cref="DiscordChange.Major"/>，优先发。
    /// </summary>
    public static DiscordChange Compare(DiscordActivity? sent, DiscordActivity? desired)
    {
        if (sent is null && desired is null) return DiscordChange.None;
        if (sent is null || desired is null) return DiscordChange.Major;

        if (!string.Equals(sent.Details, desired.Details, StringComparison.Ordinal)
            || !string.Equals(sent.State, desired.State, StringComparison.Ordinal)
            || !string.Equals(sent.LargeImage, desired.LargeImage, StringComparison.Ordinal)
            || !string.Equals(sent.SmallImage, desired.SmallImage, StringComparison.Ordinal)
            || !string.Equals(sent.SmallText, desired.SmallText, StringComparison.Ordinal)
            || sent.Button != desired.Button
            || Drifted(sent.StartMs, desired.StartMs)
            || Drifted(sent.EndMs, desired.EndMs))
        {
            return DiscordChange.Major;
        }

        return string.Equals(sent.LargeText, desired.LargeText, StringComparison.Ordinal)
            ? DiscordChange.None
            : DiscordChange.Text;
    }

    private static bool Drifted(long? a, long? b)
    {
        if (a is null || b is null) return a.HasValue != b.HasValue;
        return Math.Abs(a.Value - b.Value) > TimestampToleranceMs;
    }

    /// <summary>
    /// 拼 <c>SET_ACTIVITY</c> 命令的 JSON。<paramref name="activity"/> 为 null = 清掉我们这个进程的状态。
    /// 空串、null 的字段一律不写（Discord 对空串报「长度不够」，整份作废）。
    /// </summary>
    public static string BuildSetActivity(DiscordActivity? activity, int pid, string nonce)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("cmd", "SET_ACTIVITY");
            json.WriteStartObject("args");
            json.WriteNumber("pid", pid);
            if (activity is null)
            {
                json.WriteNull("activity");
            }
            else
            {
                json.WritePropertyName("activity");
                activity.WriteTo(json);
            }

            json.WriteEndObject();
            json.WriteString("nonce", nonce);
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private void WriteTo(Utf8JsonWriter json)
    {
        json.WriteStartObject();
        json.WriteNumber("type", ActivityTypeListening);
        json.WriteNumber("status_display_type", StatusDisplayState);
        WriteText(json, "details", Details);
        WriteText(json, "state", State);

        if (StartMs is not null || EndMs is not null)
        {
            json.WriteStartObject("timestamps");
            if (StartMs is { } start) json.WriteNumber("start", start);
            if (EndMs is { } end) json.WriteNumber("end", end);
            json.WriteEndObject();
        }

        if (!string.IsNullOrEmpty(LargeImage) || !string.IsNullOrEmpty(LargeText)
            || !string.IsNullOrEmpty(SmallImage) || !string.IsNullOrEmpty(SmallText))
        {
            json.WriteStartObject("assets");
            WriteText(json, "large_image", LargeImage);
            WriteText(json, "large_text", LargeText);
            WriteText(json, "small_image", SmallImage);
            WriteText(json, "small_text", SmallText);
            json.WriteEndObject();
        }

        if (Button is not null)
        {
            json.WriteStartArray("buttons");
            json.WriteStartObject();
            json.WriteString("label", Button.Label);
            json.WriteString("url", Button.Url);
            json.WriteEndObject();
            json.WriteEndArray();
        }

        json.WriteBoolean("instance", false);
        json.WriteEndObject();
    }

    private static void WriteText(Utf8JsonWriter json, string name, string? value)
    {
        if (!string.IsNullOrEmpty(value)) json.WriteString(name, value);
    }
}

/// <summary>想发的这一份与上次发出去的比，变了什么。</summary>
public enum DiscordChange
{
    None,

    /// <summary>只有歌词（封面悬停文字）变了：按节流发，跟不上就跳过。</summary>
    Text,

    /// <summary>换歌、暂停 / 继续、拖进度、封面晚到、清空：优先发。</summary>
    Major,
}

/// <summary>
/// Discord 对状态卡各字段的长度规矩。
///
/// details / state / large_text / small_text：2–128 个字符。超出的截到 127 个再加「…」（不拆代理对）；
/// **只有 1 个字符的补一个 U+0000**（Discord 嫌 1 个字符太短会把整份作废，比如一首叫「雨」的歌）。
/// 按钮的文字最多 32 字节（UTF-8），链接最多 512 个字符、必须是 https。
/// 图片（large_image 外链）另有更短的上限 <see cref="MaxImageUrlLength"/>：资源键那一栏 256 个字符（Discord 的文档写的是资源键；
/// 外链图片走同一栏，PreMiD 等客户端也按 256 先缩短再发）。超了整份状态被拒、什么都不显示，所以超了就退回 Apple Music 图标。
/// 这个数**没在真机上量过**。
/// </summary>
public static class DiscordText
{
    public const int MaxLength = 128;
    public const int MaxButtonLabelBytes = 32;
    public const int MaxUrlLength = 512;
    public const int MaxImageUrlLength = 256;

    /// <summary>规整一段要显示的文字；空白返回 null（不写这个字段）。</summary>
    public static string? Fit(string? text)
    {
        if (text is null) return null;
        var value = text.Trim();
        if (value.Length == 0) return null;

        if (value.Length > MaxLength)
        {
            var cut = MaxLength - 1;
            if (char.IsHighSurrogate(value[cut - 1])) cut--;
            value = value[..cut] + "…";
        }

        return value.Length == 1 ? value + "\u0000" : value;
    }

    /// <summary>能不能拿去当按钮或图片的链接。</summary>
    public static bool IsUsableUrl(string? url) =>
        !string.IsNullOrEmpty(url)
        && url.Length <= MaxUrlLength
        && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps;

    /// <summary>能不能拿去当 large_image（比按钮链接短得多）。</summary>
    public static bool IsUsableImageUrl(string? url) => IsUsableUrl(url) && url!.Length <= MaxImageUrlLength;

    public static bool FitsButtonLabel(string label) =>
        label.Length > 0 && Encoding.UTF8.GetByteCount(label) <= MaxButtonLabelBytes;
}
