using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Douze.Bench;

/// <summary>
/// A Git history for a synthetic site, written with one <c>git fast-import</c>: a first commit with every file, then
/// commits that edit four pages each, by 60 authors. One commit in ten has a co-author, one in twenty is on a branch
/// merged at once, and one page in a hundred is renamed and edited. The history only depends on the site and on the number of
/// commits.
/// </summary>
internal static class GitHistory
{
    private const int EditsPerCommit = 4;
    private const int AuthorCount = 60;
    private const long FirstDate = 1_420_070_400; // 2015-01-01

    public static void Create(string root, int commits)
    {
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(x => Path.GetRelativePath(root, x).Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.Ordinal)
            .ToArray();

        var pages = files.Where(x => x.EndsWith(".md", StringComparison.Ordinal) && x.Contains("/page-", StringComparison.Ordinal)).ToArray();
        var renamed = pages.Where((_, i) => i % 100 == 0).ToHashSet();
        var texts = pages.ToDictionary(x => x, x => File.ReadAllText(Path.Combine(root, x)));

        Git(root, null, "init", "--quiet", "--initial-branch=main");

        Git(root, stream =>
        {
            var mark = 0;

            void Text(string text) => stream.Write(Encoding.UTF8.GetBytes(text));

            void Data(ReadOnlySpan<byte> bytes)
            {
                Text(string.Create(CultureInfo.InvariantCulture, $"data {bytes.Length}\n"));
                stream.Write(bytes);
                Text("\n");
            }

            int Commit(string branch, int number, int? from, int? merge)
            {
                var author = number * 7919 % AuthorCount;
                var date = FirstDate + number * 3600L;
                var message = $"Change {number}\n" + (number % 10 == 0 ? $"\nCo-authored-by: Author {(author + 1) % AuthorCount} <author{(author + 1) % AuthorCount}@example.org>\n" : "");
                mark++;
                Text(string.Create(CultureInfo.InvariantCulture, $"commit refs/heads/{branch}\nmark :{mark}\n"));
                Text(string.Create(CultureInfo.InvariantCulture, $"author Author {author} <author{author}@example.org> {date} +0000\ncommitter Author {author} <author{author}@example.org> {date} +0000\n"));
                Data(Encoding.UTF8.GetBytes(message));
                Text(from == null ? "" : $"from :{from}\n");
                Text(merge == null ? "" : $"merge :{merge}\n");
                return mark;
            }

            void Modify(string path, ReadOnlySpan<byte> content)
            {
                Text($"M 100644 inline {path}\n");
                Data(content);
            }

            static string Old(string path) => path.Replace("/page-", "/draft-", StringComparison.Ordinal);

            var last = Commit("main", 0, null, null);

            foreach (var file in files)
            {
                Modify(renamed.Contains(file) ? Old(file) : file, File.ReadAllBytes(Path.Combine(root, file)));
            }

            var random = new Random(commits);
            var pending = new Queue<string>(renamed.Order(StringComparer.Ordinal));
            var renameEvery = Math.Max(1, commits / (renamed.Count + 1));

            // Edits four pages other than those of 'except', in the open commit.
            HashSet<string> Edit(int number, HashSet<string>? except)
            {
                var edited = new HashSet<string>(StringComparer.Ordinal);

                while (edited.Count < EditsPerCommit)
                {
                    var page = pages[random.Next(pages.Length)];

                    if (except?.Contains(page) == true || !edited.Add(page))
                    {
                        continue;
                    }

                    // The page keeps its size: the line of the previous revision is replaced.
                    var text = texts[page];
                    var line = text.LastIndexOf("\nRevision ", StringComparison.Ordinal);
                    texts[page] = (line < 0 ? text : text[..line]) + $"\nRevision {number}.\n";
                    WritePage(page);
                }

                return edited;
            }

            void WritePage(string page) => Modify(pending.Contains(page) ? Old(page) : page, Encoding.UTF8.GetBytes(texts[page]));

            for (var i = 1; i < commits; i++)
            {
                if (i % 20 == 0)
                {
                    var side = Commit("side", i, last, null);
                    var branch = Edit(i, null);
                    var main = Commit("main", i, last, null);
                    Edit(i, branch);

                    // A merge starts from the tree of its first parent: the files of the branch are written again.
                    last = Commit("main", i, main, side);

                    foreach (var page in branch)
                    {
                        WritePage(page);
                    }

                    continue;
                }

                last = Commit("main", i, last, null);

                if (i % renameEvery == 0 && pending.TryDequeue(out var path))
                {
                    Text($"R {Old(path)} {path}\n");
                    texts[path] += $"\nRenamed in revision {i}.\n";
                    WritePage(path);
                }

                Edit(i, null);
            }

            foreach (var page in pending)
            {
                last = Commit("main", commits, last, null);
                Text($"R {Old(page)} {page}\n");
            }
        }, "fast-import", "--quiet");

        Git(root, null, "reset", "--quiet", "--hard", "main");
        Console.WriteLine($"{commits} commits written to {root}");
    }

    private static void Git(string root, Action<Stream>? input, params string[] arguments)
    {
        var info = new ProcessStartInfo("git", ["-C", root, .. arguments]) { RedirectStandardInput = input != null };
        using var process = Process.Start(info)!;

        if (input != null)
        {
            using var stream = new BufferedStream(process.StandardInput.BaseStream, 1 << 20);
            input(stream);
        }

        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            throw new BenchException($"git {arguments[0]} failed with exit code {process.ExitCode}");
        }
    }
}
