using Douze.Workflow;

namespace Douze.Redirects;

/// <summary>
/// The redirects of a site, by address, with the checks between them: duplicates, addresses that are files of the site,
/// loops and chains.
/// </summary>
internal sealed class RedirectTable
{
    private readonly Dictionary<string, Redirect> _byFile = new(StringComparer.Ordinal);
    private readonly List<Redirect> _prefixes = [];

    public void EnsureCapacity(int count) => _byFile.EnsureCapacity(count);

    public List<(RedirectOrigin Origin, string Message)> Errors { get; } = [];

    /// <summary>
    /// Adds a redirect, unless its address has one: an error, but for a <paramref name="derived"/> redirect, which nobody
    /// wrote.
    /// </summary>
    public void Add(Redirect redirect, bool derived = false)
    {
        // The folder of a prefix ends with a slash, the file of an address never does: they share the dictionary.
        if (_byFile.TryAdd(redirect.File, redirect))
        {
            if (redirect.IsPrefix)
            {
                _prefixes.Add(redirect);
            }
        }
        else if (!derived)
        {
            Errors.Add((redirect.Origin(), $"'{redirect.Display}' is redirected twice: {_byFile[redirect.File].Origin()} redirects it too"));
        }
    }

    /// <summary>
    /// The redirects in the order a host must try them: addresses, sorted, then prefixes, the longest first.
    /// </summary>
    public List<Redirect> Sort()
    {
        _prefixes.Sort(static (a, b) => b.File.Length != a.File.Length ? b.File.Length.CompareTo(a.File.Length) : string.CompareOrdinal(a.File, b.File));
        var redirects = new List<Redirect>(_byFile.Count);
        redirects.AddRange(_byFile.Values.Where(static x => !x.IsPrefix));

        // An address and its folder (/a and /a/) are one entry: no two are equal.
        redirects.Sort(static (a, b) => string.CompareOrdinal(a.From, b.From));
        redirects.AddRange(_prefixes);
        return redirects;
    }

    /// <summary>
    /// Checks the sorted redirects against the files of the site (path to what made the file) and each other.
    /// </summary>
    public void Check(List<Redirect> redirects, IReadOnlyDictionary<string, VirtualFile> files)
    {
        // A file whose extension says nothing is the address itself, not a folder of it.
        foreach (var redirect in redirects)
        {
            if (!redirect.IsPrefix && (files.TryGetValue(redirect.File, out var file) || files.TryGetValue(redirect.Path.TrimEnd('/'), out file)))
            {
                Errors.Add((redirect.Origin(), $"'{redirect.Display}' is redirected, but it is the address of '{file.SourcePath ?? file.Path}'"));
            }
        }

        if (_prefixes.Count > 0)
        {
            _paths = [.. files.Keys];
            Array.Sort(_paths, StringComparer.Ordinal);
        }

        foreach (var prefix in _prefixes)
        {
            var covered = Under(_paths, prefix.File);

            if (covered.Length > 0)
            {
                Errors.Add((prefix.Origin(), $"'{prefix.Display}' is redirected, but the site has {covered.Length} file{(covered.Length == 1 ? "" : "s")} there, such as '{covered[0]}'"));
            }

            if (prefix.TargetFile is { } folder && Under(_paths, folder).IsEmpty)
            {
                Errors.Add((prefix.Origin(), $"'{prefix.Display}' is redirected to '{folder}*', but the site has no file there"));
            }
        }

        var loops = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < redirects.Count; i++)
        {
            Follow(redirects[i], loops);
        }
    }

    // The files of the site, sorted; empty without a prefix.
    private string[] _paths = [];

    /// <summary>
    /// The paths of a sorted array that are in a folder.
    /// </summary>
    private static ReadOnlySpan<string> Under(string[] paths, string folder)
    {
        var start = Array.BinarySearch(paths, folder, StringComparer.Ordinal);
        start = start < 0 ? ~start : start;
        var end = start;

        while (end < paths.Length && paths[end].StartsWith(folder, StringComparison.Ordinal))
        {
            end++;
        }

        return paths.AsSpan(start, end - start);
    }

    /// <summary>
    /// Follows a redirect as a browser would, address by address: the same redirect of a folder can be taken twice, for two
    /// pages, without a loop.
    /// </summary>
    private void Follow(Redirect redirect, HashSet<string> loops)
    {
        if (Next(redirect.TargetFile, redirect.To, redirect.IsPrefix) is not { } next)
        {
            return;
        }

        // The redirect taken at each address.
        var chain = new List<(string File, Redirect Redirect)> { (redirect.File, redirect) };
        var visited = new Dictionary<string, int>(StringComparer.Ordinal) { [redirect.File] = 0 };
        var file = redirect.TargetFile!;
        string to;

        while (true)
        {
            // Two folders can also make an address longer forever.
            if (visited.TryGetValue(file, out var start) || chain.Count > MaxHops)
            {
                ReportLoop(chain, chain.Count > MaxHops ? chain.FindLastIndex(chain.Count - 2, x => x.Redirect == chain[^1].Redirect) : start, loops);
                return;
            }

            // Whatever the page, a folder that leads back to itself is a loop.
            if (redirect.IsPrefix && chain.FindIndex(x => x.Redirect == next.Redirect) is >= 0 and var index)
            {
                ReportLoop(chain, index, loops);
                return;
            }

            visited[file] = chain.Count;
            chain.Add((file, next.Redirect));
            to = next.To;

            if (RedirectUrl.IsExternal(to))
            {
                break;
            }

            file = redirect.IsPrefix ? Uri.UnescapeDataString(to) : RedirectUrl.FileOf(Uri.UnescapeDataString(RedirectUrl.PathOf(to)));

            if (Next(file, to, redirect.IsPrefix) is not { } following)
            {
                break;
            }

            next = following;
        }

        var star = redirect.IsPrefix ? "*" : "";
        Errors.Add((redirect.Origin(), $"'{redirect.Display}' is redirected to '{redirect.To}{star}', which is redirected too: redirect it to '{to}{star}'"));
    }

    private const int MaxHops = 100;

    /// <summary>
    /// Reports a loop once, whichever redirect led to it, at its first address.
    /// </summary>
    private void ReportLoop(List<(string File, Redirect Redirect)> chain, int start, HashSet<string> loops)
    {
        var loop = chain.GetRange(Math.Max(start, 0), chain.Count - Math.Max(start, 0));
        var first = 0;

        for (var i = 1; i < loop.Count; i++)
        {
            if (string.CompareOrdinal(loop[i].Redirect.Display, loop[first].Redirect.Display) < 0)
            {
                first = i;
            }
        }

        loop = [.. loop[first..], .. loop[..first], loop[first]];
        var text = string.Join(" -> ", loop.Select(x => $"'{x.Redirect.Display}'"));

        if (loops.Add(text))
        {
            Errors.Add((loop[0].Redirect.Origin(), $"redirects form a loop: {text}"));
        }
    }

    /// <summary>
    /// The redirect of an address, and where it leads. A prefix follows prefixes only: a page that moved out of its target
    /// is not a chain for the others.
    /// </summary>
    private (Redirect Redirect, string To)? Next(string? file, string url, bool prefixOnly)
    {
        if (file == null)
        {
            return null;
        }

        if (!prefixOnly && _byFile.TryGetValue(file, out var exact))
        {
            return (exact, exact.To);
        }

        if (PrefixOf(file) is { } prefix)
        {
            var suffix = file[prefix.File.Length..];
            return (prefix, prefix.To + (suffix.Length == 0 ? "" : RedirectUrl.OfFile("/" + suffix)[1..]));
        }

        return null;
    }

    /// <summary>
    /// The longest prefix that a file is under.
    /// </summary>
    private Redirect? PrefixOf(string file)
    {
        if (_prefixes.Count == 0)
        {
            return null;
        }

        for (var slash = file.LastIndexOf('/'); slash >= 0; slash = slash == 0 ? -1 : file.LastIndexOf('/', slash - 1))
        {
            if (_byFile.TryGetValue(file[..(slash + 1)], out var prefix))
            {
                return prefix;
            }
        }

        return null;
    }

    /// <summary>
    /// The pages to write: old file to target, for every address, and for every page under the target of a prefix, the ones
    /// that moved there included. An address wins over a prefix, a longer prefix over a shorter one.
    /// </summary>
    public List<(Redirect Redirect, string File, string To)> Pages(List<Redirect> redirects)
    {
        var pages = new List<(Redirect Redirect, string File, string To)>(redirects.Count);

        foreach (var redirect in redirects)
        {
            if (!redirect.IsPrefix && RedirectUrl.IsPage(redirect.File))
            {
                pages.Add((redirect, redirect.File, redirect.To));
            }
        }

        if (_prefixes.Count == 0)
        {
            return pages;
        }

        var written = new HashSet<string>(StringComparer.Ordinal);

        foreach (var prefix in _prefixes)
        {
            if (prefix.TargetFile is not { } folder)
            {
                // The pages of another site are not known: only its root.
                Add(prefix, "index.html", prefix.To);
                continue;
            }

            foreach (var file in Under(_paths, folder))
            {
                if (RedirectUrl.IsPage(file))
                {
                    Add(prefix, file[folder.Length..], RedirectUrl.OfFile(file));
                }
            }
        }

        // The old addresses under the target of a prefix, those of the other prefixes included: each goes through a prefix
        // once, or a prefix whose target holds its own folder would never end.
        var through = new List<HashSet<Redirect>?>(pages.Count);

        for (var i = 0; i < pages.Count; i++)
        {
            var (redirect, file, to) = pages[i];
            var seen = i < through.Count ? through[i] : null;

            foreach (var prefix in _prefixes)
            {
                if (prefix != redirect && seen?.Contains(prefix) != true && prefix.TargetFile is { } folder && file.StartsWith(folder, StringComparison.Ordinal)
                    && Add(prefix, file[folder.Length..], to))
                {
                    while (through.Count < pages.Count - 1)
                    {
                        through.Add(null);
                    }

                    through.Add([.. seen ?? [], redirect]);
                }
            }
        }

        return pages;

        bool Add(Redirect prefix, string suffix, string to)
        {
            var file = prefix.File + suffix;

            if (_byFile.ContainsKey(file) || PrefixOf(file) != prefix || !written.Add(file))
            {
                return false;
            }

            pages.Add((prefix, file, to));
            return true;
        }
    }
}
