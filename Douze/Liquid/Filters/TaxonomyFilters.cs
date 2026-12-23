using Douze.Nodes;
using Douze.Workflow;
using Douze.Workflow.Steps;
using Fluid;
using Fluid.Filters;
using Fluid.Values;

namespace Douze.Liquid.Filters;

/// <summary>
/// Filters over the terms of the pages (<see cref="Taxonomy"/>): <c>group_by</c>, <c>term</c>, <c>terms</c> and <c>related</c>.
/// </summary>
internal static class TaxonomyFilters
{
    private const int DefaultRelated = 5;

    public static void Register(TemplateOptionsBuilder builder)
    {
        builder
            .AddFilter("group_by", GroupBy)
            .AddFilter("term", Term)
            .AddFilter("terms", TermsOf)
            .AddFilter("related", Related);
    }

    /// <summary>
    /// <c>{{ collections.post | group_by: "tags" }}</c>: a group per value of a key of the pages, sorted by label, each a
    /// term (<c>name</c>, <c>slug</c>, <c>label</c>, its data) with its <c>items</c> and <c>size</c>.
    /// <c>group_by: "date", "%Y"</c>: a group per formatted date, in the order of the list. The groups are those of
    /// <c>pagination.by</c>.
    /// </summary>
    public static async ValueTask<FluidValue> GroupBy(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        var key = FilterHelpers.AsString(arguments.At(0), context) is { Length: > 0 } text ? text : throw new DouzeException("group_by needs a key of the pages: group_by: \"tags\"");
        var format = FilterHelpers.AsString(arguments.At(1), context) ?? (key == CollectStep.Date ? "%Y" : null);
        var formatArguments = format == null ? null : new FilterArguments(StringValue.Create(format));
        var items = new List<(FluidValue, IReadOnlyList<string>, string?)>();

        await foreach (var item in input.EnumerateAsync(context))
        {
            IReadOnlyList<string> names;

            if (formatArguments != null)
            {
                // The date a collection item is sorted by, else another date of its data.
                var value = await item.GetValueAsync(key, context) is var own && !own.IsNil() ? own : await FilterHelpers.GetPathAsync(item, $"data.{key}", context);
                names = value.IsNil() ? [] : [(await MiscFilters.Date(value, formatArguments, context)).ToStringValue(context)];
            }
            else
            {
                var value = await FilterHelpers.GetPathAsync(item, $"data.{key}", context);
                names = await NamesAsync(value.IsNil() ? await item.GetValueAsync(key, context) : value, context);
            }

            items.Add((item, names, FilterHelpers.AsString(await item.GetValueAsync(CollectStep.InputPath, context), context)));
        }

        var data = format == null ? (await TaxonomyAsync(key, context) as NodeObjectValue)?.ReadAll() : null;
        var groups = Taxonomy.Group(key, items, terms: format == null, name => data?[name]);

        return ArrayValue.Create([.. groups.Select(x =>
        {
            var values = new Dictionary<string, FluidValue>(StringComparer.Ordinal);

            foreach (var property in x.Term)
            {
                values[property.Key] = NodeValues.ToFluidValue(property.Value);
            }

            values["items"] = ArrayValue.Create(x.Items);
            return (FluidValue)DictionaryValue.Create(new FluidValueDictionaryFluidIndexable(values));
        })]);
    }

    /// <summary>
    /// <c>{{ tag | term: "tags" }}</c>: the term of a name, <c>{ name, slug, label }</c> and its data.
    /// </summary>
    public static async ValueTask<FluidValue> Term(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        var key = Key("term", arguments, context);

        return input.Type switch
        {
            FluidValues.Nil => NilValue.Instance,
            FluidValues.Array => throw new DouzeException($"term takes one name; for a list, use terms: {{{{ {key} | terms: \"{key}\" }}}}"),
            _ => new NodeObjectValue(await TermAsync(input.ToStringValue(context), key, context)),
        };
    }

    /// <summary>
    /// <c>{{ tags | terms: "tags" }}</c>: the terms of the names of a page, always a list: a page can write one name
    /// (<c>tags: web</c>) or several.
    /// </summary>
    public static async ValueTask<FluidValue> TermsOf(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        var key = Key("terms", arguments, context);
        var terms = new List<FluidValue>();

        foreach (var name in await NamesAsync(input, context))
        {
            terms.Add(new NodeObjectValue(await TermAsync(name, key, context)));
        }

        return ArrayValue.Create(terms);
    }

    private static string Key(string filter, FilterArguments arguments, TemplateContext context)
    {
        return FilterHelpers.AsString(arguments.At(0), context) is { Length: > 0 } key ? key : throw new DouzeException($"{filter} needs the key of the names: {filter}: \"tags\"");
    }

    /// <summary>
    /// <c>{{ collections | related: 3 }}</c>: the pages that share the most <c>tags</c> with this page (5, or the
    /// argument), the newest first when they share as many. The page depends on the collections of its own tags only.
    /// </summary>
    public static async ValueTask<FluidValue> Related(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        if (input is not NodeObjectValue collections)
        {
            throw new DouzeException("related needs the collections of the site: {{ collections | related: 3 }}");
        }

        var limit = arguments.At(0).IsNil() ? DefaultRelated : (int)arguments.At(0).ToNumberValue(context);
        var url = LocaleSet.NormalizeUrl(FilterHelpers.AsString(await FilterHelpers.ResolveAsync(context, "url"), context) ?? "");
        var found = new Dictionary<string, (NodeObject Item, int Shared)>(StringComparer.Ordinal);

        foreach (var tag in await NamesAsync(await FilterHelpers.ResolveAsync(context, "tags"), context))
        {
            if (await collections.GetValueAsync(tag, context) is not NodeArrayValue pages)
            {
                continue;
            }

            foreach (var node in pages.ReadAll())
            {
                if (node is NodeObject item && item[CollectStep.Url] is NodeValue<string> { Value: var other } && LocaleSet.NormalizeUrl(other) != url)
                {
                    found[other] = (item, found.TryGetValue(other, out var known) ? known.Shared + 1 : 1);
                }
            }
        }

        return ArrayValue.Create([.. found
            .OrderByDescending(x => x.Value.Shared)
            .ThenByDescending(x => NodeDates.TryGet(x.Value.Item[CollectStep.Date], out var date) ? date : DateTimeOffset.MinValue)
            .ThenBy(x => x.Key, StringComparer.Ordinal)
            .Take(limit)
            .Select(x => (FluidValue)new NodeObjectValue(x.Value.Item))]);
    }

    /// <summary>
    /// The term of a name (<see cref="Taxonomy.Create"/>); the render depends on its own entry of the data only.
    /// </summary>
    internal static async ValueTask<NodeObject> TermAsync(string name, string key, TemplateContext context)
    {
        var taxonomy = await TaxonomyAsync(key, context);
        var entry = taxonomy.IsNil() ? NilValue.Instance : await taxonomy.GetValueAsync(name, context);

        return Taxonomy.Create(name, entry switch
        {
            NodeObjectValue obj => obj.ReadAll(),
            { Type: FluidValues.String or FluidValues.Number } => NodeValue.Create(entry.ToStringValue(context)),
            _ => null,
        });
    }

    /// <summary>
    /// The names in a value of a page: a text or a list, blank and repeated names left out, like
    /// <see cref="Taxonomy.Names"/>.
    /// </summary>
    internal static async ValueTask<IReadOnlyList<string>> NamesAsync(FluidValue value, TemplateContext context)
    {
        if (value.Type is FluidValues.String or FluidValues.Number)
        {
            return value.ToStringValue(context) is var text && string.IsNullOrWhiteSpace(text) ? [] : [text];
        }

        if (value.Type != FluidValues.Array)
        {
            return [];
        }

        var names = new List<string>();

        await foreach (var item in value.EnumerateAsync(context))
        {
            if (item.Type is FluidValues.String or FluidValues.Number && item.ToStringValue(context) is var name && !string.IsNullOrWhiteSpace(name) && !names.Contains(name))
            {
                names.Add(name);
            }
        }

        return names;
    }

    private static async ValueTask<FluidValue> TaxonomyAsync(string key, TemplateContext context)
    {
        var taxonomies = await FilterHelpers.ResolveAsync(context, Taxonomy.DataKey);
        return taxonomies.IsNil() ? NilValue.Instance : await taxonomies.GetValueAsync(key, context);
    }
}
