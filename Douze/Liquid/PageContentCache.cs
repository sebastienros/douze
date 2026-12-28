using System.Collections.Concurrent;
using Douze.FileSystems;
using Douze.Liquid.Tags;
using Douze.Workflow;
using Fluid;
using Fluid.Values;

namespace Douze.Liquid;

/// <summary>
/// What is kept of the pages that others show (<see cref="PageContent"/>).
/// </summary>
internal enum PageContentKind { Excerpt, Words }

/// <summary>
/// The excerpts and the word counts of the pages that lists and feeds show, rendered once per build (and per step, whose
/// scopes a page can read): a post is in the blog, the pages of its tags and their feeds. Whole contents are never kept.
/// Each result is kept with what it read and the files it added, which every unit that uses it records as its own.
/// </summary>
internal sealed class PageContentCache
{
    private readonly ConcurrentDictionary<Key, Lazy<Task<Result?>>> _plain = new();
    private readonly ConcurrentDictionary<Key, Result> _rendered = new();

    /// <summary>
    /// The <paramref name="kind"/> of <paramref name="item"/>, from <paramref name="compute"/> the first time.
    /// </summary>
    public static async ValueTask<string> GetAsync(PageContentKind kind, FluidValue item, TemplateContext context, string filter, Func<PageContent, ValueTask<string>> compute)
    {
        var step = TagRendering.RequireStep(context, filter);
        var data = await PageContent.DataAsync(item, context, filter);
        var path = await PageContent.SourceAsync(item, context, filter);
        var chain = PageContent.IncludesOf(context);
        var key = new Key(step.StepName, kind, path, data.Hash);
        var cache = step.Build.PageContents;

        // A page without Liquid shows no other page: the units that need it at the same time can wait for one of them.
        var result = await cache._plain.GetOrAdd(key, _ => new(() => RunAsync(plainOnly: true))).Value;

        // One with Liquid may show pages that show it, in another unit: waiting for each other would never end, so only
        // finished results are shared.
        if (result == null && !cache._rendered.TryGetValue(key, out result))
        {
            result = (await RunAsync(plainOnly: false))!;
            cache._rendered.TryAdd(key, result);
        }

        step.Dependencies.Add(result.Dependencies);

        foreach (var file in result.Added)
        {
            step.AddOutput(file);
        }

        return result.Text;

        async Task<Result?> RunAsync(bool plainOnly)
        {
            var dependencies = new DependencyTracker { SourceDates = step.Dependencies.SourceDates, TimeZone = step.Dependencies.TimeZone };
            var own = new StepContext(step.Definition, step.Scopes, step.Build, dependencies, step.Span);

            // Restored when this method returns.
            DependencyTracker.Current = dependencies;

            if (await PageContent.LoadAsync(path, data, "/", plainOnly ? [] : chain, own, plainOnly, context.CancellationToken) is not { } content)
            {
                return null;
            }

            var text = await compute(content);
            return new Result(text, dependencies.ToSet(), own.AddedOutputs);
        }
    }

    private readonly record struct Key(string Step, PageContentKind Kind, FPath Path, Hash128 Data);

    private sealed record Result(string Text, DependencySet Dependencies, IReadOnlyList<VirtualFile> Added);
}
