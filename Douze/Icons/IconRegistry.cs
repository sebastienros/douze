using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text;
using Douze.FileSystems;
using Douze.Workflow;
using Meziantou.Framework;

namespace Douze.Icons;

/// <summary>
/// Loads IconifyJSON icon sets from the site's source files with content-hash caching and dependency tracking,
/// falling back to the compile-time source-generated <c>theme</c> icons when no site override exists.
/// </summary>
internal sealed class IconRegistry
{
    private readonly ConcurrentDictionary<FPath, Lazy<Task<(bool Exists, byte[]? Bytes, Hash128 Hash)>>> _files = new();
    private readonly ConcurrentDictionary<Hash128, IconifyIconSet> _sets = new();

    /// <summary>
    /// Resolves <paramref name="name"/> from <paramref name="setName"/> (or <paramref name="fromPath"/> when given),
    /// recording file dependencies (including absent candidate paths) on <paramref name="step"/>.
    /// </summary>
    public async ValueTask<IconifyIcon> GetAsync(string setName, string name, string? fromPath, StepContext? step, CancellationToken ct)
    {
        if (fromPath is { Length: > 0 })
        {
            if (step == null)
            {
                throw new DouzeException("the icon tag needs a build step to load an icon set file");
            }

            var path = ResolveExplicitPath(fromPath);
            var (exists, bytes, hash) = await ReadSourceAsync(step.Build.Source, path);

            if (!exists || bytes == null)
            {
                step.Dependencies.RecordTemplate(path, DependencySet.Absent);
                throw new DouzeException($"icon set file '{fromPath}' was not found");
            }

            step.Dependencies.RecordTemplate(path, hash);
            var explicitSet = GetOrParse(hash, bytes, path.FullName);
            return explicitSet.TryGetIcon(name, out var found)
                ? found
                : throw new DouzeException($"icon '{name}' was not found in '{fromPath}'");
        }

        if (step != null)
        {
            foreach (var candidate in CandidatePaths(step.Build.Site, setName))
            {
                var (exists, bytes, hash) = await ReadSourceAsync(step.Build.Source, candidate);

                if (!exists || bytes == null)
                {
                    step.Dependencies.RecordTemplate(candidate, DependencySet.Absent);
                    continue;
                }

                step.Dependencies.RecordTemplate(candidate, hash);
                var set = GetOrParse(hash, bytes, candidate.FullName);
                return set.TryGetIcon(name, out var found)
                    ? found
                    : throw new DouzeException($"icon '{setName}:{name}' was not found in '{candidate}'");
            }
        }

        if (setName.Equals("theme", StringComparison.OrdinalIgnoreCase) && TryGetBuiltInThemeIcon(name, out var builtIn))
        {
            return builtIn;
        }

        throw new DouzeException($"icon set '{setName}' was not found (expected e.g. 'icons/{setName}.json' or '_data/icons/{setName}.json')");
    }

    /// <summary>
    /// Built-in docs theme icons generated at compile time by <c>Meziantou.Framework.Iconify</c>'s source generator.
    /// </summary>
    internal static bool TryGetBuiltInThemeIcon(string name, out IconifyIcon icon)
    {
        switch (name.ToLowerInvariant())
        {
            case "menu":
                icon = Iconify.DocsTheme.Icons.Menu;
                return true;
            case "search":
                icon = Iconify.DocsTheme.Icons.Search;
                return true;
            case "sun":
                icon = Iconify.DocsTheme.Icons.Sun;
                return true;
            case "moon":
                icon = Iconify.DocsTheme.Icons.Moon;
                return true;
            case "repo":
                icon = Iconify.DocsTheme.Icons.Repo;
                return true;
            case "languages":
                icon = Iconify.DocsTheme.Icons.Languages;
                return true;
            default:
                icon = default!;
                return false;
        }
    }

    /// <summary>
    /// Renders <paramref name="icon"/> as an inline <c>&lt;svg&gt;</c> element with optional size, class, title, and
    /// additional HTML attributes.
    /// </summary>
    public static string RenderSvg(
        IconifyIcon icon,
        string? cssClass,
        string? width,
        string? height,
        string? title,
        ImmutableArray<(string Name, string? Value)> attributes)
    {
        var w = width ?? FormatDimension(icon.Width);
        var h = height ?? FormatDimension(icon.Height);

        var hasAriaHidden = false;
        var hasAriaLabel = false;
        var hasRole = false;

        foreach (var (attrName, _) in attributes)
        {
            if (attrName.Equals("aria-hidden", StringComparison.OrdinalIgnoreCase))
            {
                hasAriaHidden = true;
            }
            else if (attrName.Equals("aria-label", StringComparison.OrdinalIgnoreCase) || attrName.Equals("aria-labelledby", StringComparison.OrdinalIgnoreCase))
            {
                hasAriaLabel = true;
            }
            else if (attrName.Equals("role", StringComparison.OrdinalIgnoreCase))
            {
                hasRole = true;
            }
        }

        var sb = new StringBuilder(icon.Body.Length + 128);
        sb.Append("<svg xmlns=\"http://www.w3.org/2000/svg\"");

        if (!string.IsNullOrEmpty(cssClass))
        {
            sb.Append(" class=\"").Append(WebUtility.HtmlEncode(cssClass)).Append('"');
        }

        sb.Append(" width=\"").Append(WebUtility.HtmlEncode(w)).Append('"');
        sb.Append(" height=\"").Append(WebUtility.HtmlEncode(h)).Append('"');
        sb.Append(" viewBox=\"")
            .Append(FormatDimension(icon.Left)).Append(' ')
            .Append(FormatDimension(icon.Top)).Append(' ')
            .Append(FormatDimension(icon.Width)).Append(' ')
            .Append(FormatDimension(icon.Height)).Append('"');

        if (!hasAriaHidden && !hasAriaLabel && string.IsNullOrEmpty(title))
        {
            sb.Append(" aria-hidden=\"true\"");
        }
        else if (!hasRole && (!string.IsNullOrEmpty(title) || hasAriaLabel))
        {
            sb.Append(" role=\"img\"");
        }

        foreach (var (attrName, attrValue) in attributes)
        {
            sb.Append(' ').Append(attrName);

            if (attrValue != null)
            {
                sb.Append("=\"").Append(WebUtility.HtmlEncode(attrValue)).Append('"');
            }
        }

        sb.Append('>');

        if (!string.IsNullOrEmpty(title))
        {
            sb.Append("<title>").Append(WebUtility.HtmlEncode(title)).Append("</title>");
        }

        sb.Append(icon.Body);
        sb.Append("</svg>");
        return sb.ToString();
    }

    private static string FormatDimension(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private Task<(bool Exists, byte[]? Bytes, Hash128 Hash)> ReadSourceAsync(IFileSystem source, FPath path)
    {
        return _files.GetOrAdd(path, p => new Lazy<Task<(bool, byte[]?, Hash128)>>(async () =>
        {
            var bytes = await source.TryReadFileAsync(p);
            return bytes == null ? (false, null, DependencySet.Absent) : (true, bytes, Hash128.Of(bytes));
        }, LazyThreadSafetyMode.ExecutionAndPublication)).Value;
    }

    private IconifyIconSet GetOrParse(Hash128 hash, byte[] bytes, string displayPath)
    {
        return _sets.GetOrAdd(hash, _ =>
        {
            try
            {
                using var stream = new MemoryStream(bytes, writable: false);
                return Iconify.Load(stream);
            }
            catch (Exception e)
            {
                throw new DouzeException($"failed to load Iconify icon set '{displayPath}': {e.Message}");
            }
        });
    }

    private static List<FPath> CandidatePaths(SiteOptions site, string setName)
    {
        if (setName.Length == 0 || setName.IndexOfAny(['/', '\\', ' ']) >= 0 || setName is "." or "..")
        {
            throw new DouzeException($"invalid icon set name '{setName}'");
        }

        var file = $"icons/{setName}.json";
        var paths = new List<FPath>(4);

        void AddUnique(FPath p)
        {
            if (!paths.Contains(p))
            {
                paths.Add(p);
            }
        }

        AddUnique(new FPath("/" + file));
        AddUnique(FPath.Combine(site.DataFolder, file));
        AddUnique(new FPath("/assets/" + file));

        if (site.ContentFolder != FPath.Root)
        {
            AddUnique(FPath.Combine(site.ContentFolder, "assets/" + file));
        }

        return paths;
    }

    private static FPath ResolveExplicitPath(string fromPath)
    {
        var normalized = fromPath.Replace('\\', '/').TrimStart('/');

        if (normalized.Length == 0 || normalized.Split('/').Contains(".."))
        {
            throw new DouzeException($"icon set path '{fromPath}' must be inside the source folder");
        }

        return new FPath("/" + normalized);
    }
}
