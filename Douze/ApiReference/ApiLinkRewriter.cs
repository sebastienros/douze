using Douze.FileSystems;
using Douze.Workflow;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Douze.ApiReference;

/// <summary>
/// The page whose <c>api:</c> links are resolved, with the scopes of the step that renders it.
/// </summary>
internal sealed record ApiLinkContext(Metadata Metadata, ScopeSet Scopes, DependencyTracker? Dependencies);

/// <summary>
/// Gives the links of a Markdown document to an item of the API reference (<c>[text](api:Contoso.Widget)</c>,
/// <c>[](api:Contoso.Widget)</c>, <c>&lt;api:Contoso.Widget&gt;</c>) their url, and the short name of the item as text
/// when they have none.
/// </summary>
internal static class ApiLinkRewriter
{
    /// <exception cref="ApiLinkException">Links name something that is not in the reference.</exception>
    public static void Rewrite(MarkdownDocument document, ApiLinkContext context)
    {
        List<ApiLinkError>? errors = null;

        (string Url, string Text)? Resolve(string url, MarkdownObject link)
        {
            var resolved = ApiLinks.Resolve(url[ApiLinks.Scheme.Length..], context.Metadata, context.Scopes, context.Dependencies, out var error);

            if (resolved == null)
            {
                (errors ??= []).Add(new ApiLinkError(url, link.Line + 1, error));
            }

            return resolved;
        }

        // The autolinks are replaced: listed first.
        foreach (var link in document.Descendants<AutolinkInline>().Where(x => IsApi(x.Url)).ToList())
        {
            if (Resolve(link.Url, link) is { } target)
            {
                var replacement = new LinkInline(target.Url, "") { IsClosed = true, Line = link.Line, Column = link.Column, Span = link.Span };
                replacement.AppendChild(new CodeInline(target.Text));
                link.ReplaceBy(replacement);
            }
        }

        foreach (var link in document.Descendants<LinkInline>())
        {
            if (link.IsImage || !IsApi(link.Url) || Resolve(link.Url!, link) is not { } target)
            {
                continue;
            }

            link.Url = target.Url;

            if (link.FirstChild == null)
            {
                link.AppendChild(new CodeInline(target.Text));
            }
        }

        if (errors != null)
        {
            throw new ApiLinkException(errors);
        }
    }

    private static bool IsApi(string? url) => url != null && url.StartsWith(ApiLinks.Scheme, StringComparison.Ordinal);
}

/// <param name="Url">The url as the link has it.</param>
/// <param name="Line">The line of the link in the Markdown that was rendered.</param>
/// <param name="Message">What is wrong.</param>
internal sealed record ApiLinkError(string Url, int Line, string Message);

/// <summary>
/// The <c>api:</c> links of a Markdown document that have no target.
/// </summary>
internal sealed class ApiLinkException(IReadOnlyList<ApiLinkError> errors) : Exception(string.Join("; ", errors.Select(x => x.Message)))
{
    /// <summary>
    /// The errors at their positions in the source file of the page. What is rendered does not have its lines (its
    /// front matter is gone, Liquid ran): the link is looked for in the file, the closest to where it should be.
    /// </summary>
    /// <param name="source">The source files.</param>
    /// <param name="path">The source file of the page, or null.</param>
    /// <param name="markdown">What was rendered.</param>
    /// <param name="ct">Cancels the read of the file.</param>
    public async ValueTask<Exception> LocateAsync(IFileSystem source, FPath? path, string markdown, CancellationToken ct)
    {
        if (path is not { } file || !(await source.GetFileEntryAsync(file)).Exists)
        {
            return new DouzeException(Message);
        }

        string text;

        await using (var stream = await source.OpenFileAsync(file))
        using (var reader = new StreamReader(stream))
        {
            text = await reader.ReadToEndAsync(ct);
        }

        var lines = text.Split('\n');
        var offset = lines.Length - (markdown.AsSpan().Count('\n') + 1);
        var located = errors.Select(x => (Error: x, Position: Find(lines, x.Url, x.Line - 1 + offset))).ToList();
        var (first, position) = located[0];

        var rest = string.Concat(located.Skip(1).Select(x => $"\n  {file}{(x.Position is { } p ? $"({p.Line},{p.Column})" : "")}: {x.Error.Message}"));

        return position is { } at
            ? new SourceException(file, at.Line, at.Column, first.Message + rest)
            : new DouzeException($"{first.Message} (the link is not in '{file}' itself: an include, a shortcode or a template writes it){rest}");
    }

    private static (int Line, int Column)? Find(string[] lines, string url, int expected)
    {
        (int Line, int Column)? found = null;

        for (var i = 0; i < lines.Length; i++)
        {
            var column = lines[i].IndexOf(url, StringComparison.Ordinal);

            if (column >= 0 && (found is not { } best || Math.Abs(i - expected) < Math.Abs(best.Line - 1 - expected)))
            {
                found = (i + 1, column + 1);
            }
        }

        return found;
    }
}
