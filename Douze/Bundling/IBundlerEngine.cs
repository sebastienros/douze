using Douze.Progress;
using Douze.Tracing;
using Douze.Workflow;

namespace Douze.Bundling;

/// <summary>
/// Inputs passed to an <see cref="IBundlerEngine"/> for one build of a <c>bundle</c> step.
/// </summary>
internal sealed record BundleRequest(
    BundleOptions Options,
    IReadOnlyList<VirtualFile> Files,
    string? SourceDirectory,
    string TempDirectory,
    string? NodeModulesPath,
    ITraceRecorder Trace,
    string StepName,
    Action<LogLevel, string> Log,
    bool KeepTemp);

/// <summary>
/// A swappable bundler backend behind <c>uses: bundle</c> (esbuild today; extensible to Parcel, Rolldown, Bun, or a
/// custom implementation without changing site workflows).
/// </summary>
internal interface IBundlerEngine
{
    string Name { get; }

    /// <summary>
    /// Declares the external binary requirement of this engine for <c>douze doctor</c>, <c>douze tools install</c> and
    /// pre-build checks. Runs nothing and downloads nothing.
    /// </summary>
    Requirement CreateRequirement(BuildContext context, string stepName);

    /// <summary>
    /// Computes the engine's identity hash for <see cref="Step.CacheVersion"/> without downloading the binary (a build
    /// whose bundle is already in the cache starts no download).
    /// </summary>
    ValueTask<Hash128> InitializeAsync(BuildContext context, string stepName, CancellationToken ct);

    /// <summary>
    /// Runs the bundler, installing the tool on first use when needed, and returns normalized files, manifest entries,
    /// external inputs and diagnostics.
    /// </summary>
    Task<BundleResult> BundleAsync(BundleRequest request, BuildContext context, CancellationToken ct);
}
