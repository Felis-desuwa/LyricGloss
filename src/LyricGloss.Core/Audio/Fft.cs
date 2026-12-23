namespace LyricGloss.Core.Audio;

/// <summary>
/// 迭代式 radix-2 Cooley-Tukey FFT。
///
/// 自己写而不是拉一个包：这里只需要"实数样本 → 幅度谱"这一件事，
/// 而多一个依赖就多一份要跟着 .NET 升级的东西。算法本身几十行，且完全可测。
/// </summary>
public static class Fft
{
    /// <summary>
    /// 原地变换。<paramref name="real"/> 与 <paramref name="imag"/> 必须等长，
    /// 且长度是 2 的幂。
    /// </summary>
    public static void Transform(double[] real, double[] imag)
    {
        ArgumentNullException.ThrowIfNull(real);
        ArgumentNullException.ThrowIfNull(imag);

        var n = real.Length;
        if (n != imag.Length) throw new ArgumentException("实部与虚部长度必须相同");
        if (n <= 1) return;
        if ((n & (n - 1)) != 0) throw new ArgumentException("长度必须是 2 的幂", nameof(real));

        // 位反转置换。
        for (int i = 1, j = 0; i < n; i++)
        {
            var bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
            {
                j ^= bit;
            }

            j ^= bit;

            if (i >= j) continue;

            (real[i], real[j]) = (real[j], real[i]);
            (imag[i], imag[j]) = (imag[j], imag[i]);
        }

        for (var len = 2; len <= n; len <<= 1)
        {
            var angle = -2 * Math.PI / len;
            var wReal = Math.Cos(angle);
            var wImag = Math.Sin(angle);

            for (var i = 0; i < n; i += len)
            {
                double curReal = 1, curImag = 0;

                for (var k = 0; k < len / 2; k++)
                {
                    var uReal = real[i + k];
                    var uImag = imag[i + k];

                    var vReal = (real[i + k + (len / 2)] * curReal) - (imag[i + k + (len / 2)] * curImag);
                    var vImag = (real[i + k + (len / 2)] * curImag) + (imag[i + k + (len / 2)] * curReal);

                    real[i + k] = uReal + vReal;
                    imag[i + k] = uImag + vImag;
                    real[i + k + (len / 2)] = uReal - vReal;
                    imag[i + k + (len / 2)] = uImag - vImag;

                    var nextReal = (curReal * wReal) - (curImag * wImag);
                    curImag = (curReal * wImag) + (curImag * wReal);
                    curReal = nextReal;
                }
            }
        }
    }

    /// <summary>
    /// 汉宁窗。不加窗直接变换会有严重的频谱泄漏 ——
    /// 一个纯音会在整条谱上抹开，柱子看起来就永远是一片平的。
    /// </summary>
    public static double[] HannWindow(int size)
    {
        var window = new double[size];
        for (var i = 0; i < size; i++)
        {
            window[i] = 0.5 * (1 - Math.Cos(2 * Math.PI * i / (size - 1)));
        }

        return window;
    }
}
