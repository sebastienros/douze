using System.Collections.Immutable;
using Douze.FileSystems;

namespace Douze.Workflow.Cache;

/// <summary>
/// The identity of a unit's result, used by the in-memory replay and the disk cache to find a previous result for
/// the same inputs. What the unit read besides its inputs (templates, data files, scopes) is not part of the key: it
/// is only known once the unit ran, and is kept with the result as its <see cref="DependencySet"/>, which a replay
/// checks against the current templates and scopes before reusing the result.
/// </summary>
internal static class ResultKey
{
    /// <summary>
    /// Combines the step name, its configuration hash, the input refs sorted by path, and the command version
    /// (<see cref="Hash128.Empty"/> for built-in steps). Without <paramref name="contents"/> (a step that reads only the
    /// metadata of its inputs, such as <c>collect</c>), the content hashes of the inputs are left out.
    /// <paramref name="sources"/>, in the order of <paramref name="inputs"/>, are the paths of the source files the inputs
    /// come from (<see cref="VirtualFile.SourcePath"/>), which a step can read (<c>inputPath</c> of <c>collect</c>) and
    /// which can change without changing the path of the input. The dates of the source files are not part of the key:
    /// a fresh checkout gives every file a new one. A unit that reads one (<c>page.date</c>,
    /// <see cref="Nodes.FileDateNode"/>) records it in its <see cref="DependencySet"/> instead.
    /// </summary>
    public static Hash128 Compute(StepDefinition definition, ImmutableArray<FileRef> inputs, Hash128 commandVersion, bool contents = true, IReadOnlyList<FPath?>? sources = null)
    {
        return Compute(Hash128.OfText(definition.Name), definition.ConfigHash, inputs, commandVersion, contents, sources);
    }

    internal static Hash128 Compute(Hash128 stepNameHash, Hash128 configHash, ImmutableArray<FileRef> inputs, Hash128 commandVersion, bool contents, IReadOnlyList<FPath?>? sources)
    {
        var count = inputs.Length;

        if (count == 1)
        {
            var input = inputs[0];
            Span<Hash128> single = stackalloc Hash128[7];
            single[0] = stepNameHash;
            single[1] = configHash;
            single[2] = Hash128.OfText(input.Path.FullName);
            single[3] = contents ? input.ContentHash : Hash128.Empty;
            single[4] = input.MetadataHash;
            single[5] = sources != null && sources[0] is { } source ? Hash128.OfText(source.FullName) : Hash128.Empty;
            single[6] = commandVersion;
            return Hash128.Combine(single);
        }

        if (count == 0)
        {
            Span<Hash128> empty = stackalloc Hash128[3];
            empty[0] = stepNameHash;
            empty[1] = configHash;
            empty[2] = commandVersion;
            return Hash128.Combine(empty);
        }

        var order = Order(inputs);
        var total = count * 4 + 3;
        var hashes = total <= 32 ? null : new Hash128[total];
        Span<Hash128> buffer = hashes != null ? hashes : stackalloc Hash128[total];
        var i = 0;

        buffer[i++] = stepNameHash;
        buffer[i++] = configHash;

        for (var k = 0; k < count; k++)
        {
            var index = order?[k] ?? k;
            var input = inputs[index];
            buffer[i++] = Hash128.OfText(input.Path.FullName);
            buffer[i++] = contents ? input.ContentHash : Hash128.Empty;
            buffer[i++] = input.MetadataHash;
            buffer[i++] = sources != null && sources[index] is { } source ? Hash128.OfText(source.FullName) : Hash128.Empty;
        }

        buffer[i++] = commandVersion;

        return Hash128.Combine(buffer);
    }

    internal static Hash128 ComputeFromFiles(Hash128 stepNameHash, Hash128 configHash, ImmutableArray<FileRef> inputs, Hash128 commandVersion, bool contents, IReadOnlyList<VirtualFile> files)
    {
        var count = inputs.Length;

        if (count == 1)
        {
            var input = inputs[0];
            Span<Hash128> single = stackalloc Hash128[7];
            single[0] = stepNameHash;
            single[1] = configHash;
            single[2] = Hash128.OfText(input.Path.FullName);
            single[3] = contents ? input.ContentHash : Hash128.Empty;
            single[4] = input.MetadataHash;
            single[5] = files[0].SourcePath is { } source ? Hash128.OfText(source.FullName) : Hash128.Empty;
            single[6] = commandVersion;
            return Hash128.Combine(single);
        }

        if (count == 0)
        {
            Span<Hash128> empty = stackalloc Hash128[3];
            empty[0] = stepNameHash;
            empty[1] = configHash;
            empty[2] = commandVersion;
            return Hash128.Combine(empty);
        }

        var order = Order(inputs);
        var total = count * 4 + 3;
        var hashes = total <= 32 ? null : new Hash128[total];
        Span<Hash128> buffer = hashes != null ? hashes : stackalloc Hash128[total];
        var i = 0;

        buffer[i++] = stepNameHash;
        buffer[i++] = configHash;

        for (var k = 0; k < count; k++)
        {
            var index = order?[k] ?? k;
            var input = inputs[index];
            buffer[i++] = Hash128.OfText(input.Path.FullName);
            buffer[i++] = contents ? input.ContentHash : Hash128.Empty;
            buffer[i++] = input.MetadataHash;
            buffer[i++] = files[index].SourcePath is { } source ? Hash128.OfText(source.FullName) : Hash128.Empty;
        }

        buffer[i++] = commandVersion;

        return Hash128.Combine(buffer);
    }

    /// <summary>
    /// The order of the inputs by path, or null when they are in order, as those of a reduce or group unit are.
    /// </summary>
    private static int[]? Order(ImmutableArray<FileRef> inputs)
    {
        var sorted = true;

        for (var i = 1; i < inputs.Length && sorted; i++)
        {
            sorted = inputs[i - 1].Path.CompareTo(inputs[i].Path) <= 0;
        }

        if (sorted)
        {
            return null;
        }

        var order = new int[inputs.Length];

        for (var i = 0; i < order.Length; i++)
        {
            order[i] = i;
        }

        Array.Sort(order, (a, b) => inputs[a].Path.CompareTo(inputs[b].Path));
        return order;
    }
}
