using System.Collections.Immutable;
using Douze.Nodes;

namespace Douze.Workflow;

/// <summary>
/// Adds the steps of <c>site.llms</c> to a workflow, the default one or a file's: <c>markdown-twins</c> receives what the
/// <c>markdown</c> step receives (the pages with their Liquid rendered, still in Markdown), <c>llms</c> receives the
/// twins, the <c>write</c> step receives the files of <c>llms</c>, and a <c>check-links</c> step the files of both. <c>--print-workflow</c> shows the result.
/// </summary>
internal static class LlmsWorkflow
{
    public const string Twins = "markdown-twins";
    public const string Llms = "llms";

    /// <summary>
    /// Returns <paramref name="workflow"/> as it is when the setting is off, or when the workflow has the steps already:
    /// a file that declares them places them itself.
    /// </summary>
    /// <exception cref="WorkflowValidationException">The workflow has no step to connect to, or a step has a name that the
    /// setting needs.</exception>
    public static WorkflowDefinition Apply(WorkflowDefinition workflow, LlmsOptions? options)
    {
        if (options == null || workflow.Steps.Any(x => x.Uses is Twins or Llms))
        {
            return workflow;
        }

        if (workflow.Steps.FirstOrDefault(x => x.Name is Twins or Llms) is { } taken)
        {
            throw new WorkflowValidationException($"'site.llms' adds a step named '{taken.Name}': rename this one", taken.Location);
        }

        var byName = new Dictionary<string, StepDefinition>(StringComparer.Ordinal);

        foreach (var step in workflow.Steps)
        {
            byName.TryAdd(step.Name, step);
        }

        // The pages before they become HTML, or before their layout on a site without Markdown.
        var pages = workflow.Steps.Where(x => x.Uses == "markdown").ToArray();
        pages = pages.Length > 0 ? pages : [.. workflow.Steps.Where(x => x.Uses == "layout")];
        pages = [.. pages.Where(x => !pages.Any(y => y != x && Ancestors(x).Contains(y.Name)))];

        var write = workflow.Steps.FirstOrDefault(x => x.Uses == "write" && !pages.Any(y => Ancestors(y).Contains(x.Name)));

        if (pages.Length == 0 || write == null)
        {
            throw new WorkflowValidationException($"'site.llms' needs a {(write == null ? "'write'" : "'markdown' or a 'layout'")} step in 'steps'");
        }

        var match = pages.SelectMany(x => x.Match).Distinct().ToArray();

        var with = workflow.Steps.Any(x => x.Uses == "check-links") ? new NodeObject { ["links"] = NodeValue.Create(true) } : new NodeObject();

        var twins = new StepDefinition
        {
            Name = Twins,
            Uses = Twins,
            With = with,
            Needs = [.. pages.SelectMany(x => x.Needs).Distinct()],
            Inputs = [.. pages.SelectMany(x => x.Inputs).Distinct()],
            Match = match.Length == 0 || pages.Any(x => x.Match.IsEmpty) ? [] : [.. match, "**/*.html"],
        };

        var steps = ImmutableArray.CreateBuilder<StepDefinition>(workflow.Steps.Length + 2);

        foreach (var step in workflow.Steps)
        {
            if (ReferenceEquals(step, write))
            {
                steps.Add(twins);
                steps.Add(new StepDefinition { Name = Llms, Uses = Llms, With = with, Needs = [Twins] });
            }

            steps.Add(ReferenceEquals(step, write) ? step with { Needs = [.. step.Needs, Llms] }
                : step.Uses == "check-links" ? step with { Needs = [.. step.Needs, Twins, Llms] }
                : step);
        }

        return workflow with { Steps = steps.MoveToImmutable() };

        HashSet<string> Ancestors(StepDefinition step)
        {
            var found = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>(step.Needs);

            while (pending.TryPop(out var name))
            {
                if (found.Add(name) && byName.TryGetValue(name, out var need))
                {
                    foreach (var other in need.Needs)
                    {
                        pending.Push(other);
                    }
                }
            }

            return found;
        }
    }
}
