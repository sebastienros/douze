using System.Collections.Concurrent;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Workflow.Steps;

namespace Douze.Workflow;

/// <summary>
/// Resolves the links of the twins of a build: to the twin of the page a link names, to the page itself when it has none,
/// or to the file, as an absolute url.
/// </summary>
/// <remarks>
/// The pages are found in <c>collections.urls</c>: without a <c>collect</c> step upstream, links go to the HTML pages. What
/// each url leads to is found once per build, since the same pages are linked from everywhere; each unit still records the
/// pages it looked for.
/// </remarks>
internal sealed class TwinLinks
{
    private readonly string? _site;     // site.url without its trailing slash
    private readonly string _folder;    // its path: "/docs" for https://example.com/docs, "" at the root of a host
    private readonly LocaleSet _locales;
    private readonly ConcurrentDictionary<string, Target> _targets = new(StringComparer.Ordinal);

    public TwinLinks(BuildContext build)
    {
        _site = build.Site.Url?.TrimEnd('/');
        _folder = _site != null && Uri.TryCreate(_site, UriKind.Absolute, out var uri) ? uri.AbsolutePath.TrimEnd('/') : "";
        _locales = build.Locales;
    }

    /// <summary>
    /// The page of a url: the path of its twin and its absolute url, null without a twin. <paramref name="Exists"/> is false
    /// for a url that is not a page.
    /// </summary>
    private sealed record Target(bool Exists, string? Path, string? Url)
    {
        public static readonly Target Missing = new(false, null, null);
    }

    /// <summary>
    /// A resolved link. <c>Path</c> is the target inside the site, null for a link that is not inside; <c>IsTwin</c> tells
    /// whether it is a twin.
    /// </summary>
    public readonly record struct Link(string Url, string? Path, bool IsTwin);

    /// <summary>
    /// The resolver of the links of one page.
    /// </summary>
    public Page For(string page, Metadata metadata, StepContext context)
    {
        if (!context.Scopes.TryResolveTracked(metadata, CollectStep.Collections, null, context.Dependencies, out var node, out var recorder))
        {
            return new Page(this, page, context, null, null);
        }

        return new Page(this, page, context, (node as NodeObject)?[CollectStep.Urls] as NodeObject, recorder?.Member(CollectStep.Urls));
    }

    public sealed class Page(TwinLinks links, string page, StepContext context, NodeObject? urls, AccessRecorder? recorder)
    {
        public Link Resolve(string link)
        {
            if (links._site is { } site && link.StartsWith(site, StringComparison.OrdinalIgnoreCase) && (link.Length == site.Length || link[site.Length] is '/' or '?' or '#'))
            {
                link = link.Length == site.Length ? "/" : link[site.Length] == '/' ? link[site.Length..] : "/" + link[site.Length..];
            }
            else if (link.Length == 0 || link[0] is '#' or '?' || link.StartsWith("//", StringComparison.Ordinal) || HasScheme(link))
            {
                return new(link, null, false);
            }

            var end = link.AsSpan().IndexOfAny('?', '#');
            var suffix = end < 0 ? "" : link[end..];
            var path = end < 0 ? link : link[..end];

            // Most links are paths from the root without anything to normalize.
            if (path[0] != '/' || path.Contains("/.", StringComparison.Ordinal) || path.Contains("//", StringComparison.Ordinal))
            {
                if (CheckLinksStep.Resolve(new FPath(page), path) is not { } resolved)
                {
                    return new(link, null, false);
                }

                path = resolved;
            }

            var target = Find(path);

            // A site under a folder of its host: the path may have the folder already.
            if (!target.Exists && links._folder is { Length: > 0 } folder && path.StartsWith(folder, StringComparison.Ordinal) && (path.Length == folder.Length || path[folder.Length] == '/'))
            {
                path = path.Length == folder.Length ? "/" : path[folder.Length..];
                target = Find(path);
            }

            return target.Path == null
                ? new((links._site ?? "") + path + suffix, path + suffix, false)
                : suffix.Length == 0 ? new(target.Url!, target.Path, true) : new(target.Url + suffix, target.Path + suffix, true);
        }

        private Target Find(string path)
        {
            var name = LocaleSet.NormalizeUrl(path.Contains('%') ? Uri.UnescapeDataString(path) : path);
            var target = Lookup(name);

            if (!target.Exists && !name.EndsWith('/') && !System.IO.Path.HasExtension(name))
            {
                target = Lookup(name + "/");
            }

            // A page that is not translated: the page of the default locale.
            if (!target.Exists && links._locales.StripPrefix(name) is var stripped && stripped.Length != name.Length)
            {
                target = Lookup(stripped);
            }

            return target;
        }

        private Target Lookup(string url)
        {
            // The unit depends on the item, or on its absence.
            recorder?.Member(url)?.ReadWhole();

            if (urls == null || !urls.TryGetItem(url, out var node) || node is not NodeObject item)
            {
                return Target.Missing;
            }

            if (!links._targets.TryGetValue(url, out var target))
            {
                target = links._targets.GetOrAdd(url, Create(item));
            }

            return target;
        }

        private Target Create(NodeObject item)
        {
            if (item[CollectStep.Data] is not NodeValue<Metadata> { Value: var data })
            {
                return Target.Missing;
            }

            // The scopes are part of the result keys of the step (MarkdownTwins.KeysHash).
            var source = item[CollectStep.InputPath] is NodeValue<string> { Value: { } input } ? new FPath(input) : (FPath?)null;
            var (twin, kind) = MarkdownTwins.UrlOf(data, source, "url", context.Scopes, DependencyTracker.Null);
            var path = kind == TwinKind.None ? null : MarkdownTwins.Escape(twin);

            return new Target(true, path, path == null ? null : (links._site ?? "") + path);
        }
    }

    private static bool HasScheme(string url)
    {
        var colon = url.IndexOf(':');
        return colon > 0 && char.IsAsciiLetter(url[0]) && url.AsSpan(0, colon).IndexOfAny('/', '?', '#') < 0;
    }
}
