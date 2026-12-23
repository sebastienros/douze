// Writes Douze/Scripting/libraries.zip, the script libraries Douze runs at build time: KaTeX (its script, its stylesheet
// and its fonts) for `markdown.math`, Mermaid for `markdown.mermaid`, with their licenses.
//
//     dotnet run scripts/update-script-libraries.cs
//
// Pin a version with the integrity the npm registry gives for its tarball (`npm view katex@<version> dist.integrity`),
// and set the same version in Douze/Markdown/FormulaRenderer.cs or Douze/Markdown/DiagramRenderer.cs.

#:property PublishAot=false

using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

(string Name, string Version, string Integrity)[] packages =
[
    ("katex", "0.19.1", "sha512-jG8uKntjSEcm2EpQOh0XturpPuuC9r3Sq5HLHdsFdWZT27E672SF19QEi+of0/YeOy15lDgRhKvr5614uRrEfA=="),
    ("mermaid", "13.0.0", "sha512-0Uk8PJOpT+swi1Pl+tuja0rpeBFNpC8KXNQwFqyBvggxR3ywmM6fA4JJDSJCTjFvPHSjlly7dsuedjHZR4GGIQ=="),
];

var repository = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(AppContext.GetData("EntryPointFilePath") as string ?? "scripts/update-script-libraries.cs")))!;
var output = Path.Combine(repository, "Douze", "Scripting", "libraries.zip");
var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);

using var http = new HttpClient();

foreach (var (name, version, integrity) in packages)
{
    var bytes = await http.GetByteArrayAsync($"https://registry.npmjs.org/{name}/-/{name}-{version}.tgz");
    var actual = "sha512-" + Convert.ToBase64String(SHA512.HashData(bytes));

    if (actual != integrity)
    {
        throw new InvalidOperationException($"{name}@{version}: integrity {actual}, expected {integrity}");
    }

    using var tar = new TarReader(new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress));

    while (tar.GetNextEntry() is { } entry)
    {
        var path = entry.Name["package/".Length..];

        var target = path switch
        {
            "LICENSE" => $"{name}/LICENSE.txt",
            "THIRD_PARTY_NOTICES" => $"{name}/THIRD_PARTY_NOTICES.txt",
            "dist/katex.min.js" => $"{name}/{name}.js",
            // Mermaid by modules, one per type of diagram, without those that draw as text.
            "dist/mermaid.esm.min.mjs" => $"{name}/{name}.mjs",
            _ when path.StartsWith("dist/chunks/", StringComparison.Ordinal) && path.Count(x => x == '/') == 2 && !path.Contains("ascii", StringComparison.Ordinal) => $"{name}/{path["dist/".Length..]}",
            "dist/katex.min.css" => $"{name}/katex.css",
            _ when path.StartsWith("dist/fonts/", StringComparison.Ordinal) && path.EndsWith(".woff2", StringComparison.Ordinal) => $"{name}/fonts/{Path.GetFileName(path)}",
            _ => null,
        };

        if (target == null)
        {
            continue;
        }

        // An empty file, which Mermaid has one of, has no stream.
        using var memory = new MemoryStream();
        entry.DataStream?.CopyTo(memory);
        files[target] = memory.ToArray();
    }
}

// Every browser that runs the rest of the stylesheet reads WOFF2: the WOFF and TrueType copies are left out. A formula
// wider than the page scrolls in its own box.
var css = Regex.Replace(Encoding.UTF8.GetString(files["katex/katex.css"]), """,url\([^)]*\.(?:woff|ttf)\) format\("(?:woff|truetype)"\)""", "");

if (css.Contains(".ttf", StringComparison.Ordinal) || files.Keys.Count(x => x.EndsWith(".woff2", StringComparison.Ordinal)) != Regex.Count(css, "@font-face"))
{
    throw new InvalidOperationException("The fonts of katex.css changed: update the replacement of this script");
}

files["katex/katex.css"] = Encoding.UTF8.GetBytes($"/*! KaTeX {packages[0].Version}, MIT License: see LICENSE.txt */\n{css.TrimEnd()}\n.katex-display{{overflow:auto hidden}}\n");

// Only the modules that Mermaid imports, from its entry point: most of the others are for drawing as text.
var reachable = new HashSet<string>(StringComparer.Ordinal);
var pending = new Stack<string>(["mermaid/mermaid.mjs"]);

while (pending.TryPop(out var module))
{
    if (module.Contains("ascii", StringComparison.Ordinal) || !reachable.Add(module))
    {
        continue;
    }

    if (!files.TryGetValue(module, out var content))
    {
        throw new InvalidOperationException($"'{module}' is imported, but is not in the package");
    }

    var folder = module[..(module.LastIndexOf('/') + 1)];

    foreach (Match import in Regex.Matches(Encoding.UTF8.GetString(content), "\"(?:\\./)?(chunks/)?([\\w-]+\\.mjs)\""))
    {
        pending.Push((import.Groups[1].Success ? "mermaid/chunks/" : folder) + import.Groups[2].Value);
    }
}

foreach (var module in files.Keys.Where(x => x.EndsWith(".mjs", StringComparison.Ordinal) && !reachable.Contains(x)).ToList())
{
    files.Remove(module);
}

using (var zip = new ZipArchive(File.Create(output), ZipArchiveMode.Create))
{
    foreach (var (path, content) in files)
    {
        var entry = zip.CreateEntry(path, path.EndsWith(".woff2", StringComparison.Ordinal) ? CompressionLevel.NoCompression : CompressionLevel.SmallestSize);
        entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var stream = entry.Open();
        stream.Write(content);
    }
}

Console.WriteLine($"{output}: {files.Count} files, {new FileInfo(output).Length:N0} bytes ({string.Join(", ", packages.Select(x => $"{x.Name} {x.Version}"))})");
