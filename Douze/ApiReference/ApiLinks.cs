using System.Text;
using Douze.Nodes;
using Douze.Workflow;

namespace Douze.ApiReference;

/// <summary>
/// The table of what a page can link to by name (<c>apiReference.links</c>, which the <c>api-pages</c> step writes and
/// <c>api:</c> links read): the url and the short name of each namespace, type and member of an API reference by its
/// documentation comment ID and by its names. A name is found by its key, which spells generic types one way:
/// <c>Contoso.Bag&lt;T&gt;</c>, <c>Contoso.Bag{T}</c> and <c>Contoso.Bag`1</c> are the same. <c>Contoso.Bag</c> is it
/// too, unless another type has that name.
/// </summary>
internal sealed class ApiLinks
{
    /// <summary>The key of the table in the site value.</summary>
    public const string LinksKey = "links";

    /// <summary>The scheme of a link to an item of the reference.</summary>
    public const string Scheme = "api:";

    private readonly NodeObject _table = new();

    // Names without the arity of a generic type, which stand for it when nothing else has the name.
    private readonly SortedDictionary<string, List<(string Name, NodeObject Target)>> _short = new(StringComparer.Ordinal);

    /// <param name="id">The ID, or null.</param>
    /// <param name="names">The names, the ones to show in an error first.</param>
    /// <param name="url">The url.</param>
    /// <param name="text">The text of a link without one.</param>
    /// <param name="withoutArity">Whether a name also stands without its type parameters.</param>
    public void Add(string? id, IEnumerable<string> names, string url, string text, bool withoutArity = true)
    {
        var target = new NodeObject { ["url"] = url, ["text"] = text };

        if (id != null)
        {
            _table.TryAdd(id, target);
        }

        foreach (var name in names)
        {
            var key = Key(name);

            if (!_table.TryAdd(key, target))
            {
                continue;
            }

            if (withoutArity && WithoutArity(key) is var shortKey && shortKey != key)
            {
                if (!_short.TryGetValue(shortKey, out var targets))
                {
                    _short[shortKey] = targets = [];
                }

                if (!targets.Any(x => ReferenceEquals(x.Target, target)))
                {
                    targets.Add((name, target));
                }
            }
        }
    }

    public NodeObject Build()
    {
        foreach (var (key, targets) in _short)
        {
            if (_table.ContainsKey(key))
            {
                continue;
            }

            if (targets.Count == 1)
            {
                _table[key] = targets[0].Target;
                continue;
            }

            var names = new NodeArray();

            foreach (var target in targets)
            {
                names.Add(target.Name);
            }

            _table[key] = new NodeObject { ["ambiguous"] = names };
        }

        return _table;
    }

    /// <summary>
    /// The url and the text of the item <paramref name="name"/> names in the reference of the page
    /// (<see cref="ApiReferences"/>), or, when the page could have several, in the only one that has the name. The unit
    /// depends on this entry of their tables only.
    /// </summary>
    /// <param name="name">What follows <c>api:</c> in the link.</param>
    /// <param name="page">The page, with the scopes of the step that renders it.</param>
    /// <param name="error">Why there is no item, when the result is null.</param>
    public static (string Url, string Text)? Resolve(string name, ApiLinkContext page, out string error)
    {
        error = "";
        var references = ApiReferences.Of(page.Metadata, page.Scopes, page.Dependencies, out var all);

        if (all.Count == 0)
        {
            error = $"'{Scheme}{name}' needs an API reference: the step that renders the page must need an 'api-pages' step";
            return null;
        }

        if (references.Count == 0)
        {
            error = $"'{Scheme}{name}' has no API reference: the '{ApiReferences.PageKey}' of the page is not {Urls(all, "or")}";
            return null;
        }

        var id = Uri.UnescapeDataString(name).Trim();
        var found = references.Select(x => (Reference: x, Target: Find(x, id))).Where(x => x.Target != null).ToList();

        if (found.Count > 1)
        {
            error = $"'{Scheme}{name}' is in several API references, {Urls(found.Select(x => x.Reference), "and")}: name one with '{ApiReferences.PageKey}' in the data of the page";
            return null;
        }

        if (found is [var (_, target)])
        {
            if (target!["ambiguous"] is NodeArray names)
            {
                error = $"'{Scheme}{name}' is ambiguous: {string.Join(", ", names.Select(x => $"'{((NodeValue<string>)x!).Value}'"))}";
                return null;
            }

            return (((NodeValue<string>)target["url"]!).Value, ((NodeValue<string>)target["text"]!).Value);
        }

        // With several references, which one was looked in: that of another version may have the name.
        var others = all.Except(references).Where(x => Find(x, id) != null).ToList();
        var where = all.Count == 1 ? "the API reference" : $"the API reference{(references.Count == 1 ? "" : "s")} {Urls(references, "and")}";
        error = $"'{Scheme}{name}' is not in {where}"
            + (others.Count > 0 ? $"; it is in {Urls(others, "and")}" : references.Select(x => x.Value[LinksKey] is NodeObject table ? Suggest(Key(id), table) : "").FirstOrDefault(x => x.Length > 0));
        return null;
    }

    private static NodeObject? Find(ApiReference reference, string id)
    {
        if (reference.Value[LinksKey] is not NodeObject table)
        {
            return null;
        }

        var links = reference.Recorder?.Member(LinksKey);

        foreach (var key in (string[])[id, Key(id)])
        {
            links?.Member(key).ReadWhole();

            if (table[key] is NodeObject target)
            {
                return target;
            }
        }

        return null;
    }

    private static string Urls(IEnumerable<ApiReference> references, string conjunction)
    {
        var urls = references.Select(x => $"'{x.Url}'").ToList();
        return urls.Count == 1 ? urls[0] : $"{string.Join(", ", urls.SkipLast(1))} {conjunction} {urls[^1]}";
    }

    /// <summary>
    /// A name written close to the unknown one, or with its last part: the namespace is what is most often wrong.
    /// </summary>
    private static string Suggest(string key, NodeObject table)
    {
        var names = table.Select(x => x.Key).Where(x => x.Length < 2 || x[1] != ':').ToList();

        if (WorkflowValidationException.Suggest(key, names.Where(x => Math.Abs(x.Length - key.Length) <= 2)) is { Length: > 0 } close)
        {
            return close;
        }

        var last = "." + key[(key.LastIndexOf('.') + 1)..];
        return names.Where(x => x.EndsWith(last, StringComparison.Ordinal)).Order(StringComparer.Ordinal).FirstOrDefault() is { } same ? $"; did you mean '{same}'?" : "";
    }

    /// <summary>
    /// The key of a name: without white space, the type arguments of its generic types and methods written as their
    /// number (<c>Bag`1.Map`1(Func&lt;T,TOut&gt;)</c>); its parameters stay as they are.
    /// </summary>
    internal static string Key(string name)
    {
        var builder = new StringBuilder(name.Length);

        foreach (var c in name)
        {
            if (!char.IsWhiteSpace(c))
            {
                builder.Append(c switch { '{' => '<', '}' => '>', _ => c });
            }
        }

        var text = builder.ToString();
        var end = text.IndexOf('(');
        var head = end < 0 ? text : text[..end];

        // The symbol of an operator is not a list of type arguments.
        if (head.IndexOf(".operator", StringComparison.Ordinal) is >= 0 and var at)
        {
            end = at;
            head = text[..at];
        }

        if (head.AsSpan().IndexOfAny('<', '`') < 0)
        {
            return text;
        }

        builder.Clear();
        var depth = 0;
        var arity = 0;

        foreach (var c in head)
        {
            switch (c)
            {
                case '<':
                    arity = depth++ == 0 ? 1 : arity;
                    break;
                case '>':
                    if (--depth == 0)
                    {
                        builder.Append('`').Append(arity);
                    }

                    break;
                case ',' when depth == 1:
                    arity++;
                    break;
                case '`' when builder.Length > 0 && builder[^1] == '`':
                    // Bag`1.Map``1 in an ID.
                    break;
                default:
                    if (depth == 0)
                    {
                        builder.Append(c);
                    }

                    break;
            }
        }

        return end < 0 ? builder.ToString() : builder.Append(text, end, text.Length - end).ToString();
    }

    /// <summary>
    /// A key without the number of type arguments of its types: <c>Contoso.Bag`1.Entry`1</c> is <c>Contoso.Bag.Entry</c>.
    /// </summary>
    internal static string WithoutArity(string key)
    {
        if (!key.Contains('`'))
        {
            return key;
        }

        var builder = new StringBuilder(key.Length);

        // The parameters of an ID have the positions of type parameters: (`0).
        var parameters = key.IndexOf('(');

        for (var i = 0; i < key.Length; i++)
        {
            if (key[i] == '`' && (parameters < 0 || i < parameters))
            {
                while (i + 1 < key.Length && char.IsAsciiDigit(key[i + 1]))
                {
                    i++;
                }
            }
            else
            {
                builder.Append(key[i]);
            }
        }

        return builder.ToString();
    }
}
