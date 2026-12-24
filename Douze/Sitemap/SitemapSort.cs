namespace Douze.Sitemap;

/// <summary>
/// Sorts entries by url: parts in parallel, then merged two by two. Not PLINQ, whose generic instantiations make the
/// native binary nearly three times larger.
/// </summary>
internal static class SitemapSort
{
    private static readonly Comparer<SitemapEntry> ByLocation = Comparer<SitemapEntry>.Create(static (a, b) => string.CompareOrdinal(a.Location, b.Location));

    /// <summary>
    /// The entries in order, in <paramref name="entries"/> or in another array. The urls are unique, so the order does not
    /// depend on <paramref name="parallelism"/>.
    /// </summary>
    public static SitemapEntry[] Sort(SitemapEntry[] entries, int parallelism)
    {
        if (parallelism == 1)
        {
            Array.Sort(entries, ByLocation);
            return entries;
        }

        var options = new ParallelOptions { MaxDegreeOfParallelism = parallelism };
        var size = Math.Max(1, (entries.Length + parallelism - 1) / parallelism);

        Parallel.For(0, parallelism, options, i =>
        {
            var start = Math.Min(i * size, entries.Length);
            Array.Sort(entries, start, Math.Min(size, entries.Length - start), ByLocation);
        });

        var target = new SitemapEntry[entries.Length];

        for (; size < entries.Length; size *= 2)
        {
            var (from, to, half) = (entries, target, size);

            Parallel.For(0, (entries.Length + 2 * size - 1) / (2 * size), options, i =>
            {
                var start = i * 2 * half;
                var middle = Math.Min(start + half, from.Length);
                Merge(from.AsSpan(start, middle - start), from.AsSpan(middle, Math.Min(half, from.Length - middle)), to.AsSpan(start));
            });

            (entries, target) = (target, entries);
        }

        return entries;
    }

    private static void Merge(ReadOnlySpan<SitemapEntry> left, ReadOnlySpan<SitemapEntry> right, Span<SitemapEntry> target)
    {
        var (l, r) = (0, 0);

        while (l < left.Length && r < right.Length)
        {
            target[l + r] = string.CompareOrdinal(left[l].Location, right[r].Location) <= 0 ? left[l++] : right[r++];
        }

        left[l..].CopyTo(target[(l + r)..]);
        right[r..].CopyTo(target[(left.Length + r)..]);
    }
}
