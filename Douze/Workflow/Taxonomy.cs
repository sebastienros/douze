using System.Globalization;
using Douze.Liquid;
using Douze.Nodes;

namespace Douze.Workflow;

/// <summary>
/// The terms pages are grouped by: the tags of <c>tags</c>, the authors of <c>authors</c>, the values of any other key.
/// A term has a name (as written in the pages), a slug for its url and a label; the <c>taxonomies</c> data
/// (<c>_data/taxonomies.yml</c>) can set its slug and label and add any other field:
/// <c>taxonomies.tags.dotnet: { label: ".NET", description: ... }</c>, or only a label, <c>dotnet: .NET</c>.
/// Shared by the <c>paginate</c> step (<c>pagination.by</c>) and the <c>group_by</c>, <c>term</c> and <c>feed</c> filters.
/// </summary>
internal static class Taxonomy
{
    public const string DataKey = "taxonomies";

    /// <summary>
    /// The values of a key of a page: a string or a list of strings, blank and repeated values left out.
    /// </summary>
    public static IReadOnlyList<string> Names(Node? node)
    {
        IEnumerable<Node?> values = node switch
        {
            NodeArray array => array,
            NodeValue value => [value],
            _ => [],
        };

        return [.. values
            .Select(x => x is NodeValue<string> s ? s.Value : (x as IFormattable)?.ToString(null, CultureInfo.InvariantCulture))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!)
            .Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// The term <paramref name="name"/>: the fields of <paramref name="data"/> (its entry of <c>taxonomies.&lt;key&gt;</c>,
    /// an object, a label, or null), then <c>name</c>, <c>slug</c> and <c>label</c>.
    /// </summary>
    public static NodeObject Create(string name, Node? data)
    {
        var term = data is NodeObject fields ? fields.ShallowClone() : new NodeObject();
        var label = data is NodeValue value ? Text(value) : Text(term["label"]);

        term["name"] = NodeValue.Create(name);
        term["slug"] = NodeValue.Create(Text(term["slug"]) is { Length: > 0 } slug ? slug.Trim('/') : SlugFilter.Slug(name));
        term["label"] = NodeValue.Create(label is { Length: > 0 } ? label : name);

        return term;
    }

    /// <summary>
    /// The slug of a formatted date: its folders are kept (<c>2026/02</c>).
    /// </summary>
    private static string DateSlug(string name) => string.Join('/', name.Split('/').Select(SlugFilter.Slug).Where(x => x.Length > 0));

    public static string Slug(NodeObject term) => Text(term["slug"]) ?? "";

    public static string Label(NodeObject term) => Text(term["label"]) ?? "";

    /// <summary>
    /// Groups items by the names of a key. An item with several names is in several groups; the items keep their order.
    /// The terms are sorted by label whatever the case, then by name; with <paramref name="terms"/> false (dates), the
    /// groups are in the order their names first appear, and their label is the name.
    /// </summary>
    /// <param name="key">The key, for messages and for <paramref name="data"/>.</param>
    /// <param name="items">Each item with its names and what to call it in a message.</param>
    /// <param name="terms">Whether the names are terms rather than formatted dates.</param>
    /// <param name="data">The entry of a term in the <c>taxonomies</c> data, by name.</param>
    /// <exception cref="DouzeException">Two terms have the same slug, or a term has none.</exception>
    public static List<TermGroup<T>> Group<T>(string key, IEnumerable<(T Item, IReadOnlyList<string> Names, string? Source)> items, bool terms, Func<string, Node?> data)
    {
        var groups = new Dictionary<string, TermGroup<T>>(StringComparer.Ordinal);
        var ordered = new List<TermGroup<T>>();

        foreach (var (item, names, source) in items)
        {
            foreach (var name in names)
            {
                if (!groups.TryGetValue(name, out var group))
                {
                    var term = terms
                        ? Create(name, data(name))
                        : new NodeObject { ["name"] = NodeValue.Create(name), ["slug"] = NodeValue.Create(DateSlug(name)), ["label"] = NodeValue.Create(name) };

                    groups[name] = group = new TermGroup<T>(name, term, source, []);
                    ordered.Add(group);
                }

                group.Items.Add(item);
            }
        }

        foreach (var group in ordered)
        {
            group.Term["key"] = NodeValue.Create(key);
            group.Term["size"] = NodeValue.Create(group.Items.Count);
        }

        if (!terms)
        {
            return ordered;
        }

        ordered = [.. ordered.OrderBy(x => Label(x.Term), StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Name, StringComparer.Ordinal)];
        CheckSlugs(key, ordered);
        return ordered;
    }

    /// <summary>
    /// Two terms with one slug would be one page, with half of the posts of each. Compared whatever the case: the files
    /// of <c>/tags/Go/</c> and <c>/tags/go/</c> are the same on some file systems.
    /// </summary>
    private static void CheckSlugs<T>(string key, List<TermGroup<T>> groups)
    {
        var bySlug = new Dictionary<string, TermGroup<T>>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in groups)
        {
            var slug = Slug(group.Term);

            if (slug.Length == 0)
            {
                throw new DouzeException($"'{group.Name}' of '{key}'{In(group)} has no letter or digit to make a url from; give it a 'slug' in {Entry(key, group.Name)}");
            }

            if (!bySlug.TryAdd(slug, group))
            {
                var other = bySlug[slug];
                throw new DouzeException($"'{other.Name}'{In(other)} and '{group.Name}'{In(group)} of '{key}' would share the url of '{slug}'; write them the same way, or give one another 'slug' in {Entry(key, group.Name)}");
            }
        }

        static string In(TermGroup<T> group) => group.Source is { } source ? $" ({source})" : "";
        static string Entry(string key, string name) => $"_data/taxonomies.yml ({key}: {{ \"{name}\": {{ slug: ... }} }})";
    }

    private static string? Text(Node? node)
    {
        return node switch
        {
            NodeValue<string> s => s.Value,
            NodeValue and IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => null,
        };
    }
}

/// <summary>
/// The items of a term. <paramref name="Term"/> is its node (<see cref="Taxonomy.Create"/>) with <c>key</c>, what the items
/// are grouped by, and <c>size</c>, their number; <paramref name="Source"/> is the first page that has it, for messages.
/// </summary>
internal sealed record TermGroup<T>(string Name, NodeObject Term, string? Source, List<T> Items);
