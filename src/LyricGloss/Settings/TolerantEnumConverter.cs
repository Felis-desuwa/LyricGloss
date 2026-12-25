using System.Text.Json;
using System.Text.Json.Serialization;

namespace LyricGloss.Settings;

/// <summary>
/// 认不出来的枚举值落回 0 值，而不是让**整份配置**作废。
///
/// 默认的 <see cref="JsonStringEnumConverter"/> 遇到不认识的字符串会抛 <see cref="JsonException"/>，
/// 而 <see cref="AppSettings.Load()"/> 把那个异常兜住之后返回的是一份全新的默认配置 ——
/// 于是「手改坏一个字段」的后果是**引擎、地址、快捷键、外观全部被重置**，
/// 而且没有任何提示。用户只会觉得"我改了一下配置文件，程序就把我的设置全清了"。
/// （后来别的类型也改成了只丢那一个字段，见 <see cref="SettingsFile.Parse"/>；枚举仍在这里落回 0 值，不算丢、不提示。）
///
/// 会走到这里的情形不止手改：从新版本退回旧版本（新版本写了旧版本不认识的枚举名）、
/// 配置被同步工具串改，都是。所以宽容一格是对的，前提是 0 值必须是安全的默认
/// —— <see cref="DisplayMode.Overlay"/> 与 <see cref="BarBackdrop.CoverGradient"/> 都满足。
/// </summary>
internal sealed class TolerantEnumConverter<T> : JsonConverter<T>
    where T : struct, Enum
{
    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                var text = reader.GetString();

                // "99" 这种写成字符串的数字 TryParse 照收，得到一个不存在的枚举值，所以同样要核一遍。
                return Enum.TryParse<T>(text, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) ? parsed : default;

            case JsonTokenType.Number:
                // 老版本可能把枚举写成数字。越界的数字同样落回 0 值。
                return reader.TryGetInt32(out var number) && Enum.IsDefined(typeof(T), number)
                    ? (T)Enum.ToObject(typeof(T), number)
                    : default;

            default:
                // 对象、数组这类完全对不上的形状要先消费掉，否则读取器的位置会错乱，
                // 后面每一个字段都跟着解析失败 —— 那又回到"整份配置作废"了。
                reader.Skip();
                return default;
        }
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
