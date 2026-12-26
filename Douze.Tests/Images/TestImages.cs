using Douze.Images;
using Meziantou.Framework.Imaging;
using Meziantou.Framework.Imaging.Formats;
using ImagingImage = Meziantou.Framework.Imaging.Image;

namespace Douze.Tests.Images;

/// <summary>
/// Images made with <c>Meziantou.Framework.Imaging</c> for the image tests.
/// </summary>
internal static class TestImages
{
    /// <summary>
    /// Creates the fully managed image processor.
    /// </summary>
    public static ImageProcessor CreateProcessor() => ImageProcessor.Create();

    /// <summary>
    /// A plain image of one color, encoded in the requested format (<c>.png</c>, <c>.jpg</c>, <c>.webp</c>, <c>.avif</c>, <c>.jxl</c>).
    /// </summary>
    public static byte[] Solid(int width, int height, (int R, int G, int B) color, string format = ".png")
    {
        using var image = new Image<Rgb24>(width, height, new Rgb24((byte)color.R, (byte)color.G, (byte)color.B));
        using var output = new MemoryStream();
        ImageEncoder encoder = format.ToLowerInvariant() switch
        {
            ".png" => new PngEncoder(),
            ".jpg" or ".jpeg" => new JpegEncoder { Quality = 90 },
            ".webp" => new WebPEncoder { Compression = WebPCompression.Lossy, Quality = 80 },
            ".avif" => new AvifEncoder { Compression = AvifCompression.Lossy, Quality = 80 },
            ".jxl" => new JpegXlEncoder { Compression = JpegXlCompression.Lossy, Quality = 80 },
            _ => throw new ArgumentException($"unsupported test format '{format}'"),
        };

        image.Save(output, encoder);
        return output.ToArray();
    }

    /// <summary>
    /// The size, format name (<c>png</c>, <c>jpeg</c>, <c>webp</c>, <c>avif</c>, <c>jxl</c>) and channel count of encoded image bytes.
    /// </summary>
    public static (int Width, int Height, string Format, int Channels) Describe(ReadOnlyMemory<byte> bytes)
    {
        var info = ImagingImage.Identify(bytes.Span);
        var format = info.Format switch
        {
            Meziantou.Framework.Imaging.ImageFormat.Png => "png",
            Meziantou.Framework.Imaging.ImageFormat.Jpeg => "jpeg",
            Meziantou.Framework.Imaging.ImageFormat.WebP => "webp",
            Meziantou.Framework.Imaging.ImageFormat.Avif => "avif",
            Meziantou.Framework.Imaging.ImageFormat.JpegXl => "jxl",
            _ => info.Format.ToString().ToLowerInvariant(),
        };

        var channels = info.PixelFormat switch
        {
            PixelFormat.Gray8 or PixelFormat.Gray16 or PixelFormat.A8 => 1,
            PixelFormat.La16 or PixelFormat.La32 => 2,
            PixelFormat.Rgb24 or PixelFormat.Rgb48 => 3,
            _ => 4,
        };

        return (info.Width, info.Height, format, channels);
    }

    /// <summary>
    /// The RGBA pixel of encoded image bytes at <paramref name="x"/>, <paramref name="y"/>.
    /// </summary>
    public static byte[] Pixel(ReadOnlyMemory<byte> bytes, int x, int y)
    {
        using var image = ImagingImage.Load<Rgba32>(bytes.Span);
        var p = image.Frames[0][x, y];
        return [p.R, p.G, p.B, p.A];
    }

    /// <summary>
    /// Inspects a rectangular region of encoded image bytes and returns the min/max of each channel.
    /// </summary>
    public static (byte MinR, byte MaxR, byte MinG, byte MaxG, byte MinB, byte MaxB) RegionStats(ReadOnlyMemory<byte> bytes, int x, int y, int width, int height)
    {
        using var image = ImagingImage.Load<Rgba32>(bytes.Span);
        byte minR = 255, maxR = 0, minG = 255, maxG = 0, minB = 255, maxB = 0;
        var frame = image.Frames[0];

        for (var row = y; row < y + height && row < image.Height; row++)
        {
            for (var col = x; col < x + width && col < image.Width; col++)
            {
                var p = frame[col, row];
                if (p.R < minR) minR = p.R;
                if (p.R > maxR) maxR = p.R;
                if (p.G < minG) minG = p.G;
                if (p.G > maxG) maxG = p.G;
                if (p.B < minB) minB = p.B;
                if (p.B > maxB) maxB = p.B;
            }
        }

        return (minR, maxR, minG, maxG, minB, maxB);
    }

    /// <summary>
    /// A font file of the system for the text tests, or null.
    /// </summary>
    public static string? FontFile()
    {
        string[] candidates =
        [
            "/System/Library/Fonts/Supplemental/Arial.ttf",
            "/Library/Fonts/Arial.ttf",
            "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
            "/usr/share/fonts/dejavu/DejaVuSans.ttf",
            @"C:\Windows\Fonts\arial.ttf",
        ];

        return candidates.FirstOrDefault(File.Exists);
    }
}
