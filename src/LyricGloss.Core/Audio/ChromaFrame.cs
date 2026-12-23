using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LyricGloss.Core.Audio;

/// <summary>
/// 12 个音级各一个字节，下标 0 = C、1 = C#、…、9 = A、11 = B（MIDI 音号 mod 12）。
///
/// **按最大值归一到 255 存，不按 L1 存。** L1 归一之后最大那一维通常只有 0.15–0.4，
/// 乘 255 只用得上 40–100 个台阶，CENS 的 0.05 门限附近只剩十来级；按最大值存，
/// 最大那一维永远是 255，读的时候再除以总和就是 L1 —— 同样 12 个字节，精度多出一倍以上。
/// 全零 = 这一帧没有可用的音级（静音），非静音帧的最大值必定是 255，两者不会混。
/// </summary>
[InlineArray(ChromaExtractor.PitchClasses)]
public struct ChromaBytes : IEquatable<ChromaBytes>
{
    private byte _element;

    // InlineArray 类型不许用 ValueType 自带的 Equals / GetHashCode（运行时直接抛 NotSupportedException），
    // 而 ChromaFrame 是 record struct，它的相等比较会走到这里 —— 必须自己写。
    public readonly bool Equals(ChromaBytes other) => AsSpan().SequenceEqual(other.AsSpan());

    public override readonly bool Equals(object? obj) => obj is ChromaBytes other && Equals(other);

    public override readonly int GetHashCode()
    {
        var hash = new HashCode();
        hash.AddBytes(AsSpan());
        return hash.ToHashCode();
    }

    /// <summary>12 个十六进制字节，C 在前。只用于调试输出。</summary>
    public override readonly string ToString() => Convert.ToHexString(AsSpan());

    public static bool operator ==(ChromaBytes left, ChromaBytes right) => left.Equals(right);

    public static bool operator !=(ChromaBytes left, ChromaBytes right) => !left.Equals(right);

    private readonly ReadOnlySpan<byte> AsSpan() =>
        MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in _element), ChromaExtractor.PitchClasses);
}

/// <summary>
/// 一帧音级特征（10 Hz，窗长 256 ms）。
/// </summary>
/// <param name="Index">自构造或 <see cref="ChromaExtractor.Reset"/> 以来的第几帧，从 0 起。</param>
/// <param name="CenterSample">
/// 这一帧的窗中心对应**输入**采样率下的第几个样本（自构造或 Reset 以来）。
/// 抽取滤波器是对称的、按输出时刻居中取样，所以没有群延迟要补 ——
/// 调用方拿它配上捕获时刻与 SMTC 位置就能换算成曲目位置。
/// </param>
/// <param name="Chroma">见 <see cref="ChromaBytes"/>。静音帧全零。</param>
/// <param name="Loudness">
/// 这一窗（0–8 kHz）的 RMS 电平，0.5 dB 一级：<c>dB = Loudness / 2 - 127.5</c>，
/// 相对满幅 1.0（满幅正弦约 -3 dB）。只适合同一次收听内部做相对比较 ——
/// 中途调音量、Sound Check 都会整体平移它。
/// </param>
/// <param name="IsSilent">
/// 这一窗没有可用的音级：电平低于 <see cref="ChromaExtractor.SilenceGateDb"/>，
/// 或 130 Hz–8 kHz 里一个谱峰都没有。**不是**一个均匀的假 chroma ——
/// 均匀向量和任何和弦的余弦都在 0.5 上下，会被当成"有点像"参与比对。
/// </param>
public readonly record struct ChromaFrame(
    long Index,
    long CenterSample,
    ChromaBytes Chroma,
    byte Loudness,
    bool IsSilent)
{
    /// <summary>电平（dB，相对满幅 1.0）。</summary>
    public double LoudnessDb => (Loudness / 2.0) - 127.5;

    /// <summary>取出 L1 归一的 12 维向量。静音帧返回 false，<paramref name="destination"/> 清零。</summary>
    public bool TryGetL1(Span<float> destination) => ChromaMath.BytesToL1(Chroma, destination);
}

/// <summary>
/// 每出一帧回调一次。按 <c>in</c> 传是为了不复制那 12 个字节 + 两个 long；
/// 调用方把委托缓存成字段就不会每批样本分配一次。
/// </summary>
public delegate void ChromaFrameHandler(in ChromaFrame frame);

/// <summary>字节 ↔ 浮点的换算，特征容器与提取器共用一份，免得两边的归一口径悄悄分叉。</summary>
public static class ChromaMath
{
    /// <summary>
    /// 12 个字节（按最大值归一）→ L1 归一的浮点向量。全零（静音）返回 false 并清零。
    /// </summary>
    public static bool BytesToL1(ReadOnlySpan<byte> chroma, Span<float> destination)
    {
        if (chroma.Length < ChromaExtractor.PitchClasses || destination.Length < ChromaExtractor.PitchClasses)
        {
            throw new ArgumentException("音级向量必须有 12 维");
        }

        var sum = 0;
        for (var i = 0; i < ChromaExtractor.PitchClasses; i++) sum += chroma[i];

        if (sum == 0)
        {
            destination[..ChromaExtractor.PitchClasses].Clear();
            return false;
        }

        var inv = 1f / sum;
        for (var i = 0; i < ChromaExtractor.PitchClasses; i++) destination[i] = chroma[i] * inv;
        return true;
    }

    /// <inheritdoc cref="BytesToL1(ReadOnlySpan{byte}, Span{float})"/>
    public static bool BytesToL1(in ChromaBytes chroma, Span<float> destination) =>
        BytesToL1((ReadOnlySpan<byte>)chroma, destination);

    /// <summary>
    /// 非负向量 → 按最大值归一的 12 个字节。全零或含非有限值时返回全零（= 静音），
    /// 让一次坏的浮点运算落在"不知道"一侧，而不是一个随手的和弦。
    /// </summary>
    public static void ToBytes(ReadOnlySpan<float> values, Span<byte> destination)
    {
        var max = 0f;
        for (var i = 0; i < ChromaExtractor.PitchClasses; i++)
        {
            var v = values[i];
            if (!float.IsFinite(v) || v < 0)
            {
                destination[..ChromaExtractor.PitchClasses].Clear();
                return;
            }

            if (v > max) max = v;
        }

        if (max <= 0)
        {
            destination[..ChromaExtractor.PitchClasses].Clear();
            return;
        }

        var scale = 255f / max;
        for (var i = 0; i < ChromaExtractor.PitchClasses; i++)
        {
            destination[i] = (byte)Math.Clamp((int)MathF.Round(values[i] * scale), 0, 255);
        }
    }

    /// <summary>
    /// 两个 12 维非负向量的余弦，第二个按 <paramref name="shift"/> 个半音循环移位：
    /// 比的是 <c>a[pc]</c> 与 <c>b[(pc + shift) mod 12]</c>，也就是"b 是 a 升高 shift 个半音"。
    /// 任一方全零返回 0。
    /// </summary>
    public static float Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b, int shift = 0)
    {
        shift = ((shift % 12) + 12) % 12;
        float dot = 0, na = 0, nb = 0;
        for (var i = 0; i < 12; i++)
        {
            var x = a[i];
            var y = b[(i + shift) % 12];
            dot += x * y;
            na += x * x;
            nb += y * y;
        }

        if (na <= 0 || nb <= 0) return 0;
        return dot / MathF.Sqrt(na * nb);
    }
}
