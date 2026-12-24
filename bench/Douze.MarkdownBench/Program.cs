using Douze.MarkdownBench;

const string Usage = """
    usage: dotnet run -c Release --project bench/Douze.MarkdownBench -- <command> [options]

    Commands (docs/markdown-engines.md has the results):
      fetch                         downloads the CommonMark and GFM specifications into bench/Douze.MarkdownBench/data
      conformance [dump file]       the examples of the specifications, by section, and the failures
      pages <extensions|commonmark> <folder>... [--readmes] [--details]
                                    the Markdown files of folders: where the HTML of the two libraries differs
      html <markdig|meziantou|douze> <commonmark|gfm|extensions>
                                    the HTML of the standard input
      hostile [case]                hostile texts of growing sizes, each in a process
      cuts [changes] [folder]       parts of the specification, cut and changed at random; the differences go to the folder
      equivalent                    whether the measured inputs give the same HTML, on one thread and on every core
      time [rounds]                 time and allocations on one thread (JIT or native AOT)
      throughput [rounds] [threads] pages of a site on every core (JIT or native AOT)
      benchmarks [options]          BenchmarkDotNet (not in a native AOT publish); '--filter *' runs all
    """;

switch (args.FirstOrDefault())
{
    case "fetch":
        await Specifications.FetchAsync(Inputs.Data);
        return 0;
    case "conformance":
        Conformance.Run(Inputs.Data, args.ElementAtOrDefault(1));
        return 0;
    case "pages":
        Pages.Run([.. args.Skip(2).Where(x => !x.StartsWith("--", StringComparison.Ordinal))], Enum.Parse<Configuration>(args[1], ignoreCase: true), args.Contains("--readmes"), args.Contains("--details"));
        return 0;
    case "html":
        Console.Write(Engines.Html(args[1], Console.In.ReadToEnd(), Enum.Parse<Configuration>(args[2], ignoreCase: true)));
        return 0;
    case "hostile":
        await Robustness.RunAsync(args.ElementAtOrDefault(1));
        return 0;
    case "hostile-child":
        Robustness.RunChild(args[1], Enum.Parse<Configuration>(args[2]), int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture));
        return 0;
    case "cuts":
        Robustness.RunCuts(Number(1, 20_000), args.ElementAtOrDefault(2));
        return 0;
    case "equivalent":
        foreach (var configuration in new[] { Configuration.CommonMark, Configuration.Extensions })
        {
            foreach (var input in Inputs.Names)
            {
                var text = Inputs.Get(input);
                var (a, b) = (Engines.MarkdigHtml(text, configuration), Engines.MeziantouHtml(text, configuration));
                var same = HtmlNormalizer.Normalize(a) == HtmlNormalizer.Normalize(b) ? "the same" : HtmlNormalizer.Normalize(Conformance.Loosen(a)) == HtmlNormalizer.Normalize(Conformance.Loosen(b)) ? "the same but for attributes" : "DIFFERENT";
                Console.WriteLine($"{configuration}, {input}: {text.Length} characters, HTML {a.Length} and {b.Length}: {same}");
            }
        }

        // The same pages on every core: the output must be the one of a single thread.
        foreach (var engine in new[] { "markdig", "meziantou", "douze" })
        {
            var pages = Inputs.DocumentationPages().Select(x => x.Text).ToArray();
            var expected = pages.Select(x => Engines.Html(engine, x, Configuration.Extensions)).ToArray();
            var wrong = 0;
            Parallel.For(0, pages.Length * 100, i => Interlocked.Add(ref wrong, Engines.Html(engine, pages[i % pages.Length], Configuration.Extensions) == expected[i % pages.Length] ? 0 : 1));
            Console.WriteLine($"{engine}, {pages.Length * 100} renders on {Environment.ProcessorCount} cores: {wrong} different from those of one thread");
        }

        return 0;
    case "time":
        Timing.Run(Number(1, 15));
        return 0;
    case "throughput":
        Timing.RunThroughput(Number(1, 10), Number(2, Environment.ProcessorCount));
        return 0;
    case "benchmarks" when System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled:
#if BENCHMARKS
        BenchmarkCommand.Run([.. args.Skip(1)]);
#endif
        return 0;
    default:
        Console.WriteLine(Usage);
        return 2;
}

int Number(int index, int value) => args.Length > index ? int.Parse(args[index], System.Globalization.CultureInfo.InvariantCulture) : value;
