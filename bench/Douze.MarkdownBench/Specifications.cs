namespace Douze.MarkdownBench;

internal static class Specifications
{
    private static readonly (string File, string Url)[] Files =
    [
        ("commonmark.json", "https://spec.commonmark.org/0.31.2/spec.json"),
        ("commonmark.txt", "https://spec.commonmark.org/0.31.2/spec.txt"),
        ("gfm.txt", "https://raw.githubusercontent.com/github/cmark-gfm/0.29.0.gfm.13/test/spec.txt"),
    ];

    /// <summary>
    /// Their license (CC-BY-SA) is not the one of this repository: downloaded, not committed.
    /// </summary>
    public static async Task FetchAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        using var client = new HttpClient();

        foreach (var (file, url) in Files)
        {
            await File.WriteAllBytesAsync(Path.Combine(folder, file), await client.GetByteArrayAsync(url));
            Console.WriteLine($"{file}: {url}");
        }
    }
}
