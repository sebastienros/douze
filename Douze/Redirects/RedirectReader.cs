using Douze.FileSystems;
using Douze.Nodes;
using Douze.Workflow;
using Douze.Workflow.Yaml;

namespace Douze.Redirects;

/// <summary>
/// One declaration, as written.
/// </summary>
internal readonly record struct RedirectEntry(string From, string To, string? Status, RedirectOrigin Origin);

/// <summary>
/// Reads the redirects of a data file (YAML, or JSON read as YAML) with their positions: a mapping <c>from: to</c>, or a
/// list of <c>{ from, to, status }</c>.
/// </summary>
internal static class RedirectReader
{
    public static List<RedirectEntry> Read(FPath file, string text, List<(RedirectOrigin Origin, string Message)> errors)
    {
        var entries = new List<RedirectEntry>();
        IReadOnlyList<YamlElement> documents;

        try
        {
            documents = YamlElement.ParseAll(text);
        }
        catch (YamlSyntaxException e)
        {
            errors.Add((new RedirectOrigin(file.FullName, e.Line, e.Column), e.Reason));
            return entries;
        }

        switch (documents.Count == 0 ? null : documents[0])
        {
            case null or YamlValue { Value: "", IsPlain: true }:
                break;

            case YamlMapping mapping:
                foreach (var (key, value) in mapping)
                {
                    if (key is YamlValue { Value: var from } && value is YamlValue { Value: var to })
                    {
                        entries.Add(new RedirectEntry(from, to, null, At(key)));
                    }
                    else
                    {
                        errors.Add((At(key), "a redirect of a mapping is 'from: to'; use a list of { from, to, status } to set a status"));
                    }
                }

                break;

            case YamlSequence sequence:
                foreach (var item in sequence)
                {
                    ReadItem(item);
                }

                break;

            case var other:
                errors.Add((At(other), "redirects are a mapping 'from: to' or a list of { from, to, status }"));
                break;
        }

        return entries;

        void ReadItem(YamlElement item)
        {
            string? from = null, to = null, status = null;

            if (item is YamlMapping mapping)
            {
                foreach (var (key, value) in mapping)
                {
                    var name = (key as YamlValue)?.Value;

                    if (name is not ("from" or "to" or "status"))
                    {
                        errors.Add((At(key), $"unknown key '{name}' in a redirect{WorkflowValidationException.Suggest(name ?? "", ["from", "to", "status"])}"));
                        return;
                    }

                    if (value is not YamlValue { Value: var text })
                    {
                        errors.Add((At(value), $"'{name}' must be a single value"));
                        return;
                    }

                    _ = name switch { "from" => from = text, "to" => to = text, _ => status = text };
                }
            }

            if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to))
            {
                errors.Add((At(item), "a redirect of a list needs 'from' and 'to'"));
                return;
            }

            entries.Add(new RedirectEntry(from, to, status, At(item)));
        }

        RedirectOrigin At(YamlElement element) => new(file.FullName, element.Line, element.Column);
    }

    /// <summary>
    /// The position of the item <paramref name="index"/> of the front matter key <paramref name="key"/> of a page: front
    /// matter values keep none, so an error reads the source again.
    /// </summary>
    public static RedirectOrigin Locate(IFileSystem source, FPath page, string key, int index)
    {
        var unknown = new RedirectOrigin(page.FullName, 0, 0);

        try
        {
            using var reader = new StreamReader(source.OpenFileAsync(page).AsTask().GetAwaiter().GetResult());
            var text = reader.ReadToEnd();
            var (frontMatter, _) = FrontMatter.Split(text);

            if (frontMatter.Length == 0 || YamlElement.ParseAll(frontMatter) is not [YamlMapping mapping, ..])
            {
                return unknown;
            }

            var offset = text.AsSpan(0, text.IndexOf(frontMatter, StringComparison.Ordinal)).Count('\n');

            foreach (var (name, value) in mapping)
            {
                if (name is YamlValue { Value: var n } && n == key)
                {
                    var element = value is YamlSequence sequence && index < sequence.Count ? sequence[index] : value;
                    return new RedirectOrigin(page.FullName, offset + element.Line, element.Column);
                }
            }
        }
        catch (Exception e) when (e is IOException or YamlSyntaxException)
        {
            // The page is reported without a position.
        }

        return unknown;
    }
}
