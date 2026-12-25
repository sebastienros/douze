using System.Collections.Concurrent;
using Douze.Workflow;
using Douze.Workflow.Scheduling;

namespace Douze.Progress;

/// <summary>
/// Keeps the warnings of a build as errors (<c>--warnings-as-errors</c>), and forwards the rest to the view of the
/// build, which prints them with the other errors at the end. A warning stops no step, so that all of them are reported.
/// </summary>
internal sealed class WarningsAsErrorsView(IProgressView view) : IProgressView
{
    private readonly ConcurrentQueue<BuildError> _errors = new();

    /// <summary>
    /// The warnings so far, in the order of the steps, then of their text: the same whatever the timing.
    /// </summary>
    public IEnumerable<BuildError> Errors(WorkflowGraph graph)
    {
        var order = graph.Nodes.ToDictionary(x => x.Definition.Name, x => x.Index, StringComparer.Ordinal);
        return _errors.OrderBy(x => order.GetValueOrDefault(x.Step, -1)).ThenBy(x => x.Message, StringComparer.Ordinal);
    }

    public void Message(LogLevel level, string? step, string message)
    {
        if (level == LogLevel.Warning)
        {
            _errors.Enqueue(new BuildError(step ?? "", null, message, null, null));
        }
        else
        {
            view.Message(level, step, message);
        }
    }

    public void BuildStarted(WorkflowGraph graph) => view.BuildStarted(graph);
    public void StepStarted(StepRun run) => view.StepStarted(run);
    public void StepProgress(StepRun run) => view.StepProgress(run);
    public void StepCompleted(StepRun run) => view.StepCompleted(run);
    public void BuildCompleted(BuildResult result) => view.BuildCompleted(result);

    // The view belongs to the caller of the build.
    public void Dispose() { }
}
