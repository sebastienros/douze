using System.Buffers;
using System.Runtime.CompilerServices;
using Douze.Nodes;
using Douze.Workflow;
using Douze.Workflow.Steps;

namespace Douze.Liquid.Filters;

/// <summary>
/// The pages of the collections by number, for <c>related</c>: every post of a blog counts the tags it shares with the
/// others, so each one must cost little even when they all have the same tag. Counting is an increment per page of each
/// of its tags. Built once per collections (published nodes never change).
/// </summary>
internal sealed class RelatedIndex
{
    private static readonly ConditionalWeakTable<NodeObject, RelatedIndex> Indexes = new();

    private readonly Dictionary<string, int> _numbers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int[]> _collections = new(StringComparer.Ordinal);
    private readonly List<(NodeObject Item, string Url, DateTimeOffset? Date)> _pages = [];

    private RelatedIndex(NodeObject collections)
    {
        foreach (var (name, value) in collections)
        {
            if (value is not NodeArray items)
            {
                continue;
            }

            var numbers = new List<int>(items.Count);

            foreach (var node in items)
            {
                if (node is not NodeObject item || item[CollectStep.Url] is not NodeValue<string> { Value: var url })
                {
                    continue;
                }

                url = LocaleSet.NormalizeUrl(url);

                if (!_numbers.TryGetValue(url, out var number))
                {
                    _numbers[url] = number = _pages.Count;

                    // The date of a file is not kept: it can change in a watch session, and what reads it depends on it.
                    var date = item[CollectStep.Date] is not FileDateNode && NodeDates.TryGet(item[CollectStep.Date], out var read) ? read : (DateTimeOffset?)null;
                    _pages.Add((item, url, date));
                }

                numbers.Add(number);
            }

            _collections[name] = [.. numbers];
        }
    }

    public static RelatedIndex Of(NodeObject collections) => Indexes.GetValue(collections, static x => new RelatedIndex(x));

    /// <summary>
    /// The pages that are in the most of the collections <paramref name="names"/>, without the page
    /// <paramref name="url"/>; for the same number, the newest first, then by url.
    /// </summary>
    public IReadOnlyList<NodeObject> Find(string url, IReadOnlyList<string> names, int limit)
    {
        if (limit <= 0)
        {
            return [];
        }

        var self = _numbers.GetValueOrDefault(url, -1);
        var counts = ArrayPool<int>.Shared.Rent(_pages.Count);
        Array.Clear(counts, 0, _pages.Count);

        try
        {
            foreach (var name in names)
            {
                foreach (var number in _collections.GetValueOrDefault(name, []))
                {
                    counts[number]++;
                }
            }

            // The best ones so far, sorted: a page is compared with the last one, and rarely moves further.
            var best = new List<(int Number, int Count, DateTimeOffset Date)>(Math.Min(limit, 64) + 1);

            foreach (var name in names)
            {
                foreach (var number in _collections.GetValueOrDefault(name, []))
                {
                    var count = counts[number];

                    // Counted once, whatever the number of collections it is in.
                    if (count == 0)
                    {
                        continue;
                    }

                    counts[number] = 0;

                    if (number == self || best.Count == limit && count < best[^1].Count)
                    {
                        continue;
                    }

                    var page = (number, count, DateOf(number));

                    if (best.Count == limit)
                    {
                        if (Compare(page, best[^1]) >= 0)
                        {
                            continue;
                        }

                        best.RemoveAt(best.Count - 1);
                    }

                    var position = best.Count;

                    while (position > 0 && Compare(page, best[position - 1]) < 0)
                    {
                        position--;
                    }

                    best.Insert(position, page);
                }
            }

            return [.. best.Select(x => _pages[x.Number].Item)];
        }
        finally
        {
            ArrayPool<int>.Shared.Return(counts);
        }
    }

    private DateTimeOffset DateOf(int number)
    {
        var (item, _, date) = _pages[number];
        return date ?? (NodeDates.TryGet(item[CollectStep.Date], out var read) ? read : DateTimeOffset.MinValue);
    }

    private int Compare((int Number, int Count, DateTimeOffset Date) a, (int Number, int Count, DateTimeOffset Date) b)
    {
        return a.Count != b.Count ? b.Count.CompareTo(a.Count)
            : a.Date != b.Date ? b.Date.CompareTo(a.Date)
            : string.CompareOrdinal(_pages[a.Number].Url, _pages[b.Number].Url);
    }
}
