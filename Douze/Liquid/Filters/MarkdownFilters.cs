using System.Net;
using System.Text;
using Douze.Liquid.Tags;
using Douze.Markdown;
using Fluid;
using Fluid.Values;

namespace Douze.Liquid.Filters;

/// <summary>
/// Filters that render Markdown with the site's pipeline.
/// </summary>
internal static class MarkdownFilters
{
    /// <summary>
    /// The marker that ends an excerpt.
    /// </summary>
    public const string MoreMarker = "<!-- more -->";

    public static void Register(TemplateOptionsBuilder builder)
    {
        builder.AddFilter("markdownify", Markdownify);
        builder.AddFilter("strip_markdown", StripMarkdown);
        builder.AddFilter("excerpt", Excerpt);
        builder.AddFilter("page_content", Content);
        builder.AddFilter("reading_time", ReadingTime);
    }

    /// <summary>
    /// <c>{{ text | markdownify }}</c>: the Markdown as HTML. <c>inline: true</c> returns a single paragraph without its
    /// <c>&lt;p&gt;</c> element.
    /// </summary>
    public static async ValueTask<FluidValue> Markdownify(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        if (input.IsNil())
        {
            return StringValue.Empty;
        }

        var inline = arguments["inline"].ToBooleanValue(context);
        var html = await TagRendering.RenderMarkdownAsync(input.ToStringValue(context), context, inline, "markdownify");

        return StringValue.Create(html, encode: false);
    }

    /// <summary>
    /// <c>{{ text | strip_markdown }}</c>: the text of the Markdown, without markup, entities decoded.
    /// </summary>
    public static async ValueTask<FluidValue> StripMarkdown(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        if (input.IsNil())
        {
            return StringValue.Empty;
        }

        var html = await TagRendering.RenderMarkdownAsync(input.ToStringValue(context), context, inline: false, "strip_markdown", reportsLinks: false);

        return StringValue.Create(StripTags(RenderedMarkup.WithoutDrawings(html)).Trim());
    }

    /// <summary>
    /// <c>{{ post | excerpt }}</c>: the excerpt of a page of a collection as HTML, what comes before
    /// <c>&lt;!-- more --&gt;</c>, else its <c>description</c>, else its first paragraph (<see cref="PageContent"/>). For a
    /// text, <c>{{ content | excerpt }}</c>: the Markdown before the marker as HTML, else the first paragraph.
    /// </summary>
    public static async ValueTask<FluidValue> Excerpt(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        if (input.IsNil())
        {
            return StringValue.Empty;
        }

        if (PageContent.IsItem(input))
        {
            return StringValue.Create(await PageContent.ExcerptAsync(input, context, "excerpt"), encode: false);
        }

        var markdown = input.ToStringValue(context);

        if (PageContent.FindMarker(markdown, isMarkdown: true) is { } more)
        {
            return StringValue.Create(await TagRendering.RenderMarkdownAsync(markdown[..more], context, inline: false, "excerpt", reportsLinks: false, truncated: true), encode: false);
        }

        var html = await TagRendering.RenderMarkdownAsync(markdown, context, inline: false, "excerpt", reportsLinks: false);

        return StringValue.Create(FormulaRenderer.WithLink(FirstParagraph(html), TagRendering.RequireStep(context, "excerpt").Build.Site.Markdown.Math), encode: false);
    }

    /// <summary>
    /// <c>{{ post | page_content }}</c>: the HTML of a page of a collection without its layout, its urls from the root of
    /// the site (<see cref="PageContent"/>).
    /// </summary>
    public static async ValueTask<FluidValue> Content(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        if (input.IsNil())
        {
            return StringValue.Empty;
        }

        return StringValue.Create(await (await PageContent.LoadAsync(input, context, "page_content")).HtmlAsync(), encode: false);
    }

    /// <summary>
    /// <c>{{ content | reading_time }}</c>, <c>{{ post | reading_time }}</c>: the minutes it takes to read HTML, or a page
    /// of a collection, at 200 words a minute (or the argument), at least 1.
    /// </summary>
    public static async ValueTask<FluidValue> ReadingTime(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        if (input.IsNil())
        {
            return NumberValue.Create(1);
        }

        var speed = arguments.At(0).IsNil() ? 200 : arguments.At(0).ToNumberValue(context);

        if (speed <= 0)
        {
            throw new DouzeException("reading_time needs a positive number of words per minute");
        }

        var words = PageContent.IsItem(input) ? await PageContent.CountWordsAsync(input, context, "reading_time") : CountWords(OutputFilters.StripHtml(input.ToStringValue(context)));

        return NumberValue.Create(Math.Max(1, Math.Ceiling(words / speed)));
    }

    /// <summary>
    /// The words of a text using Unicode 18.0 (UAX #29) word segmentation via <see cref="Meziantou.Framework.Unicode"/>:
    /// alphabetic and numeric words count as 1, punctuation and whitespace are skipped, and CJK ideographic and kana
    /// characters count for 0.4 word each (~500 characters a minute vs 200 words a minute).
    /// </summary>
    internal static decimal CountWords(string text)
    {
        var span = text.AsSpan();
        var words = 0;
        var characters = 0;
        var enumerator = Meziantou.Framework.Unicode.EnumerateWordBoundaries(span);

        while (enumerator.MoveNext())
        {
            switch (enumerator.CurrentKind)
            {
                case Meziantou.Framework.UnicodeWordKind.Letter or Meziantou.Framework.UnicodeWordKind.Number:
                    words++;
                    break;

                case Meziantou.Framework.UnicodeWordKind.Ideographic or Meziantou.Framework.UnicodeWordKind.Kana:
                    var segment = span[enumerator.Current];
                    characters += segment.Length == 1 ? 1 : CountRunes(segment);
                    break;
            }
        }

        return words + characters * 0.4m;
    }

    private static int CountRunes(ReadOnlySpan<char> text)
    {
        var count = 0;

        foreach (var _ in text.EnumerateRunes())
        {
            count++;
        }

        return count;
    }

    /// <summary>
    /// The first <c>&lt;p&gt;</c> element of <paramref name="html"/>, or an empty string.
    /// </summary>
    internal static string FirstParagraph(string html)
    {
        var start = 0;

        while ((start = html.IndexOf("<p", start, StringComparison.Ordinal)) >= 0)
        {
            // <p> or <p class=...>, not <pre>.
            if (start + 2 < html.Length && html[start + 2] is '>' or ' ')
            {
                var end = html.IndexOf("</p>", start, StringComparison.Ordinal);
                return end < 0 ? "" : html[start..(end + 4)];
            }

            start += 2;
        }

        return "";
    }

    /// <summary>
    /// <paramref name="html"/> without its tags, entities decoded.
    /// </summary>
    internal static string StripTags(string html)
    {
        var builder = new StringBuilder(html.Length);
        var inTag = false;

        foreach (var c in html)
        {
            if (c == '<')
            {
                inTag = true;
            }
            else if (c == '>' && inTag)
            {
                inTag = false;
            }
            else if (!inTag)
            {
                builder.Append(c);
            }
        }

        return WebUtility.HtmlDecode(builder.ToString());
    }
}
