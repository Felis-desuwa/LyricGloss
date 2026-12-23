using LyricGloss.Core.Audio;

namespace LyricGloss.Tests;

/// <summary>
/// 合成音频与合成 chroma 的小工具。只有正弦、和弦与伪随机噪声 —— 这批测试里没有任何真实录音或歌词。
/// </summary>
internal static class ChromaSynth
{
    /// <summary>C 大三和弦（C4 E4 G4）。</summary>
    public static readonly int[] CMajor = [60, 64, 67];

    /// <summary>A 小三和弦（A3 C4 E4）。</summary>
    public static readonly int[] AMinor = [57, 60, 64];

    /// <summary>F 大三和弦（F3 A3 C4）。</summary>
    public static readonly int[] FMajor = [53, 57, 60];

    /// <summary>G 大三和弦（G3 B3 D4）。</summary>
    public static readonly int[] GMajor = [55, 59, 62];

    /// <summary>
    /// 往 <paramref name="buffer"/> 的 [start, start+length) 上叠一个带泛音的音：第 h 次谐波振幅 1/h，
    /// 高于 0.45 倍采样率的谐波不画（它们本来就不该存在）。两端各 10 ms 线性淡入淡出，免得接缝处的咔哒声
    /// 往全频带撒能量。振荡器用复数旋转递推，比逐点 sin 快一个量级。
    /// </summary>
    public static void AddNote(
        float[] buffer, int sampleRate, double midi, double amplitude, int start, int length,
        int harmonics = 6, double phase = 0)
    {
        var f0 = ChromaExtractor.MidiToHz(midi);
        var fade = Math.Max(1, sampleRate / 100);
        var end = Math.Min(buffer.Length, start + length);
        for (var h = 1; h <= harmonics; h++)
        {
            var hz = f0 * h;
            if (hz >= 0.45 * sampleRate) break;
            AddSine(buffer, sampleRate, hz, amplitude / h, start, end, fade, phase * h);
        }
    }

    /// <summary>叠一个纯正弦（无泛音）。</summary>
    public static void AddSine(float[] buffer, int sampleRate, double hz, double amplitude, int start, int end, int fade = 0, double phase = 0)
    {
        var w = 2 * Math.PI * hz / sampleRate;
        double cr = Math.Cos(w), sr = Math.Sin(w);
        double c = Math.Cos(phase), s = Math.Sin(phase);
        end = Math.Min(buffer.Length, end);
        for (var i = Math.Max(0, start); i < end; i++)
        {
            var env = 1.0;
            if (fade > 0)
            {
                var fromStart = i - start;
                var toEnd = end - 1 - i;
                env = Math.Min(1.0, Math.Min(fromStart, toEnd) / (double)fade);
            }

            buffer[i] += (float)(amplitude * env * s);
            (c, s) = ((c * cr) - (s * sr), (s * cr) + (c * sr));
            if ((i & 4095) == 0)
            {
                var norm = Math.Sqrt((c * c) + (s * s));
                c /= norm;
                s /= norm;
            }
        }
    }

    public static void AddChord(
        float[] buffer, int sampleRate, int[] notes, double amplitude, int start, int length,
        int transpose = 0, int harmonics = 6)
    {
        for (var i = 0; i < notes.Length; i++)
        {
            AddNote(buffer, sampleRate, notes[i] + transpose, amplitude, start, length, harmonics, phase: 0.7 * i);
        }
    }

    /// <summary>一段只有一个和弦的音频。</summary>
    public static float[] Chord(int sampleRate, double seconds, int[] notes, double amplitude = 0.15, int harmonics = 6)
    {
        var buffer = new float[(int)(sampleRate * seconds)];
        AddChord(buffer, sampleRate, notes, amplitude, 0, buffer.Length, harmonics: harmonics);
        return buffer;
    }

    /// <summary>叠均匀白噪声（按目标 RMS），种子固定。</summary>
    public static void AddWhiteNoise(float[] buffer, double rms, int seed)
    {
        var random = new Random(seed);
        var amp = rms * Math.Sqrt(3);     // 均匀分布 [-a, a] 的 RMS 是 a/√3
        for (var i = 0; i < buffer.Length; i++) buffer[i] += (float)(((random.NextDouble() * 2) - 1) * amp);
    }

    public static double Rms(ReadOnlySpan<float> x)
    {
        var sum = 0.0;
        foreach (var v in x) sum += v * v;
        return Math.Sqrt(sum / Math.Max(1, x.Length));
    }

    /// <summary>12 个音级按字节值从大到小的前 <paramref name="count"/> 个（平局按音级号）。</summary>
    public static int[] Top(in ChromaFrame frame, int count)
    {
        var values = new byte[12];
        for (var i = 0; i < 12; i++) values[i] = frame.Chroma[i];
        return Enumerable.Range(0, 12).OrderByDescending(i => values[i]).ThenBy(i => i).Take(count).Order().ToArray();
    }

    /// <summary>一组音的音级集合，排好序。</summary>
    public static int[] Classes(int[] notes, int transpose = 0) =>
        notes.Select(n => ((n + transpose) % 12 + 12) % 12).Distinct().Order().ToArray();

    /// <summary>两帧 L1 向量的余弦。</summary>
    public static double Cosine(in ChromaFrame a, in ChromaFrame b)
    {
        Span<float> x = stackalloc float[12];
        Span<float> y = stackalloc float[12];
        a.TryGetL1(x);
        b.TryGetL1(y);
        return ChromaMath.Cosine(x, y);
    }

    /// <summary>
    /// 合成一帧 chroma：和弦的三个音 1.0 / 0.8 / 0.9，根音的五度泛音 0.15，再叠 [0, noise) 的均匀噪声，
    /// 按 <paramref name="transpose"/> 整体移调。直接给出字节，绕开音频 —— 给融合的测试用，
    /// 那里要控制的是"哪几行和声相同"，不是 DSP。
    /// </summary>
    public static void SyntheticFrame(int[] chord, int transpose, double noise, Random random, Span<byte> destination)
    {
        Span<float> v = stackalloc float[12];
        var weights = new[] { 1.0f, 0.8f, 0.9f };
        for (var i = 0; i < chord.Length; i++)
        {
            v[(((chord[i] + transpose) % 12) + 12) % 12] += weights[i % weights.Length];
        }

        v[(((chord[0] + transpose + 7) % 12) + 12) % 12] += 0.15f;
        for (var i = 0; i < 12; i++) v[i] += (float)(random.NextDouble() * noise);
        ChromaMath.ToBytes(v, destination);
    }
}
