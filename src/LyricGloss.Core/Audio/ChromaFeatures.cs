using System.Buffers.Binary;

namespace LyricGloss.Core.Audio;

/// <summary>反序列化的结论。每一种的处置不同，所以不合并成一个 bool。</summary>
public enum ChromaBlobStatus
{
    Ok,

    /// <summary>开头四个字节不是 <c>AMCH</c>：根本不是这种数据。</summary>
    NotChroma,

    /// <summary>版本号不认识。旧程序读到新格式时要原样留着，不许当成坏档覆盖。</summary>
    UnsupportedVersion,

    /// <summary>长度与头里声明的帧数对不上（写到一半、被截断）。</summary>
    Truncated,

    /// <summary>长度对，但校验和不对，或者头里的数字不合理。</summary>
    Corrupt,
}

/// <summary>
/// 一首歌按**曲目位置**排好的 10 Hz 音级特征：每帧 12 字节 chroma + 1 字节电平 + 1 位覆盖标记。
///
/// 按曲目位置而不是按墙钟：第 k 帧就是曲目第 k×100 ms（帧中心）。暂停、跳转、没听到的地方
/// 自然是"未覆盖"，不会把两段不相邻的音乐拼在一起；几次没听完的收听按帧合并（<see cref="Merge"/>）。
///
/// 只存特征、从不存声音：12 个音级、10 Hz、每维 1 字节，没有八度、没有音色与相位，
/// 数据量是 16 kHz PCM 的约 1/250（中位 237 s 一首约 31 KB）。
///
/// 「覆盖」与「静音」是两回事：覆盖 = 听到过这一帧；静音 = 听到了、但没有可用的音级（chroma 全零）。
/// 被别的程序的声音污染的帧由调用方标成未覆盖 —— 对比对来说它就是"不知道"。
/// </summary>
public sealed class ChromaFeatures
{
    public const int FrameRateHz = ChromaExtractor.FrameRateHz;

    public const int Dims = ChromaExtractor.PitchClasses;

    /// <summary>一帧多少毫秒。</summary>
    public const int FrameMs = 1000 / FrameRateHz;

    /// <summary>
    /// 二进制格式版本。改布局就加一，并且**读旧版本的代码要留着** ——
    /// 缓存里的特征是用户听了整首歌才攒出来的，读不了就等于让他再听一遍。
    /// </summary>
    public const ushort FormatVersion = 1;

    /// <summary>帧数上限：两小时。反序列化时挡住一个坏头要求分配几个 GB。</summary>
    public const int MaxFrames = 2 * 60 * 60 * FrameRateHz;

    /// <summary>头的长度：magic 4 + 版本 2 + 维数 1 + 帧率 1 + 帧数 4 + 听过几遍 2 + 保留 2 + 校验 4。</summary>
    public const int HeaderSize = 20;

    private static ReadOnlySpan<byte> Magic => "AMCH"u8;

    private byte[] _chroma;
    private byte[] _loudness;
    private byte[] _coverage;

    public ChromaFeatures(int frameCount = 0)
    {
        if (frameCount < 0 || frameCount > MaxFrames) throw new ArgumentOutOfRangeException(nameof(frameCount));
        FrameCount = frameCount;
        _chroma = new byte[frameCount * Dims];
        _loudness = new byte[frameCount];
        _coverage = new byte[(frameCount + 7) / 8];
    }

    public int FrameCount { get; private set; }

    /// <summary>这份特征由几次收听合并而来。合并时按它加权。</summary>
    public int Listens { get; set; } = 1;

    /// <summary>被覆盖的帧数。</summary>
    public int CoveredFrames
    {
        get
        {
            var n = 0;
            for (var i = 0; i < FrameCount; i++)
            {
                if (IsCovered(i)) n++;
            }

            return n;
        }
    }

    /// <summary>曲目位置（毫秒）→ 帧号：第 k 帧的中心在 k×100 ms，取最近的一帧。</summary>
    public static int FrameAt(double positionMs) =>
        positionMs <= 0 ? 0 : (int)Math.Min(int.MaxValue, Math.Round(positionMs / FrameMs));

    /// <summary>帧号 → 帧中心的曲目位置（毫秒）。</summary>
    public static long PositionMsOf(int frame) => (long)frame * FrameMs;

    /// <summary>把帧数扩到至少 <paramref name="frameCount"/>，新增的帧都未覆盖。只增不减。</summary>
    public void EnsureFrameCount(int frameCount)
    {
        if (frameCount <= FrameCount) return;
        if (frameCount > MaxFrames) throw new ArgumentOutOfRangeException(nameof(frameCount));

        Array.Resize(ref _chroma, frameCount * Dims);
        Array.Resize(ref _loudness, frameCount);
        Array.Resize(ref _coverage, (frameCount + 7) / 8);
        FrameCount = frameCount;
    }

    /// <summary>写一帧（标为已覆盖）。超出当前帧数时自动扩。</summary>
    public void SetFrame(int index, in ChromaFrame frame) =>
        SetFrame(index, frame.IsSilent ? default(ChromaBytes) : frame.Chroma, frame.Loudness);

    /// <summary>写一帧（标为已覆盖）。<paramref name="chroma"/> 全零表示静音。</summary>
    public void SetFrame(int index, ReadOnlySpan<byte> chroma, byte loudness)
    {
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(index));
        if (chroma.Length != Dims) throw new ArgumentException("音级向量必须有 12 维", nameof(chroma));

        EnsureFrameCount(index + 1);
        chroma.CopyTo(_chroma.AsSpan(index * Dims, Dims));
        _loudness[index] = loudness;
        _coverage[index >> 3] |= (byte)(1 << (index & 7));
    }

    /// <inheritdoc cref="SetFrame(int, ReadOnlySpan{byte}, byte)"/>
    public void SetFrame(int index, in ChromaBytes chroma, byte loudness) =>
        SetFrame(index, (ReadOnlySpan<byte>)chroma, loudness);

    /// <summary>把一帧标回未覆盖（例如事后发现那几秒被别的程序的声音污染了）。</summary>
    public void ClearFrame(int index)
    {
        if ((uint)index >= (uint)FrameCount) return;
        _chroma.AsSpan(index * Dims, Dims).Clear();
        _loudness[index] = 0;
        _coverage[index >> 3] &= (byte)~(1 << (index & 7));
    }

    public bool IsCovered(int index) =>
        (uint)index < (uint)FrameCount && (_coverage[index >> 3] & (1 << (index & 7))) != 0;

    /// <summary>听到了、但没有可用的音级。</summary>
    public bool IsSilent(int index) => IsCovered(index) && IsZero(GetChroma(index));

    /// <summary>这一帧的 12 个字节（按最大值归一）。越界返回空。</summary>
    public ReadOnlySpan<byte> GetChroma(int index) =>
        (uint)index < (uint)FrameCount ? _chroma.AsSpan(index * Dims, Dims) : ReadOnlySpan<byte>.Empty;

    public byte GetLoudness(int index) => (uint)index < (uint)FrameCount ? _loudness[index] : (byte)0;

    /// <summary>取 L1 归一的向量。未覆盖或静音返回 false。</summary>
    public bool TryGetL1(int index, Span<float> destination)
    {
        if (!IsCovered(index))
        {
            destination[..Dims].Clear();
            return false;
        }

        return ChromaMath.BytesToL1(GetChroma(index), destination);
    }

    /// <summary>[start, end) 里被覆盖的帧占多少。空区间返回 0。</summary>
    public double CoveredFraction(int start, int endExclusive)
    {
        start = Math.Max(0, start);
        if (endExclusive <= start) return 0;

        var covered = 0;
        for (var i = start; i < endExclusive; i++)
        {
            if (IsCovered(i)) covered++;
        }

        return covered / (double)(endExclusive - start);
    }

    /// <summary>
    /// 小端序：<c>"AMCH"</c>、版本 u16、维数 u8（12）、帧率 u8（10）、帧数 u32、听过几遍 u16、保留 u16、
    /// 正文的 FNV-1a 32 位校验，然后是 chroma[12·N]、电平[N]、覆盖位图[⌈N/8⌉]。
    /// </summary>
    public byte[] Serialize()
    {
        var bodyLength = BodyLength(FrameCount);
        var blob = new byte[HeaderSize + bodyLength];
        var span = blob.AsSpan();

        Magic.CopyTo(span);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..], FormatVersion);
        span[6] = Dims;
        span[7] = FrameRateHz;
        BinaryPrimitives.WriteUInt32LittleEndian(span[8..], (uint)FrameCount);
        BinaryPrimitives.WriteUInt16LittleEndian(span[12..], (ushort)Math.Clamp(Listens, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16LittleEndian(span[14..], 0);

        var body = span[HeaderSize..];
        _chroma.AsSpan(0, FrameCount * Dims).CopyTo(body);
        _loudness.AsSpan(0, FrameCount).CopyTo(body[(FrameCount * Dims)..]);
        _coverage.AsSpan(0, (FrameCount + 7) / 8).CopyTo(body[(FrameCount * (Dims + 1))..]);

        BinaryPrimitives.WriteUInt32LittleEndian(span[16..], Fnv1a(body));
        return blob;
    }

    /// <summary>
    /// 反序列化。任何不对劲都返回非 <see cref="ChromaBlobStatus.Ok"/> 且 <paramref name="features"/> 为 null，
    /// 不抛异常 —— 调用方据此决定"当作没听过"还是"原样留着"。
    /// </summary>
    public static ChromaBlobStatus TryDeserialize(ReadOnlySpan<byte> blob, out ChromaFeatures? features)
    {
        features = null;
        if (blob.Length < 4 || !blob[..4].SequenceEqual(Magic)) return ChromaBlobStatus.NotChroma;
        if (blob.Length < HeaderSize) return ChromaBlobStatus.Truncated;

        var version = BinaryPrimitives.ReadUInt16LittleEndian(blob[4..]);
        if (version != FormatVersion) return ChromaBlobStatus.UnsupportedVersion;
        if (blob[6] != Dims || blob[7] != FrameRateHz) return ChromaBlobStatus.Corrupt;

        var frames = BinaryPrimitives.ReadUInt32LittleEndian(blob[8..]);
        if (frames > MaxFrames) return ChromaBlobStatus.Corrupt;

        var count = (int)frames;
        var bodyLength = BodyLength(count);
        if (blob.Length < HeaderSize + bodyLength) return ChromaBlobStatus.Truncated;
        if (blob.Length > HeaderSize + bodyLength) return ChromaBlobStatus.Corrupt;

        var body = blob[HeaderSize..];
        if (Fnv1a(body) != BinaryPrimitives.ReadUInt32LittleEndian(blob[16..])) return ChromaBlobStatus.Corrupt;

        var result = new ChromaFeatures(count)
        {
            Listens = BinaryPrimitives.ReadUInt16LittleEndian(blob[12..]),
        };
        body[..(count * Dims)].CopyTo(result._chroma);
        body.Slice(count * Dims, count).CopyTo(result._loudness);
        body.Slice(count * (Dims + 1), (count + 7) / 8).CopyTo(result._coverage);

        // 位图最后一个字节里超出帧数的那几位必须是 0，否则就是写坏了的数据。
        if ((count & 7) != 0 && (result._coverage[^1] >> (count & 7)) != 0) return ChromaBlobStatus.Corrupt;

        features = result;
        return ChromaBlobStatus.Ok;
    }

    /// <summary>
    /// 合并两次收听：<paramref name="b"/> 的第 k 帧对到结果的第 k + <paramref name="offsetB"/> 帧。
    ///
    /// 规则：只有一方覆盖就取那一方；两边都覆盖时，两边都有音级就按 <see cref="Listens"/> 加权平均
    /// L1 向量（电平同样加权平均 dB）；一边静音一边有音级时取有音级的一边 ——
    /// 同一首歌同一个位置，一次听到和声一次什么都没有，多半是那一次的对齐差了一两帧、或者暂停的边缘，
    /// 而不是歌本身在这里一会儿有声一会儿没声。两边都静音就是静音。
    ///
    /// <paramref name="offsetB"/> 由 <c>StructureEval.Consistency</c> 的互相关给出；两次收听的曲目位置
    /// 都来自 SMTC 外推，偏几帧是常态，不先对齐就平均会把两个和弦糊成一个。
    /// </summary>
    public static ChromaFeatures Merge(ChromaFeatures a, ChromaFeatures b, int offsetB = 0)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        var count = Math.Max(a.FrameCount, Math.Max(0, b.FrameCount + offsetB));
        var result = new ChromaFeatures(Math.Min(count, MaxFrames))
        {
            Listens = Math.Clamp(Math.Max(1, a.Listens) + Math.Max(1, b.Listens), 1, ushort.MaxValue),
        };

        var wa = Math.Max(1, a.Listens);
        var wb = Math.Max(1, b.Listens);
        Span<float> va = stackalloc float[Dims];
        Span<float> vb = stackalloc float[Dims];
        Span<byte> merged = stackalloc byte[Dims];

        for (var k = 0; k < result.FrameCount; k++)
        {
            var kb = k - offsetB;
            var hasA = a.IsCovered(k);
            var hasB = b.IsCovered(kb);
            if (!hasA && !hasB) continue;

            if (hasA && !hasB)
            {
                result.SetFrame(k, a.GetChroma(k), a.GetLoudness(k));
                continue;
            }

            if (!hasA)
            {
                result.SetFrame(k, b.GetChroma(kb), b.GetLoudness(kb));
                continue;
            }

            var toneA = ChromaMath.BytesToL1(a.GetChroma(k), va);
            var toneB = ChromaMath.BytesToL1(b.GetChroma(kb), vb);
            var loud = (byte)Math.Clamp(
                (int)Math.Round(((a.GetLoudness(k) * wa) + (b.GetLoudness(kb) * wb)) / (double)(wa + wb)), 0, 255);

            if (toneA && toneB)
            {
                for (var i = 0; i < Dims; i++) va[i] = ((va[i] * wa) + (vb[i] * wb)) / (wa + wb);
                ChromaMath.ToBytes(va, merged);
                result.SetFrame(k, merged, loud);
            }
            else if (toneA)
            {
                result.SetFrame(k, a.GetChroma(k), loud);
            }
            else if (toneB)
            {
                result.SetFrame(k, b.GetChroma(kb), loud);
            }
            else
            {
                merged.Clear();
                result.SetFrame(k, merged, loud);
            }
        }

        return result;
    }

    private static int BodyLength(int frames) => (frames * (Dims + 1)) + ((frames + 7) / 8);

    private static bool IsZero(ReadOnlySpan<byte> chroma)
    {
        foreach (var b in chroma)
        {
            if (b != 0) return false;
        }

        return true;
    }

    /// <summary>
    /// FNV-1a 32 位。不是防篡改（这份数据只在本机），是为了认出写到一半、磁盘出错那种"长度对但内容坏了"的行 ——
    /// 坏了的特征拿去比对，结论是一段莫名其妙的"副歌"，而且没人会想到去查它。
    /// </summary>
    private static uint Fnv1a(ReadOnlySpan<byte> data)
    {
        var hash = 2166136261u;
        foreach (var b in data)
        {
            hash ^= b;
            hash *= 16777619u;
        }

        return hash;
    }
}
