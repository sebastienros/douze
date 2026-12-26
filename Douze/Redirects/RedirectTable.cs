using Douze.Workflow;
using Meziantou.Framework;

namespace Douze.Redirects;

/// <summary>
/// The redirects of a site, by address, with the checks between them: duplicates, addresses that are files of the site,
/// loops and chains.
/// </summary>
internal sealed class RedirectTable
{
    private const string DummyBase = "https://douze.local";

    private readonly Dictionary<string, Redirect> _byFile = new(StringComparer.Ordinal);
    private readonly List<Redirect> _prefixes = [];
    private readonly List<Redirect> _patterns = [];
    private readonly Dictionary<string, Redirect> _byPattern = new(StringComparer.Ordinal);
    private UrlPatternCollection? _patternCollection;
    private Dictionary<UrlPattern, Redirect>? _byCompiledPattern;

    public void EnsureCapacity(int count) => _byFile.EnsureCapacity(count);

    public List<(RedirectOrigin Origin, string Message)> Errors { get; } = [];

    /// <summary>
    /// Adds a redirect, unless its address has one: an error, but for a <paramref name="derived"/> redirect, which nobody
    /// wrote.
    /// </summary>
    public void Add(Redirect redirect, bool derived = false)
    {
        if (redirect.Pattern is { } pattern)
        {
            if (_byPattern.TryAdd(pattern.CanonicalFrom, redirect))
            {
                _patterns.Add(redirect);
                (_patternCollection ??= new()).Add(pattern.Compiled);
                (_byCompiledPattern ??= new())[pattern.Compiled] = redirect;
            }
            else if (!derived)
            {
                Errors.Add((redirect.Origin(), $"'{redirect.Display}' is redirected twice: {_byPattern[pattern.CanonicalFrom].Origin()} redirects it too"));
            }

            return;
        }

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
    /// The redirects in the order a host must try them: addresses, sorted, then prefixes, the longest first, then URL
    /// patterns in declaration order.
    /// </summary>
    public List<Redirect> Sort()
    {
        _prefixes.Sort(static (a, b) => b.File.Length != a.File.Length ? b.File.Length.CompareTo(a.File.Length) : string.CompareOrdinal(a.File, b.File));
        var redirects = new List<Redirect>(_byFile.Count + _patterns.Count);
        redirects.AddRange(_byFile.Values.Where(static x => !x.IsPrefix));

        // An address and its folder (/a and /a/) are one entry: no two are equal.
        redirects.Sort(static (a, b) => string.CompareOrdinal(a.From, b.From));
        redirects.AddRange(_prefixes);
        redirects.AddRange(_patterns);
        return redirects;
    }

    /// <summary>
    /// Whether the lists of a host have a rule for a redirect: a server never sees a fragment, so a page with
    /// <see cref="Redirect.Fragments"/> must answer for its address, unless the rule of its folder would answer first.
    /// </summary>
    public bool HasRule(Redirect redirect) => redirect.Fragments.Count == 0 || (!redirect.IsPattern && PrefixOf(redirect.File) != null);

    /// <summary>
    /// Matches <paramref name="path"/> against the table in priority order (exact addresses, folder prefixes, then URL
    /// patterns) and returns the safely encoded destination.
    /// </summary>
    public bool TryRewrite(string path, out string destination) => TryRewrite(path, out destination, out _);

    /// <summary>
    /// Matches <paramref name="path"/> against the table in priority order (exact addresses, folder prefixes, then URL
    /// patterns) and returns the safely encoded destination and matched <see cref="Redirect"/>.
    /// </summary>
    public bool TryRewrite(string path, out string destination, out Redirect? matched)
    {
        destination = "";
        matched = null;

        if (string.IsNullOrEmpty(path) || !path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        if (path.Contains('\\') || path.Any(char.IsControl))
        {
            return false;
        }

        var pathOnly = RedirectUrl.PathOf(path);

        if (pathOnly.Contains('%') && !RedirectUrl.HasUtf8Escapes(pathOnly))
        {
            return false;
        }

        var decoded = Uri.UnescapeDataString(pathOnly);

        if (RedirectUrl.CheckPath(decoded) != null)
        {
            return false;
        }

        // Exact address match.
        var file = RedirectUrl.FileOf(decoded);

        if (_byFile.TryGetValue(file, out var exact) && !exact.IsPrefix)
        {
            if (exact.Fragments.Count > 0 && path.IndexOf('#') is >= 0 and var hash)
            {
                var fragmentName = Uri.UnescapeDataString(path[(hash + 1)..]);

                if (exact.Fragments.FirstOrDefault(x => x.Name == fragmentName) is { } fragment)
                {
                    destination = fragment.To;
                    matched = exact;
                    return true;
                }
            }

            destination = exact.To;
            matched = exact;
            return true;
        }

        // Longest folder prefix match.
        if (PrefixOf(decoded) is { } prefix)
        {
            var suffix = decoded[prefix.File.Length..];
            destination = prefix.To + (suffix.Length == 0 ? "" : RedirectUrl.EncodePath(suffix));
            matched = prefix;
            return true;
        }

        // Ordered WHATWG UrlPattern match.
        return TryRewritePattern(pathOnly, out destination, out matched);
    }

    private bool TryRewritePattern(string pathOnly, out string destination, out Redirect? matched)
    {
        destination = "";
        matched = null;

        if (_patternCollection == null || _byCompiledPattern == null)
        {
            return false;
        }

        var url = DummyBase + pathOnly;
        var compiled = _patternCollection.FindPattern(url);

        if (compiled == null)
        {
            return false;
        }

        var redirect = _byCompiledPattern[compiled];
        var match = compiled.Match(url);

        if (match == null || !redirect.Pattern!.TryExpandMatch(match, out destination))
        {
            return false;
        }

        matched = redirect;
        return true;
    }

    /// <summary>
    /// Checks the sorted redirects against the files of the site (path to what made the file) and each other.
    /// </summary>
    public void Check(List<Redirect> redirects, IReadOnlyDictionary<string, VirtualFile> files)
    {
        // A file whose extension says nothing is the address itself, not a folder of it.
        foreach (var redirect in redirects)
        {
            if (!redirect.IsPrefix && !redirect.IsPattern && (files.TryGetValue(redirect.File, out var file) || files.TryGetValue(redirect.Path.TrimEnd('/'), out file)))
            {
                Errors.Add((redirect.Origin(), $"'{redirect.Display}' is redirected, but it is the address of '{file.SourcePath ?? file.Path}'"));
            }
        }

        if (_prefixes.Count > 0 || _patterns.Count > 0)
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

        var selfPatterns = new HashSet<Redirect>();

        if (_patterns.Count > 0)
        {
            var collisions = new (int Count, string? First)[_patterns.Count];

            foreach (var filePath in _paths)
            {
                var normalized = LocaleSet.NormalizeUrl(filePath);
                var encodedFile = DummyBase + RedirectUrl.EncodePath(filePath);
                var encodedNorm = normalized != filePath ? DummyBase + RedirectUrl.EncodePath(normalized) : null;

                if (!_patternCollection!.IsMatch(encodedFile) && (encodedNorm == null || !_patternCollection.IsMatch(encodedNorm)))
                {
                    continue;
                }

                for (var i = 0; i < _patterns.Count; i++)
                {
                    var compiled = _patterns[i].Pattern!.Compiled;

                    if (compiled.IsMatch(encodedFile) || (encodedNorm != null && compiled.IsMatch(encodedNorm)))
                    {
                        collisions[i] = (collisions[i].Count + 1, collisions[i].First ?? filePath);
                    }
                }
            }

            for (var i = 0; i < _patterns.Count; i++)
            {
                var pattern = _patterns[i];

                if (pattern.Pattern!.IsSelfRedirect)
                {
                    selfPatterns.Add(pattern);
                    Errors.Add((pattern.Origin(), $"redirects form a loop: '{pattern.Display}' -> '{pattern.Display}'"));
                }

                if (collisions[i].Count > 0)
                {
                    var (count, first) = collisions[i];
                    Errors.Add((pattern.Origin(), $"'{pattern.Display}' matches {count} file{(count == 1 ? "" : "s")} of the site, such as '{first}'"));
                }
            }
        }

        var loops = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < redirects.Count; i++)
        {
            var redirect = redirects[i];

            if (redirect.IsPattern)
            {
                if (!selfPatterns.Contains(redirect))
                {
                    FollowPattern(redirect, loops);
                }

                continue;
            }

            Follow(new Hop(redirect, null, redirect.To), loops);

            foreach (var fragment in redirect.Fragments)
            {
                Follow(new Hop(redirect, fragment, fragment.To), loops);
            }
        }
    }

    // The files of the site, sorted; empty without a prefix or pattern.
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
    /// A redirect taken at an address, or the one of a fragment of the address, and where it leads.
    /// </summary>
    private readonly record struct Hop(Redirect Redirect, RedirectFragment? Fragment, string To)
    {
        public string Display => Fragment == null ? Redirect.Display : $"{Redirect.Display}#{Fragment.Name}";

        public RedirectOrigin Origin => Fragment?.Origin ?? Redirect.Origin();
    }

    /// <summary>
    /// Follows a pattern redirect to detect loops and chains with other redirects.
    /// </summary>
    private void FollowPattern(Redirect redirect, HashSet<string> loops)
    {
        var pattern = redirect.Pattern!;

        if (!pattern.HasTargetPlaceholders)
        {
            Follow(new Hop(redirect, null, redirect.To), loops);
            return;
        }

        if (pattern.IsExternal || !pattern.TryCreateSamplePath(out var samplePath) || !pattern.TryRewrite(samplePath, out var firstTarget))
        {
            return;
        }

        var firstFile = RedirectUrl.FileOf(Uri.UnescapeDataString(RedirectUrl.PathOf(firstTarget)));

        if (Next(firstFile, firstTarget, prefixOnly: false, includeExact: false) is not { } next)
        {
            return;
        }

        var chain = new List<Hop> { new(redirect, null, firstTarget) };
        var visited = new Dictionary<string, int>(StringComparer.Ordinal) { [samplePath] = 0 };
        var currentPath = RedirectUrl.PathOf(firstTarget);

        while (true)
        {
            if (visited.TryGetValue(currentPath, out var start) || chain.Count > MaxHops)
            {
                ReportLoop(chain, chain.Count > MaxHops ? chain.FindLastIndex(chain.Count - 2, x => x.Redirect == chain[^1].Redirect) : start, loops);
                return;
            }

            if (chain.FindIndex(x => x.Redirect == next.Redirect) is >= 0 and var index)
            {
                ReportLoop(chain, index, loops);
                return;
            }

            visited[currentPath] = chain.Count;
            chain.Add(next);
            var to = next.To;

            if (RedirectUrl.IsExternal(to))
            {
                break;
            }

            currentPath = RedirectUrl.PathOf(to);
            var file = RedirectUrl.FileOf(Uri.UnescapeDataString(currentPath));

            if (Next(file, to, prefixOnly: false, includeExact: false) is not { } following)
            {
                break;
            }

            next = following;
        }

        Errors.Add((redirect.Origin(), $"'{redirect.Display}' is redirected to '{redirect.To}', which is redirected too by '{chain[1].Redirect.Display}'"));
    }

    /// <summary>
    /// Follows a redirect as a browser would, address by address: the same redirect of a folder can be taken twice, for two
    /// pages, without a loop.
    /// </summary>
    private void Follow(Hop first, HashSet<string> loops)
    {
        var redirect = first.Redirect;
        var file = first.Fragment == null ? redirect.TargetFile : RedirectUrl.TargetFile(first.To);

        if (file == null || Next(file, first.To, redirect.IsPrefix) is not { } next)
        {
            return;
        }

        // The redirect taken at each address.
        var chain = new List<Hop> { first };
        var visited = new Dictionary<(string File, RedirectFragment? Fragment), int> { [(redirect.File, first.Fragment)] = 0 };
        string to;

        while (true)
        {
            // Two folders can also make an address longer forever.
            if (visited.TryGetValue((file, next.Fragment), out var start) || chain.Count > MaxHops)
            {
                ReportLoop(chain, chain.Count > MaxHops ? chain.FindLastIndex(chain.Count - 2, x => x.Redirect == chain[^1].Redirect) : start, loops);
                return;
            }

            // Whatever the page, a folder or pattern that leads back to itself is a loop.
            if ((redirect.IsPrefix || redirect.IsPattern) && chain.FindIndex(x => x.Redirect == next.Redirect) is >= 0 and var index)
            {
                ReportLoop(chain, index, loops);
                return;
            }

            visited[(file, next.Fragment)] = chain.Count;
            chain.Add(next);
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
        Errors.Add((first.Origin, $"'{first.Display}' is redirected to '{first.To}{star}', which is redirected too: redirect it to '{to}{star}'"));
    }

    private const int MaxHops = 100;

    /// <summary>
    /// Reports a loop once, whichever redirect led to it, at its first address.
    /// </summary>
    private void ReportLoop(List<Hop> chain, int start, HashSet<string> loops)
    {
        var loop = chain.GetRange(Math.Max(start, 0), chain.Count - Math.Max(start, 0));
        var first = 0;

        for (var i = 1; i < loop.Count; i++)
        {
            if (string.CompareOrdinal(loop[i].Display, loop[first].Display) < 0)
            {
                first = i;
            }
        }

        loop = [.. loop[first..], .. loop[..first], loop[first]];
        var text = string.Join(" -> ", loop.Select(x => $"'{x.Display}'"));

        if (loops.Add(text))
        {
            Errors.Add((loop[0].Origin, $"redirects form a loop: {text}"));
        }
    }

    /// <summary>
    /// The redirect of an address, and where it leads. A prefix follows prefixes only: a page that moved out of its target
    /// is not a chain for the others.
    /// </summary>
    private Hop? Next(string file, string url, bool prefixOnly, bool includeExact = true)
    {
        if (!prefixOnly && includeExact && _byFile.TryGetValue(file, out var exact))
        {
            var fragment = exact.Fragments.Count > 0 && url.IndexOf('#') is >= 0 and var hash
                ? exact.Fragments.FirstOrDefault(x => x.Name == Uri.UnescapeDataString(url[(hash + 1)..]))
                : null;

            return new Hop(exact, fragment, fragment?.To ?? exact.To);
        }

        if (PrefixOf(file) is { } prefix)
        {
            var suffix = file[prefix.File.Length..];
            return new Hop(prefix, null, prefix.To + (suffix.Length == 0 ? "" : RedirectUrl.OfFile("/" + suffix)[1..]));
        }

        if (!prefixOnly && _patterns.Count > 0 && TryRewritePattern(RedirectUrl.PathOf(url), out var rewritten, out var matched))
        {
            return new Hop(matched!, null, rewritten);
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
    /// The pages to write: old file to target, with those of its fragments, for every address, and for every page under the
    /// target of a prefix, the ones that moved there included. An address wins over a prefix, a longer prefix over a shorter
    /// one.
    /// </summary>
    public List<(Redirect Redirect, string File, string To, IReadOnlyList<RedirectFragment> Fragments)> Pages(List<Redirect> redirects)
    {
        var pages = new List<(Redirect Redirect, string File, string To, IReadOnlyList<RedirectFragment> Fragments)>(redirects.Count);

        foreach (var redirect in redirects)
        {
            if (!redirect.IsPrefix && !redirect.IsPattern && RedirectUrl.IsPage(redirect.File))
            {
                pages.Add((redirect, redirect.File, redirect.To, redirect.Fragments));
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
                Add(prefix, "index.html", prefix.To, []);
                continue;
            }

            foreach (var file in Under(_paths, folder))
            {
                if (RedirectUrl.IsPage(file))
                {
                    Add(prefix, file[folder.Length..], RedirectUrl.OfFile(file), []);
                }
            }
        }

        // The old addresses under the target of a prefix, those of the other prefixes included: each goes through a prefix
        // once, or a prefix whose target holds its own folder would never end.
        var through = new List<HashSet<Redirect>?>(pages.Count);

        for (var i = 0; i < pages.Count; i++)
        {
            var (redirect, file, to, fragments) = pages[i];
            var seen = i < through.Count ? through[i] : null;

            foreach (var prefix in _prefixes)
            {
                if (prefix != redirect && seen?.Contains(prefix) != true && prefix.TargetFile is { } folder && file.StartsWith(folder, StringComparison.Ordinal)
                    && Add(prefix, file[folder.Length..], to, fragments))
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

        bool Add(Redirect prefix, string suffix, string to, IReadOnlyList<RedirectFragment> fragments)
        {
            var file = prefix.File + suffix;

            if (_byFile.ContainsKey(file) || PrefixOf(file) != prefix || !written.Add(file))
            {
                return false;
            }

            pages.Add((prefix, file, to, fragments));
            return true;
        }
    }
}
