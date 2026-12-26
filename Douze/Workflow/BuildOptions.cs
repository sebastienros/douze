using Douze.FileSystems;
using Douze.Liquid;
using Douze.Progress;
using Douze.Tracing;
using Douze.Workflow.Cache;

namespace Douze.Workflow;

internal sealed class BuildOptions
{
    public int MaxDegreeOfParallelism { get; init; } = Environment.ProcessorCount;
    public FailurePolicy Failure { get; init; } = FailurePolicy.Default;
    public bool WarningsAsErrors { get; init; }      // --warnings-as-errors: a build with warnings fails, once every step ran
    public bool Verbose { get; init; }
    public bool TraceUnits { get; init; }
    public string? TracePath { get; init; }          // --trace <file.json>
    public string? TimelinePath { get; init; }       // --timeline <file.html>
    public IProgressView? View { get; init; }        // null: chosen by Program; SiteBuilder falls back to a silent view
    public ITraceRecorder? Trace { get; init; }      // null: a TraceRecorder honoring TraceUnits
    public string? CacheDirectory { get; init; }     // default: <source>/.douze/
    public bool UseCache { get; init; } = true;      // --no-cache
    public bool RecordResults { get; init; } = true; // records UnitResult (refs, dependencies, BuildResult.Outputs) for every unit; false in one-shot --no-cache CLI builds
    public bool KeepFiles { get; init; }             // keeps the output files of every unit in UnitResult.Files (tests)
    public BuildCache? Cache { get; init; }          // a cache kept open across builds (watch mode): committed, not saved, not disposed
    public TemplateLoader? Templates { get; init; }  // a template loader kept across builds (watch mode), invalidated by its owner
    public IReadOnlyList<(FPath Path, long Length, DateTime LastWriteTimeUtc)>? PreviousWritten { get; init; }  // what the previous build wrote, when there is no cache to tell
    public bool RecordWritten { get; init; }         // records the files written without the cache too (a watch session without it deletes stale outputs)
    public SourceSnapshot? Sources { get; init; }    // the source files, kept up to date by the caller (watch mode); null: the build scans the source folder
    public bool Drafts { get; init; }                // --drafts: builds drafts and pages dated in the future too
    public DateTimeOffset? Date { get; init; }       // --date: the date of the build, for the same output whenever it runs
    public DateTimeOffset Now { get; init; } = DateTimeOffset.UtcNow;  // the date of the build without --date: when it starts
    public TimeProvider? HttpTimeProvider { get; init; }               // time provider for HTTP caching (tests replace it)
    public CancellationToken Cancellation { get; init; }
    public Func<Action<string>, Images.ImageProcessor> Images { get; init; } = Douze.Images.ImageProcessor.Create;  // creates BuildContext.Images (tests replace it)
}
