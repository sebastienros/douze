using System.Collections.Concurrent;
using Douze.FileSystems;

namespace Douze.Workflow;

/// <summary>
/// The pages a build leaves out because they are drafts or dated in the future, which the end of the build reports: a
/// page that is missing without a word is hard to understand.
/// </summary>
internal sealed class LeftOutPages
{
    // The pages named by the summary: enough to see what kind of pages they are.
    private const int Named = 3;

    private readonly ConcurrentBag<FPath> _drafts = [];
    private readonly ConcurrentBag<FPath> _future = [];

    public void AddDraft(FPath source) => _drafts.Add(source);

    public void AddFuture(FPath source) => _future.Add(source);

    /// <summary>
    /// <c>3 pages left out: 2 drafts, 1 dated in the future (/_content/a.md). --drafts builds them</c>, or null when
    /// there are none. The pages dated in the future are named, since a <c>date</c> can be there for something else.
    /// </summary>
    public string? Summary()
    {
        var count = _drafts.Count + _future.Count;

        if (count == 0)
        {
            return null;
        }

        var reasons = new List<string>(2);

        if (!_drafts.IsEmpty)
        {
            reasons.Add(_drafts.Count == 1 ? "1 draft" : $"{_drafts.Count} drafts");
        }

        if (!_future.IsEmpty)
        {
            var names = string.Join(", ", _future.Order().Take(Named));
            reasons.Add($"{_future.Count} dated in the future ({names}{(_future.Count > Named ? ", ..." : "")})");
        }

        return $"{count} {(count == 1 ? "page" : "pages")} left out: {string.Join(", ", reasons)}. {(count == 1 ? "--drafts builds it" : "--drafts builds them")}";
    }
}
