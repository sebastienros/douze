using Douze.FileSystems;

namespace Douze.Bundling;

/// <summary>
/// A file produced by an <see cref="IBundlerEngine"/> (bundle, shared chunk, extracted stylesheet, source map, or
/// copied asset).
/// </summary>
internal sealed record BundleFile(FPath Path, byte[] Bytes, string? ContentType = null);

/// <summary>
/// Metadata published in the step's site scope for one entry point.
/// </summary>
/// <param name="Key">The entry's normalized virtual path (for example <c>/assets/js/main.ts</c>).</param>
/// <param name="Url">The emitted URL of the entry bundle (for example <c>/assets/js/main-A1B2C3D4.js</c>).</param>
/// <param name="CssUrl">The URL of the sibling CSS bundle when a script imported CSS, or null.</param>
/// <param name="Hash">First 8 hex characters of the emitted bundle's content hash.</param>
/// <param name="Length">Byte length of the emitted bundle.</param>
internal sealed record BundleEntry(string Key, string Url, string? CssUrl, string Hash, long Length);

/// <summary>
/// A normalized diagnostic reported by a bundler engine.
/// </summary>
internal sealed record BundleDiagnostic(string Message, string? File, int? Line, int? Column, bool IsWarning)
{
    public string Format()
    {
        if (File == null)
        {
            return Message;
        }

        return Line is { } line
            ? Column is { } col ? $"{File}({line},{col}): {Message}" : $"{File}({line}): {Message}"
            : $"{File}: {Message}";
    }
}

/// <summary>
/// Normalized output of one <see cref="IBundlerEngine.BundleAsync"/> invocation. <c>ExternalInputs</c> are the absolute
/// paths of the files the bundler read that are neither inputs of the step nor packages of its lockfile (a <c>.json</c>
/// file next to a script, a file of <c>node_modules</c>).
/// </summary>
internal sealed record BundleResult(
    IReadOnlyList<BundleFile> Files,
    IReadOnlyList<BundleEntry> Entries,
    IReadOnlyList<string> ExternalInputs,
    IReadOnlyList<BundleDiagnostic> Diagnostics);
