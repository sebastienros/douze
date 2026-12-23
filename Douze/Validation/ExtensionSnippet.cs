using Douze.Extensions;
using Douze.Nodes;
using Douze.Workflow;
using Douze.Workflow.Yaml;

namespace Douze.Validation;

/// <summary>
/// Checks an <c>extension.yml</c> sample: the manifest, the fields of its steps with the defaults of its options, and,
/// when every option has a default, the options of its built-in steps. The positions are not checked: they depend on the
/// workflow of a site.
/// </summary>
internal static class ExtensionSnippet
{
    // What 'enabled' expressions see: the same on every machine, so that the result does not depend on it.
    private static readonly WorkflowEnvironment Environment = new("other", "other", new Dictionary<string, string>(), watch: false);

    /// <param name="code">The sample, valid YAML.</param>
    public static async ValueTask<IReadOnlyList<CodeError>> CheckAsync(string code)
    {
        try
        {
            var manifest = ExtensionManifest.Load(code, ExtensionManifest.FileName);
            var options = new NodeObject();

            foreach (var option in manifest.Options)
            {
                options[option.Name] = option.Default != null && ExtensionManifest.TryRead(option, manifest.Yaml, option.Default, null, out var value, out _) ? value : null;
            }

            var source = new ExtensionSource(ExtensionSourceKind.Local, "./", "./", "");
            var reference = new ExtensionReference(manifest.Name, source, new SourceLocation(ExtensionManifest.FileName, 1, 1)) { Yaml = manifest.Yaml };
            var steps = ExtensionExpander.ReadSteps(new SiteExtension(reference, manifest, "", options, new NodeObject(), null), Environment);

            if (manifest.Options.All(x => options[x.Name] != null))
            {
                foreach (var step in steps)
                {
                    await StepFactory.Create(step).DisposeAsync();
                }
            }

            return [];
        }
        catch (WorkflowValidationException e)
        {
            return [.. e.Errors.Select(x => new CodeError(x.Location?.Line ?? 0, x.Location?.Column ?? 0, x.Message))];
        }
    }
}
