using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Douze.Workflow;

namespace Douze.Tools;

/// <summary>
/// One package entry from an npm <c>package-lock.json</c> (lockfileVersion 2 or 3).
/// </summary>
/// <param name="Path">Relative path inside the tree, starting with <c>node_modules/</c> (for example
/// <c>node_modules/@codemirror/state</c> or <c>node_modules/a/node_modules/b</c>).</param>
/// <param name="Resolved">The tarball URL.</param>
/// <param name="Integrity">The subresource integrity string (<c>sha512-...</c>).</param>
/// <param name="HasInstallScript">Whether the lockfile marks the package with <c>hasInstallScript: true</c>.</param>
internal sealed record NpmLockedPackage(string Path, string Resolved, string Integrity, bool HasInstallScript);

/// <summary>
/// The runtime packages declared in an npm <c>package-lock.json</c> (lockfileVersion 2 or 3), validated and ordered
/// so parent packages are extracted before nested <c>node_modules</c> children. Douze resolves no versions and runs
/// no install scripts.
/// </summary>
internal sealed record NpmLockFile(ImmutableArray<NpmLockedPackage> Packages, int DevCount, Hash128 Hash)
{
    private const string NodeModulesPrefix = "node_modules/";

    public static NpmLockFile Parse(string json, string sourceName, string? platform = null)
        => Parse(Encoding.UTF8.GetBytes(json), sourceName, platform);

    /// <summary>
    /// Parses a <c>package-lock.json</c> document.
    /// </summary>
    /// <exception cref="DouzeException">The lockfile is invalid, uses lockfileVersion 1, contains workspace links, or
    /// has an entry without a valid <c>resolved</c> URL and <c>integrity</c> hash.</exception>
    public static NpmLockFile Parse(ReadOnlySpan<byte> utf8, string sourceName, string? platform = null)
    {
        JsonDocument document;

        try
        {
            document = JsonDocument.Parse(utf8.ToArray());
        }
        catch (JsonException e)
        {
            throw new DouzeException($"'{sourceName}' is not valid JSON: {e.Message}");
        }

        using (document)
        {
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new DouzeException($"'{sourceName}' must be a JSON object");
            }

            if (root.TryGetProperty("lockfileVersion", out var versionElement) && versionElement.ValueKind == JsonValueKind.Number && versionElement.TryGetInt32(out var version) && version < 2)
            {
                throw new DouzeException($"'{sourceName}' uses lockfileVersion {version} (no 'packages' section): regenerate it with npm 7 or later");
            }

            if (!root.TryGetProperty("packages", out var packages) || packages.ValueKind != JsonValueKind.Object)
            {
                throw new DouzeException($"'{sourceName}' has no 'packages' object (lockfileVersion 2 or 3 is required)");
            }

            var (nodeOs, nodeCpu) = NodePlatform(platform ?? NpmTool.CurrentPlatform);
            var entries = new List<NpmLockedPackage>();
            var devCount = 0;

            foreach (var property in packages.EnumerateObject())
            {
                var key = property.Name;

                if (key.Length == 0)
                {
                    continue;
                }

                var entry = property.Value;

                if (entry.ValueKind != JsonValueKind.Object)
                {
                    throw new DouzeException($"'{sourceName}': package entry '{key}' must be an object");
                }

                if (IsTrue(entry, "dev") || IsTrue(entry, "devOptional"))
                {
                    devCount++;
                    continue;
                }

                if (IsTrue(entry, "link"))
                {
                    throw new DouzeException($"'{sourceName}': '{key}' is a workspace link, which Douze cannot unpack");
                }

                var optional = IsTrue(entry, "optional");

                if (optional && (!MatchesPlatformList(entry, "os", nodeOs) || !MatchesPlatformList(entry, "cpu", nodeCpu)))
                {
                    continue;
                }

                ValidatePackagePath(key, sourceName);

                var resolved = GetString(entry, "resolved");
                var integrity = GetString(entry, "integrity");

                if (optional && string.IsNullOrEmpty(resolved))
                {
                    // Optional dependency skipped on the author's platform when the lockfile was created.
                    continue;
                }

                if (string.IsNullOrEmpty(resolved))
                {
                    throw new DouzeException($"'{sourceName}': '{key}' has no 'resolved' tarball URL");
                }

                if (!Uri.TryCreate(resolved, UriKind.Absolute, out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
                {
                    throw new DouzeException($"'{sourceName}': '{key}' has an unsupported 'resolved' URL '{resolved}' (https is required)");
                }

                if (string.IsNullOrEmpty(integrity))
                {
                    throw new DouzeException($"'{sourceName}': '{key}' has no 'integrity' hash");
                }

                try
                {
                    _ = Integrity.Parse(integrity);
                }
                catch (DouzeException e)
                {
                    throw new DouzeException($"'{sourceName}': '{key}' has an invalid integrity: {e.Message}");
                }

                entries.Add(new NpmLockedPackage(key, resolved, integrity, IsTrue(entry, "hasInstallScript")));
            }

            entries.Sort(static (a, b) =>
            {
                var depth = Depth(a.Path).CompareTo(Depth(b.Path));
                return depth != 0 ? depth : string.CompareOrdinal(a.Path, b.Path);
            });

            var hashInputs = new string[entries.Count * 3];

            for (var i = 0; i < entries.Count; i++)
            {
                hashInputs[i * 3] = entries[i].Path;
                hashInputs[i * 3 + 1] = entries[i].Resolved;
                hashInputs[i * 3 + 2] = entries[i].Integrity;
            }

            return new NpmLockFile([.. entries], devCount, Hash128.OfStrings(hashInputs));
        }
    }

    private static void ValidatePackagePath(string path, string sourceName)
    {
        if (!path.StartsWith(NodeModulesPrefix, StringComparison.Ordinal)
            || path.Length == NodeModulesPrefix.Length
            || path.EndsWith('/')
            || path.Contains('\\', StringComparison.Ordinal))
        {
            throw new DouzeException($"'{sourceName}': invalid package path '{path}' (must be under 'node_modules/')");
        }

        foreach (var segment in path.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                throw new DouzeException($"'{sourceName}': invalid package path '{path}'");
            }
        }
    }

    private static int Depth(string path)
    {
        var count = 0;
        var index = 0;

        while ((index = path.IndexOf("/node_modules/", index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += "/node_modules/".Length;
        }

        return count;
    }

    private static bool IsTrue(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? GetString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool MatchesPlatformList(JsonElement obj, string property, string current)
    {
        if (!obj.TryGetProperty(property, out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return true;
        }

        var hasPositive = false;
        var matchedPositive = false;

        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 } value)
            {
                continue;
            }

            if (value[0] == '!')
            {
                if (string.Equals(value[1..], current, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            else
            {
                hasPositive = true;

                if (string.Equals(value, current, StringComparison.Ordinal))
                {
                    matchedPositive = true;
                }
            }
        }

        return !hasPositive || matchedPositive;
    }

    private static (string Os, string Cpu) NodePlatform(string platform)
    {
        var os = platform.StartsWith("osx-", StringComparison.Ordinal) ? "darwin"
            : platform.StartsWith("win-", StringComparison.Ordinal) ? "win32"
            : platform.StartsWith("linux-", StringComparison.Ordinal) ? "linux"
            : platform.Split('-')[0];

        var arch = platform[(platform.LastIndexOf('-') + 1)..];
        var cpu = arch == "x86" ? "ia32" : arch;

        return (os, cpu);
    }
}
