// Writes Douze/Markdown/Math/, the font that formulas are drawn with (markdown.math) and its license: STIX Two Math, SIL
// Open Font License.
//
//     dotnet run scripts/update-math-font.cs
//
// Pin the version with the integrity the npm registry gives for its tarball
// (`npm view @fontsource/stix-two-math@<version> dist.integrity`).

#:property PublishAot=false

using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;

const string version = "5.3.1";
const string integrity = "sha512-PFbVOp3bLbdHizxc82Wv5nI/BiDvF4mNXxxyVDEP1t+3PFKAVhrs+6QvuBmVu9OA8kTkPI13GyrXDjBiwu5mkg==";

var repository = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(AppContext.GetData("EntryPointFilePath") as string ?? "scripts/update-math-font.cs")))!;
var folder = Path.Combine(repository, "Douze", "Markdown", "Math");
Directory.CreateDirectory(folder);

using var http = new HttpClient();
var bytes = await http.GetByteArrayAsync($"https://registry.npmjs.org/@fontsource/stix-two-math/-/stix-two-math-{version}.tgz");
var actual = "sha512-" + Convert.ToBase64String(SHA512.HashData(bytes));

if (actual != integrity)
{
    throw new InvalidOperationException($"stix-two-math@{version}: integrity {actual}, expected {integrity}");
}

var files = new Dictionary<string, string>
{
    ["package/files/stix-two-math-latin-400-normal.woff2"] = "stix-two-math.woff2",
    ["package/LICENSE"] = "stix-two-math.LICENSE.txt",
};

using var tar = new TarReader(new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress));

while (tar.GetNextEntry() is { } entry)
{
    if (files.Remove(entry.Name, out var name))
    {
        await entry.ExtractToFileAsync(Path.Combine(folder, name), overwrite: true);
    }
}

if (files.Count > 0)
{
    throw new InvalidOperationException($"stix-two-math@{version} has no {string.Join(", ", files.Keys)}");
}

Console.WriteLine($"{folder}: STIX Two Math {version}");
