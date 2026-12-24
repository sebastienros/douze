using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Douze.MarkdownBench;

/// <summary>
/// Hostile and malformed texts, each in a process of its own: a stack overflow or an endless loop ends that process only.
/// </summary>
internal static class Robustness
{
    // A size is not tried when the last one took this long.
    private const double StopAfterMs = 1500;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static readonly int[] Sizes = [2_000, 4_000, 8_000, 16_000, 32_000, 64_000, 128_000, 256_000];

    /// <summary>
    /// A text of about <c>n</c> characters.
    /// </summary>
    private static readonly (string Name, Func<int, string> Create)[] Cases =
    [
        ("nested quotes >>>", n => Repeat(">", n) + "a"),
        ("nested lists - - -", n => Repeat("- ", n) + "a"),
        ("nested lists by indentation", n => string.Concat(Enumerable.Range(0, (int)Math.Sqrt(n)).Select(i => new string(' ', i * 2) + "- a\n"))),
        ("quotes on many lines", n => Repeat("> a\n", n)),
        ("***", n => Repeat("*", n) + "a"),
        ("*a *a", n => Repeat("*a ", n)),
        ("a**b", n => Repeat("a**b", n)),
        ("*a_ ", n => Repeat("*a_ ", n)),
        ("*a **a", n => Repeat("*a **a ", n)),
        ("_a **b_ c**", n => Repeat("_a **b_ c** ", n)),
        ("**x* nested emphasis", n => Repeat("*a **a ", n / 2) + "b" + Repeat(" a** a*", n / 2)),
        ("escaped \\* and _", n => Repeat("\\*a_ ", n)),
        ("[[[", n => Repeat("[", n) + "a"),
        ("[a](", n => Repeat("[a](", n)),
        ("[a](<b", n => Repeat("[a](<b", n)),
        ("![![", n => Repeat("![", n) + "a"),
        ("![[]()", n => Repeat("![[]()", n)),
        ("[ and links", n => Repeat("[", n / 2) + Repeat("[a](b)", n / 2)),
        ("![ and links", n => Repeat("![", n / 2) + Repeat("[a](b)", n / 2)),
        ("[[a](b)] nested", n => Repeat("[", n / 3) + "a" + Repeat("](b)", n * 2 / 3)),
        ("[a][ references", n => "[a]: /u\n\n" + Repeat("[a][", n)),
        ("many definitions", n => string.Concat(Enumerable.Range(0, n / 12).Select(i => $"[a{i}]: /u\n")) + "\n[a1]"),
        ("the same definition", n => Repeat("[a]: /u\n", n) + "\n[a]"),
        ("((( in a link", n => "[a](" + Repeat("(", n)),
        ("``` run", n => Repeat("`", n) + "a"),
        ("` runs of growing length", n => string.Concat(Enumerable.Range(1, (int)Math.Sqrt(2.0 * n)).Select(i => new string('`', i) + " "))),
        ("`a", n => Repeat("`a", n | 1)),
        ("<<<", n => Repeat("<", n)),
        ("<a ", n => "x " + Repeat("<a ", n)),
        ("<a href=\"", n => "x " + Repeat("<a href=\"", n)),
        ("<!-- unclosed", n => "x " + Repeat("<!--", n)),
        ("<? unclosed", n => "x " + Repeat("<?", n)),
        ("<![CDATA[ unclosed", n => "x " + Repeat("<![CDATA[", n)),
        ("<!A unclosed", n => "x " + Repeat("<!A", n)),
        ("<a:", n => "x " + Repeat("<a:", n)),
        ("&&&", n => Repeat("&", n)),
        ("&a", n => Repeat("&a", n)),
        ("|||", n => Repeat("|", n)),
        ("a|a|a then dashes", n => Repeat("a|", n / 2) + "\n" + Repeat("-|", n / 2)),
        ("a|b rows", n => "a|b\n-|-\n" + Repeat("a|b\n", n)),
        ("wide header, short rows", n => Repeat("a|", n / 3) + "\n" + Repeat("-|", n / 3) + "\n" + Repeat("a\n", n / 3)),
        ("rows without a header", n => Repeat("a|b\n", n)),
        ("unclosed fence", n => "```\n" + Repeat("a\n", n)),
        ("many fences", n => Repeat("```\na\n```\n", n)),
        ("setext", n => Repeat("a\n", n) + "==="),
        ("empty lines in a list", n => "- a\n" + Repeat("\n", n) + "  b"),
        ("many items", n => Repeat("- a\n", n)),
        ("tabs", n => Repeat("\t", n) + "a"),
        ("spaces then a", n => "a" + Repeat(" ", n) + "b"),
        ("NUL characters", n => Repeat("\0", n)),
        ("lone surrogates", n => Repeat("*\uD800", n)),
        ("one long word", n => Repeat("a", n)),
        ("one long line of words", n => Repeat("word ", n)),
        ("\\\\\\", n => Repeat("\\", n)),
        ("http://a", n => Repeat("http://a", n)),
        ("http://a.b spaced", n => Repeat("http://a.b ", n)),
        ("www.", n => Repeat("www.", n)),
        ("https://_ invalid domains", n => Repeat("https://_.a_,", n)),
        ("[^a] undefined", n => Repeat("[^a]", n)),
        ("[^a] of one note", n => "[^a]: note\n\n" + Repeat("[^a] ", n)),
        ("nested footnotes", n => Repeat("[^a]: ", n) + "b [^a]"),
        ("{ unclosed", n => Repeat("a {#b ", n)),
        ("{{{", n => "a " + Repeat("{", n)),
        ("{.a} on a word", n => Repeat("*a*{.b} ", n)),
        (":::a unclosed", n => Repeat(":::a\n", n)),
        ("definitions", n => Repeat("a\n: b\n\n", n)),
        ("nested definitions", n => "a\n" + Repeat(": ", n) + "b"),
        ("[!NOTE]", n => Repeat("> [!NOTE]\n", n)),
    ];

    private static string Repeat(string text, int length) => new StringBuilder().Insert(0, text, Math.Max(1, length / text.Length)).ToString();

    /// <summary>
    /// Runs every case for both libraries, two processes at a time, and prints a row each.
    /// </summary>
    public static async Task RunAsync(string? only)
    {
        Console.WriteLine($"Time in ms of one conversion, by size (characters). Growth: the exponent of the last two sizes that took over 5 ms (1 is linear, 2 quadratic).\n");
        Console.WriteLine($"| Case | Extensions | Library | {string.Join(" | ", Sizes.Select(x => $"{x / 1000}k"))} | Growth | End |\n|---|---|---|{string.Concat(Sizes.Select(_ => "---:|"))}---:|---|");

        var work = Cases.Where(x => only == null || x.Name.Contains(only, StringComparison.Ordinal))
            .SelectMany(x => new[] { Configuration.CommonMark, Configuration.Extensions }, (x, configuration) => (x.Name, Configuration: configuration))
            .SelectMany(_ => new[] { "markdig", "meziantou" }, (x, engine) => (x.Name, x.Configuration, Engine: engine))
            .ToList();

        var rows = new string[work.Count];

        await Parallel.ForAsync(0, work.Count, new ParallelOptions { MaxDegreeOfParallelism = 2 }, async (i, ct) =>
        {
            var (name, configuration, engine) = work[i];
            var (times, end) = await RunChildAsync(["hostile-child", engine, configuration.ToString(), Array.FindIndex(Cases, x => x.Name == name).ToString(CultureInfo.InvariantCulture)]);
            var cells = Sizes.Select((_, k) => k < times.Count ? times[k].ToString("0.0", CultureInfo.InvariantCulture) : "");
            var growth = "";

            if (times.Count >= 3 && times[^2] > 5)
            {
                growth = Math.Log2(times[^1] / times[^2]).ToString("0.0", CultureInfo.InvariantCulture);
            }

            rows[i] = $"| `{name.Replace("|", "\\|", StringComparison.Ordinal)}` | {(configuration == Configuration.Extensions ? "yes" : "no")} | {engine} | {string.Join(" | ", cells)} | {growth} | {end} |";
        });

        Array.ForEach(rows, Console.WriteLine);
    }

    private static async Task<(List<double> Times, string End)> RunChildAsync(string[] arguments)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardError = true };

        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet")
        {
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Douze.MarkdownBench.dll"));
        }

        Array.ForEach(arguments, start.ArgumentList.Add);
        start.Environment["DOTNET_DbgEnableMiniDump"] = "0";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(Timeout);
        var end = "";

        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            end = $"stopped after {Timeout.TotalSeconds} s";
        }

        var times = new List<double>();

        foreach (var line in (await output).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (double.TryParse(line, CultureInfo.InvariantCulture, out var time))
            {
                times.Add(time);
            }
            else
            {
                end = line;
            }
        }

        if (end.Length == 0 && process.ExitCode != 0)
        {
            end = (await error).Contains("Stack overflow", StringComparison.OrdinalIgnoreCase) ? "**stack overflow**" : $"**exit code {process.ExitCode}**";
        }

        return (times, end);
    }

    public static void RunChild(string engine, Configuration configuration, int index)
    {
        // A thread like those of the pool, where Douze renders.
        var thread = new Thread(() =>
        {
            for (var i = 0; i < 40; i++)
            {
                foreach (var input in new[] { "small", "tables", "code" })
                {
                    Engines.Html(engine, Inputs.Get(input), configuration);
                }
            }

            foreach (var size in Sizes)
            {
                var text = Cases[index].Create(size);
                var best = double.MaxValue;

                try
                {
                    // The fastest of a few, unless one is long.
                    for (var i = 0; i < 5 && (i == 0 || best < 200); i++)
                    {
                        var start = Stopwatch.GetTimestamp();
                        Engines.Html(engine, text, configuration);
                        best = Math.Min(best, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    }
                }
                catch (Exception e)
                {
                    Console.WriteLine($"{e.GetType().Name} at {size / 1000}k: {e.Message.ReplaceLineEndings(" ")}");
                    return;
                }

                Console.WriteLine(best.ToString("0.000", CultureInfo.InvariantCulture));

                if (best > StopAfterMs)
                {
                    return;
                }
            }
        });

        thread.Start();
        thread.Join();
    }

    /// <summary>
    /// Real texts cut at many places, and with random changes: none may throw. The texts whose HTML differs are written to
    /// a folder, <c>n.md</c> with <c>n.markdig.html</c> and <c>n.meziantou.html</c>.
    /// </summary>
    public static void RunCuts(int changes, string? differences)
    {
        var spec = Inputs.Get("spec");
        var texts = new List<string>();
        var random = new Random(1);
        const string Characters = "*_`[]()<>!|#-+=~:{}^$\\\"'&.\n\t 0a\0\uFFFD\u00A0";

        for (var i = 0; i < 1000; i++)
        {
            var start = random.Next(spec.Length - 3000);
            texts.Add(spec.Substring(start, random.Next(1, 3000)));
        }

        for (var i = 0; i < changes; i++)
        {
            var start = random.Next(spec.Length - 600);
            var text = new StringBuilder(spec, start, random.Next(20, 600), 700);

            for (var change = random.Next(1, 12); change > 0 && text.Length > 1; change--)
            {
                var at = random.Next(text.Length);

                switch (random.Next(3))
                {
                    case 0:
                        text.Remove(at, Math.Min(random.Next(1, 20), text.Length - at));
                        break;
                    case 1:
                        text.Insert(at, new string(Characters[random.Next(Characters.Length)], random.Next(1, 6)));
                        break;
                    default:
                        text[at] = Characters[random.Next(Characters.Length)];
                        break;
                }
            }

            texts.Add(text.ToString());
        }

        foreach (var configuration in new[] { Configuration.CommonMark, Configuration.Extensions })
        {
            var (same, index) = (0, 0);

            foreach (var text in texts)
            {
                var html = new string[2];

                for (var e = 0; e < 2; e++)
                {
                    try
                    {
                        html[e] = Engines.Html(e == 0 ? "markdig" : "meziantou", text, configuration);
                    }
                    catch (Exception exception)
                    {
                        Console.WriteLine($"THROWS {(e == 0 ? "markdig" : "meziantou")} {configuration}: {exception.GetType().Name}: {exception.Message.ReplaceLineEndings(" ")} for {Conformance.JsonEncode(text.Length > 400 ? text[..400] : text)}");
                        html[e] = "";
                    }
                }

                if (HtmlNormalizer.Normalize(Conformance.Loosen(html[0])) == HtmlNormalizer.Normalize(Conformance.Loosen(html[1])))
                {
                    same++;
                }
                else if (differences != null)
                {
                    var folder = Path.Combine(differences, configuration.ToString());
                    Directory.CreateDirectory(folder);
                    var name = Path.Combine(folder, $"{index}");
                    File.WriteAllText($"{name}.md", text);
                    File.WriteAllText($"{name}.markdig.html", html[0]);
                    File.WriteAllText($"{name}.meziantou.html", html[1]);
                }

                index++;
            }

            Console.WriteLine($"{configuration}: {texts.Count} texts, {same} with the same HTML");
        }
    }
}
