using System.Text;
using Douze.Images;
using Meziantou.Framework.Imaging;
using Meziantou.Framework.Imaging.Formats;
using Meziantou.Framework.Imaging.Metadata;
using Xunit;
using ImagingImage = Meziantou.Framework.Imaging.Image;

namespace Douze.Tests.Images;

public class ImageProcessorTests
{
    [Fact]
    public void VariantHasTheRequestedWidthAndFormat()
    {
        var images = TestImages.CreateProcessor();
        var source = TestImages.Solid(1600, 900, (10, 20, 30));

        var webp = images.Encode(source, new ImageVariant(400, "webp", 80));
        var avif = images.Encode(source, new ImageVariant(400, "avif", 60));
        var jxl = images.Encode(source, new ImageVariant(400, "jxl", 80));
        var jpeg = images.Encode(source, new ImageVariant(null, "jpg", 80));

        Assert.Equal((400, 225), (webp.Width, webp.Height));
        Assert.Equal((400, 225, "webp", 3), TestImages.Describe(webp.Bytes));
        Assert.Equal(ImageFormats.Avif, ImageFormats.Sniff(avif.Bytes.Span));
        Assert.Equal((400, 225, "avif", 3), TestImages.Describe(avif.Bytes));
        Assert.Equal(ImageFormats.Jxl, ImageFormats.Sniff(jxl.Bytes.Span));
        Assert.Equal((400, 225, "jxl", 3), TestImages.Describe(jxl.Bytes));
        Assert.Equal((1600, 900, "jpeg", 3), TestImages.Describe(jpeg.Bytes));
    }

    [Fact]
    public void VariantIsNeverWiderThanTheSource()
    {
        var images = TestImages.CreateProcessor();

        var variant = images.Encode(TestImages.Solid(300, 100, (0, 0, 0)), new ImageVariant(1200, "png", 0));

        Assert.Equal((300, 100), (variant.Width, variant.Height));
    }

    [Fact]
    public void VariantStripsMetadata()
    {
        var ct = TestContext.Current.CancellationToken;
        var images = TestImages.CreateProcessor();

        using var plain = ImagingImage.Load(TestImages.Solid(400, 300, (90, 90, 90), ".jpg"), cancellationToken: ct);
        plain.Metadata.XmpProfile = new XmpProfile(new MetadataBlob(Encoding.UTF8.GetBytes("<x:xmpmeta>" + new string('x', 2000) + "</x:xmpmeta>")));
        using var taggedStream = new MemoryStream();
        plain.Save(taggedStream, new JpegEncoder { Quality = 90 });
        var source = taggedStream.ToArray();

        var variant = images.Encode(source, new ImageVariant(200, "webp", 80));

        using var kept = ImagingImage.Load(source, cancellationToken: ct);
        kept.Resize(new ResizeOptions(200, 150) { Mode = ResizeMode.Stretch, Filter = ResamplingFilter.Lanczos3 }, ct);
        using var keepAllStream = new MemoryStream();
        kept.Save(keepAllStream, new WebPEncoder { Compression = WebPCompression.Lossy, Quality = 80, MetadataHandling = MetadataHandling.DiscardUnsupported });
        var keepAll = keepAllStream.ToArray();

        var decoded = ImagingImage.Identify(variant.Bytes.Span, new ImageIdentifyOptions { Mode = ImageIdentifyMode.FullScan });
        Assert.Null(decoded.Metadata.XmpProfile);
        Assert.True(variant.Bytes.Length < keepAll.Length, $"{variant.Bytes.Length} >= {keepAll.Length}");
    }

    [Fact]
    public async Task VariantsAreMemoizedForTheBuild()
    {
        var images = TestImages.CreateProcessor();
        var source = TestImages.Solid(200, 100, (0, 0, 0));

        var first = images.VariantAsync(source, new ImageVariant(50, "webp", 80));
        var second = images.VariantAsync(source.ToArray(), new ImageVariant(50, "webp", 80));

        Assert.Same(first, second);
        Assert.NotSame(first, images.VariantAsync(source, new ImageVariant(50, "webp", 70)));
        Assert.Same(await first, await second);
    }

    [Fact]
    public void ProbeAppliesTheOrientation()
    {
        var ct = TestContext.Current.CancellationToken;
        var images = TestImages.CreateProcessor();

        using var plain = ImagingImage.Load(TestImages.Solid(600, 400, (0, 0, 0), ".jpg"), cancellationToken: ct);
        plain.Metadata.Orientation = ExifOrientation.RightTop; // EXIF 6 (90 deg CW)
        using var ms = new MemoryStream();
        plain.Save(ms, new JpegEncoder { Quality = 90 });
        var source = ms.ToArray();

        Assert.Equal(new Douze.Images.ImageInfo(400, 600, "jpeg", false), images.Probe(source));
        Assert.Equal((200, 300), Size(images.Encode(source, new ImageVariant(200, "png", 0))));

        static (int, int) Size(ProcessedImage image) => (image.Width, image.Height);
    }

    [Fact]
    public void InvalidImage()
    {
        var images = TestImages.CreateProcessor();

        var error = Assert.Throws<DouzeException>(() => images.Probe("not an image"u8.ToArray()));

        Assert.Equal("not an image format douze reads (png, jpeg, webp, avif, jxl, gif, svg)", error.Message);
    }

    [Fact]
    public void RasterizeAndCompose()
    {
        var images = TestImages.CreateProcessor();
        var svg = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"120\" height=\"63\"><rect width=\"120\" height=\"63\" fill=\"#204080\"/></svg>";

        var background = images.Rasterize(svg, 1200, 630);
        Assert.Equal((1200, 630, 1200 * 630 * 4), (background.Width, background.Height, background.Pixels.Length));
        Assert.Equal([32, 64, 128, 255], background.Pixels.AsSpan((300 * 1200 + 600) * 4, 4).ToArray());
        Assert.Same(background, images.Rasterize(svg, 1200, 630));

        ReadOnlyMemory<byte>? fontBytes = TestImages.FontFile() is { } fontPath ? File.ReadAllBytes(fontPath) : null;
        var blocks = new List<TextBlock>
        {
            new("Title & more", "sans bold 60", fontBytes, 80, 100, 1040, 200, "#ffffff", "left"),
            new("Centered", "sans 30", fontBytes, 0, 500, 1200, 100, "#ff0000", "center"),
        };

        var png = images.Compose(background, blocks);

        Assert.Equal((1200, 630, "png", 4), TestImages.Describe(png));

        // Outside the text, the background; inside the boxes, some text pixels.
        Assert.Equal([32, 64, 128, 255], TestImages.Pixel(png, 10, 10));

        if (fontBytes == null)
        {
            return;
        }

        var title = TestImages.RegionStats(png, 80, 100, 1040, 200);
        var centered = TestImages.RegionStats(png, 0, 500, 1200, 100);
        Assert.True(title.MaxR > 200, "no white text in the title box");
        Assert.True(centered.MaxR > 200 && centered.MinG < 64, "no red text in the second box");
    }

    [Fact]
    public void ComposeLoadsWoff2FromMemoryWithoutTempFiles()
    {
        var images = TestImages.CreateProcessor();
        var woff2Path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Douze", "Markdown", "Math", "stix-two-math.woff2");

        if (!File.Exists(woff2Path))
        {
            return;
        }

        var fontBytes = File.ReadAllBytes(woff2Path);
        var svg = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"400\" height=\"120\"><rect width=\"400\" height=\"120\" fill=\"#102030\"/></svg>";
        var background = images.Rasterize(svg, 400, 120);

        var png = images.Compose(background, [new TextBlock("Hello WOFF2", "sans 40", fontBytes, 20, 20, 360, 80, "#ffffff", "left")]);

        Assert.Equal((400, 120, "png", 4), TestImages.Describe(png));
        var stats = TestImages.RegionStats(png, 20, 20, 360, 80);
        Assert.True(stats.MaxR > 200, "no white text rendered from WOFF2");
    }

    [Fact]
    public void ColorsAreValidated()
    {
        Assert.Equal((255, 0, 0, 255), ImageProcessor.ParseColor("#f00"));
        Assert.Equal((200, 200, 208, 128), ImageProcessor.ParseColor("#c8c8d080"));
        Assert.Equal("invalid color 'red'; expected #rrggbb or #rrggbbaa", Assert.Throws<DouzeException>(() => ImageProcessor.ParseColor("red")).Message);
    }

    [Fact]
    public void FontSpecsAreParsed()
    {
        Assert.Equal(("sans", 700, false, 60.0), ImageProcessor.ParseFontSpec("sans bold 60"));
        Assert.Equal(("Inter", 600, true, 48.0), ImageProcessor.ParseFontSpec("Inter SemiBold Italic 48px"));
        Assert.Equal(("DejaVu Sans", 400, false, 30.0), ImageProcessor.ParseFontSpec("DejaVu Sans 30"));
        Assert.Equal(("serif", 400, false, 32.0), ImageProcessor.ParseFontSpec("serif"));
    }
}
