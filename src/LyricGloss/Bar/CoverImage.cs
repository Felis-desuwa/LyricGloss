using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Rendering;

namespace LyricGloss.Bar;

/// <summary>
/// 专辑封面：字节 → 可显示的位图 + 一套配色。
///
/// 解码只做一次。取色需要的是像素，显示需要的是 BitmapSource，两者共用同一次解码结果 ——
/// 分开解会在每次切歌时白白多解一张 1200×1200 的 JPEG（实测 Apple Music 就是这个尺寸）。
/// </summary>
public static class CoverImage
{
    /// <summary>
    /// 解码宽度。歌词条上最大显示 88px，256 留了三倍余量给高 DPI 与将来更大的版式，
    /// 又远小于原图的 1200 —— 按原尺寸解一张 1200² 的图，每次切歌都要多花几毫秒和几 MB。
    /// </summary>
    private const int DecodeWidth = 256;

    /// <summary>取色用的缩略边长。48×48 足够统计主色。</summary>
    private const int PaletteSide = 48;

    /// <summary>解不出来时返回 (null, 中性配色)，调用方照常显示占位图。</summary>
    public static (BitmapSource? Image, CoverColors Colors) Decode(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0) return (null, CoverColors.Neutral);

        try
        {
            using var stream = new MemoryStream(bytes, writable: false);

            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = stream;
            // OnLoad：流在 EndInit 之后就能释放，否则 BitmapImage 会一直攥着这个 MemoryStream。
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = DecodeWidth;
            image.EndInit();
            image.Freeze();

            return (image, ExtractPalette(image));
        }
        catch (Exception ex) when (IsDecodeFailure(ex))
        {
            Log.WriteDeduped("[歌词条]", $"封面解码失败：{ex.GetType().Name}");
            return (null, CoverColors.Neutral);
        }
    }

    private static CoverColors ExtractPalette(BitmapSource source)
    {
        var scale = PaletteSide / (double)Math.Max(1, source.PixelWidth);
        BitmapSource small = scale < 1
            ? new TransformedBitmap(source, new ScaleTransform(scale, scale))
            : source;

        // 统一成 BGRA32：原图可能是索引色、灰度、CMYK，直接 CopyPixels 会拿到解释不了的字节。
        var converted = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);

        var width = converted.PixelWidth;
        var height = converted.PixelHeight;
        if (width <= 0 || height <= 0) return CoverColors.Neutral;

        var stride = width * 4;
        var buffer = new byte[stride * height];
        converted.CopyPixels(buffer, stride, 0);

        return CoverPalette.Extract(buffer, width, height, stride);
    }

    private static bool IsDecodeFailure(Exception ex) =>
        ex is NotSupportedException
            or ArgumentException
            or FileFormatException
            or OverflowException
            or InvalidOperationException
            or IOException;
}
