using System.Collections.Frozen;
using System.Net;
using System.Text;
using Douze.FileSystems;
using Douze.Images;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: pictures</c>. Rewrites the <c>&lt;img src&gt;</c> of HTML files whose source is in <c>images</c> (from
/// <c>image-map</c>) into the markup of the <c>image</c> tag: a <c>&lt;picture&gt;</c> of the variants with
/// <c>width</c> and <c>height</c>. A relative source starts from the page's source folder, one starting with <c>/</c>
/// from the content folder. The other attributes are kept (<c>alt</c>, <c>title</c>, <c>class</c>, <c>loading</c>...);
/// images that are not in <c>images</c>, and those already in a <c>&lt;picture&gt;</c>, are left as they are. A page
/// depends on the entries of <c>images</c> it used only.
/// </summary>
internal sealed class PicturesStep : Step, IMapStep
{
    private static readonly GlobSet HtmlFiles = GlobSet.Parse(["**/*.html"]);

    // Replaced by the markup, or written by it.
    private static readonly FrozenSet<string> Replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "src", "srcset", "width", "height", "alt", "class", "loading", "decoding", "sizes",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public PicturesStep(StepDefinition definition) : base(definition)
    {
        _ = new WithOptions(definition);
    }

    public override StepShape NativeShape => StepShape.Map;

    public override GlobSet DefaultMatch => HtmlFiles;

    /// <summary>
    /// The url rules, which decide the images of root relative sources, and the image defaults of the <c>markdown</c>
    /// section (<c>loading</c>).
    /// </summary>
    public override Hash128 CacheVersion => _renderOptions;

    private Hash128 _renderOptions;

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _renderOptions = context.MarkdownVersion(Name);
        return default;
    }

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        var html = await file.Content.ReadTextAsync(ct);

        if (!html.Contains("<img", StringComparison.OrdinalIgnoreCase))
        {
            return FileList.Of(file);
        }

        var build = context.Build;
        var lookedUp = false;
        Nodes.NodeObject? images = null;
        AccessRecorder? recorder = null;
        UrlRoot[]? roots = null;

        StringBuilder? builder = null;
        var position = 0;

        foreach (var tag in ImgScanner.Scan(html))
        {
            if (tag.InPicture
                || tag.Attribute("src") is not { } encoded
                || Decode(encoded) is not { } src
                || ImageSources.Resolve(src, file.Metadata.Directory, build.Site.ContentFolder) is null)
            {
                continue;
            }

            if (!lookedUp)
            {
                lookedUp = true;

                if (context.Scopes.TryResolveTracked(file.Metadata, ImageMapStep.Key, null, context.Dependencies, out var node, out recorder))
                {
                    images = node as Nodes.NodeObject;
                }
            }

            if (images == null)
            {
                break;
            }

            if (Find(src, file.Metadata.Directory, roots ??= [.. build.Urls.RootsFrom(file.Metadata.Directory)], build.Site.ContentFolder, images, recorder) is not { } set)
            {
                continue;
            }

            List<(string Name, string? EncodedValue)>? passthrough = null;

            for (var i = 0; i < tag.Attributes.Count; i++)
            {
                var attr = tag.Attributes[i];

                if (!Replaced.Contains(attr.Name))
                {
                    (passthrough ??= []).Add(attr);
                }
            }

            var options = new PictureOptions(
                tag.Attribute("alt") is { } alt ? Decode(alt) : null,
                tag.Attribute("sizes") is { } sizes ? Decode(sizes) : null,
                tag.Attribute("class") is { } cssClass ? Decode(cssClass) : null,
                tag.Attribute("loading") is { } loading ? Decode(loading) : build.Site.Markdown.Images.Loading ?? "lazy",
                tag.Attribute("decoding") is { } decoding ? Decode(decoding) : "async",
                passthrough is { Count: > 0 } ? passthrough : []);

            builder ??= new StringBuilder(html.Length);
            builder.Append(html, position, tag.Start - position);
            builder.Append(PictureMarkup.Write(set, null, options));
            position = tag.End;
        }

        if (builder == null)
        {
            return FileList.Of(file);
        }

        builder.Append(html, position, html.Length - position);
        return FileList.Of(file.With(Name, content: FileContent.FromText(builder.ToString())));
    }

    /// <summary>
    /// The image of a source: a relative one starts from the page's source folder; one that starts with <c>/</c> is a
    /// url, from the folder removed from the urls of the site (<see cref="SourceUrls.RootsFrom"/>), or a path of the
    /// content folder.
    /// </summary>
    private static ImageSet? Find(string src, FPath directory, UrlRoot[] roots, FPath contentFolder, Nodes.NodeObject images, AccessRecorder? recorder)
    {
        foreach (var root in roots)
        {
            if ((src.StartsWith('/') ? root.Strip(src) : src) is { } relative && ImageSources.Resolve(relative, directory, root.Folder) is { } path)
            {
                var url = ImageSources.Url(path, contentFolder);
                recorder?.Member(url).ReadWhole();

                if (ImageSet.FromNode(images[url]) is { } set)
                {
                    return set;
                }
            }

            if (!src.StartsWith('/'))
            {
                break;
            }
        }

        return null;
    }

    private static string Decode(string value) => value.Contains('&') ? WebUtility.HtmlDecode(value) : value;
}

/// <summary>
/// The <c>&lt;img&gt;</c> tags of HTML, with their attributes as written (values still encoded), found with a forward scan
/// that skips comments, <c>&lt;pre&gt;</c>, <c>&lt;code&gt;</c>, <c>&lt;script&gt;</c> and <c>&lt;style&gt;</c>, and tells
/// the ones in a <c>&lt;picture&gt;</c>.
/// </summary>
internal static class ImgScanner
{
    internal sealed record ImgTag(int Start, int End, bool InPicture, IReadOnlyList<(string Name, string? EncodedValue)> Attributes)
    {
        public string? Attribute(string name)
        {
            for (var i = 0; i < Attributes.Count; i++)
            {
                var attr = Attributes[i];

                if (string.Equals(attr.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return attr.EncodedValue;
                }
            }

            return null;
        }
    }

    public static List<ImgTag> Scan(string html)
    {
        var tags = new List<ImgTag>();
        var index = 0;
        var pictureDepth = 0;

        while ((index = html.IndexOf('<', index)) >= 0)
        {
            if (index + 1 >= html.Length)
            {
                break;
            }

            var first = html[index + 1];

            if (first == '!' && string.CompareOrdinal(html, index, "<!--", 0, 4) == 0)
            {
                var close = html.IndexOf("-->", index + 4, StringComparison.Ordinal);
                index = close < 0 ? html.Length : close + 3;
                continue;
            }

            if (first == '/')
            {
                if (pictureDepth > 0 && IsCloseTag(html, index, "picture"))
                {
                    pictureDepth--;
                }

                index++;
                continue;
            }

            var skippedClose = SkippedCloseTag(html, index, first);

            if (skippedClose != null)
            {
                var close = html.IndexOf(skippedClose, index + 1, StringComparison.OrdinalIgnoreCase);
                index = close < 0 ? html.Length : close + 2;
                continue;
            }

            if (first is 'p' or 'P' && IsTag(html, index, "picture"))
            {
                pictureDepth++;
                index += 8;
                continue;
            }

            if (first is 'i' or 'I' && IsTag(html, index, "img") && ReadTag(html, index, pictureDepth > 0) is { } tag)
            {
                tags.Add(tag);
                index = tag.End;
                continue;
            }

            index++;
        }

        return tags;
    }

    private static string? SkippedCloseTag(string html, int index, char first) => first switch
    {
        'p' or 'P' when IsTag(html, index, "pre") => "</pre",
        'c' or 'C' when IsTag(html, index, "code") => "</code",
        's' or 'S' when IsTag(html, index, "script") => "</script",
        's' or 'S' when IsTag(html, index, "style") => "</style",
        't' or 'T' when IsTag(html, index, "textarea") => "</textarea",
        _ => null,
    };

    private static bool IsTag(string html, int index, string name)
    {
        var end = index + 1 + name.Length;
        return end < html.Length
            && string.Compare(html, index + 1, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) == 0
            && (char.IsWhiteSpace(html[end]) || html[end] is '>' or '/');
    }

    private static bool IsCloseTag(string html, int index, string name)
    {
        var end = index + 2 + name.Length;
        return end < html.Length
            && string.Compare(html, index + 2, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) == 0
            && (char.IsWhiteSpace(html[end]) || html[end] == '>');
    }

    private static ImgTag? ReadTag(string html, int start, bool inPicture)
    {
        var attributes = new List<(string, string?)>();
        var i = start + 4;

        while (i < html.Length)
        {
            while (i < html.Length && char.IsWhiteSpace(html[i]))
            {
                i++;
            }

            if (i >= html.Length)
            {
                return null;
            }

            if (html[i] == '>')
            {
                return new ImgTag(start, i + 1, inPicture, attributes);
            }

            if (html[i] == '/' && i + 1 < html.Length && html[i + 1] == '>')
            {
                return new ImgTag(start, i + 2, inPicture, attributes);
            }

            var nameStart = i;

            while (i < html.Length && !char.IsWhiteSpace(html[i]) && html[i] is not ('=' or '>' or '/'))
            {
                i++;
            }

            if (i == nameStart)
            {
                // A stray '/'.
                i++;
                continue;
            }

            var name = html[nameStart..i];

            while (i < html.Length && char.IsWhiteSpace(html[i]))
            {
                i++;
            }

            if (i >= html.Length || html[i] != '=')
            {
                attributes.Add((name, null));
                continue;
            }

            i++;

            while (i < html.Length && char.IsWhiteSpace(html[i]))
            {
                i++;
            }

            if (i < html.Length && html[i] is '"' or '\'')
            {
                var quote = html[i];
                var close = html.IndexOf(quote, i + 1);

                if (close < 0)
                {
                    return null;
                }

                attributes.Add((name, html[(i + 1)..close]));
                i = close + 1;
            }
            else
            {
                var valueStart = i;

                while (i < html.Length && !char.IsWhiteSpace(html[i]) && html[i] != '>')
                {
                    i++;
                }

                attributes.Add((name, html[valueStart..i]));
            }
        }

        return null;
    }
}
