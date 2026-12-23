using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Douze.Tracing;
using Douze.Workflow;
using Douze.Workflow.Commands;

namespace Douze.Book;

/// <summary>
/// A Chromium based browser of the machine (Chrome, Edge, Chromium), which prints pages to PDF without a window. Douze
/// finds it or is told where it is; it never downloads one.
/// </summary>
internal static class Browser
{
    /// <summary>
    /// The environment variable that names the browser when the option does not: a path or a command.
    /// </summary>
    public const string Variable = "DOUZE_BROWSER";

    private static readonly string[] Commands = ["google-chrome", "google-chrome-stable", "chromium", "chromium-browser", "microsoft-edge", "microsoft-edge-stable", "chrome", "msedge"];

    /// <summary>
    /// The path of the browser: the one <paramref name="option"/> or <see cref="Variable"/> names, which must exist, else
    /// the first one installed. Nothing is run.
    /// </summary>
    /// <returns>The path, or null and why.</returns>
    public static (string? Path, string? Problem) Find(string? option, string sourceDirectory)
    {
        var (name, origin) = option != null ? (option, "the option 'browser'") : (Environment.GetEnvironmentVariable(Variable), Variable);

        if (!string.IsNullOrWhiteSpace(name))
        {
            var isPath = name.AsSpan().IndexOfAny('/', '\\') >= 0;
            var found = isPath ? Path.GetFullPath(Path.Combine(sourceDirectory, name)) : CommandRequirements.FindOnPath(name, sourceDirectory);

            return found != null && File.Exists(found) ? (found, null) : (null, isPath ? $"does not exist at '{found}' ({origin})" : $"'{name}' is not on PATH ({origin})");
        }

        return Commands.Select(x => CommandRequirements.FindOnPath(x, sourceDirectory)).Concat(InstallPaths().Where(File.Exists)).FirstOrDefault(x => x != null) is { } path
            ? (path, null)
            : (null, "is not installed");
    }

    private static IEnumerable<string> InstallPaths()
    {
        if (OperatingSystem.IsMacOS())
        {
            string[] apps = ["Google Chrome", "Microsoft Edge", "Chromium"];
            string[] roots = ["/Applications", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications")];
            return from app in apps from root in roots select $"{root}/{app}.app/Contents/MacOS/{app}";
        }

        if (OperatingSystem.IsWindows())
        {
            string[] apps = [@"Google\Chrome\Application\chrome.exe", @"Microsoft\Edge\Application\msedge.exe", @"Chromium\Application\chrome.exe"];
            string?[] roots = [Environment.GetEnvironmentVariable("ProgramFiles"), Environment.GetEnvironmentVariable("ProgramFiles(x86)"), Environment.GetEnvironmentVariable("LocalAppData")];
            return from app in apps from root in roots where !string.IsNullOrEmpty(root) select Path.Combine(root, app);
        }

        return [];
    }

    public static Requirement Requirement(string step, string? option, string sourceDirectory)
    {
        return Workflow.Requirement.Create(
            "browser",
            $"install Chrome, Edge or Chromium, or give the path of one with the option 'browser' of step '{step}' or the environment variable {Variable}; Douze does not download it",
            _ => ValueTask.FromResult(Find(option, sourceDirectory) is { Path: { } path } ? RequirementStatus.Found(path: path) : RequirementStatus.Missing(Find(option, sourceDirectory).Problem!)));
    }

    /// <summary>
    /// Prints a page to a PDF with bookmarks, dated <paramref name="date"/>.
    /// </summary>
    /// <param name="files">The files of the site by path, which the page is loaded from.</param>
    /// <param name="page">The path of the page.</param>
    /// <param name="siteUrl">The url of the site, for the links of the page to its other pages; without it, they are removed.</param>
    /// <exception cref="DouzeException">The browser fails.</exception>
    public static async Task<byte[]> PrintAsync(string browser, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, VirtualFile> files, string page, string? siteUrl, DateTime date, TimeSpan wait, TimeSpan timeout, string folder, ITraceRecorder trace, string step, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        var output = Path.Combine(folder, "page.pdf");

        try
        {
            await using var server = Server.Start(files, page, Script(siteUrl));

            var info = new ProcessStartInfo(browser)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = folder,
            };

            string[] options =
            [
                "--headless", "--disable-gpu", "--no-first-run", "--no-default-browser-check", "--disable-extensions", "--disable-sync",
                "--disable-background-networking", "--disable-component-update", "--mute-audio",
                // What differs between machines and would show in the output.
                "--lang=en-US", "--force-color-profile=srgb", "--font-render-hinting=none",
                // A profile of its own: the browser may be running with the user's.
                "--user-data-dir=" + Path.Combine(folder, "profile"),
                "--no-pdf-header-footer", "--generate-pdf-document-outline",
                // The time scripts and timers get, not a real delay: the clock of the page runs as fast as it can.
                "--virtual-time-budget=" + ((long)wait.TotalMilliseconds).ToString(CultureInfo.InvariantCulture),
                .. arguments,
                "--print-to-pdf=" + output,
                server.Url + PageRewriter.EncodePath(page),
            ];

            foreach (var option in options)
            {
                info.ArgumentList.Add(option);
            }

            info.Environment["TZ"] = "UTC";

            var result = await ProcessRunner.RunAsync(info, writeInput: null, captureOutput: false, onOutputLine: null, timeout, trace, step, $" for '{page}'", ct);

            if (result.ExitCode != 0 || !File.Exists(output))
            {
                var hint = result.Stderr.Contains("--no-sandbox", StringComparison.Ordinal)
                    ? $"{Environment.NewLine}The browser needs its sandbox: build as a normal user or, in a container that only builds pages you trust, set 'args: [--no-sandbox]'"
                    : "";
                throw new DouzeException($"'{browser}' did not print '{page}' (exit code {result.ExitCode}): {ProcessRunner.Tail(result.Stderr, 8)}{hint}");
            }

            var pdf = await File.ReadAllBytesAsync(output, ct);
            Normalize(pdf, date);
            return pdf;
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A process of the browser still closing: the temporary folder of the build is deleted at its end.
            }
        }
    }

    /// <summary>
    /// The links to the other pages of the site would lead to the local server: they lead to the site.
    /// </summary>
    private static string Script(string? siteUrl) => $$"""
        <script>addEventListener("load", () => {
          const site = "{{JsonEncodedText.Encode(siteUrl ?? "")}}";
          for (const link of document.querySelectorAll("a[href]")) {
            const url = new URL(link.getAttribute("href"), document.baseURI);
            if (url.origin !== location.origin || (url.hash && url.pathname === location.pathname)) continue;
            if (site) link.setAttribute("href", site + url.pathname + url.search + url.hash);
            else link.removeAttribute("href");
          }
        });</script>
        """;

    /// <summary>
    /// Replaces what differs between two prints of a page, in place, since the offsets of the file must not change: the
    /// time of the print, by <paramref name="date"/>, and the numbers of the elements in the ids of the accessibility
    /// tags, which depend on the timing of the browser, by their rank.
    /// </summary>
    internal static void Normalize(Span<byte> pdf, DateTime date)
    {
        SetDates(pdf, date);

        var numbers = new SortedSet<uint>();
        ForEachNodeId(pdf, digits => numbers.Add(uint.Parse(digits, CultureInfo.InvariantCulture)));

        // The order of the ids is kept: the file has an index sorted by them.
        var ranks = numbers.Select((x, i) => (x, i)).ToDictionary(x => x.x, x => x.i + 1);
        ForEachNodeId(pdf, digits => ranks[uint.Parse(digits, CultureInfo.InvariantCulture)].TryFormat(digits, out _, "D8", CultureInfo.InvariantCulture));
    }

    private delegate void DigitsAction(Span<byte> digits);

    private static void ForEachNodeId(Span<byte> pdf, DigitsAction action)
    {
        while (pdf.IndexOf("(node"u8) is var i and >= 0)
        {
            pdf = pdf[(i + 5)..];

            if (pdf.Length > 8 && pdf[8] == ')' && !pdf[..8].ContainsAnyExceptInRange((byte)'0', (byte)'9'))
            {
                action(pdf[..8]);
            }
        }
    }

    private static void SetDates(Span<byte> pdf, DateTime date)
    {
        Span<byte> digits = stackalloc byte[14];
        Encoding.ASCII.GetBytes(date.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture), digits);

        foreach (var name in new[] { "/CreationDate (D:", "/ModDate (D:" })
        {
            var rest = pdf;

            while (rest.IndexOf(Encoding.ASCII.GetBytes(name)) is var i and >= 0)
            {
                rest = rest[(i + name.Length)..];

                if (rest.Length > 21 && !rest[..14].ContainsAnyExceptInRange((byte)'0', (byte)'9'))
                {
                    digits.CopyTo(rest);

                    // D:20261231120000+01'00'
                    if (rest[14] is (byte)'+' or (byte)'-')
                    {
                        "+00'00'"u8.CopyTo(rest[14..]);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Serves the files of the build to the browser, on this machine only.
    /// </summary>
    private sealed class Server : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly IReadOnlyDictionary<string, VirtualFile> _files;
        private readonly string _page;
        private readonly string _script;
        private Task _accepting = Task.CompletedTask;

        private Server(IReadOnlyDictionary<string, VirtualFile> files, string page, string script, int port)
        {
            (_files, _page, _script) = (files, page, script);
            Url = $"http://localhost:{port}";
            _listener.Prefixes.Add(Url + "/");
        }

        public string Url { get; }

        public static Server Start(IReadOnlyDictionary<string, VirtualFile> files, string page, string script)
        {
            for (var attempt = 1; ; attempt++)
            {
                int port;

                // HttpListener cannot choose a free port itself; another process may take this one in between.
                using (var probe = new TcpListener(IPAddress.Loopback, 0))
                {
                    probe.Start();
                    port = ((IPEndPoint)probe.LocalEndpoint).Port;
                }

                var server = new Server(files, page, script, port);

                try
                {
                    server._listener.Start();
                    server._accepting = server.AcceptAsync();
                    return server;
                }
                catch (HttpListenerException e)
                {
                    ((IDisposable)server._listener).Dispose();

                    if (attempt == 5)
                    {
                        throw new DouzeException($"cannot serve the page to the browser on {server.Url}: {e.Message}");
                    }
                }
            }
        }

        private async Task AcceptAsync()
        {
            while (true)
            {
                HttpListenerContext context;

                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }

                _ = Task.Run(() => HandleAsync(context));
            }
        }

        private async Task HandleAsync(HttpListenerContext context)
        {
            using var response = context.Response;

            try
            {
                var path = Uri.UnescapeDataString(context.Request.Url?.AbsolutePath ?? "/");

                if (!_files.TryGetValue(path, out var file))
                {
                    response.StatusCode = 404;
                    return;
                }

                var type = file.EffectiveContentType;
                response.ContentType = file.Content.IsText && !type.Contains("charset", StringComparison.Ordinal) ? type + "; charset=utf-8" : type;

                using var bytes = await file.Content.RentBytesAsync(CancellationToken.None);
                await response.OutputStream.WriteAsync(bytes.Memory);

                if (path == _page)
                {
                    // After </html>, where the parser still runs it.
                    await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(_script));
                }
            }
            catch (Exception e) when (e is IOException or HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                // The browser went away.
            }
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Close();
            await _accepting;
        }
    }
}
