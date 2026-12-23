using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using Jint;
using Jint.Native;
using Jint.Runtime;
using Jint.Runtime.Modules;
using PreparedModule = Jint.Prepared<Acornima.Ast.Module>;

namespace Douze.Scripting;

/// <summary>
/// A JavaScript library that Douze runs while it builds, in its own process, with Jint: an interpreter in managed code,
/// so that it works under native AOT with no Node and no native library. The libraries are embedded in the binary
/// (<c>libraries.zip</c>, written by <c>scripts/update-script-libraries.cs</c>), and nothing of them is read until the first
/// <see cref="Render"/>. A module is parsed once per process, when an engine first imports it: Mermaid has one per type of
/// diagram. An engine is not thread safe: a call takes one from a pool, which has as many as threads rendered at once.
/// </summary>
/// <param name="folder">The folder of the library in the archive.</param>
/// <param name="main">A module that imports the library, relative to its folder, and sets the global function <c>render</c>,
/// which takes strings and returns a string or a promise of one.</param>
internal sealed class ScriptLibrary(string folder, string main) : IModuleLoader
{
    private const string MainModule = "main.mjs";

    // The interpreter recurses with the input (a formula of thousands of nested braces): deep calls go on on another
    // stack, and past this number of them the script gets a RangeError, rather than the process a stack overflow.
    private const int MaxStacks = 100;

    // What a script of a browser finds there: Mermaid builds the paths of its modules with URL, KaTeX exports to self.
    private const string Globals = "globalThis.self = globalThis; globalThis.URL = class { constructor(url) { this.href = this.pathname = String(url.href ?? url); } };";

    /// <summary>
    /// The limits of one <see cref="Render"/>, for an input that would never end or fill the memory; a large diagram takes
    /// seconds. The memory is what the call allocates in all. Settable for tests.
    /// </summary>
    internal static TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);

    internal const long MaxAllocated = 4L << 30;

    private readonly ConcurrentDictionary<string, Lazy<PreparedModule>> _modules = new(StringComparer.Ordinal);

    private readonly ConcurrentBag<Engine> _engines = [];

    /// <summary>
    /// The engines that no call uses.
    /// </summary>
    internal int Pooled => _engines.Count;

    /// <summary>
    /// The modules parsed so far.
    /// </summary>
    internal ICollection<string> Modules => _modules.Keys;

    /// <summary>
    /// Calls the function <c>render</c>.
    /// </summary>
    /// <exception cref="DouzeException">The call reached one of its limits.</exception>
    public string Render(params ReadOnlySpan<string> arguments)
    {
        if (!_engines.TryTake(out var engine))
        {
            engine = CreateEngine();
        }

        var values = new object?[arguments.Length];

        for (var i = 0; i < arguments.Length; i++)
        {
            values[i] = arguments[i];
        }

        // An engine whose call throws is not pooled: its state is not known.
        try
        {
            var result = engine.Invoke("render", values).UnwrapIfPromise().AsString();
            _engines.Add(engine);
            return result;
        }
        catch (TimeoutException)
        {
            throw new DouzeException($"rendering it takes more than {Timeout.TotalSeconds:0} seconds");
        }
        catch (MemoryLimitExceededException)
        {
            throw new DouzeException($"rendering it allocates more than {MaxAllocated >> 30} GB");
        }
    }

    /// <summary>
    /// Keeps one engine: a watch session does not hold the memory of the others between its builds.
    /// </summary>
    public void Trim()
    {
        while (_engines.Count > 1 && _engines.TryTake(out var engine))
        {
            engine.Dispose();
        }
    }

    private Engine CreateEngine()
    {
        var engine = new Engine(options =>
        {
            // Nothing of the machine: neither its time zone nor its culture.
            options.LocalTimeZone(TimeZoneInfo.Utc);
            options.Culture(CultureInfo.InvariantCulture);
            options.EnableModules(this);
            options.Constraints.MaxExecutionStackCount = MaxStacks;
            options.Constraints.PromiseTimeout = Timeout;
            options.TimeoutInterval(Timeout);
            options.LimitMemory(MaxAllocated);
        });

        engine.Execute(Globals);
        engine.Modules.Import($"./{MainModule}");
        return engine;
    }

    ResolvedSpecifier IModuleLoader.Resolve(string? referencingModuleLocation, ModuleRequest moduleRequest)
    {
        // Relative to the module that imports it, or to the folder of the library (chunks/x.mjs, from Mermaid's URL).
        var specifier = moduleRequest.Specifier;
        var from = specifier.StartsWith('.') && referencingModuleLocation is { } location ? location[..(location.LastIndexOf('/') + 1)] : "";
        var segments = new List<string>();

        foreach (var segment in (from + specifier).Split('/'))
        {
            if (segment == "..")
            {
                segments.RemoveAt(segments.Count - 1);
            }
            else if (segment is not ("." or ""))
            {
                segments.Add(segment);
            }
        }

        return new ResolvedSpecifier(moduleRequest, string.Join('/', segments), null, SpecifierType.RelativeOrAbsolute);
    }

    Jint.Runtime.Modules.Module IModuleLoader.LoadModule(Engine engine, ResolvedSpecifier resolved)
    {
        var module = _modules.GetOrAdd(resolved.Key, key => new Lazy<PreparedModule>(() =>
            Engine.PrepareModule(key == MainModule ? main : Encoding.UTF8.GetString(ReadFile($"{folder}/{key}")), key)));

        return ModuleFactory.BuildSourceTextModule(engine, module.Value);
    }

    /// <summary>
    /// The files of the archive whose path starts with <paramref name="prefix"/>, by path.
    /// </summary>
    public static IEnumerable<(string Path, byte[] Content)> ReadFiles(string prefix)
    {
        using var archive = Open();

        foreach (var entry in archive.Entries.Where(x => x.FullName.StartsWith(prefix, StringComparison.Ordinal)))
        {
            yield return (entry.FullName, Read(entry));
        }
    }

    private static byte[] ReadFile(string path)
    {
        using var archive = Open();
        return Read(archive.GetEntry(path) ?? throw new InvalidOperationException($"'{path}' is not in libraries.zip"));
    }

    private static byte[] Read(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        var content = new byte[entry.Length];
        stream.ReadExactly(content);
        return content;
    }

    private static ZipArchive Open() => new(Assembly.GetExecutingAssembly().GetManifestResourceStream("libraries.zip")
        ?? throw new InvalidOperationException("The resource 'libraries.zip' is missing"), ZipArchiveMode.Read);
}
