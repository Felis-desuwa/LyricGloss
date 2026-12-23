namespace LyricGloss.Core.Rendering;

/// <summary>
/// E1「流动封面」用的那张糊掉的小图：封面缩到很小，放大、模糊、提饱和，四周渐隐成透明。
///
/// **每首歌只算一次**，之后每帧只是把这张 128×128 的图放大、旋转、平移 —— 分层窗口上
/// 不能用会动的 <c>BlurEffect</c>（每帧的模糊代价都会算进 <c>UpdateLayeredWindow</c>）。
///
/// 做法逐步照设计画布的 canvas 代码：封面画成 24×24 → 以 152×152 画进 128×128 的画布
/// （四周各溢出 12px，边上就不会糊进黑边）→ <c>blur(7px) saturate(1.5)</c> → 径向遮罩
/// （中心 1、半径 0.55 处 0.85、边缘 0）。四周必须渐隐：不渐隐的话方块的边会在旋转时露出来
/// （离屏目检里看得一清二楚）。
/// </summary>
public static class CoverBlur
{
    /// <summary>输出边长。</summary>
    public const int Size = 128;

    /// <summary>缩略图边长（封面先压到这么小）。</summary>
    public const int SourceSide = 24;

    /// <summary>缩略图画进输出时的边长（比输出大一圈，四周溢出）。</summary>
    private const double DrawSide = 152;

    private const double BlurSigma = 7;
    private const double Saturation = 1.5;

    /// <summary>
    /// <paramref name="bgra"/> 是 BGRA32 的缩略图（任意边长，通常 24×24，视为不透明）。
    /// 返回 128×128 的**预乘** BGRA（WPF 的 <c>Pbgra32</c>）。输入不像样时返回空数组。
    /// </summary>
    public static byte[] Build(ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        if (width <= 0 || height <= 0 || stride < width * 4 || bgra.Length < stride * (height - 1) + (width * 4))
        {
            return [];
        }

        // 模糊要往外垫 3σ，否则边上会被「边界外当 0」拉暗（遮罩会把边缘压掉，但半径 0.55 以内要干净）。
        var pad = (int)Math.Ceiling(BlurSigma * 3);
        var side = Size + (2 * pad);
        var r = new float[side * side];
        var g = new float[side * side];
        var b = new float[side * side];

        // 输出坐标 (x, y) 对应缩略图上的哪一点：缩略图以 152 边长、左上角 (-12, -12) 画进 128 的画布。
        var offset = (DrawSide - Size) / 2;
        for (var y = 0; y < side; y++)
        {
            var sy = ((y - pad + 0.5 + offset) / DrawSide * height) - 0.5;
            for (var x = 0; x < side; x++)
            {
                var sx = ((x - pad + 0.5 + offset) / DrawSide * width) - 0.5;
                Sample(bgra, width, height, stride, sx, sy, out var cr, out var cg, out var cb);
                var i = (y * side) + x;
                r[i] = cr;
                g[i] = cg;
                b[i] = cb;
            }
        }

        TextGlowMath.GaussianApprox(r, side, side, BlurSigma);
        TextGlowMath.GaussianApprox(g, side, side, BlurSigma);
        TextGlowMath.GaussianApprox(b, side, side, BlurSigma);

        var output = new byte[Size * Size * 4];
        const double c = Size / 2.0;
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var i = ((y + pad) * side) + x + pad;
                Saturate(r[i], g[i], b[i], out var sr, out var sg, out var sb);

                var dx = (x + 0.5 - c) / c;
                var dy = (y + 0.5 - c) / c;
                var alpha = Mask(Math.Sqrt((dx * dx) + (dy * dy)));

                var o = ((y * Size) + x) * 4;
                output[o] = ToByte(sb * alpha);
                output[o + 1] = ToByte(sg * alpha);
                output[o + 2] = ToByte(sr * alpha);
                output[o + 3] = ToByte(alpha);
            }
        }

        return output;
    }

    /// <summary>径向遮罩：中心 1，半径 0.55 处 0.85，边缘 0；之间线性。</summary>
    public static double Mask(double d)
    {
        if (!(d >= 0)) return 0;
        if (d <= 0.55) return 1 - (0.15 * (d / 0.55));
        if (d >= 1) return 0;
        return 0.85 * (1 - ((d - 0.55) / 0.45));
    }

    /// <summary>双线性采样，越界按边缘像素延伸（缩略图四周溢出画布，本来就不会有空白）。</summary>
    private static void Sample(
        ReadOnlySpan<byte> bgra, int width, int height, int stride, double sx, double sy,
        out float r, out float g, out float b)
    {
        var x0 = (int)Math.Floor(sx);
        var y0 = (int)Math.Floor(sy);
        var fx = sx - x0;
        var fy = sy - y0;
        var xa = Math.Clamp(x0, 0, width - 1);
        var xb = Math.Clamp(x0 + 1, 0, width - 1);
        var ya = Math.Clamp(y0, 0, height - 1);
        var yb = Math.Clamp(y0 + 1, 0, height - 1);

        var i00 = (ya * stride) + (xa * 4);
        var i10 = (ya * stride) + (xb * 4);
        var i01 = (yb * stride) + (xa * 4);
        var i11 = (yb * stride) + (xb * 4);

        b = Bilinear(bgra[i00], bgra[i10], bgra[i01], bgra[i11], fx, fy);
        g = Bilinear(bgra[i00 + 1], bgra[i10 + 1], bgra[i01 + 1], bgra[i11 + 1], fx, fy);
        r = Bilinear(bgra[i00 + 2], bgra[i10 + 2], bgra[i01 + 2], bgra[i11 + 2], fx, fy);
    }

    private static float Bilinear(byte p00, byte p10, byte p01, byte p11, double fx, double fy)
    {
        var top = p00 + ((p10 - p00) * fx);
        var bottom = p01 + ((p11 - p01) * fx);
        return (float)((top + ((bottom - top) * fy)) / 255.0);
    }

    /// <summary>CSS <c>saturate()</c> 的那个矩阵（W3C Filter Effects），与画布上的观感对得上。</summary>
    private static void Saturate(float r, float g, float b, out double or, out double og, out double ob)
    {
        const double s = Saturation;
        or = ((0.213 + (0.787 * s)) * r) + ((0.715 - (0.715 * s)) * g) + ((0.072 - (0.072 * s)) * b);
        og = ((0.213 - (0.213 * s)) * r) + ((0.715 + (0.285 * s)) * g) + ((0.072 - (0.072 * s)) * b);
        ob = ((0.213 - (0.213 * s)) * r) + ((0.715 - (0.715 * s)) * g) + ((0.072 + (0.928 * s)) * b);

        // 提饱和会把某一通道推出 [0, 1]。必须在预乘之前夹住：预乘格式要求每个通道 ≤ alpha，
        // 超了的像素 WPF 合成时会发白发亮，而且只在透明的边缘上出现。
        or = Math.Clamp(or, 0, 1);
        og = Math.Clamp(og, 0, 1);
        ob = Math.Clamp(ob, 0, 1);
    }

    private static byte ToByte(double v) => (byte)Math.Clamp(Math.Round(v * 255), 0, 255);
}
