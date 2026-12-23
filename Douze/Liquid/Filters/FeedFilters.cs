using System.Collections.Frozen;
using Douze.Feeds;
using Douze.Liquid.Tags;
using Douze.Nodes;
using Douze.Workflow;
using Douze.Workflow.Steps;
using Fluid;
using Fluid.Values;

namespace Douze.Liquid.Filters;

/// <summary>
/// <c>feed</c>: a list of pages as an RSS, Atom or JSON feed.
/// </summary>
internal static class FeedFilters
{
    private const int DefaultLimit = 20;

    private static readonly FrozenSet<string> Options = new[] { "title", "description", "url", "limit", "content", "author", "language" }.ToFrozenSet(StringComparer.Ordinal);

    public static void Register(TemplateOptionsBuilder builder)
    {
        builder.AddFilter("feed", Feed);
    }

    /// <summary>
    /// <c>{{ collections.post | feed: "rss", title: "News", content: "full" }}</c>: the newest pages of the list (20, or
    /// <c>limit</c>), as the whole feed. <c>content</c> is <c>excerpt</c> (default), <c>full</c> or <c>none</c>;
    /// <c>title</c>, <c>description</c>, <c>author</c> and <c>language</c> default to those of <c>site</c>, <c>url</c>
    /// (the page the feed is about) to the home page. The feed is at the <c>url</c> of the page that renders it.
    /// </summary>
    public static async ValueTask<FluidValue> Feed(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        TagRendering.RequireStep(context, "feed");

        if (arguments.Names.FirstOrDefault(x => !Options.Contains(x)) is { } unknown)
        {
            throw new DouzeException($"feed has no option '{unknown}'{WorkflowValidationException.Suggest(unknown, Options.Order(StringComparer.Ordinal))}");
        }

        var format = FilterHelpers.AsString(arguments.At(0), context);

        if (format is not ("rss" or "atom" or "json"))
        {
            throw new DouzeException($"feed needs a format, 'rss', 'atom' or 'json', not '{format}': {{{{ collections.post | feed: \"rss\" }}}}");
        }

        var content = Argument("content") ?? "excerpt";

        if (content is not ("excerpt" or "full" or "none"))
        {
            throw new DouzeException($"the 'content' of a feed must be 'excerpt', 'full' or 'none', not '{content}'");
        }

        var limit = arguments["limit"].IsNil() ? DefaultLimit : (int)arguments["limit"].ToNumberValue(context);

        if (await OutputFilters.SiteUrlAsync(context) is not { } root || !Uri.TryCreate(root, UriKind.Absolute, out var rootUri) || rootUri.Scheme is not ("http" or "https"))
        {
            throw new DouzeException("a feed needs absolute urls: set 'site.url' in douze.yml, or 'url' in _data/site.yml, to the address of the site (https://example.com)");
        }

        var title = Argument("title") ?? await SiteAsync("title") ?? rootUri.Host;
        var siteAuthor = Argument("author") ?? await SiteAsync("author") ?? title;

        var feed = new Feed(
            title,
            Argument("description") ?? await SiteAsync("description"),
            Absolute(Argument("url") ?? "/"),
            // The page's own url, not a variable of the template.
            Absolute(FilterHelpers.AsString(await context.Model.GetValueAsync("url", context), context) ?? "/"),
            Argument("language") ?? await SiteAsync("language"),
            [await AuthorAsync(siteAuthor, context)],
            await EntriesAsync(await NewestAsync(input, limit, context), content, Absolute, context));

        return StringValue.Create(format switch
        {
            "rss" => FeedWriter.WriteRss(feed),
            "atom" => FeedWriter.WriteAtom(feed),
            _ => FeedWriter.WriteJson(feed),
        }, encode: false);

        string? Argument(string name) => FilterHelpers.AsString(arguments[name], context) is { Length: > 0 } text ? text : null;

        async ValueTask<string?> SiteAsync(string name)
        {
            var site = await FilterHelpers.ResolveAsync(context, "site");
            return await site.GetValueAsync(name, context) is { Type: FluidValues.String } value && value.ToStringValue(context) is { Length: > 0 } text ? text : null;
        }

        // As absolute_url writes it, with the characters that a url cannot hold escaped.
        string Absolute(string url)
        {
            var text = url.Contains("://", StringComparison.Ordinal) ? url : root.TrimEnd('/') + (url.StartsWith('/') ? url : "/" + url);
            return Uri.TryCreate(LocaleSet.NormalizeUrl(text), UriKind.Absolute, out var uri) ? uri.AbsoluteUri : text;
        }
    }

    /// <summary>
    /// The items by date, newest first, items of the same date in the order of the list; only the first ones are read
    /// further.
    /// </summary>
    private static async ValueTask<List<(FluidValue Item, DateTimeOffset Date)>> NewestAsync(FluidValue input, int limit, TemplateContext context)
    {
        var items = new List<(FluidValue Item, DateTimeOffset Date)>();

        await foreach (var item in input.EnumerateAsync(context))
        {
            items.Add((item, Date(await item.GetValueAsync(CollectStep.Date, context), context) ?? DateTimeOffset.UnixEpoch));
        }

        return [.. items.OrderByDescending(x => x.Date).Take(limit)];
    }

    private static async ValueTask<List<FeedEntry>> EntriesAsync(List<(FluidValue Item, DateTimeOffset Date)> items, string content, Func<string, string> absolute, TemplateContext context)
    {
        var entries = new List<FeedEntry>(items.Count);

        foreach (var (item, date) in items)
        {
            if (!PageContent.IsItem(item) || await item.GetValueAsync(CollectStep.Data, context) is not MetadataValue data)
            {
                throw new DouzeException("feed needs a list of pages, such as collections.all");
            }

            var url = absolute(FilterHelpers.AsString(data.GetValueOrNil("url", context), context) ?? "/");
            var id = FilterHelpers.AsString(data.GetValueOrNil("guid", context), context) is { Length: > 0 } guid ? guid : url;

            if (!Uri.TryCreate(id, UriKind.Absolute, out _) || id.StartsWith('/'))
            {
                throw new DouzeException($"the 'guid' of '{await InputPathAsync(item, context)}' must be a URI, such as 'urn:uuid:...' or the first url of the post, not '{id}'");
            }

            string? summary = null, full = null;

            if (content != "none")
            {
                var page = await PageContent.LoadAsync(item, context, "feed");

                // A full feed keeps its summary short: the description, when there is one.
                if (content == "full")
                {
                    full = await page.HtmlAsync(url);
                }

                summary = content == "excerpt" || page.Description != null ? await page.ExcerptAsync(url) : null;
            }
            else if (FilterHelpers.AsString(data.GetValueOrNil("description", context), context) is { Length: > 0 } description)
            {
                summary = System.Net.WebUtility.HtmlEncode(description);
            }

            var authors = new List<FeedAuthor>();
            var names = data.GetValueOrNil("authors", context);

            foreach (var name in await NamesAsync(names.IsNil() ? data.GetValueOrNil("author", context) : names, context))
            {
                authors.Add(await AuthorAsync(name, context));
            }

            var categories = new List<string>();

            foreach (var tag in await NamesAsync(data.GetValueOrNil("tags", context), context))
            {
                categories.Add(Taxonomy.Label(await TaxonomyFilters.TermAsync(tag, "tags", context)));
            }

            entries.Add(new FeedEntry(
                id,
                url,
                FilterHelpers.AsString(data.GetValueOrNil("title", context), context) is { Length: > 0 } title ? title : url,
                date,
                Date(data.GetValueOrNil("updated", context), context) is { } updated && updated > date ? updated : date,
                summary is { Length: > 0 } ? summary : null,
                full,
                authors,
                categories));
        }

        return entries;
    }

    private static async ValueTask<string?> InputPathAsync(FluidValue item, TemplateContext context) => FilterHelpers.AsString(await item.GetValueAsync(CollectStep.InputPath, context), context);

    private static async ValueTask<IReadOnlyList<string>> NamesAsync(FluidValue value, TemplateContext context) => await TaxonomyFilters.NamesAsync(value, context);

    /// <summary>
    /// An author by name, with the label and the <c>url</c> of <c>taxonomies.authors</c>.
    /// </summary>
    private static async ValueTask<FeedAuthor> AuthorAsync(string name, TemplateContext context)
    {
        var term = await TaxonomyFilters.TermAsync(name, "authors", context);
        var url = term["url"] is NodeValue<string> { Value: var text } && Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.AbsoluteUri : null;
        return new FeedAuthor(Taxonomy.Label(term), url);
    }

    /// <summary>
    /// A date; a text without a time zone is UTC, like the dates of collections.
    /// </summary>
    private static DateTimeOffset? Date(FluidValue value, TemplateContext context)
    {
        if (value.Type == FluidValues.String)
        {
            return NodeDates.TryGet(NodeValue.Create(value.ToStringValue(context)), out var parsed) ? parsed : null;
        }

        return value.Type == FluidValues.DateTime && value.TryGetDateTimeInput(context, out var date) ? date : null;
    }
}
