using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using Acornima.Ast;
using Jint;

namespace Douze.Scripting;

/// <summary>
/// A JavaScript library that Douze runs while it builds, in its own process, with Jint: an interpreter in managed code,
/// so that it works under native AOT with no Node and no native library. The libraries are embedded in the binary
/// (<c>libraries.zip</c>, written by <c>scripts/update-script-libraries.cs</c>). The script is parsed once per process, on
/// first use, and run by as many engines as threads need at once: an engine is not thread safe, so calls take one from a
/// pool.
/// </summary>
/// <param name="path">The script in the archive.</param>
/// <param name="bootstrap">A script that runs after the library and defines the function <c>render</c>, which takes
/// strings and returns a string or a promise of one.</param>
internal sealed class ScriptLibrary(string path, string bootstrap)
{
    // The interpreter recurses with the input (a formula of thousands of nested braces): deep calls go on on another
    // stack, and past this number of them the script gets a RangeError, rather than the process a stack overflow.
    private const int MaxStacks = 100;

    private readonly Lazy<(Prepared<Script> Library, Prepared<Script> Bootstrap)> _scripts = new(() =>
        (Engine.PrepareScript(Encoding.UTF8.GetString(ReadFile(path)), path), Engine.PrepareScript(bootstrap, "bootstrap.js")));

    private readonly ConcurrentBag<Engine> _engines = [];

    /// <summary>
    /// Whether the library was loaded: a build that does not use it never reads it.
    /// </summary>
    public bool IsLoaded => _scripts.IsValueCreated;

    /// <summary>
    /// Calls the function <c>render</c> of the bootstrap script.
    /// </summary>
    public string Render(params ReadOnlySpan<string> arguments)
    {
        if (!_engines.TryTake(out var engine))
        {
            // Nothing of the machine: neither its time zone nor its culture.
            engine = new Engine(options =>
            {
                options.Constraints.MaxExecutionStackCount = MaxStacks;
                options.LocalTimeZone(TimeZoneInfo.Utc);
                options.Culture(CultureInfo.InvariantCulture);
            });

            var (library, start) = _scripts.Value;
            engine.Execute(library);
            engine.Execute(start);
        }

        var values = new object?[arguments.Length];

        for (var i = 0; i < arguments.Length; i++)
        {
            values[i] = arguments[i];
        }

        // An engine whose call throws is not pooled: its state is not known.
        var result = engine.Invoke("render", values).UnwrapIfPromise().AsString();
        _engines.Add(engine);
        return result;
    }

    /// <summary>
    /// The files of the archive whose path starts with <paramref name="prefix"/>, by path.
    /// </summary>
    public static IEnumerable<(string Path, byte[] Content)> ReadFiles(string prefix)
    {
        using var archive = Open();

        foreach (var entry in archive.Entries.Where(x => x.FullName.StartsWith(prefix, StringComparison.Ordinal)))
        {
            using var stream = entry.Open();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            yield return (entry.FullName, memory.ToArray());
        }
    }

    private static byte[] ReadFile(string path) => ReadFiles(path).Single().Content;

    private static ZipArchive Open() => new(Assembly.GetExecutingAssembly().GetManifestResourceStream("libraries.zip")
        ?? throw new InvalidOperationException("The resource 'libraries.zip' is missing"), ZipArchiveMode.Read);
}
