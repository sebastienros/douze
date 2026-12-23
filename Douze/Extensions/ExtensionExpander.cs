using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Workflow;
using Douze.Workflow.Yaml;

namespace Douze.Extensions;

/// <summary>
/// Adds the steps of the extensions to the workflow of a site, as ordinary steps named <c>&lt;extension&gt;-&lt;step&gt;</c>.
/// </summary>
/// <remarks>
/// A step of a manifest has the fields of a step of <c>douze.yml</c>, and says where it goes:
/// <list type="bullet">
/// <item><c>after: markdown</c>: it receives what the step that uses <c>markdown</c> emits, and what followed that step
/// now follows it. The steps of several extensions after the same step run in the order of <c>douze.yml</c>.</item>
/// <item><c>before: layout</c>: it receives what entered the step that uses <c>layout</c>, which receives its files.</item>
/// <item><c>into: write</c>: the files it makes (from its <c>inputs</c> or <c>needs</c>) join those entering <c>write</c>.</item>
/// <item><c>needs</c> alone: a branch, such as a check.</item>
/// </list>
/// A position is a built-in step or an earlier step of the extension. In every field but <c>run</c>,
/// <c>${{ options.name }}</c> is the value of an option.
/// </remarks>
internal sealed partial class ExtensionExpander
{
    /// <summary>
    /// How long a command of an extension has for each file, group or run when its manifest does not say: the site, which
    /// cannot edit the manifest, must not wait forever.
    /// </summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The built-in steps that a manifest can use: those that run no program and read files through the site. The hover
    /// steps download and start language servers, with options that choose which ones: an extension that uses them would
    /// run code while it says that it runs no command. A new step is added here once this was checked.
    /// </summary>
    internal static readonly FrozenSet<string> AllowedSteps = FrozenSet.Create(StringComparer.Ordinal,
        "data", "frontmatter", "parse", "markdown", "headings", "paginate", "permalink", "collect", "liquid", "layout", "images", "image-map",
        "pictures", "social-image", "write", "localize", "replace", "fork", "highlight", "dotnet-api", "check-code", "links", "check-links", "minisearch");

    private static readonly ImmutableArray<string> PositionKeys = ["after", "before", "into"];

    private readonly WorkflowEnvironment _environment;
    private readonly string _sourceDirectory;
    private readonly List<StepDefinition> _steps;
    private readonly List<WorkflowValidationError> _errors = [];

    // The step that was last inserted after a step.
    private readonly Dictionary<string, string> _tails = new(StringComparer.Ordinal);

    private ExtensionExpander(WorkflowDefinition workflow, string sourceDirectory, WorkflowEnvironment environment)
    {
        _environment = environment;
        _sourceDirectory = sourceDirectory;
        _steps = [.. workflow.Steps];
    }

    /// <summary>
    /// The workflow with the steps of <paramref name="extensions"/>, and the extensions with the names of their steps.
    /// </summary>
    /// <exception cref="WorkflowValidationException">Every error of the steps of the manifests and of their positions.</exception>
    public static (WorkflowDefinition Workflow, ImmutableArray<SiteExtension> Extensions) Expand(WorkflowDefinition workflow, IReadOnlyList<SiteExtension> extensions, string sourceDirectory, WorkflowEnvironment environment)
    {
        var expander = new ExtensionExpander(workflow, sourceDirectory, environment);
        var expanded = extensions.Select(expander.Add).ToImmutableArray();

        return expander._errors.Count == 0
            ? (workflow with { Steps = [.. expander._steps] }, expanded)
            : throw new WorkflowValidationException(expander._errors);
    }

    /// <summary>
    /// The steps of a manifest, with their positions dropped: what the check of a sample validates.
    /// </summary>
    /// <exception cref="WorkflowValidationException">Every error of the steps.</exception>
    public static ImmutableArray<StepDefinition> ReadSteps(SiteExtension extension, WorkflowEnvironment environment)
    {
        var expander = new ExtensionExpander(new WorkflowDefinition([], null), "", environment);
        var steps = extension.Manifest.Steps.Select(x => expander.Read(extension, x.Name, x.NameNode, x.Fields).Step).ToImmutableArray();
        return expander._errors.Count == 0 ? steps : throw new WorkflowValidationException(expander._errors);
    }

    private SiteExtension Add(SiteExtension extension)
    {
        // The site's steps that each built-in position can mean: not those that extensions added.
        var names = new List<string>();
        var skipped = new Dictionary<string, ImmutableArray<string>>(StringComparer.Ordinal);
        var skippedBefore = new Dictionary<string, string>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (localName, nameNode, fields) in extension.Manifest.Steps)
        {
            var count = _errors.Count;
            var (step, position, target, needs) = Read(extension, localName, nameNode, fields);

            if (_errors.Count > count)
            {
                continue;
            }

            // After a step that is not enabled and goes before another one: before that one.
            if (position == "after" && skippedBefore.TryGetValue(target!, out var next))
            {
                (position, target) = ("before", next);
            }

            string[] Resolve(string anchor, bool tail) => ResolveAnchor(extension, names, skipped, used, anchor, tail, step.Location);

            var needed = needs.SelectMany(x => Resolve(x, tail: true)).ToList();

            // 'before' and 'into' are the step itself, whatever other extensions put after it.
            var targets = target == null ? [] : Resolve(target, tail: position == "after");

            if (_errors.Count > count)
            {
                continue;
            }

            if (target != null && (targets.Length == 0 || targets.Length > 1 && position != "after"))
            {
                _errors.Add(new($"step '{localName}' goes {position} '{target}', which is not enabled", step.Location));
                continue;
            }

            if (!step.Enabled)
            {
                // What followed it follows what it followed.
                if (position == "before")
                {
                    skippedBefore[localName] = target!;
                }

                skipped[localName] = position switch
                {
                    "after" => [.. targets],
                    "before" => [.. targets.SelectMany(x => _steps.Single(s => s.Name == x).Needs)],
                    _ => [.. needed],
                };
                names.Add(localName);
                continue;
            }

            Insert(step, position, targets, needed);
            names.Add(localName);
        }

        if (extension.AssetsFolder is { } assets)
        {
            var root = $"{extension.Mount.FullName}assets";
            var step = new StepDefinition
            {
                Name = $"{extension.Name}-{ExtensionManifest.AssetsStep}",
                Inputs = [root + "/**"],
                Uses = "permalink",
                With = new NodeObject { ["root"] = NodeValue.Create(root), ["move-to"] = NodeValue.Create(assets) },
                Location = extension.Reference.Location,
                Extension = extension.Name,
            };

            var count = _errors.Count;
            var write = ResolveAnchor(extension, names, skipped, used, "write", tail: false, extension.Reference.Location);

            if (_errors.Count == count)
            {
                Insert(step, "into", write, []);
            }
        }

        foreach (var (anchor, _) in extension.Reference.At)
        {
            if (!used.Contains(anchor))
            {
                var expected = Anchors(extension).ToImmutableArray();
                _errors.Add(new($"'at' of extension '{extension.Name}' has '{anchor}', which is not a position of the extension{(expected.IsEmpty ? "; it has none" : $"; expected {WorkflowSchema.Expected(expected)}")}", extension.Reference.Location));
            }
        }

        return extension with { Steps = [.. _steps.Where(x => x.Extension == extension.Name).Select(x => x.Name)] };
    }

    // The built-in positions of a manifest.
    private static IEnumerable<string> Anchors(SiteExtension extension)
    {
        var positions = extension.Manifest.Steps
            .SelectMany(x => x.Fields)
            .Where(x => x.Key is YamlValue { Value: "after" or "before" or "into" or "needs" })
            .SelectMany(x => x.Value is YamlSequence sequence ? sequence : (IEnumerable<YamlElement>)[x.Value])
            .Select(YamlSource.Scalar)
            .OfType<string>()
            .Where(BuiltInSteps.Registry.ContainsKey);

        return (extension.AssetsFolder == null ? positions : positions.Append("write")).Distinct().Order(StringComparer.Ordinal);
    }

    private void Insert(StepDefinition step, string? position, string[] targets, List<string> needed)
    {
        switch (position)
        {
            case "after":
                // What the step needs besides its target stays before it.
                var upstream = Upstream(needed);

                for (var i = 0; i < _steps.Count; i++)
                {
                    if (!upstream.Contains(_steps[i].Name) && _steps[i].Needs.Any(targets.Contains))
                    {
                        _steps[i] = _steps[i] with { Needs = [.. _steps[i].Needs.Select(x => targets.Contains(x) ? step.Name : x).Distinct()] };
                    }
                }

                foreach (var target in targets)
                {
                    _tails[target] = step.Name;
                }

                _steps.Insert(targets.Max(IndexOf) + 1, step with { Needs = [.. targets.Concat(needed).Distinct()] });
                break;

            case "before":
                var index = IndexOf(targets[0]);
                var before = _steps[index];

                // It takes everything that entered the step, the source files included.
                _steps[index] = before with { Needs = [step.Name], Inputs = [] };
                _steps.Insert(index, step with { Needs = [.. before.Needs.Concat(needed).Distinct()], Inputs = [.. before.Inputs, .. step.Inputs] });
                break;

            case "into":
                var into = IndexOf(targets[0]);
                _steps[into] = _steps[into] with { Needs = [.. _steps[into].Needs, step.Name] };
                _steps.Insert(into, step with { Needs = [.. needed.Distinct()] });
                break;

            default:
                _steps.Insert(needed.Count == 0 ? _steps.Count : needed.Max(IndexOf) + 1, step with { Needs = [.. needed.Distinct()] });
                break;
        }
    }

    /// <summary>
    /// <paramref name="names"/> and every step they need, directly or not.
    /// </summary>
    private HashSet<string> Upstream(IEnumerable<string> names)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>(names);

        while (pending.TryPop(out var name))
        {
            // A need that does not exist is reported with the graph.
            if (result.Add(name) && _steps.Find(x => x.Name == name) is { } step)
            {
                foreach (var need in step.Needs)
                {
                    pending.Push(need);
                }
            }
        }

        return result;
    }

    private int IndexOf(string name) => _steps.FindIndex(x => x.Name == name);

    /// <summary>
    /// The steps that a position means: an earlier step of the extension, or the step of the site that uses the built-in
    /// step, and with <paramref name="tail"/> what extensions already inserted after it. Several only for a step of the extension that is not
    /// enabled and had several needs. Empty after adding an error.
    /// </summary>
    private string[] ResolveAnchor(SiteExtension extension, List<string> names, Dictionary<string, ImmutableArray<string>> skipped, HashSet<string> used, string anchor, bool tail, SourceLocation? location)
    {
        string Tail(string name) => tail ? LastAfter(name) : name;

        if (skipped.TryGetValue(anchor, out var instead))
        {
            return [.. instead.Select(Tail)];
        }

        if (names.Contains(anchor))
        {
            return [Tail($"{extension.Name}-{anchor}")];
        }

        var own = extension.Manifest.Steps.Select(x => x.Name).ToArray();

        if (!BuiltInSteps.Registry.ContainsKey(anchor))
        {
            _errors.Add(new(own.Contains(anchor)
                ? $"step '{anchor}' is defined after the step that refers to it; move it before"
                : $"'{anchor}' is neither a built-in step nor a step of extension '{extension.Name}'{WorkflowValidationException.Suggest(anchor, own.Concat(BuiltInSteps.Registry.Keys))}", location));
            return [];
        }

        used.Add(anchor);

        if (extension.Reference.At.TryGetValue(anchor, out var chosen))
        {
            if (_steps.Any(x => x.Name == chosen))
            {
                return [Tail(chosen)];
            }

            _errors.Add(new($"'at' of extension '{extension.Name}' names unknown step '{chosen}'{WorkflowValidationException.Suggest(chosen, _steps.Select(x => x.Name))}", extension.Reference.Location));
            return [];
        }

        var candidates = _steps.Where(x => x.Extension == null && x.Uses == anchor).Select(x => x.Name).ToArray();

        if (candidates.Length == 1 || candidates.Contains(anchor))
        {
            return [Tail(candidates.Length == 1 ? candidates[0] : anchor)];
        }

        _errors.Add(new($"extension '{extension.Name}' has a step that goes with the step that uses '{anchor}', and the workflow has {(candidates.Length == 0 ? "none" : $"several ({string.Join(", ", candidates)})")}; name the step to use: at: {{ {anchor}: {(candidates.Length == 0 ? "<step>" : candidates[0])} }}", extension.Reference.Location));
        return [];
    }

    private string LastAfter(string name)
    {
        while (_tails.TryGetValue(name, out var next))
        {
            name = next;
        }

        return name;
    }

    /// <summary>
    /// Reads a step of a manifest: its fields with the values of the options, and its position.
    /// </summary>
    private (StepDefinition Step, string? Position, string? Target, ImmutableArray<string> Needs) Read(SiteExtension extension, string localName, YamlElement nameNode, YamlMapping fields)
    {
        var yaml = extension.Manifest.Yaml;
        var name = $"{extension.Name}-{localName}";
        var location = yaml.Location(nameNode);
        var kept = new List<KeyValuePair<YamlElement, YamlElement>>();
        string? position = null, target = null;
        ImmutableArray<string> needs = [];

        foreach (var (key, value) in fields)
        {
            var field = YamlSource.Scalar(key);

            if (field is "run")
            {
                if (YamlSource.Scalar(value)?.Contains("${{", StringComparison.Ordinal) == true)
                {
                    _errors.Add(new("'run' cannot reference options, which the shell would interpret; pass them with 'env', or with 'with' to a worker", yaml.Location(value)));
                }

                kept.Add(new(key, value));
            }
            else if (field is "cwd" or "version")
            {
                _errors.Add(new(field == "cwd" ? "'cwd' is not valid in an extension: its commands run in its folder" : "'version' is not valid in a step of an extension: the version of the manifest is used", yaml.Location(key)));
            }
            else if (field != null && PositionKeys.Contains(field))
            {
                if (YamlSource.Scalar(value) is not { } text)
                {
                    _errors.Add(new($"'{field}' must be the name of a built-in step or of a step of the extension", yaml.Location(value)));
                }
                else if (position != null)
                {
                    _errors.Add(new($"step '{localName}' has both '{position}' and '{field}'; use one", yaml.Location(key)));
                }
                else
                {
                    (position, target) = (field, text);
                }
            }
            else if (field == "needs")
            {
                var items = value is YamlSequence sequence ? [.. sequence] : (IReadOnlyList<YamlElement>)[value];

                if (items.Any(x => YamlSource.Scalar(x) == null))
                {
                    _errors.Add(new("'needs' must be a string or a list of strings", yaml.Location(value)));
                }
                else
                {
                    needs = [.. items.Select(x => YamlSource.Scalar(x)!)];
                }
            }
            else if (field == "env" && value is YamlMapping variables)
            {
                // Text for the command: without a value it is empty, and Liquid markup in it is not a template.
                kept.Add(new(key, new YamlMapping([.. variables.Select(x => new KeyValuePair<YamlElement, YamlElement>(x.Key, Substitute(extension, x.Value, env: true)))], value.Line, value.Column)));
            }
            else
            {
                var substituted = Substitute(extension, value);

                // Without a value, an option that enables a step does not.
                kept.Add(new(key, field == "enabled" && !YamlSource.IsNull(value) && YamlSource.IsNull(substituted) ? new YamlValue("false", isPlain: true, value.Line, value.Column) : substituted));
            }
        }

        var step = WorkflowLoader.ReadStep(yaml, name, nameNode, new YamlMapping(kept, fields.Line, fields.Column), _environment, _errors);

        foreach (var pattern in step.Inputs.Concat(step.Sources).Where(x => FPath.HasParentSegment(x.TrimStart('!').Replace('\\', '/'))))
        {
            _errors.Add(new($"'{pattern}' leaves the source folder of the site", location));
        }

        if (position == null && needs.IsEmpty && step.Inputs.IsEmpty)
        {
            _errors.Add(new($"step '{localName}' needs a position: 'after', 'before', 'into' or 'needs'", location));
        }
        else if (position == "into" && needs.IsEmpty && step.Inputs.IsEmpty)
        {
            _errors.Add(new($"step '{localName}' has 'into' and nothing to read; add 'inputs' or 'needs'", location));
        }

        if (step.Uses != null && BuiltInSteps.Registry.ContainsKey(step.Uses) && !AllowedSteps.Contains(step.Uses))
        {
            _errors.Add(new($"an extension cannot use the step '{step.Uses}', which downloads and runs programs; the site adds it to its own steps", location));
        }

        step = step with { Extension = extension.Name };

        if (step.IsCommand)
        {
            step = step with
            {
                WorkingDirectory = _sourceDirectory.Length == 0 ? null : Path.GetRelativePath(_sourceDirectory, extension.Folder).Replace(Path.DirectorySeparatorChar, '/'),
                Version = extension.Manifest.Version,
                Timeout = step.Timeout ?? DefaultTimeout,

                // Every file of the extension: its command can read any of them.
                Sources = [$"{extension.Mount.FullName}**", $"!{extension.Mount.FullName}{ExtensionManifest.FileName}", "!**/{node_modules,__pycache__,.git}/**", .. step.Sources],
                With = step.Mode == CommandMode.Worker && step.With.Count == 0 ? extension.Options : step.With,
            };
        }

        return (step, position, target, needs);
    }

    /// <summary>
    /// Replaces the references of a node: a scalar that is a reference becomes the value of the option, with its type (a
    /// list in a list adds its items, nothing adds none), and a reference inside a text its text. With
    /// <paramref name="env"/>, always text, in which Liquid markup is escaped.
    /// </summary>
    private YamlElement Substitute(SiteExtension extension, YamlElement node, bool env = false)
    {
        switch (node)
        {
            case YamlMapping mapping:
                return new YamlMapping([.. mapping.Select(x => new KeyValuePair<YamlElement, YamlElement>(x.Key, Substitute(extension, x.Value)))], node.Line, node.Column);

            case YamlSequence sequence:
                var items = new List<YamlElement>();

                foreach (var item in sequence)
                {
                    var value = Substitute(extension, item);

                    if (item is YamlValue && value is YamlSequence list)
                    {
                        items.AddRange(list);
                    }
                    else if (YamlSource.IsNull(value) && !YamlSource.IsNull(item))
                    {
                        continue;
                    }
                    else
                    {
                        items.Add(value);
                    }
                }

                return new YamlSequence(items, node.Line, node.Column);

            case YamlValue { Value: var text } scalar when text.Contains("${{", StringComparison.Ordinal):
                var match = Reference().Match(text);

                if (!env && match.Success && match.Length == text.Length)
                {
                    return TryResolve(extension, match.Groups[1].Value, node, out var whole) ? ToElement(whole, node.Line, node.Column) : node;
                }

                var replaced = Reference().Replace(text, x =>
                {
                    if (!TryResolve(extension, x.Groups[1].Value, node, out var value))
                    {
                        return "";
                    }

                    if (value is NodeObject or NodeArray)
                    {
                        _errors.Add(new($"'{x.Value}' is a {(value is NodeArray ? "list" : "mapping")}, which cannot be part of a text", extension.Manifest.Yaml.Location(node)));
                        return "";
                    }

                    return env ? Markup().Replace(Text(value), "{{ '$0' }}") : Text(value);
                });

                if (Reference().Replace(text, "").Contains("${{", StringComparison.Ordinal))
                {
                    _errors.Add(new($"invalid reference in '{text}'; use ${{{{ options.<name> }}}}, ${{{{ extension.path }}}} or ${{{{ extension.assets }}}}", extension.Manifest.Yaml.Location(node)));
                }

                return new YamlValue(replaced, !env && scalar.IsPlain && replaced.Length > 0, node.Line, node.Column);

            default:
                return node;
        }
    }

    private bool TryResolve(SiteExtension extension, string name, YamlElement node, out Node? value)
    {
        value = null;

        switch (name)
        {
            case "extension.path":
                value = NodeValue.Create(extension.Mount.FullName.TrimEnd('/'));
                return true;

            case "extension.assets":
                value = NodeValue.Create(extension.AssetsFolder ?? "");
                return true;
        }

        var segments = name.Split('.');

        if (segments[0] != "options" || segments.Length < 2)
        {
            _errors.Add(new($"unknown reference '{name}'; expected 'options.<name>', 'extension.path' or 'extension.assets'", extension.Manifest.Yaml.Location(node)));
            return false;
        }

        if (extension.Manifest.Options.All(x => x.Name != segments[1]))
        {
            _errors.Add(new($"extension '{extension.Name}' has no option '{segments[1]}'{WorkflowValidationException.Suggest(segments[1], extension.Manifest.Options.Select(x => x.Name))}", extension.Manifest.Yaml.Location(node)));
            return false;
        }

        value = extension.Options;

        foreach (var segment in segments.Skip(1))
        {
            value = value is NodeObject obj ? obj[segment] : null;
        }

        return true;
    }

    private static string Text(Node? value) => value switch
    {
        null => "",
        NodeValue<string> s => s.Value,
        NodeValue<bool> b => b.Value ? "true" : "false",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    private static YamlElement ToElement(Node? value, int line, int column) => value switch
    {
        null => new YamlValue("null", isPlain: true, line, column),
        NodeObject obj => new YamlMapping([.. obj.Select(x => new KeyValuePair<YamlElement, YamlElement>(new YamlValue(x.Key, isPlain: false, line, column), ToElement(x.Value, line, column)))], line, column),
        NodeArray array => new YamlSequence([.. array.Select(x => ToElement(x, line, column))], line, column),
        NodeValue<string> s => new YamlValue(s.Value, isPlain: false, line, column),
        _ => new YamlValue(Text(value), isPlain: true, line, column),
    };

    [GeneratedRegex(@"\$\{\{\s*([A-Za-z0-9_.-]+)\s*\}\}")]
    private static partial Regex Reference();

    [GeneratedRegex(@"\{[{%]")]
    private static partial Regex Markup();
}
