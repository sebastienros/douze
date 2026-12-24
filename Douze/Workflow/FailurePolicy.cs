namespace Douze.Workflow;

/// <summary>
/// What happens when a unit of work fails.
/// </summary>
internal enum FailurePolicy
{
    /// <summary>The failing step stops; its dependents are skipped; independent steps finish.</summary>
    Default,

    /// <summary>The whole build stops on the first error (<c>--fail-fast</c>).</summary>
    FailFast,

    /// <summary>
    /// The failing step processes its other units and reports every error (<c>--keep-going</c>). Its dependents are
    /// skipped, but the map steps among them finish the files they receive, so that the files a failed page has no part
    /// in are written, whatever the timing. A reduce or group step whose input is incomplete does not run, and a step that
    /// would miss the contribution of a reduce step does not start.
    /// </summary>
    KeepGoing,
}
