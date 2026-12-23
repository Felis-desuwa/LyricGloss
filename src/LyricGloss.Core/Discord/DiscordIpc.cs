using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;

namespace LyricGloss.Core.Discord;

/// <summary>Discord 本机 IPC 的帧类型（官方 discord-rpc 与 DiscordRPC-csharp 用的是同一套）。</summary>
internal enum DiscordOpcode
{
    Handshake = 0,
    Frame = 1,
    Close = 2,
    Ping = 3,
    Pong = 4,
}

/// <summary>
/// 一帧 = 4 字节小端的帧类型 + 4 字节小端的长度 + 那么长的 UTF-8 JSON。
///
/// 协议没有公开的正式文档，照的是 Discord 自己的 discord-rpc（已归档）与 DiscordRPC-csharp（MIT）的实现。
/// </summary>
internal static class DiscordFrame
{
    /// <summary>
    /// 一帧最长收多少。READY 那一帧带着用户资料与配置，几 KB；比这大得多的只可能是读错了位置（或者管道那头不是 Discord），
    /// 当坏连接处理，不照着一个离谱的长度去分配。
    /// </summary>
    public const int MaxPayloadBytes = 64 * 1024;

    public static byte[] Encode(DiscordOpcode opcode, string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var frame = new byte[8 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, (int)opcode);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), body.Length);
        body.CopyTo(frame, 8);
        return frame;
    }

    /// <summary>读一帧。对方干净地关了（一个字节都没读到）返回 null；读到一半断了、长度离谱都抛。</summary>
    public static async Task<(DiscordOpcode Opcode, string Json)?> ReadAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[8];
        var got = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        if (got == 0) return null;
        if (got < header.Length) throw new EndOfStreamException("帧头读到一半断了");

        var opcode = BinaryPrimitives.ReadUInt32LittleEndian(header);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
        if (length > MaxPayloadBytes) throw new InvalidDataException($"帧长 {length} 超出上限");

        var body = new byte[length];
        if (length > 0) await stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        return ((DiscordOpcode)opcode, Encoding.UTF8.GetString(body));
    }

    /// <summary>握手：<c>{"v":1,"client_id":"…"}</c>。</summary>
    public static string Handshake(string clientId)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            json.WriteNumber("v", 1);
            json.WriteString("client_id", clientId);
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>
    /// 从一帧里取 <c>evt</c> 与错误码（<c>data.code</c>，Close 帧是顶层的 <c>code</c>）。
    /// 只取这两样：READY 那一帧里有用户名、头像这些，一个字都不往外拿、不进日志。
    /// </summary>
    public static (string? Evt, int? Code) Inspect(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, null);

            string? evt = root.TryGetProperty("evt", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;

            int? code = null;
            if (root.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var top))
            {
                code = top;
            }
            else if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                     && data.TryGetProperty("code", out var dc) && dc.ValueKind == JsonValueKind.Number
                     && dc.TryGetInt32(out var inner))
            {
                code = inner;
            }

            return (evt, code);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }
}
