using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LyricGloss.Bar;

/// <summary>
/// 给一个元素**当前的样子**当场拍一张照（它自己的 <c>ActualWidth × ActualHeight</c>，设备像素）。
/// 粒子消散（拍旧的一句）与副歌辉光（拍原文 / 译文取字形）共用这一份。
/// </summary>
/// <param name="Bitmap">冻结的位图，DPI 与拍照时一致。</param>
/// <param name="Pixels">同一张图的像素，逐行、每像素 4 字节 BGRA，预乘 alpha。</param>
internal sealed record ElementSnapshot(BitmapSource Bitmap, byte[] Pixels, int PixelWidth, int PixelHeight)
{
    /// <summary>防一手异常尺寸：拍一张几千万像素的图只为了一个效果不值得。</summary>
    private const long MaxPixels = 8_000_000;

    /// <summary>
    /// 拍照。尺寸不足 1 DIP、或者大得离谱时返回 null。
    ///
    /// **不能用 VisualBrush 把它画到原点上再拍** —— 那是粒子消散第一版的写法，实测拍出来是一张
    /// 空白（墨迹像素 0）：VisualBrush 的内容要等下一轮渲染才会生效，当场拍什么都没有，
    /// 于是效果永远不启动，而且一声不吭。
    ///
    /// 直接渲染元素本身才靠得住。代价是 <see cref="RenderTargetBitmap.Render"/> 会带上它在父元素里的偏移，
    /// 所以位图开大到能装下那段偏移，渲完再按偏移裁出来。它**不带祖先的裁剪**（只带元素自己的），
    /// 需要的话由调用方自己挡。
    /// </summary>
    /// <param name="dpi">像素 / DIP 比例。非有限或 ≤ 0 时当 1。</param>
    public static ElementSnapshot? Capture(FrameworkElement source, double dpi)
    {
        var width = source.ActualWidth;
        var height = source.ActualHeight;
        if (width < 1 || height < 1) return null;

        if (!(dpi > 0) || !double.IsFinite(dpi)) dpi = 1;

        var offset = VisualTreeHelper.GetOffset(source);
        var offsetX = Math.Max(0, offset.X);
        var offsetY = Math.Max(0, offset.Y);

        var fullWidth = (int)Math.Ceiling((offsetX + width) * dpi);
        var fullHeight = (int)Math.Ceiling((offsetY + height) * dpi);

        if ((long)fullWidth * fullHeight > MaxPixels) return null;

        var full = new RenderTargetBitmap(fullWidth, fullHeight, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
        full.Render(source);

        var cropX = Math.Min((int)Math.Round(offsetX * dpi), fullWidth - 1);
        var cropY = Math.Min((int)Math.Round(offsetY * dpi), fullHeight - 1);
        var pixelWidth = Math.Min((int)Math.Ceiling(width * dpi), fullWidth - cropX);
        var pixelHeight = Math.Min((int)Math.Ceiling(height * dpi), fullHeight - cropY);
        if (pixelWidth < 1 || pixelHeight < 1) return null;

        var bitmap = new CroppedBitmap(full, new Int32Rect(cropX, cropY, pixelWidth, pixelHeight));
        bitmap.Freeze();

        var pixels = new byte[pixelWidth * pixelHeight * 4];
        bitmap.CopyPixels(pixels, pixelWidth * 4, 0);

        return new ElementSnapshot(bitmap, pixels, pixelWidth, pixelHeight);
    }
}
