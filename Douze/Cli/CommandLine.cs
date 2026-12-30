using System.Globalization;
using Douze.Workflow;
using Douze.Workflow.Watch;
using Douze.Workflow.Yaml;

namespace Douze.Cli;

internal enum Command { Build, Watch, Serve, Doctor, ToolsInstall, New, Theme, VersionsAdd, WorkerHelper, Help, Version }

/// <summary>
/// A command line usage error. Exit code 2.
/// </summary>
internal sealed class CommandLineException(string message) : Exception(message);

/// <summary>
/// The parsed command line.
/// </summary>
internal sealed class CommandLine
{
    public const string Usage = """
        Usage:
          douze [build] [options]          build once (default command)
          douze watch [options]            build, then rebuild on changes
          douze serve [options]            watch + dev server with live reload
          douze doctor [options]           check what the steps need (tools, commands) without building
          douze tools install [options]    download the tools the steps need into the cache folder
          douze new docs <folder>          create a documentation site (never overwrites a file)
          douze theme [<file>]             list the files of the documentation theme, or print one
          douze versions add <name>        copy the docs of a version to a new one and register it
          douze worker-helper              print douze-worker.mjs to stdout

        Options:
          -s, --source <dir>             source folder (default: .)
          -o, --output <dir>             output folder (default: _site)
          -w, --workflow <file>          workflow file (default: <source>/douze.yml when it exists)
              --var <name>=<value>       set a variable of the workflow file's 'vars' section
              --env <name>=<variable>    set a variable from an environment variable, when it is set
          -p, --parallelism <n>          max parallel units (default: processor count)
              --drafts               build drafts and pages dated in the future too (the default of serve)
              --no-drafts            leave them out of serve
              --date <date>          the date of the build, which decides what is in the future (default: now)
              --timezone <zone>          time zone of dates, such as Europe/Paris, or local (default: site.timezone, else UTC)
              --keep-going               report every error instead of stopping the failing step
              --fail-fast                stop everything on the first error
              --warnings-as-errors       fail the build when it has warnings, once it reported them all
              --trace <file>             write a Chrome trace event file
              --timeline <file>          write a self-contained timeline.html
              --trace-units              include one span per file or group in the trace
              --plain                    one line per step, no live view
          -q, --quiet                    errors only
          -v, --verbose                  one line per file, stack traces
              --print-workflow           print the effective workflow as YAML and exit
              --no-cache                 ignore and do not write the disk cache
              --cache-dir <dir>          cache location (default: <source>/.douze)
              --port <n>                 dev server port (serve, default 8080)
              --host <name>              host name or address of the dev server, * for all (serve, default localhost)
              --from <name>              version to copy (versions add, default: the first of versions.yml)
          -h, --help                     show this help
              --version                  show the version
        """;

    public Command Command { get; private set; } = Command.Build;
    public string Folder { get; private set; } = "";   // new
    public string ThemeFile { get; private set; } = "";   // theme
    public string Source { get; private set; } = ".";
    public string? Output { get; private set; }        // null: WorkflowSource.DefaultOutput (the workflow file's site.output in phase 2)
    public string? Workflow { get; private set; }
    public int? Parallelism { get; private set; }
    public bool Drafts => _drafts ?? Command == Command.Serve;   // --drafts, --no-drafts; serve shows drafts unless told not to
    public FailurePolicy Failure { get; private set; } = FailurePolicy.Default;
    public bool WarningsAsErrors { get; private set; }
    public string? TracePath { get; private set; }
    public string? TimelinePath { get; private set; }
    public bool TraceUnits { get; private set; }
    public bool Plain { get; private set; }
    public bool Quiet { get; private set; }
    public bool Verbose { get; private set; }
    public bool PrintWorkflow { get; private set; }
    public bool NoCache { get; private set; }
    public string? CacheDirectory { get; private set; }
    public int Port { get; private set; } = 8080;
    public string Host { get; private set; } = DevServer.DefaultHost;
    public string? VersionName { get; private set; }   // versions add
    public string? VersionFrom { get; private set; }   // null: the first version of the list
    public List<VarOverride> Vars { get; } = [];       // --var and --env, in order: the last one of a name wins

    public TimeZoneInfo? TimeZone { get; private set; }   // --timezone; null: site.timezone

    private string? _date;   // --date, a valid date

    /// <summary>
    /// The date of <c>--date</c>, in <paramref name="zone"/> when it has no time zone, or null: when the build starts.
    /// </summary>
    public DateTimeOffset? GetDate(TimeZoneInfo zone) => _date != null && NodeDates.TryParse(_date, zone, out var date) ? date : null;

    private bool? _drafts;

    /// <exception cref="CommandLineException">The arguments are invalid.</exception>
    public static CommandLine Parse(IReadOnlyList<string> args)
    {
        var result = new CommandLine();
        var i = 0;

        if (args.Count > 0 && !args[0].StartsWith('-'))
        {
            result.Command = args[0] switch
            {
                "build" => Command.Build,
                "watch" => Command.Watch,
                "serve" => Command.Serve,
                "doctor" => Command.Doctor,
                "tools" => Command.ToolsInstall,
                "new" => Command.New,
                "theme" => Command.Theme,
                "versions" => Command.VersionsAdd,
                "worker-helper" => Command.WorkerHelper,
                var other => throw new CommandLineException($"unknown command '{other}'"),
            };

            i++;

            if (result.Command == Command.ToolsInstall)
            {
                if (args.Count < 2 || args[1] != "install")
                {
                    throw new CommandLineException(args.Count < 2 || args[1].StartsWith('-') ? "'tools' needs a subcommand: 'tools install'" : $"unknown tools subcommand '{args[1]}'");
                }

                i++;
            }
            else if (result.Command == Command.New && !args.Any(x => x is "-h" or "--help"))
            {
                if (args.Count < 2 || args[1] != "docs")
                {
                    throw new CommandLineException(args.Count < 2 || args[1].StartsWith('-') ? "'new' needs a kind of site: 'new docs <folder>'" : $"unknown kind of site '{args[1]}'; expected 'docs'");
                }

                if (args.Count < 3 || string.IsNullOrWhiteSpace(args[2]) || args[2].StartsWith('-'))
                {
                    throw new CommandLineException("'new docs' needs a folder: 'new docs <folder>'");
                }

                result.Folder = args[2];
                i += 2;
            }
            else if (result.Command == Command.Theme && args.Count > 1 && !args[1].StartsWith('-'))
            {
                result.ThemeFile = args[1];
                i++;
            }
            else if (result.Command == Command.VersionsAdd)
            {
                if (args.Count < 3 || args[1] != "add" || args[2].StartsWith('-'))
                {
                    throw new CommandLineException("'versions' needs a subcommand and a name: 'versions add <name>'");
                }

                result.VersionName = args[2];
                i += 2;
            }
        }

        for (; i < args.Count; i++)
        {
            var arg = args[i];

            switch (arg)
            {
                case "-s" or "--source": result.Source = Value(); break;
                case "-o" or "--output": result.Output = Value(); break;
                case "-w" or "--workflow": result.Workflow = Value(); break;
                case "--var": result.Vars.Add(Assignment((name, value) => VarOverride.FromValue(name, value))); break;
                case "--env": result.Vars.Add(Assignment((name, variable) => VarOverride.FromVariable(name, variable))); break;
                case "-p" or "--parallelism": result.Parallelism = Positive(); break;
                case "--drafts": result._drafts = true; break;
                case "--no-drafts": result._drafts = false; break;
                case "--date": result._date = DateValue(); break;
                case "--timezone": result.TimeZone = TimeZoneValue(); break;
                case "--keep-going": result.Failure = FailurePolicy.KeepGoing; break;
                case "--fail-fast": result.Failure = FailurePolicy.FailFast; break;
                case "--warnings-as-errors": result.WarningsAsErrors = true; break;
                case "--trace": result.TracePath = Value(); break;
                case "--timeline": result.TimelinePath = Value(); break;
                case "--trace-units": result.TraceUnits = true; break;
                case "--plain": result.Plain = true; break;
                case "-q" or "--quiet": result.Quiet = true; break;
                case "-v" or "--verbose": result.Verbose = true; break;
                case "--print-workflow": result.PrintWorkflow = true; break;
                case "--no-cache": result.NoCache = true; break;
                case "--cache-dir": result.CacheDirectory = Value(); break;
                case "--port": result.Port = Positive(); break;
                case "--host": result.Host = HostName(); break;
                case "--from" when result.Command == Command.VersionsAdd: result.VersionFrom = Value(); break;
                case "-h" or "--help": result.Command = Command.Help; break;
                case "--version": result.Command = Command.Version; break;
                default: throw new CommandLineException($"unknown option '{arg}'");
            }
        }

        if (args.Contains("--keep-going") && args.Contains("--fail-fast"))
        {
            throw new CommandLineException("'--keep-going' and '--fail-fast' cannot be used together");
        }

        if (args.Contains("--drafts") && args.Contains("--no-drafts"))
        {
            throw new CommandLineException("'--drafts' and '--no-drafts' cannot be used together");
        }

        if (result.Quiet && result.Verbose)
        {
            throw new CommandLineException("'--quiet' and '--verbose' cannot be used together");
        }

        return result;

        string Value()
        {
            if (i + 1 >= args.Count || args[i + 1].StartsWith('-') && args[i + 1].Length > 1)
            {
                throw new CommandLineException($"option '{args[i]}' needs a value");
            }

            return args[++i];
        }

        VarOverride Assignment(Func<string, string, VarOverride> create)
        {
            var option = args[i];
            var value = Value();
            var equals = value.IndexOf('=');

            if (equals <= 0 || option == "--env" && equals == value.Length - 1)
            {
                throw new CommandLineException(option == "--var"
                    ? $"option '--var' needs <name>=<value>, not '{value}'"
                    : $"option '--env' needs <name>=<environment variable>, not '{value}'");
            }

            return create(value[..equals], value[(equals + 1)..]);
        }

        string HostName()
        {
            var name = args[i];
            var value = Value();

            // HttpListener has no IPv6 prefix on Linux and macOS.
            if (value != DevServer.AllHosts && Uri.CheckHostName(value) is not (UriHostNameType.Dns or UriHostNameType.IPv4))
            {
                throw new CommandLineException($"option '{name}' needs a host name, an IPv4 address or '*', not '{value}'");
            }

            return value;
        }

        // Like the dates of pages, a date without a time zone is in the one of the site, which is not known yet.
        string DateValue()
        {
            var name = args[i];
            var value = Value();

            return NodeDates.TryParse(value, TimeZoneInfo.Utc, out _)
                ? value
                : throw new CommandLineException($"option '{name}' needs a date such as 2026-01-31 or 2026-01-31T09:00:00Z, not '{value}'");
        }

        TimeZoneInfo TimeZoneValue()
        {
            var name = args[i];
            var value = Value();

            return value == SiteTimeZone.Local ? SiteTimeZone.TryFind(TimeZoneInfo.Local.Id, out var local) ? local : TimeZoneInfo.Local
                : SiteTimeZone.TryFind(value, out var zone) ? zone
                : throw new CommandLineException($"option '{name}' needs an IANA time zone such as Europe/Paris, or 'local', not '{value}'");
        }

        int Positive()
        {
            var name = args[i];
            var value = Value();

            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1)
            {
                throw new CommandLineException($"option '{name}' needs a positive number, not '{value}'");
            }

            return number;
        }
    }

    /// <summary>
    /// Runs the command of <paramref name="args"/> and returns the exit code: 0 success, 1 build errors (or warnings with
    /// <c>--warnings-as-errors</c>, a missing requirement, a tool that cannot be installed), 2 usage or configuration error, 130 cancelled.
    /// </summary>
    public static async Task<int> RunAsync(string[] args)
    {
        CommandLine commandLine;

        try
        {
            commandLine = Parse(args);
        }
        catch (CommandLineException e)
        {
            Console.Error.WriteLine($"error: {e.Message}");
            Console.Error.WriteLine("Run 'douze --help' for usage.");
            return ExitCodes.Usage;
        }

        switch (commandLine.Command)
        {
            case Command.Help:
                Console.WriteLine(Usage);
                return ExitCodes.Success;

            case Command.Version:
                Console.WriteLine(StepDefinition.DouzeVersion);
                return ExitCodes.Success;

            case Command.New:
                return NewCommand.Run(commandLine.Folder, Console.Out, Console.Error);

            case Command.Theme:
                using (var output = Console.OpenStandardOutput())
                {
                    return ThemeCommand.Run(commandLine.ThemeFile, output, Console.Error);
                }

            case Command.WorkerHelper:
                return WorkerHelperCommand.Run();

            case Command.Doctor:
                return await DoctorCommand.RunAsync(commandLine, Console.Out);

            case Command.ToolsInstall:
                return await ToolsCommand.InstallAsync(commandLine, Console.Out, Console.Error);

            case Command.VersionsAdd:
                return await VersionsCommand.AddAsync(commandLine, Console.Out, Console.Error);

            case Command.Watch or Command.Serve:
                return await WatchCommand.RunAsync(commandLine);

            default:
                return await BuildCommand.RunAsync(commandLine);
        }
    }
}

internal static class ExitCodes
{
    public const int Success = 0;
    public const int BuildErrors = 1;
    public const int Usage = 2;
    public const int Cancelled = 130;
}
