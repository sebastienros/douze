using System.Collections.Immutable;
using Douze.Markdown;
using Douze.Samples;

namespace Douze.Workflow.Yaml;

/// <summary>
/// The <c>samples</c> section.
/// </summary>
internal static partial class WorkflowLoader
{
    private static readonly ImmutableArray<string> SamplesKeys = ["pages", "timeout", "sources", "languages"];

    private static readonly ImmutableArray<string> SampleLanguageKeys = ["run", "check", "default", "file", "hide", "timeout"];

    /// <summary>
    /// The Markdown options with the samples, which say what is hidden in the fences. Without a <c>markdown</c> section
    /// they are still <see cref="MarkdownOptions.None"/>: declaring samples changes no page.
    /// </summary>
    private static MarkdownOptions? WithSamples(MarkdownOptions? markdown, SamplesOptions? samples) =>
        samples == null ? markdown : (markdown ?? MarkdownOptions.None) with { Samples = samples };

    /// <summary>
    /// Reads the <c>samples</c> section. Without a value, it is the same as no section.
    /// </summary>
    private static SamplesOptions? ReadSamples(YamlSource yaml, YamlElement? node, List<WorkflowValidationError> errors)
    {
        if (YamlSource.IsNull(node))
        {
            return null;
        }

        var samples = SamplesOptions.Default;

        foreach (var (key, _, value) in Section(yaml, node!, "samples", SamplesKeys, errors))
        {
            switch (key)
            {
                case "pages":
                    if (ReadNames(yaml, value, key, errors) is { } pages)
                    {
                        try
                        {
                            samples = samples with { Pages = GlobSet.Parse(pages.Select(x => x.Name)) };
                        }
                        catch (FormatException e)
                        {
                            errors.Add(new(e.Message, yaml.Location(value)));
                        }
                    }

                    break;

                case "timeout":
                    samples = samples with { Timeout = ReadDuration(yaml, value, errors) ?? samples.Timeout };
                    break;

                case "sources":
                    if (ReadNames(yaml, value, key, errors) is { } sources)
                    {
                        samples = samples with { Sources = [.. sources.Select(x => x.Name)] };
                    }

                    break;

                case "languages":
                    if (value is not YamlMapping mapping)
                    {
                        errors.Add(new("'languages' must be a mapping of fence languages to commands", yaml.Location(value)));
                        break;
                    }

                    foreach (var (language, languageNode, settings) in yaml.Entries(mapping, errors))
                    {
                        if (ReadSampleLanguage(yaml, language, languageNode, settings, errors) is { } read)
                        {
                            samples = samples with { Languages = samples.Languages.SetItem(language, read) };
                        }
                    }

                    break;
            }
        }

        return samples;
    }

    private static SampleLanguage? ReadSampleLanguage(YamlSource yaml, string language, YamlElement languageNode, YamlElement? node, List<WorkflowValidationError> errors)
    {
        var name = $"samples.languages.{language}";
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        TimeSpan? timeout = null;

        // 'python: python3 {file}' is the command that runs the samples.
        if (!YamlSource.IsNull(node) && YamlSource.Scalar(node!) is { } command)
        {
            values["run"] = command;
            CheckCommand("run", command, node!);
        }
        else if (!YamlSource.IsNull(node))
        {
            foreach (var (key, _, value) in Section(yaml, node!, name, SampleLanguageKeys, errors))
            {
                if (key == "timeout")
                {
                    timeout = ReadDuration(yaml, value, errors);
                    continue;
                }

                if (ReadString(yaml, value, key, errors) is not { } text)
                {
                    continue;
                }

                values[key] = text;

                switch (key)
                {
                    case "run" or "check":
                        CheckCommand(key, text, value);
                        break;

                    case "default" when text is not ("run" or "check" or "skip"):
                        errors.Add(new("'default' must be 'run', 'check' or 'skip'", yaml.Location(value)));
                        break;

                    case "file" when text.Length == 0 || text.IndexOfAny(['/', '\\']) >= 0 || text is "." or "..":
                        errors.Add(new("'file' must be a file name", yaml.Location(value)));
                        break;

                    case "hide" when string.IsNullOrWhiteSpace(text) || text != text.Trim():
                        errors.Add(new("'hide' must be the characters that hidden lines start with, without spaces around them", yaml.Location(value)));
                        break;
                }
            }
        }

        var run = values.GetValueOrDefault("run");
        var check = values.GetValueOrDefault("check");

        if (run == null && check == null)
        {
            errors.Add(new($"'{name}' needs 'run' or 'check', a command such as 'python3 {{file}}'", yaml.Location(languageNode)));
            return null;
        }

        var action = values.GetValueOrDefault("default") switch
        {
            "run" => SampleAction.Run,
            "check" => SampleAction.Check,
            "skip" => SampleAction.Skip,
            _ => run != null ? SampleAction.Run : SampleAction.Check,
        };

        if (action == SampleAction.Run && run == null || action == SampleAction.Check && check == null)
        {
            errors.Add(new($"'{name}' has no '{values["default"]}' command, its 'default'", yaml.Location(languageNode)));
        }

        return new SampleLanguage(run, check, action, values.GetValueOrDefault("file") ?? SamplesOptions.DefaultFile(language), values.GetValueOrDefault("hide"), timeout);

        void CheckCommand(string key, string text, YamlElement value)
        {
            if (!text.Contains("{file}", StringComparison.Ordinal) && !SampleLanguage.IsBatch(text))
            {
                errors.Add(new($"the '{key}' command of '{name}' must contain {{file}}, the file of the sample", yaml.Location(value)));
            }
        }
    }

    private static TimeSpan? ReadDuration(YamlSource yaml, YamlElement node, List<WorkflowValidationError> errors)
    {
        if (YamlSource.Scalar(node) is { } text && WorkflowSchema.TryParseDuration(text, out var duration))
        {
            return duration;
        }

        errors.Add(new($"invalid timeout '{YamlSource.Scalar(node)}'; use 30s, 5m or 1h", yaml.Location(node)));
        return null;
    }
}
