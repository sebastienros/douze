using Douze.Bench;

const string Usage = """
    usage: dotnet run -c Release --project bench/Douze.Bench -- <command> [options]

    Commands:
      synthetic     --out <dir> [--pages 32000] [--nav limit|index|none] [--commits <n>]
                    generates a site of N Markdown pages with tags, layouts, includes, data, a paginated page and assets;
                    --commits makes it a Git repository with that many commits, and writes douze-git.yml: the default
                    workflow with the git step (run it with '-- --workflow <dir>/douze-git.yml')
      theme         --out <dir> [--pages 4000] [--items 500]
                    generates a site of N of these pages with the documentation theme and a sidebar of that many items
      blog          --out <dir> [--posts 10000] [--tags 1000] [--features on|off]
                    generates a blog: a post list, tag pages, archives, related posts and feeds (off: the posts alone)
      api-reference --data <dir> --out <dir> [--mode full|data]
                    generates a site that renders the pages of a real-world API reference from its JSON data
                    (bench/fetch-api-data.sh fetches the data); --mode data writes the data and a single page
      markup        --out <dir> [--formulas 1000] [--diagrams 200] [--pages 200]
                    generates a site of formulas and Mermaid diagrams
      run           --site <dir> --out <dir> [--douze <path>] [--repeat 3] [--label <text>] [--cache clean|warm|edit|tag|sidebar]
                    [-- <douze options>]
                    builds the site with the douze binary (default: tool-out/douze) and prints a Markdown table row;
                    --cache clean (default) deletes the output and the cache before each build, warm builds again without
                    changes, edit appends a paragraph to one page before each build, tag changes the tags of one page,
                    sidebar adds an item to the sidebar
    """;

try
{
    if (args.Length == 0 || args[0] is "-h" or "--help")
    {
        Console.WriteLine(Usage);
        return args.Length == 0 ? 2 : 0;
    }

    var options = Arguments.Parse(args.AsSpan(1));

    switch (args[0])
    {
        case "synthetic":
            SyntheticSite.Generate(options.Required("out"), options.Int("pages", 32_000), options.Get("nav") ?? "limit", options.Get("commits") == null ? 0 : options.Int("commits", 0));
            return 0;
        case "theme":
            SyntheticSite.GenerateTheme(options.Required("out"), options.Int("pages", 4_000), options.Int("items", 500));
            return 0;
        case "blog":
            BlogSite.Generate(options.Required("out"), options.Int("posts", 10_000), options.Int("tags", 1_000), (options.Get("features") ?? "on") != "off");
            return 0;
        case "api-reference":
            ApiReferenceSite.Generate(options.Required("data"), options.Required("out"), (options.Get("mode") ?? "full") switch
            {
                "full" => false,
                "data" => true,
                var other => throw new BenchException($"--mode must be 'full' or 'data', not '{other}'"),
            });
            return 0;
        case "markup":
            MarkupSite.Generate(options.Required("out"), options.Int("formulas", 1000), options.Int("diagrams", 200), options.Int("pages", 200));
            return 0;
        case "run":
            return await Runner.RunAsync(
                options.Required("site"),
                options.Required("out"),
                options.Get("douze"),
                options.Int("repeat", 3),
                options.Get("label"),
                options.Get("cache") ?? "clean",
                options.Rest);
        default:
            Console.Error.WriteLine($"unknown command '{args[0]}'");
            Console.Error.WriteLine(Usage);
            return 2;
    }
}
catch (BenchException e)
{
    Console.Error.WriteLine($"error: {e.Message}");
    return 2;
}
