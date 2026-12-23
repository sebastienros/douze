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

    public int Count => _byFile.Count;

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
        return [.. _byFile.Values.Where(static x => !x.IsPrefix).OrderBy(static x => x.From, StringComparer.Ordinal), .. _prefixes];
    }

    /// <summary>
    /// Checks the sorted redirects against the files of the site (path to what made the file) and each other.
    /// </summary>
    public void Check(List<Redirect> redirects, IReadOnlyDictionary<string, VirtualFile> files)
    {
        foreach (var redirect in redirects)
        {
            if (!redirect.IsPrefix && files.TryGetValue(redirect.File, out var file))
            {
                Errors.Add((redirect.Origin(), $"'{redirect.Display}' is redirected, but it is the address of '{file.SourcePath ?? file.Path}'"));
            }
        }

        foreach (var prefix in _prefixes)
        {
            var covered = files.Keys.Where(x => x.StartsWith(prefix.File, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();

            if (covered.Count > 0)
            {
                Errors.Add((prefix.Origin(), $"'{prefix.Display}' is redirected, but the site has {covered.Count} file{(covered.Count == 1 ? "" : "s")} there, such as '{covered[0]}'"));
            }

            if (prefix.TargetFile is { } folder && !files.Keys.Any(x => x.StartsWith(folder, StringComparison.Ordinal)))
            {
                Errors.Add((prefix.Origin(), $"'{prefix.Display}' is redirected to '{folder}*', but the site has no file there"));
            }
        }

        foreach (var redirect in redirects)
        {
            Follow(redirect, redirects);
        }
    }

    private void Follow(Redirect redirect, List<Redirect> order)
    {
        if (Next(redirect.TargetFile, redirect.To, redirect.IsPrefix) is not { } next)
        {
            return;
        }

        var chain = new List<Redirect> { redirect };
        var to = redirect.To;

        for (var current = next; ;)
        {
            var index = chain.IndexOf(current.Redirect);

            if (index == 0)
            {
                // Reported once, by the first redirect of the loop.
                if (chain.TrueForAll(x => order.IndexOf(x) >= order.IndexOf(redirect)))
                {
                    Errors.Add((redirect.Origin(), $"redirects form a loop: {string.Join(" -> ", chain.Append(redirect).Select(x => $"'{x.Display}'"))}"));
                }

                return;
            }

            if (index > 0)
            {
                // Leads to a loop, reported by its first redirect.
                return;
            }

            chain.Add(current.Redirect);
            to = current.To;

            if (Next(RedirectUrl.IsExternal(to) ? null : redirect.IsPrefix ? Uri.UnescapeDataString(to) : RedirectUrl.FileOf(Uri.UnescapeDataString(RedirectUrl.PathOf(to))), to, redirect.IsPrefix) is not { } following)
            {
                break;
            }

            current = following;
        }

        var star = redirect.IsPrefix ? "*" : "";
        Errors.Add((redirect.Origin(), $"'{redirect.Display}' is redirected to '{redirect.To}{star}', which is redirected too: redirect it to '{to}{star}'"));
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

        foreach (var prefix in _prefixes)
        {
            if (file.StartsWith(prefix.File, StringComparison.Ordinal))
            {
                var suffix = file[prefix.File.Length..];
                return (prefix, prefix.To + (suffix.Length == 0 ? "" : RedirectUrl.OfFile("/" + suffix)[1..]));
            }
        }

        return null;
    }

    /// <summary>
    /// The pages to write: old file to target, for every address, and for every page under the target of a prefix, moved
    /// pages included. An address wins over a prefix, a longer prefix over a shorter one.
    /// </summary>
    public List<(Redirect Redirect, string File, string To)> Pages(List<Redirect> redirects, IReadOnlyDictionary<string, VirtualFile> files)
    {
        var pages = new List<(Redirect, string, string)>(redirects.Count);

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

        var written = new HashSet<string>(_byFile.Keys, StringComparer.Ordinal);
        var addresses = pages.ToArray();
        var targets = files.Keys.Where(RedirectUrl.IsPage).Order(StringComparer.Ordinal).ToArray();

        foreach (var prefix in _prefixes)
        {
            if (prefix.TargetFile is not { } folder)
            {
                // The pages of another site are not known: only its root.
                Add(prefix, "index.html", prefix.To);
                continue;
            }

            foreach (var file in targets)
            {
                if (file.StartsWith(folder, StringComparison.Ordinal))
                {
                    Add(prefix, file[folder.Length..], RedirectUrl.OfFile(file));
                }
            }

            foreach (var (_, file, to) in addresses)
            {
                if (file.StartsWith(folder, StringComparison.Ordinal))
                {
                    Add(prefix, file[folder.Length..], to);
                }
            }
        }

        return pages;

        void Add(Redirect prefix, string suffix, string to)
        {
            if (written.Add(prefix.File + suffix))
            {
                pages.Add((prefix, prefix.File + suffix, to));
            }
        }
    }
}
