using System.Globalization;
using System.Runtime.InteropServices;
using Meziantou.Framework.Imaging;
using Meziantou.Framework.Imaging.Formats;
using Meziantou.Framework.Imaging.Metadata;
using Meziantou.Framework.WebPlatform.Dom;
using Meziantou.Framework.WebPlatform.Imaging;
using SkiaSharp;
using Svg.Skia;
using ImagingImage = Meziantou.Framework.Imaging.Image;

namespace Douze.ImageBench;

/// <summary>
/// One library's take on Douze's image operations: a variant from a source in memory to bytes in memory (Douze's
/// path), the same from a source file to an output file through streams, and an SVG rasterized to a PNG.
/// </summary>
internal interface IPipeline
{
    string Name { get; }

    (byte[] Bytes, int Width, int Height) EncodeBuffer(byte[] source, Variant variant);

    Encoded EncodeStream(string input, Variant variant, string folder, string name);

    byte[] RasterizeSvg(string svg, int width, int height);
}

internal static class Pipelines
{
    public static IPipeline Create(string name, int? effort = null) => name switch
    {
        "meziantou" => new MeziantouPipeline(effort),
        "skia" => new SkiaPipeline(),
        _ => throw new ArgumentException($"unknown library '{name}'"),
    };

    // Source files are read 16 KB at a time on the stream paths.
    public static FileStream OpenSource(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 16 * 1024);
}

/// <summary>
/// Meziantou.Framework.Imaging + Meziantou.Framework.WebPlatform.Imaging: fully managed, single-threaded per operation
/// (<c>MaxDegreeOfParallelism = 1</c>), <c>TargetSize</c> shrink-on-load, <c>AutoOrient()</c>, alpha-aware Lanczos3
/// resize, JPEG flattened on white, metadata stripped, and SVG rasterized via <c>BrowsingContext</c> with a shared
/// <c>ImagingRenderingBackend</c>.
/// </summary>
internal sealed class MeziantouPipeline : IPipeline
{
    private static readonly ImageConfiguration SingleThreadedConfig = new()
    {
        MaxDegreeOfParallelism = 1,
        DecodingStrictness = DecodingStrictness.Lenient,
    };

    private static readonly ImageIdentifyOptions IdentifyOptions = new()
    {
        Configuration = SingleThreadedConfig,
    };

    private static readonly ScreenshotOptions SvgScreenshotOptions = new()
    {
        OmitBackground = true,
    };

    private readonly int? _effort;
    private readonly ImagingRenderingBackend _backend = new();

    public MeziantouPipeline(int? effort = null)
    {
        _effort = effort;
    }

    public string Name => _effort is { } e ? $"meziantou(e={e})" : "meziantou";

    public (byte[] Bytes, int Width, int Height) EncodeBuffer(byte[] source, Variant variant)
    {
        var info = ImagingImage.Identify(source, IdentifyOptions);
        var (decodeOptions, targetW, targetH) = PlanDecode(info, variant.Width);

        using var image = ImagingImage.Load(source, decodeOptions);
        ProcessInPlace(image, targetW, targetH);

        using var output = new MemoryStream();
        image.Frames[0].Save(output, CreateEncoder(variant));
        return (output.ToArray(), image.Width, image.Height);
    }

    public Encoded EncodeStream(string input, Variant variant, string folder, string name)
    {
        using var file = Pipelines.OpenSource(input);
        var info = ImagingImage.Identify(file, IdentifyOptions);
        file.Position = 0;

        var (decodeOptions, targetW, targetH) = PlanDecode(info, variant.Width);
        using var image = ImagingImage.Load(file, decodeOptions);
        ProcessInPlace(image, targetW, targetH);

        using var target = new HashingFileStream(folder);
        image.Frames[0].Save(target, CreateEncoder(variant));
        var (path, length) = target.Complete(hash => Naming.FileName(name, image.Width, hash, variant.Format));
        return new Encoded(path, image.Width, image.Height, length);
    }

    public byte[] RasterizeSvg(string svg, int width, int height)
    {
        using var context = new BrowsingContext(new BrowsingContextOptions
        {
            Viewport = new ViewportOptions { Width = width, Height = height },
            RenderingBackend = _backend,
        });

        context.Navigate("https://douze.local/card.svg", _ => new DocumentResource(svg)
        {
            Headers = [new KeyValuePair<string, string>("Content-Type", "image/svg+xml")],
        });

        if (context.Document.DocumentElement is { } root)
        {
            EnsureSvgFillsViewport(root, width, height);
        }

        context.EventLoop.RunUntilIdleAsync().GetAwaiter().GetResult();

        using var image = context.TakeScreenshot(SvgScreenshotOptions);
        using var output = new MemoryStream();
        image.Frames[0].Save(output, new PngEncoder { Effort = _effort ?? 5, MetadataHandling = MetadataHandling.Strip });
        return output.ToArray();
    }

    private static void EnsureSvgFillsViewport(Element root, int width, int height)
    {
        var hasViewBox = root.HasAttribute("viewBox");
        var attrW = ParseLength(root.GetAttribute("width"));
        var attrH = ParseLength(root.GetAttribute("height"));

        if (!hasViewBox && attrW is > 0 && attrH is > 0 && (Math.Abs(attrW.Value - width) > 0.5 || Math.Abs(attrH.Value - height) > 0.5))
        {
            root.SetAttribute("viewBox", string.Create(CultureInfo.InvariantCulture, $"0 0 {attrW.Value} {attrH.Value}"));
        }

        root.SetAttribute("width", width.ToString(CultureInfo.InvariantCulture));
        root.SetAttribute("height", height.ToString(CultureInfo.InvariantCulture));

        if (!root.HasAttribute("preserveAspectRatio"))
        {
            root.SetAttribute("preserveAspectRatio", "none");
        }
    }

    private static double? ParseLength(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.EndsWith("px", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^2].Trim();
        }

        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static (ImageDecodeOptions DecodeOptions, int TargetWidth, int TargetHeight) PlanDecode(ImageInfo info, int requestedWidth)
    {
        var rotated = info.Metadata.Orientation is ExifOrientation.LeftTop or ExifOrientation.RightTop or ExifOrientation.RightBottom or ExifOrientation.LeftBottom;
        var displayW = rotated ? info.Height : info.Width;
        var displayH = rotated ? info.Width : info.Height;

        var targetW = Math.Min(requestedWidth, displayW);
        var targetH = Math.Max(1, (int)Math.Round((double)displayH * targetW / displayW, MidpointRounding.AwayFromZero));

        Size? shrinkTarget = targetW < displayW
            ? (rotated ? new Size(targetH, targetW) : new Size(targetW, targetH))
            : null;

        var decodeOptions = new ImageDecodeOptions
        {
            Configuration = SingleThreadedConfig,
            FrameLimit = 1,
            CmykConversion = CmykConversionOptions.Default,
            TargetSize = shrinkTarget,
        };

        return (decodeOptions, targetW, targetH);
    }

    private static void ProcessInPlace(ImagingImage image, int targetW, int targetH)
    {
        image.AutoOrient();

        if (image.Width != targetW || image.Height != targetH)
        {
            image.Resize(new ResizeOptions(targetW, targetH)
            {
                Mode = ResizeMode.Stretch,
                AllowUpscaling = false,
                Filter = ResamplingFilter.Lanczos3,
            });
        }
    }

    private ImageEncoder CreateEncoder(Variant variant) => variant.Format switch
    {
        "webp" => new WebPEncoder
        {
            Compression = WebPCompression.Lossy,
            Quality = variant.Quality,
            Effort = _effort ?? 5,
            AllowBitDepthReduction = true,
            MetadataHandling = MetadataHandling.Strip,
        },
        "jpeg" => new JpegEncoder
        {
            Quality = variant.Quality,
            BackgroundColor = new Rgba32(255, 255, 255),
            AllowBitDepthReduction = true,
            MetadataHandling = MetadataHandling.Strip,
        },
        "png" => new PngEncoder
        {
            Effort = _effort ?? 5,
            MetadataHandling = MetadataHandling.Strip,
        },
        "avif" => new AvifEncoder
        {
            Compression = AvifCompression.Lossy,
            Quality = variant.Quality,
            Effort = _effort ?? 5,
            AllowBitDepthReduction = true,
            MetadataHandling = MetadataHandling.Strip,
        },
        "jxl" => new JpegXlEncoder
        {
            Compression = JpegXlCompression.Lossy,
            Quality = variant.Quality,
            MetadataHandling = MetadataHandling.Strip,
        },
        _ => throw new ArgumentException($"unknown format '{variant.Format}'"),
    };
}

/// <summary>
/// SkiaSharp: <c>SKCodec</c> decodes at the closest smaller scale it supports (JPEG: 1/2, 1/4, 1/8; PNG: none), to sRGB;
/// the rest of the reduction is a draw with mipmaps (a reduction of 2 or more, which a cubic alone would alias) or a
/// Mitchell cubic; WebP and JPEG encoders at the same quality, without metadata (no color space on the output).
/// </summary>
internal sealed class SkiaPipeline : IPipeline
{
    public string Name => "skia";

    public (byte[] Bytes, int Width, int Height) EncodeBuffer(byte[] source, Variant variant)
    {
        // The source bytes as SKData without a copy, as Douze would hand its array over.
        var handle = GCHandle.Alloc(source, GCHandleType.Pinned);
        using var data = SKData.Create(handle.AddrOfPinnedObject(), source.Length, (_, _) => handle.Free());
        using var codec = SKCodec.Create(data) ?? throw new InvalidOperationException("not an image");
        using var bitmap = Resize(codec, variant);
        using var pixmap = bitmap.PeekPixels();
        using var encoded = new SKDynamicMemoryWStream();
        Encode(pixmap, encoded, variant);
        using var bytes = encoded.DetachAsData();
        return (bytes.ToArray(), bitmap.Width, bitmap.Height);
    }

    public Encoded EncodeStream(string input, Variant variant, string folder, string name)
    {
        using var file = Pipelines.OpenSource(input);
        using var codec = SKCodec.Create(file) ?? throw new InvalidOperationException("not an image");
        using var bitmap = Resize(codec, variant);
        using var pixmap = bitmap.PeekPixels();
        using var target = new HashingFileStream(folder);

        using (var stream = new SKManagedWStream(target))
        {
            Encode(pixmap, stream, variant);
        }

        var (path, length) = target.Complete(hash => Naming.FileName(name, bitmap.Width, hash, variant.Format));
        return new Encoded(path, bitmap.Width, bitmap.Height, length);
    }

    public byte[] RasterizeSvg(string svg, int width, int height)
    {
        using var document = new SKSvg();
        var picture = document.FromSvg(svg) ?? throw new InvalidOperationException("cannot read the SVG");
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(width / picture.CullRect.Width, height / picture.CullRect.Height);
        canvas.DrawPicture(picture);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static SKBitmap Resize(SKCodec codec, Variant variant)
    {
        var info = codec.Info;

        // Never wider than the source, the height from the aspect ratio.
        var width = Math.Min(variant.Width, info.Width);
        var height = Math.Max(1, (int)Math.Round((double)info.Height * width / info.Width));

        // Shrink on load: the smallest scale the codec decodes at (JPEG: n/8) that is not smaller than the target.
        var scaled = info.Size;

        for (var eighths = 1; eighths < 8; eighths++)
        {
            var candidate = codec.GetScaledDimensions(eighths / 8f);

            if (candidate.Width >= width && candidate.Height >= height)
            {
                scaled = candidate;
                break;
            }
        }

        var decodedInfo = new SKImageInfo(scaled.Width, scaled.Height, SKColorType.Rgba8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
        using var decoded = new SKBitmap(decodedInfo);
        var result = codec.GetPixels(decodedInfo, decoded.GetPixels());

        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            throw new InvalidOperationException($"cannot decode: {result}");
        }

        if (scaled.Width == width && scaled.Height == height && variant.Format != "jpeg")
        {
            return decoded.Copy();
        }

        var output = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));

        using (var canvas = new SKCanvas(output))
        using (var pixels = decoded.PeekPixels())
        using (var image = SKImage.FromPixels(pixels))
        {
            canvas.Clear(variant.Format == "jpeg" ? SKColors.White : SKColors.Transparent);
            var sampling = scaled.Width >= 2 * width
                ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)
                : new SKSamplingOptions(SKCubicResampler.Mitchell);
            canvas.DrawImage(image, new SKRect(0, 0, width, height), sampling);
        }

        return output;
    }

    private static void Encode(SKPixmap pixmap, SKWStream stream, Variant variant)
    {
        var encoded = variant.Format switch
        {
            "webp" => pixmap.Encode(stream, new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossy, variant.Quality)),
            "jpeg" => pixmap.Encode(stream, new SKJpegEncoderOptions(variant.Quality, SKJpegEncoderDownsample.Downsample420, SKJpegEncoderAlphaOption.Ignore)),
            "png" => pixmap.Encode(stream, SKPngEncoderOptions.Default),
            _ => throw new ArgumentException($"unknown format '{variant.Format}'"),
        };

        if (!encoded)
        {
            throw new InvalidOperationException($"cannot encode {variant.Format}");
        }
    }
}
