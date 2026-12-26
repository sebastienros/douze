using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using Douze.Workflow;
using Meziantou.Framework.Fonts;
using Meziantou.Framework.Imaging;
using Meziantou.Framework.Imaging.Drawing;
using Meziantou.Framework.Imaging.Formats;
using Meziantou.Framework.Imaging.Metadata;
using Meziantou.Framework.Imaging.Typography;
using Meziantou.Framework.WebPlatform.Dom;
using Meziantou.Framework.WebPlatform.Imaging;
using ImagingImage = Meziantou.Framework.Imaging.Image;
using ImagingSize = Meziantou.Framework.Imaging.Size;
using ImagingFont = Meziantou.Framework.Imaging.Typography.Font;
using ImagingFontCollection = Meziantou.Framework.Imaging.Typography.FontCollection;

namespace Douze.Images;

/// <summary>
/// Fully managed image processor built on <c>Meziantou.Framework.Imaging</c> and
/// <c>Meziantou.Framework.WebPlatform.Imaging</c>: reads image sizes, encodes variants (WebP, AVIF, JXL, PNG, JPEG),
/// rasterizes SVG and HTML+CSS cards, and lays out text from in-memory or system fonts without any native library or
/// temporary files on disk. Thread safe: the engine runs units in parallel, so each image operation runs single-threaded
/// (<c>MaxDegreeOfParallelism = 1</c>), variants and rasters are memoized for the build, and a shared
/// <see cref="ImagingRenderingBackend"/> caches fonts and glyph coverages across threads.
/// </summary>
internal sealed class ImageProcessor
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

    private static readonly FontLoadOptions FontLoadOptions = new()
    {
        Configuration = SingleThreadedConfig,
    };

    private static readonly ScreenshotOptions SvgScreenshotOptions = new()
    {
        OmitBackground = true,
    };

    private static readonly PngEncoder DefaultPngEncoder = new()
    {
        MetadataHandling = MetadataHandling.Strip,
    };

    /// <summary>
    /// The most memory the memoized rasters of a build use (<see cref="Rasterize"/>): 256 MB, about 80 backgrounds of
    /// 1200 by 630.
    /// </summary>
    public const long RasterBudget = 256L * 1024 * 1024;

    private readonly ConcurrentDictionary<(Hash128 Source, ImageVariant Variant), Lazy<Task<ProcessedImage>>> _variants = new();
    private readonly ConcurrentDictionary<(Hash128 Svg, int Width, int Height), Lazy<Raster>> _rasters = new();
    private readonly ConcurrentDictionary<Hash128, Lazy<ImagingFontCollection>> _fonts = new();
    private readonly ImagingRenderingBackend _backend = new();
    private long _rasterBytes;

    private ImageProcessor()
    {
    }

    /// <summary>
    /// The version of <c>Meziantou.Framework.Imaging</c>, part of what the image steps' results depend on.
    /// </summary>
    public string Version { get; } = typeof(ImagingImage).Assembly.GetName().Version?.ToString(3) ?? "1.2.30";

    /// <summary>
    /// Creates the processor of a build.
    /// </summary>
    public static ImageProcessor Create(Action<string>? warn = null) => new();

    /// <summary>
    /// The size, format and alpha of an image. GIF and SVG are read without decoding (<see cref="ImageFormats.ReadSize"/>).
    /// </summary>
    /// <exception cref="DouzeException">The bytes are not an image Douze reads.</exception>
    public ImageInfo Probe(ReadOnlyMemory<byte> source)
    {
        var format = ImageFormats.Sniff(source.Span) ?? throw new DouzeException("not an image format douze reads (png, jpeg, webp, avif, jxl, gif, svg)");

        if (format.CopiedAsIs)
        {
            var (width, height) = ImageFormats.ReadSize(format, source.Span);
            return new ImageInfo(width, height, format.Name, HasAlpha: true);
        }

        return Run(() =>
        {
            var info = ImagingImage.Identify(source.Span, IdentifyOptions);
            var rotated = IsTransposed(info.Metadata.Orientation);
            var hasAlpha = info.MayHaveTransparency ?? false;

            return rotated
                ? new ImageInfo(info.Height, info.Width, format.Name, hasAlpha)
                : new ImageInfo(info.Width, info.Height, format.Name, hasAlpha);
        });
    }

    /// <summary>
    /// A variant of a source, memoized by source content and variant for the build and encoded on the thread pool: the
    /// pages that use one image (and the fallback copies of a page) encode it once, and a page that uses several
    /// encodes them in parallel when it starts them before awaiting them (<see cref="ImageBuilder.Prefetch"/>).
    /// </summary>
    /// <exception cref="DouzeException">The format cannot be encoded, or the source cannot be decoded or encoded.</exception>
    public Task<ProcessedImage> VariantAsync(ReadOnlyMemory<byte> source, ImageVariant variant)
    {
        var format = ImageFormats.Encodable(variant.Format) ?? throw new DouzeException($"cannot encode images as '{variant.Format}'; expected {ImageFormats.EncodableNames}");
        var key = (Hash128.Of(source.Span), variant);

        return _variants.GetOrAdd(
            key,
            static (key, state) => new Lazy<Task<ProcessedImage>>(() => Task.Run(() => Encode(state.Source, key.Variant, state.Format)), LazyThreadSafetyMode.ExecutionAndPublication),
            (Source: source, Format: format)).Value;
    }

    /// <summary>
    /// Encodes a variant: shrink on load (<c>TargetSize</c>), auto-orientation, alpha-aware Lanczos3 downscaling, never
    /// wider than the source, JPEG alpha flattened over white, metadata stripped. Not memoized: for a source processed
    /// once (the <c>images</c> step), whose variants would only stay in memory.
    /// </summary>
    /// <exception cref="DouzeException">The format cannot be encoded, or the source cannot be decoded or encoded.</exception>
    public ProcessedImage Encode(ReadOnlyMemory<byte> source, ImageVariant variant)
    {
        var format = ImageFormats.Encodable(variant.Format) ?? throw new DouzeException($"cannot encode images as '{variant.Format}'; expected {ImageFormats.EncodableNames}");
        return Encode(source, variant, format);
    }

    private static ProcessedImage Encode(ReadOnlyMemory<byte> source, ImageVariant variant, ImageFormat format)
    {
        return Run(() =>
        {
            var info = ImagingImage.Identify(source.Span, IdentifyOptions);
            var rotated = IsTransposed(info.Metadata.Orientation);
            var displayW = rotated ? info.Height : info.Width;
            var displayH = rotated ? info.Width : info.Height;

            var targetW = variant.Width is { } requested ? Math.Min(requested, displayW) : displayW;
            var targetH = targetW == displayW
                ? displayH
                : Math.Max(1, (int)Math.Round((double)displayH * targetW / displayW, MidpointRounding.AwayFromZero));

            ImagingSize? shrinkTarget = targetW < displayW
                ? (rotated ? new ImagingSize(targetH, targetW) : new ImagingSize(targetW, targetH))
                : null;

            var decodeOptions = new ImageDecodeOptions
            {
                Configuration = SingleThreadedConfig,
                FrameLimit = 1,
                CmykConversion = CmykConversionOptions.Default,
                TargetSize = shrinkTarget,
            };

            using var image = ImagingImage.Load(source.Span, decodeOptions);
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

            using var output = new MemoryStream();
            image.Frames[0].Save(output, CreateEncoder(format, variant.Quality));
            return new ProcessedImage(output.ToArray(), image.Width, image.Height);
        });
    }

    private static ImageEncoder CreateEncoder(ImageFormat format, int quality)
    {
        if (format == ImageFormats.Webp)
        {
            return new WebPEncoder
            {
                Compression = WebPCompression.Lossy,
                Quality = quality,
                AllowBitDepthReduction = true,
                MetadataHandling = MetadataHandling.Strip,
            };
        }

        if (format == ImageFormats.Avif)
        {
            return new AvifEncoder
            {
                Compression = AvifCompression.Lossy,
                Quality = quality,
                AllowBitDepthReduction = true,
                MetadataHandling = MetadataHandling.Strip,
            };
        }

        if (format == ImageFormats.Jxl)
        {
            return new JpegXlEncoder
            {
                Compression = JpegXlCompression.Lossy,
                Quality = quality,
                MetadataHandling = MetadataHandling.Strip,
            };
        }

        if (format == ImageFormats.Jpeg)
        {
            return new JpegEncoder
            {
                Quality = quality,
                BackgroundColor = new Rgba32(255, 255, 255),
                AllowBitDepthReduction = true,
                MetadataHandling = MetadataHandling.Strip,
            };
        }

        if (format == ImageFormats.Png)
        {
            return DefaultPngEncoder;
        }

        throw new DouzeException($"cannot encode images as '{format.Name}'; expected {ImageFormats.EncodableNames}");
    }

    /// <summary>
    /// Rasterizes an SVG at <paramref name="width"/> by <paramref name="height"/> (stretched when its aspect differs),
    /// as sRGB pixels with an alpha channel. Memoized by SVG and size for the build, within
    /// <see cref="RasterBudget"/>: the social images of pages with the same background SVG rasterize it once.
    /// </summary>
    public Raster Rasterize(string svg, int width, int height)
    {
        var key = (Hash128.OfText(svg), width, height);

        if (_rasters.TryGetValue(key, out var memoized))
        {
            return memoized.Value;
        }

        var size = (long)width * height * 4;

        if (Interlocked.Add(ref _rasterBytes, size) > RasterBudget)
        {
            Interlocked.Add(ref _rasterBytes, -size);
            return RasterizeOnce(svg, width, height);
        }

        var lazy = _rasters.GetOrAdd(key, static (key, state) => new Lazy<Raster>(() => state.Processor.RasterizeOnce(state.Svg, key.Width, key.Height), LazyThreadSafetyMode.ExecutionAndPublication), (Processor: this, Svg: svg));
        return lazy.Value;
    }

    private Raster RasterizeOnce(string svg, int width, int height)
    {
        return Run(() =>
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
            return ExtractRaster(image);
        });
    }

    /// <summary>
    /// Renders an HTML+CSS document directly into a PNG at <paramref name="width"/> by <paramref name="height"/> using
    /// <c>Meziantou.Framework.WebPlatform</c> and <c>Meziantou.Framework.WebPlatform.Imaging</c>. Subresources (local
    /// images, CSS stylesheets, <c>@font-face</c> web fonts) are loaded through <paramref name="loader"/>.
    /// </summary>
    public async ValueTask<ReadOnlyMemory<byte>> RenderHtmlAsPngAsync(string html, int width, int height, DocumentLoader? loader = null, string baseUrl = "https://douze.local/card.html", CancellationToken ct = default)
    {
        try
        {
            using var context = new BrowsingContext(new BrowsingContextOptions
            {
                Viewport = new ViewportOptions { Width = width, Height = height },
                RenderingBackend = _backend,
                DocumentLoader = loader,
            });

            context.Navigate(baseUrl, _ => new DocumentResource(html)
            {
                Headers = [new KeyValuePair<string, string>("Content-Type", "text/html; charset=utf-8")],
            });

            await context.EventLoop.RunUntilIdleAsync(ct);

            using var image = context.TakeScreenshot();
            using var output = new MemoryStream();
            image.Frames[0].Save(output, DefaultPngEncoder);
            return (ReadOnlyMemory<byte>)output.ToArray();
        }
        catch (ImageException e)
        {
            throw new DouzeException(e.Message);
        }
    }

    /// <summary>
    /// Renders an HTML+CSS document into an RGBA <see cref="Raster"/> at <paramref name="width"/> by
    /// <paramref name="height"/> so optional <c>with.text</c> blocks can be composited over it.
    /// </summary>
    public async ValueTask<Raster> RenderHtmlAsync(string html, int width, int height, DocumentLoader? loader = null, string baseUrl = "https://douze.local/card.html", CancellationToken ct = default)
    {
        try
        {
            using var context = new BrowsingContext(new BrowsingContextOptions
            {
                Viewport = new ViewportOptions { Width = width, Height = height },
                RenderingBackend = _backend,
                DocumentLoader = loader,
            });

            context.Navigate(baseUrl, _ => new DocumentResource(html)
            {
                Headers = [new KeyValuePair<string, string>("Content-Type", "text/html; charset=utf-8")],
            });

            await context.EventLoop.RunUntilIdleAsync(ct);

            using var image = context.TakeScreenshot();
            return ExtractRaster(image);
        }
        catch (ImageException e)
        {
            throw new DouzeException(e.Message);
        }
    }

    private static Raster ExtractRaster(Image<Rgba32> image)
    {
        var pixels = new byte[image.Width * image.Height * 4];

        image.Frames[0].ProcessPixelRows(pixels, static (accessor, dst) =>
        {
            var rowBytes = accessor.Width * 4;

            for (var y = 0; y < accessor.Height; y++)
            {
                MemoryMarshal.AsBytes(accessor.GetRowSpan(y)).CopyTo(dst.AsSpan(y * rowBytes, rowBytes));
            }
        });

        return new Raster(pixels, image.Width, image.Height, 72.0 / 25.4, 72.0 / 25.4);
    }

    private static void EnsureSvgFillsViewport(Element root, int width, int height)
    {
        var hasViewBox = root.HasAttribute("viewBox");
        var attrW = ParseSvgLength(root.GetAttribute("width"));
        var attrH = ParseSvgLength(root.GetAttribute("height"));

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

    private static double? ParseSvgLength(string? raw)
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

    /// <summary>
    /// Renders each text block with <c>Meziantou.Framework.Imaging</c>'s <see cref="TextLayout"/> and composites it over
    /// <paramref name="background"/>, encoded as a PNG.
    /// </summary>
    /// <exception cref="DouzeException">A color is invalid, or a font file cannot be loaded.</exception>
    public ReadOnlyMemory<byte> Compose(Raster background, IReadOnlyList<TextBlock> blocks)
    {
        var colors = blocks.Select(x => ParseColor(x.Color)).ToArray();

        return Run(() =>
        {
            using var canvasImage = new Image<Rgba32>(background.Width, background.Height, SingleThreadedConfig);
            canvasImage.Frames[0].ProcessPixelRows(background.Pixels, static (accessor, src) =>
            {
                var rowBytes = accessor.Width * 4;

                for (var y = 0; y < accessor.Height; y++)
                {
                    src.AsSpan(y * rowBytes, rowBytes).CopyTo(MemoryMarshal.AsBytes(accessor.GetRowSpan(y)));
                }
            });

            if (blocks.Count > 0)
            {
                var prepared = new List<(TextBlock Block, TextLayout Layout, Rgba32 Color)>(blocks.Count);

                for (var i = 0; i < blocks.Count; i++)
                {
                    var block = blocks[i];

                    if (string.IsNullOrWhiteSpace(block.Text) || block.Width <= 0 || block.Height <= 0)
                    {
                        continue;
                    }

                    var (family, weight, isItalic, size) = ParseFontSpec(block.Font);
                    var font = ResolveFont(block.FontBytes, family, weight, isItalic);

                    if (font == null)
                    {
                        continue;
                    }

                    var synthesis = FontSynthesis.None;

                    if (weight >= 600 && font.Weight < 600)
                    {
                        synthesis |= FontSynthesis.Bold;
                    }

                    if (isItalic && !font.IsItalic)
                    {
                        synthesis |= FontSynthesis.Oblique;
                    }

                    var style = new TextStyle(font, size)
                    {
                        Synthesis = synthesis,
                    };

                    var alignment = block.Align switch
                    {
                        "center" or "centre" => TextAlignment.Center,
                        "right" => TextAlignment.End,
                        _ => TextAlignment.Start,
                    };

                    var layout = TextLayout.Create(block.Text, style, new TextLayoutOptions
                    {
                        MaxWidth = block.Width,
                        Alignment = alignment,
                    });

                    var c = colors[i];
                    prepared.Add((block, layout, new Rgba32((byte)c.R, (byte)c.G, (byte)c.B, (byte)c.A)));
                }

                if (prepared.Count > 0)
                {
                    canvasImage.Draw(canvas =>
                    {
                        foreach (var (block, layout, color) in prepared)
                        {
                            var clip = new RectangleD(block.X, block.Y, block.Width, block.Height);
                            canvas.Clip(clip, (block, layout, color), static (c, state) => c.FillText(state.color, state.layout, new PointD(state.block.X, state.block.Y)));
                        }
                    });
                }
            }

            using var output = new MemoryStream();
            canvasImage.Frames[0].Save(output, DefaultPngEncoder);
            return (ReadOnlyMemory<byte>)output.ToArray();
        });
    }

    private ImagingFont? ResolveFont(ReadOnlyMemory<byte>? fontBytes, string family, int weight, bool isItalic)
    {
        if (fontBytes is { IsEmpty: false } bytes)
        {
            var hash = Hash128.Of(bytes.Span);
            var collection = _fonts.GetOrAdd(
                hash,
                static (_, data) => new Lazy<ImagingFontCollection>(() => ImagingFontCollection.Load(data.Span, FontLoadOptions), LazyThreadSafetyMode.ExecutionAndPublication),
                bytes).Value;

            if (collection.Count == 0)
            {
                return null;
            }

            // Pick the face closest to the requested weight and slant.
            var best = collection[0];
            var bestScore = int.MaxValue;

            for (var i = 0; i < collection.Count; i++)
            {
                var face = collection[i];
                var score = Math.Abs(face.Weight - weight) + (face.IsItalic == isItalic ? 0 : 500);

                if (score < bestScore)
                {
                    bestScore = score;
                    best = face;
                }
            }

            return ApplyVariableAxes(best, weight, isItalic);
        }

        // No explicit font file: look up by family (or generic fallback) in installed system fonts.
        ReadOnlySpan<string> candidates = family.ToLowerInvariant() switch
        {
            "" or "sans" or "sans-serif" => ["Arial", "DejaVu Sans", "Liberation Sans", "FreeSans", "Helvetica", "Noto Sans", "Segoe UI"],
            "serif" => ["Times New Roman", "DejaVu Serif", "Liberation Serif", "FreeSerif", "Georgia", "Noto Serif"],
            "mono" or "monospace" => ["Consolas", "DejaVu Sans Mono", "Liberation Mono", "FreeMono", "Courier New", "Menlo"],
            _ => [family],
        };

        foreach (var candidate in candidates)
        {
            if (ImagingFont.LoadInstalled(candidate, weight: weight, isItalic: isItalic, options: FontLoadOptions) is { } loaded)
            {
                return loaded;
            }
        }

        // Last resort: any installed font on the machine so text still renders when an explicit family is missing.
        foreach (var descriptor in SystemFontCollection.Default.Fonts)
        {
            try
            {
                return ApplyVariableAxes(ImagingFont.Load(descriptor, FontLoadOptions), weight, isItalic);
            }
            catch (ImageException)
            {
            }
        }

        return null;
    }

    private static ImagingFont ApplyVariableAxes(ImagingFont font, int weight, bool isItalic)
    {
        if (font.VariationAxes.Count == 0)
        {
            return font;
        }

        var settings = new List<FontVariationSetting>(2);

        foreach (var axis in font.VariationAxes)
        {
            if (axis.Tag == "wght")
            {
                settings.Add(new FontVariationSetting("wght", Math.Clamp(weight, axis.Minimum, axis.Maximum)));
            }
            else if (isItalic && axis.Tag == "ital")
            {
                settings.Add(new FontVariationSetting("ital", Math.Clamp(1.0, axis.Minimum, axis.Maximum)));
            }
            else if (isItalic && axis.Tag == "slnt")
            {
                settings.Add(new FontVariationSetting("slnt", Math.Clamp(-14.0, axis.Minimum, axis.Maximum)));
            }
        }

        return settings.Count > 0 ? font.WithVariations([.. settings]) : font;
    }

    /// <summary>
    /// Parses a font description such as <c>"sans bold 60"</c>, <c>"Inter SemiBold Italic 48"</c> or
    /// <c>"sans 30"</c>. Sizes are in pixels.
    /// </summary>
    internal static (string Family, int Weight, bool IsItalic, double Size) ParseFontSpec(string spec)
    {
        var tokens = spec.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var size = 32.0;
        var weight = 400;
        var isItalic = false;
        var end = tokens.Length;

        if (end > 0)
        {
            var last = tokens[end - 1];
            var numeric = last.EndsWith("px", StringComparison.OrdinalIgnoreCase) || last.EndsWith("pt", StringComparison.OrdinalIgnoreCase)
                ? last[..^2]
                : last;

            if (double.TryParse(numeric, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            {
                size = parsed;
                end--;
            }
        }

        var familyTokens = new List<string>(end);

        for (var i = 0; i < end; i++)
        {
            switch (tokens[i].ToLowerInvariant())
            {
                case "thin": weight = 100; break;
                case "extralight" or "ultralight": weight = 200; break;
                case "light": weight = 300; break;
                case "regular" or "normal": weight = 400; break;
                case "medium": weight = 500; break;
                case "semibold" or "demibold": weight = 600; break;
                case "bold": weight = 700; break;
                case "extrabold" or "ultrabold": weight = 800; break;
                case "black" or "heavy": weight = 900; break;
                case "italic" or "oblique": isItalic = true; break;
                default: familyTokens.Add(tokens[i]); break;
            }
        }

        var family = familyTokens.Count > 0 ? string.Join(' ', familyTokens) : "sans";
        return (family, weight, isItalic, size);
    }

    private static bool IsTransposed(ExifOrientation orientation) =>
        orientation is ExifOrientation.LeftTop or ExifOrientation.RightTop or ExifOrientation.RightBottom or ExifOrientation.LeftBottom;

    /// <summary>
    /// <c>#rgb</c>, <c>#rgba</c>, <c>#rrggbb</c> or <c>#rrggbbaa</c>.
    /// </summary>
    /// <exception cref="DouzeException">The color is not one of these.</exception>
    public static (double R, double G, double B, double A) ParseColor(string color)
    {
        var hex = color.Trim().TrimStart('#');

        if (hex.Length is 3 or 4)
        {
            hex = string.Concat(hex.Select(x => $"{x}{x}"));
        }

        if (hex.Length is not (6 or 8) || !uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
        {
            throw new DouzeException($"invalid color '{color}'; expected #rrggbb or #rrggbbaa");
        }

        if (hex.Length == 6)
        {
            value = (value << 8) | 0xFF;
        }

        return ((value >> 24) & 0xFF, (value >> 16) & 0xFF, (value >> 8) & 0xFF, value & 0xFF);
    }

    /// <summary>
    /// Runs an imaging operation, translating <see cref="ImageException"/> into <see cref="DouzeException"/>.
    /// </summary>
    private static T Run<T>(Func<T> operation)
    {
        try
        {
            return operation();
        }
        catch (ImageException e)
        {
            throw new DouzeException(e.Message);
        }
    }
}
