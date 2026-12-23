using System.Collections.Immutable;
using Douze.Extensions;

namespace Douze.Workflow.Yaml;

internal static partial class WorkflowLoader
{
    /// <summary>
    /// Reads the <c>extensions</c> section: a name and a source (<c>glossary: ./extensions/glossary</c>), or a mapping
    /// with the source and the options. What only the manifests know (the options) is checked by
    /// <see cref="ExtensionLoader"/>.
    /// </summary>
    private static ImmutableArray<ExtensionReference> ReadExtensions(YamlSource yaml, YamlElement? node, List<WorkflowValidationError> errors)
    {
        if (YamlSource.IsNull(node))
        {
            return [];
        }

        if (node is not YamlMapping mapping)
        {
            errors.Add(new("'extensions' must be a mapping of extension names to sources", yaml.Location(node!)));
            return [];
        }

        var extensions = ImmutableArray.CreateBuilder<ExtensionReference>();

        foreach (var (name, nameNode, value) in yaml.Entries(mapping, errors))
        {
            if (ExtensionManifest.NameError(name) is { } nameError)
            {
                errors.Add(new(nameError, yaml.Location(nameNode)));
                continue;
            }

            if (ReadExtension(yaml, name, nameNode, value, errors) is { } extension)
            {
                extensions.Add(extension);
            }
        }

        return extensions.ToImmutable();
    }

    private static ExtensionReference? ReadExtension(YamlSource yaml, string name, YamlElement nameNode, YamlElement? node, List<WorkflowValidationError> errors)
    {
        var location = yaml.Location(nameNode);

        if (YamlSource.IsNull(node))
        {
            errors.Add(new($"extension '{name}' needs a source: a folder (./extensions/{name}), git:<url>#<tag or commit> or npm:<package>@<version>", location));
            return null;
        }

        if (YamlSource.Scalar(node!) != null)
        {
            return ReadSource(node!, null) is { } single ? new ExtensionReference(name, single, location) { Yaml = yaml } : null;
        }

        if (node is not YamlMapping mapping)
        {
            errors.Add(new($"extension '{name}' must be a source or a mapping with 'from'", yaml.Location(node!)));
            return null;
        }

        var count = errors.Count;
        YamlElement? from = null, path = null;
        string? assets = null;
        var options = ImmutableArray<(string, YamlElement, YamlElement?)>.Empty;
        var at = ImmutableDictionary<string, string>.Empty;

        foreach (var (key, keyNode, value) in yaml.Entries(mapping, errors))
        {
            if (!WorkflowSchema.ExtensionKeys.Contains(key))
            {
                errors.Add(new($"unknown key '{key}' in extension '{name}'; expected {WorkflowSchema.Expected(WorkflowSchema.ExtensionKeys)}{WorkflowValidationException.Suggest(key, WorkflowSchema.ExtensionKeys)}", yaml.Location(keyNode)));
                continue;
            }

            if (YamlSource.IsNull(value))
            {
                continue;
            }

            switch (key)
            {
                case "from":
                    from = value;
                    break;

                case "path":
                    path = value;
                    break;

                case "assets":
                    if (ReadString(yaml, value!, key, errors) is { } folder)
                    {
                        assets = ExtensionSource.NormalizeFolder(folder);

                        if (assets == null)
                        {
                            errors.Add(new("'assets' must be a folder of the output, such as 'assets/" + name + "'", yaml.Location(value!)));
                        }
                    }

                    break;

                case "with":
                    if (value is not YamlMapping with)
                    {
                        errors.Add(new("'with' must be a mapping", yaml.Location(value!)));
                        break;
                    }

                    options = [.. yaml.Entries(with, errors)];
                    break;

                case "at":
                    if (value is not YamlMapping positions || positions.Any(x => YamlSource.Scalar(x.Value) == null))
                    {
                        errors.Add(new("'at' must be a mapping of built-in steps to step names", yaml.Location(value!)));
                        break;
                    }

                    at = yaml.Entries(positions, errors).ToImmutableDictionary(x => x.Key, x => YamlSource.Scalar(x.Value!)!, StringComparer.Ordinal);
                    break;
            }
        }

        if (from == null)
        {
            // Not after another error, which may be a misspelled 'from'.
            if (errors.Count == count)
            {
                errors.Add(new($"extension '{name}' needs 'from'", location));
            }

            return null;
        }

        return ReadSource(from, path) is { } source ? new ExtensionReference(name, source, location) { Yaml = yaml, Options = options, At = at, Assets = assets } : null;

        ExtensionSource? ReadSource(YamlElement fromNode, YamlElement? pathNode)
        {
            if (YamlSource.Scalar(fromNode) is not { } text)
            {
                errors.Add(new("'from' must be a string", yaml.Location(fromNode)));
                return null;
            }

            ExtensionSource source;

            try
            {
                source = ExtensionSource.Parse(text);
            }
            catch (DouzeException e)
            {
                errors.Add(new($"extension '{name}': {e.Message}", yaml.Location(fromNode)));
                return null;
            }

            if (pathNode == null)
            {
                return source;
            }

            if (!source.IsRemote)
            {
                errors.Add(new("'path' is only valid with a Git repository or a package; write the whole folder in 'from'", yaml.Location(pathNode)));
                return null;
            }

            if (YamlSource.Scalar(pathNode) is not { } pathText || ExtensionSource.NormalizeFolder(pathText) is not { } folder)
            {
                errors.Add(new($"'path' must be a folder inside the {(source.Kind == ExtensionSourceKind.Git ? "repository" : "package")}", yaml.Location(pathNode)));
                return null;
            }

            return source with { Folder = folder };
        }
    }
}
