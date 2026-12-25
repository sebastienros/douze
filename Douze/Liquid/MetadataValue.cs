using System.Text.Encodings.Web;
using Douze.ApiReference;
using Douze.Nodes;
using Douze.Workflow;
using Fluid;
using Fluid.Values;

namespace Douze.Liquid;

/// <summary>
/// The model of a render: resolves names through the <see cref="ScopeSet"/> and records dependencies in the
/// <see cref="DependencyTracker"/> found in the context's ambient values.
/// </summary>
internal sealed class MetadataValue : FluidValue
{
    private readonly NodeObject? _fallback;

    // fallback: Values with the lowest precedence, such as the front matter of a layout.
    public MetadataValue(Metadata metadata, NodeObject? fallback = null)
    {
        Metadata = metadata;
        _fallback = fallback;
    }

    public Metadata Metadata { get; }

    public override FluidValues Type => FluidValues.Dictionary;

    /// <summary>
    /// Resolves <paramref name="name"/>. With <see cref="AmbientKeys.Strict"/> set, a name that resolves to nothing is
    /// an error rather than nil (<c>with.strict</c> of the <c>liquid</c> step).
    /// </summary>
    /// <exception cref="DouzeException">Strict mode and <paramref name="name"/> is not defined.</exception>
    public override ValueTask<FluidValue> GetValueAsync(string name, TemplateContext context)
    {
        var value = GetValueOrNil(name, context);

        if (value.IsNil() && context.AmbientValues.TryGetValue(AmbientKeys.Strict, out var strict) && strict is true)
        {
            throw new DouzeException($"undefined variable '{name}'");
        }

        return new(value);
    }

    /// <summary>
    /// Resolves <paramref name="name"/>, nil when it is not defined, even in strict mode.
    /// </summary>
    public FluidValue GetValueOrNil(string name, TemplateContext context)
    {
        var scopes = context.AmbientValues.TryGetValue(AmbientKeys.Scopes, out var s) && s is ScopeSet scopeSet ? scopeSet : ScopeSet.Empty;
        var deps = context.AmbientValues.TryGetValue(AmbientKeys.Dependencies, out var d) ? d as DependencyTracker : null;

        // Each step that makes an API reference publishes its own: the page reads the one it has, or none when it could be
        // any of them.
        if (name == ApiReferences.SiteKey && !Metadata.Own.ContainsKey(name) && ApiReferences.Of(Metadata, scopes, deps, out var all) is var references && all.Count > 0)
        {
            return references.Count == 1 ? NodeValues.ToFluidValue(references[0].Value, references[0].Recorder) : NilValue.Instance;
        }

        // The unit depends on what the template reads of a value from the scopes, not on all of it.
        if (scopes.TryResolveTracked(Metadata, name, _fallback, deps, out var node, out var recorder))
        {
            return NodeValues.ToFluidValue(node, recorder);
        }

        return NilValue.Instance;
    }

    public override ValueTask<FluidValue> GetIndexAsync(FluidValue index, TemplateContext context)
    {
        return GetValueAsync(index.ToStringValue(context), context);
    }

    // Enumerating would mean reading every scope without tracking: not supported.
    public override async IAsyncEnumerable<FluidValue> EnumerateAsync(TemplateContext context)
    {
        await Task.CompletedTask;
        yield break;
    }

    public override bool Equals(FluidValue other) => other is MetadataValue metadata && ReferenceEquals(metadata.Metadata, Metadata);

    public override bool ToBooleanValue(TemplateContext context) => true;

    public override decimal ToNumberValue(TemplateContext context) => 0;

    public override string ToStringValue(TemplateContext context) => "";

    public override object ToObjectValue(TemplateContext context) => Metadata;

    public override ValueTask WriteToAsync(IFluidOutput output, TextEncoder encoder, TemplateContext context) => default;

    public override bool Equals(object? obj) => obj is FluidValue other && Equals(other);

    public override int GetHashCode() => Metadata.GetHashCode();
}
