// Writes Douze/Search/minisearch.js and Douze/Search/MINISEARCH-LICENSE.txt, the bundled MiniSearch UMD build that the
// `minisearch` step emits for client-side search.
//
//     dotnet run scripts/update-minisearch.cs
//
// Pin the version with the integrity the npm registry gives for its tarball
// (`npm view minisearch@<version> dist.integrity`).

#:property PublishAot=false

using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;

const string version = "7.2.0";
const string integrity = "sha512-dqT2XBYUOZOiC5t2HRnwADjhNS2cecp9u+TJRiJ1Qp/f5qjkeT5APcGPjHw+bz89Ms8Jp+cG4AlE+QZ/QnDglg==";

var repository = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(AppContext.GetData("EntryPointFilePath") as string ?? "scripts/update-minisearch.cs")))!;
var outputDir = Path.Combine(repository, "Douze", "Search");
Directory.CreateDirectory(outputDir);

using var http = new HttpClient();
var bytes = await http.GetByteArrayAsync($"https://registry.npmjs.org/minisearch/-/minisearch-{version}.tgz");
var actual = "sha512-" + Convert.ToBase64String(SHA512.HashData(bytes));

if (actual != integrity)
{
    throw new InvalidOperationException($"minisearch@{version}: integrity {actual}, expected {integrity}");
}

byte[]? bundle = null;
byte[]? license = null;

using (var tar = new TarReader(new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress)))
{
    while (tar.GetNextEntry() is { } entry)
    {
        if (entry.DataStream is not { } data)
        {
            continue;
        }

        if (entry.Name is "package/dist/umd/index.js")
        {
            using var memory = new MemoryStream();
            data.CopyTo(memory);
            bundle = memory.ToArray();
        }
        else if (entry.Name is "package/LICENSE.txt")
        {
            using var memory = new MemoryStream();
            data.CopyTo(memory);
            license = memory.ToArray();
        }
    }
}

if (bundle is null || license is null)
{
    throw new InvalidOperationException($"minisearch@{version}: missing dist/umd/index.js or LICENSE.txt");
}

await File.WriteAllBytesAsync(Path.Combine(outputDir, "minisearch.js"), bundle);
await File.WriteAllBytesAsync(Path.Combine(outputDir, "MINISEARCH-LICENSE.txt"), license);

Console.WriteLine($"Updated Douze/Search/minisearch.js ({bundle.Length:N0} bytes) from minisearch@{version}");
