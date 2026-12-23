using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using Douze.Nodes;
using Douze.Workflow;
using Douze.Workflow.Yaml;

namespace Douze.Extensions;

internal enum ExtensionOptionType
{
    /// <summary>A scalar, as it is written.</summary>
    String,

    /// <summary><c>true</c> or <c>false</c>.</summary>
    Boolean,

    /// <summary>A whole number.</summary>
    Integer,

    /// <summary>A number.</summary>
    Number,

    /// <summary>A string or a list of strings; always a list for the extension.</summary>
    List,

    /// <summary>A mapping.</summary>
    Mapping,

    /// <summary>The path of a data file of the site, whose parsed content is the value, or the value itself (a mapping or a list).</summary>
    Data,
}

/// <summary>
/// An option that an extension declares.
/// </summary>
/// <param name="Name">The name of the option.</param>
/// <param name="Type">What its value must be.</param>
/// <param name="Description">What it does, in a sentence.</param>
/// <param name="Default">Its value when the site does not set it, or null.</param>
/// <param name="Required">Whether the site must set it.</param>
/// <param name="Values">The values it accepts; empty for any.</param>
internal sealed record ExtensionOption(string Name, ExtensionOptionType Type, string Description, YamlElement? Default, bool Required, ImmutableArray<string> Values);

/// <summary>
/// The manifest of an extension, <c>extension.yml</c> at the root of its folder.
/// </summary>
/// <param name="Name">The name of the extension, which the site uses as the key of its entry.</param>
/// <param name="Version">Its version, part of the cache key of its commands.</param>
/// <param name="Description">What it does, in a sentence.</param>
/// <param name="Options">Its options.</param>
/// <param name="Steps">Its steps as they are written: their values may reference options (<see cref="ExtensionExpander"/>).</param>
/// <param name="Yaml">The file.</param>
internal sealed partial record ExtensionManifest(string Name, string Version, string Description, ImmutableArray<ExtensionOption> Options, ImmutableArray<(string Name, YamlElement NameNode, YamlMapping Fields)> Steps, YamlSource Yaml)
{
    public const string FileName = "extension.yml";

    /// <summary>
    /// The name of the step that Douze adds for the assets of an extension.
    /// </summary>
    public const string AssetsStep = "assets";

    private static readonly ImmutableArray<string> Keys = ["name", "version", "description", "options", "steps"];

    private static readonly ImmutableArray<string> OptionKeys = ["description", "type", "default", "required", "values"];

    private static readonly ImmutableArray<string> TypeNames = [.. Enum.GetNames<ExtensionOptionType>().Select(x => x.ToLowerInvariant())];

    /// <summary>
    /// Whether <paramref name="name"/> can be the name of an extension, and if not why: a built-in step is a name of
    /// its own, which positions (<c>after: markdown</c>) use.
    /// </summary>
    public static string? NameError(string name)
    {
        return !WorkflowSchema.IsValidStepName(name) || name.Length > 32 ? $"invalid extension name '{name}': use up to 32 lowercase letters, digits and dashes"
            : BuiltInSteps.Registry.ContainsKey(name) || name == WorkflowGraph.ReservedName ? $"extension '{name}' has the name of a built-in step; an extension cannot replace it"
            : null;
    }

    /// <param name="text">The YAML text.</param>
    /// <param name="fileName">The name used in error locations.</param>
    /// <exception cref="WorkflowValidationException">Every error of the manifest.</exception>
    public static ExtensionManifest Load(string text, string fileName)
    {
        var yaml = YamlSource.Parse(text, fileName);

        if (yaml.Root is not YamlMapping root)
        {
            throw new WorkflowValidationException($"the manifest of an extension must be a mapping with {WorkflowSchema.Expected(Keys).Replace(" or ", " and ", StringComparison.Ordinal)}", new SourceLocation(fileName, 1, 1));
        }

        var errors = new List<WorkflowValidationError>();
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        var missing = new List<string> { "name", "version", "description" };
        var options = ImmutableArray.CreateBuilder<ExtensionOption>();
        var steps = ImmutableArray.CreateBuilder<(string, YamlElement, YamlMapping)>();

        foreach (var (key, keyNode, value) in yaml.Entries(root, errors))
        {
            if (!Keys.Contains(key))
            {
                errors.Add(new($"unknown key '{key}'; expected {WorkflowSchema.Expected(Keys)}", yaml.Location(keyNode)));
                continue;
            }

            if (YamlSource.IsNull(value))
            {
                continue;
            }

            missing.Remove(key);

            if (key is "options" or "steps")
            {
                if (value is not YamlMapping mapping)
                {
                    errors.Add(new($"'{key}' must be a mapping of names to {key}", yaml.Location(value!)));
                }
                else if (key == "options")
                {
                    ReadOptions(yaml, mapping, options, errors);
                }
                else
                {
                    ReadSteps(yaml, mapping, steps, errors);
                }
            }
            else if (YamlSource.Scalar(value!) is not { } scalar)
            {
                errors.Add(new($"'{key}' must be a string", yaml.Location(value!)));
            }
            else if (key == "name" && NameError(scalar) is { } error)
            {
                errors.Add(new(error, yaml.Location(value!)));
            }
            else
            {
                texts[key] = scalar;
            }
        }

        errors.AddRange(missing.Select(x => new WorkflowValidationError($"the manifest needs '{x}'", yaml.Location(root))));

        return errors.Count == 0
            ? new ExtensionManifest(texts["name"], texts["version"], texts["description"], options.ToImmutable(), steps.ToImmutable(), yaml)
            : throw new WorkflowValidationException([.. errors.OrderBy(x => x.Location?.Line).ThenBy(x => x.Location?.Column)]);
    }

    private static void ReadOptions(YamlSource yaml, YamlMapping mapping, ImmutableArray<ExtensionOption>.Builder options, List<WorkflowValidationError> errors)
    {
        foreach (var (name, nameNode, value) in yaml.Entries(mapping, errors))
        {
            if (!OptionName().IsMatch(name))
            {
                errors.Add(new($"invalid option name '{name}': use lowercase letters, digits, dashes and underscores", yaml.Location(nameNode)));
                continue;
            }

            if (value is not YamlMapping fields)
            {
                errors.Add(new($"option '{name}' must be a mapping of {WorkflowSchema.Expected(OptionKeys).Replace(" or ", " and ", StringComparison.Ordinal)}", yaml.Location(value ?? nameNode)));
                continue;
            }

            var count = errors.Count;
            string? description = null;
            ExtensionOptionType? type = null;
            YamlElement? defaultValue = null;
            var required = false;
            ImmutableArray<string> values = [];

            foreach (var (key, keyNode, node) in yaml.Entries(fields, errors))
            {
                if (!OptionKeys.Contains(key))
                {
                    errors.Add(new($"unknown key '{key}' in option '{name}'; expected {WorkflowSchema.Expected(OptionKeys)}", yaml.Location(keyNode)));
                    continue;
                }

                if (YamlSource.IsNull(node))
                {
                    continue;
                }

                switch (key)
                {
                    case "description" when YamlSource.Scalar(node!) is { } text:
                        description = text;
                        break;

                    case "type" when YamlSource.Scalar(node!) is { } text && TypeNames.Contains(text):
                        type = (ExtensionOptionType)TypeNames.IndexOf(text);
                        break;

                    case "required" when YamlSource.Scalar(node!) is { } text && bool.TryParse(text, out var parsed):
                        required = parsed;
                        break;

                    case "values" when node is YamlSequence { Count: > 0 } sequence && sequence.All(x => YamlSource.Scalar(x) != null):
                        values = [.. sequence.Select(x => YamlSource.Scalar(x)!)];
                        break;

                    case "default":
                        defaultValue = node;
                        break;

                    default:
                        errors.Add(new($"'{key}' of option '{name}' must be {key switch { "description" => "a string", "type" => WorkflowSchema.Expected(TypeNames), "required" => "true or false", _ => "a list of strings" }}", yaml.Location(node!)));
                        break;
                }
            }

            if (errors.Count > count)
            {
                continue;
            }

            if (description == null || type == null)
            {
                errors.Add(new($"option '{name}' needs a '{(description == null ? "description" : "type")}'", yaml.Location(nameNode)));
                continue;
            }

            if (required && defaultValue != null)
            {
                errors.Add(new($"option '{name}' is required, so its default is never used", yaml.Location(nameNode)));
                continue;
            }

            if (!values.IsEmpty && type is not (ExtensionOptionType.String or ExtensionOptionType.List))
            {
                errors.Add(new($"'values' is only valid with the types 'string' and 'list' (option '{name}')", yaml.Location(nameNode)));
                continue;
            }

            var option = new ExtensionOption(name, type.Value, description, defaultValue, required, values);

            // The content of a data file is only known with the site.
            if (defaultValue != null && !(type == ExtensionOptionType.Data && YamlSource.Scalar(defaultValue) != null) && !TryRead(option, yaml, defaultValue, null, out _, out var error))
            {
                errors.Add(new($"the default of option '{name}' {error}", yaml.Location(defaultValue)));
                continue;
            }

            options.Add(option);
        }
    }

    private static void ReadSteps(YamlSource yaml, YamlMapping mapping, ImmutableArray<(string, YamlElement, YamlMapping)>.Builder steps, List<WorkflowValidationError> errors)
    {
        foreach (var (name, nameNode, value) in yaml.Entries(mapping, errors))
        {
            if (!WorkflowSchema.IsValidStepName(name))
            {
                errors.Add(new($"invalid step name '{name}': use lowercase letters, digits and dashes", yaml.Location(nameNode)));
            }
            else if (name == AssetsStep)
            {
                errors.Add(new($"'{AssetsStep}' is the step that Douze adds for the 'assets' folder; use another name", yaml.Location(nameNode)));
            }
            else if (BuiltInSteps.Registry.ContainsKey(name))
            {
                // 'after: markdown' in the manifest is always the built-in step.
                errors.Add(new($"step '{name}' has the name of a built-in step; use another name", yaml.Location(nameNode)));
            }
            else if (value is not YamlMapping fields)
            {
                errors.Add(new($"step '{name}' must be a mapping of fields", yaml.Location(value ?? nameNode)));
            }
            else
            {
                steps.Add((name, nameNode, fields));
            }
        }
    }

    /// <summary>
    /// The value of an option, or false with what is wrong with it (<c>must be true or false</c>).
    /// </summary>
    /// <param name="option">The option.</param>
    /// <param name="yaml">The file that sets it.</param>
    /// <param name="node">The value that the file has.</param>
    /// <param name="readData">Reads a data file of the site; it throws a <see cref="DouzeException"/> with what is wrong with it.</param>
    /// <param name="value">The value.</param>
    /// <param name="error">What is wrong.</param>
    public static bool TryRead(ExtensionOption option, YamlSource yaml, YamlElement node, Func<string, Node?>? readData, out Node? value, out string? error)
    {
        value = null;
        error = null;
        var text = YamlSource.Scalar(node);
        var plain = node is YamlValue { IsPlain: true };

        switch (option.Type)
        {
            case ExtensionOptionType.String:
                value = text == null ? null : NodeValue.Create(text);
                error = "must be a string";
                break;

            case ExtensionOptionType.Boolean:
                value = plain && bool.TryParse(text, out var boolean) ? NodeValue.Create(boolean) : null;
                error = "must be true or false";
                break;

            case ExtensionOptionType.Integer:
                value = plain && int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer) ? NodeValue.Create(integer) : null;
                error = "must be an integer";
                break;

            case ExtensionOptionType.Number:
                value = plain && decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) ? NodeValue.Create(number) : null;
                error = "must be a number";
                break;

            case ExtensionOptionType.List:
                var items = text != null ? [text] : node is YamlSequence sequence ? sequence.Select(YamlSource.Scalar).ToArray() : [null];

                if (items.All(x => x != null))
                {
                    var array = new NodeArray();

                    foreach (var item in items)
                    {
                        array.Add(NodeValue.Create(item!));
                    }

                    value = array;
                }

                error = "must be a string or a list of strings";
                break;

            case ExtensionOptionType.Mapping:
                value = node is YamlMapping ? ToNode(yaml, node) : null;
                error = "must be a mapping";
                break;

            case ExtensionOptionType.Data:
                error = "must be the path of a data file, a mapping or a list";

                if (text == null)
                {
                    value = ToNode(yaml, node);
                }
                else if (readData != null)
                {
                    try
                    {
                        value = readData(text);
                        error = $"names an empty data file ('{text}')";
                    }
                    catch (DouzeException e)
                    {
                        error = e.Message;
                    }
                }

                break;
        }

        if (value != null && !option.Values.IsEmpty)
        {
            var unknown = (value is NodeArray list ? list.Select(x => ((NodeValue<string>)x!).Value) : [((NodeValue<string>)value).Value]).FirstOrDefault(x => !option.Values.Contains(x));

            if (unknown != null)
            {
                error = $"must be {WorkflowSchema.Expected(option.Values)}, not '{unknown}'{WorkflowValidationException.Suggest(unknown, option.Values)}";
                value = null;
            }
        }

        if (value != null)
        {
            error = null;
        }

        return value != null;
    }

    // A repeated key is an error of the whole value.
    private static Node? ToNode(YamlSource yaml, YamlElement node)
    {
        var errors = new List<WorkflowValidationError>();
        var value = yaml.ToNode(node, errors);
        return errors.Count == 0 ? value : null;
    }

    [GeneratedRegex("^[a-z][a-z0-9_-]*$")]
    private static partial Regex OptionName();
}
