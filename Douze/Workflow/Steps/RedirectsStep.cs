using System.Buffers;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using Douze.FileSystems;
using Douze.Liquid;
using Douze.Liquid.Filters;
using Douze.Nodes;
using Douze.Redirects;
using Fluid;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: redirects</c>. Redirects old addresses, listed in a data file (<c>data</c>) and in the front matter of the
/// pages that replace them (<c>key</c>): writes a page at each one, the list of them for a host (<c>manifest</c>), and
/// the files of <c>lists</c>, for the hosts that send real redirects. A reduce over the files of the site, whose paths
/// tell the addresses in use; it emits its own files only, so that the steps that do not need it (<c>minisearch</c>) never
/// see them.
/// </summary>
/// <remarks>
/// The targets are the <c>links</c> of the manifest, whose source is the data file: <c>check-links</c> reports the ones
/// that do not exist with their lines. They are not in the metadata of the pages, which a line added at the top of the
/// data file would otherwise all change.
/// </remarks>
internal sealed class RedirectsStep : Step, IReduceStep
{
    public const string DefaultKey = "aliases";
    private const string NetlifyFile = "_redirects";

    private readonly FPath? _data;
    private readonly string _key;
    private readonly int _status;
    private readonly bool _pages;
    private readonly string? _template;
    private readonly FPath _manifest;

    // Output path and template; a null template is the built-in format of _redirects.
    private readonly ImmutableArray<(FPath Path, string? Template)> _lists;

    public RedirectsStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "data", "key", "status", "stubs", "template", "manifest", "lists");

        _data = options.GetString("data") is { } data ? OutputPath("data", data) : (FPath?)null;
        _key = options.GetString("key", DefaultKey)!;
        _pages = options.GetBool("stubs", true);
        _template = options.GetString("template");
        _manifest = OutputPath("manifest", options.GetString("manifest", "/redirects.json")!);
        _status = options.GetInt("status", 301);

        if (!IsStatus(_status))
        {
            throw Error($"option 'status' of step '{Name}' must be 301, 302, 307 or 308, not '{_status}'");
        }

        var lists = ImmutableArray.CreateBuilder<(FPath, string?)>();

        if (options.Has("lists"))
        {
            if (definition.With["lists"] is not NodeObject map)
            {
                throw Error($"option 'lists' of step '{Name}' must be a mapping of output files to templates");
            }

            foreach (var (path, value) in map)
            {
                var file = OutputPath("lists", path);

                lists.Add(value switch
                {
                    NodeValue<string> { Value: { Length: > 0 } template } => (file, template),
                    NodeValue<bool> { Value: true } when Path.GetFileName(file.FullName) == NetlifyFile => (file, null),
                    _ => throw Error($"option 'lists' of step '{Name}': '{path}' must name a template{(Path.GetFileName(file.FullName) == NetlifyFile ? ", or be true" : "")}"),
                });
            }
        }

        _lists = lists.ToImmutable();
    }

    public override StepShape NativeShape => StepShape.Reduce;

    // Paths and front matter: editing the body of a page does not run the step again.
    public override bool ReadsContent => false;

    /// <summary>
    /// The options of the <c>markdown</c> section, which the tags of the templates read.
    /// </summary>
    public override Hash128 CacheVersion => _renderOptions;

    private Hash128 _renderOptions;

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _renderOptions = context.MarkdownVersion(Name);
        return default;
    }

    public async ValueTask<StepOutput> ProcessAllAsync(IReadOnlyList<VirtualFile> files, StepContext context, CancellationToken ct)
    {
        var root = new Metadata(new NodeObject(), FPath.Root);
        var siteUrl = context.Scopes.TryResolve(root, "site", null, context.Dependencies, out var site, out _)
            && site is NodeObject { } settings && settings["url"] is NodeValue<string> { Value: { Length: > 0 } value } ? value.TrimEnd('/') : null;

        var table = new RedirectTable();
        var byPath = new Dictionary<string, VirtualFile>(files.Count, StringComparer.Ordinal);

        foreach (var file in files)
        {
            byPath[file.Path.FullName] = file;
        }

        var links = await ReadDataAsync(table, root, siteUrl, context, ct);
        ReadPages(table, files, byPath, context.Build);

        var redirects = table.Sort();
        table.Check(redirects, byPath);

        if (table.Errors.Count > 0)
        {
            throw new DouzeException(string.Join(Environment.NewLine, table.Errors
                .OrderBy(x => x.Origin.File, StringComparer.Ordinal).ThenBy(x => x.Origin.Line).ThenBy(x => x.Origin.Column).ThenBy(x => x.Message, StringComparer.Ordinal)
                .Select(x => $"{x.Origin}: {x.Message}")));
        }

        // Shared by every page: one hash, and no list of the inputs in each.
        var provenance = new Provenance(Name, []);
        var outputs = new List<VirtualFile>(redirects.Count + _lists.Length + 1);

        // Only a page can read the fragment of its address: those that need it have one without stubs too.
        if (_pages || redirects.Any(static x => x.Fragments.Count > 0))
        {
            var pages = table.Pages(redirects);

            if (!_pages)
            {
                pages.RemoveAll(static x => x.Fragments.Count == 0);
            }

            await WritePagesAsync(pages, siteUrl, provenance, outputs, context, ct);
        }

        // Hosts see the address with the path of site.url.
        var basePath = siteUrl != null && Uri.TryCreate(siteUrl, UriKind.Absolute, out var uri) ? uri.AbsolutePath.TrimEnd('/') : "";
        var manifest = new Metadata(links.Count == 0 ? new NodeObject() : new NodeObject { [LinksStep.LinksKey] = links }, FPath.Root);
        outputs.Add(new VirtualFile(_manifest, FileContent.FromBytes(Manifest(redirects, basePath), isText: true), manifest, null, provenance, sourcePath: _data));

        if (_lists.Length > 0)
        {
            Metadata? model = null;
            var rules = redirects.FindAll(table.HasRule);

            foreach (var (path, template) in _lists)
            {
                var text = template == null
                    ? Netlify(rules, basePath)
                    : await RenderAsync(await LoadAsync(template, context, ct), model ??= Model(rules, basePath), path, context, ct);

                outputs.Add(new VirtualFile(path, FileContent.FromText(text), root, null, provenance));
            }
        }

        return new StepOutput(FileList.Of(outputs));
    }

    /// <summary>
    /// Reads the data file into <paramref name="table"/>; returns the links to check.
    /// </summary>
    private async ValueTask<NodeArray> ReadDataAsync(RedirectTable table, Metadata root, string? siteUrl, StepContext context, CancellationToken ct)
    {
        var links = new NodeArray();

        if (_data is not { } path)
        {
            return links;
        }

        if (await context.Build.Source.TryReadFileAsync(path) is not { } bytes)
        {
            context.Dependencies.RecordTemplate(path, DependencySet.Absent);
            throw new DouzeException($"the file '{path}' of option 'data' does not exist");
        }

        context.Dependencies.RecordTemplate(path, Hash128.Of(bytes));
        var text = await FileContent.FromBytes(bytes, isText: true).ReadTextAsync(ct);

        var entries = RedirectReader.Read(path, text, table.Errors);
        var redirects = new (Redirect? Redirect, List<(RedirectOrigin, string)>? Errors)[entries.Count];

        await ForEachAsync(entries.Count, context, async i => redirects[i] = await CheckAsync(entries[i], root, siteUrl, path, context, ct), ct);

        table.EnsureCapacity(redirects.Length);

        for (var i = 0; i < redirects.Length; i++)
        {
            if (redirects[i].Redirect is not { } redirect)
            {
                table.Errors.AddRange(redirects[i].Errors!);
                continue;
            }

            table.Add(redirect);

            // The table checks that the folder of a prefix has files; parameterized targets have no single address.
            if (!redirect.IsPrefix && redirect.Pattern?.HasTargetPlaceholders != true)
            {
                AddLink(redirect.To, entries[i].Origin);
            }

            foreach (var fragment in redirect.Fragments)
            {
                AddLink(fragment.To, fragment.Origin);
            }
        }

        return links;

        void AddLink(string to, RedirectOrigin origin)
        {
            if (!RedirectUrl.IsExternal(to))
            {
                links.Add(new NodeObject { ["url"] = NodeValue.Create(to), ["line"] = NodeValue.Create(origin.Line) });
            }
        }
    }

    /// <summary>
    /// Runs <paramref name="body"/> for each index, on the threads of the build when they are many. The bodies store their
    /// results by index, so the order they run in does not show.
    /// </summary>
    private static async ValueTask ForEachAsync(int count, StepContext context, Func<int, ValueTask> body, CancellationToken ct)
    {
        const int ChunkSize = 256;

        if (count <= ChunkSize || context.Build.MaxDegreeOfParallelism == 1)
        {
            for (var i = 0; i < count; i++)
            {
                await body(i);
            }

            return;
        }

        var options = new ParallelOptions { MaxDegreeOfParallelism = context.Build.MaxDegreeOfParallelism, CancellationToken = ct };

        await Parallel.ForAsync(0, (count + ChunkSize - 1) / ChunkSize, options, async (chunk, _) =>
        {
            for (var i = chunk * ChunkSize; i < Math.Min(count, (chunk + 1) * ChunkSize); i++)
            {
                await body(i);
            }
        });
    }

    /// <summary>
    /// Reads an entry of the data file: a redirect, or what is wrong with it.
    /// </summary>
    private async ValueTask<(Redirect? Redirect, List<(RedirectOrigin, string)>? Errors)> CheckAsync(RedirectEntry entry, Metadata root, string? siteUrl, FPath path, StepContext context, CancellationToken ct)
    {
        var status = _status;

        if (entry.Status != null && (!int.TryParse(entry.Status, NumberStyles.None, CultureInfo.InvariantCulture, out status) || !IsStatus(status)))
        {
            return Error($"the status of a redirect must be 301, 302, 307 or 308, not '{entry.Status}'");
        }

        var (target, templateError) = await RenderTargetAsync(entry.To, root, path, context, ct);

        if (templateError != null)
        {
            return Error($"'to' {templateError}");
        }

        var isPattern = entry.Pattern ?? RedirectPattern.LooksLikePattern(entry.From, target);

        if (isPattern)
        {
            if (entry.Fragments.Count > 0)
            {
                return Error($"'fragments' needs the address of a page, not '{entry.From}'");
            }

            if (!RedirectPattern.TryParse(entry.From, target, siteUrl, out var pattern, out var patternError))
            {
                return Error(patternError!);
            }

            var patternOrigin = entry.Origin;
            return (new Redirect(pattern!.EncodedFrom, pattern.RawFrom, "", pattern.To, status, false, () => patternOrigin, path, pattern), null);
        }

        var isPrefix = entry.From.EndsWith("/*", StringComparison.Ordinal);

        if (isPrefix != target.EndsWith("/*", StringComparison.Ordinal))
        {
            return Error($"'{entry.From}: {target}': 'from' and 'to' must both end with '/*', or neither");
        }

        if (RedirectUrl.ParsePath(isPrefix ? entry.From[..^1] : entry.From, out var from) is { } fromError)
        {
            return Error($"'from' {fromError}: '{entry.From}'");
        }

        if (RedirectUrl.ParseTarget(isPrefix ? target[..^1] : target, siteUrl, out var to) is { } toError)
        {
            return Error($"'to' {toError}: '{target}'");
        }

        if (isPrefix && RedirectUrl.PathOf(to) != to)
        {
            return Error($"'to' cannot have a query or a fragment before '*': '{target}'");
        }

        var origin = entry.Origin;
        var redirect = new Redirect(RedirectUrl.EncodePath(from), from, isPrefix ? from : RedirectUrl.FileOf(from), to, status, isPrefix, () => origin, path);

        if (entry.Fragments.Count == 0)
        {
            return (redirect, null);
        }

        if (isPrefix || !RedirectUrl.IsPage(redirect.File))
        {
            return Error($"'fragments' needs the address of a page, not '{entry.From}'");
        }

        var (fragments, errors) = await CheckFragmentsAsync(entry.Fragments, root, siteUrl, path, context, ct);
        return errors.Count > 0 ? (null, errors) : (redirect with { Fragments = fragments }, null);

        (Redirect?, List<(RedirectOrigin, string)>?) Error(string message) => (null, [(entry.Origin, message)]);
    }

    /// <summary>
    /// Reads the fragments of an entry, named as a browser compares them with the ids of a page: decoded.
    /// </summary>
    private static async ValueTask<(List<RedirectFragment> Fragments, List<(RedirectOrigin, string)> Errors)> CheckFragmentsAsync(IReadOnlyList<RedirectFragment> entries, Metadata root, string? siteUrl, FPath path, StepContext context, CancellationToken ct)
    {
        var fragments = new List<RedirectFragment>(entries.Count);
        var errors = new List<(RedirectOrigin, string)>();
        var byName = new Dictionary<string, RedirectOrigin>(StringComparer.Ordinal);

        foreach (var entry in entries)
        {
            var name = Uri.UnescapeDataString(entry.Name);

            if (name.Length == 0)
            {
                errors.Add((entry.Origin, "a fragment cannot be empty: 'to' is the target of the address without one"));
                continue;
            }

            if (entry.Name[0] == '#')
            {
                errors.Add((entry.Origin, $"a fragment is written without its '#': '{entry.Name}'"));
                continue;
            }

            if (!byName.TryAdd(name, entry.Origin))
            {
                errors.Add((entry.Origin, $"'#{name}' is redirected twice: {byName[name]} redirects it too"));
                continue;
            }

            var (target, templateError) = await RenderTargetAsync(entry.To, root, path, context, ct);

            if (templateError != null)
            {
                errors.Add((entry.Origin, $"the target of '#{name}' {templateError}"));
            }
            else if (RedirectUrl.ParseTarget(target, siteUrl, out var to) is { } targetError)
            {
                errors.Add((entry.Origin, $"the target of '#{name}' {targetError}: '{target}'"));
            }
            else
            {
                fragments.Add(new RedirectFragment(name, to, entry.Origin));
            }
        }

        return (fragments, errors);
    }

    /// <summary>
    /// The target of an entry, which can be a template over the data of the site, or what is wrong with the template.
    /// </summary>
    private static async ValueTask<(string Target, string? Error)> RenderTargetAsync(string target, Metadata root, FPath path, StepContext context, CancellationToken ct)
    {
        if (!target.Contains("{{", StringComparison.Ordinal) && !target.Contains("{%", StringComparison.Ordinal))
        {
            return (target, null);
        }

        try
        {
            var template = context.Build.Templates.GetOrParse(Hash128.OfText(target), target, path.FullName);
            return ((await template.Template.RenderAsync(context.CreateTemplateContext(new MetadataValue(root), null, ct), NullEncoder.Default)).Trim(), null);
        }
        catch (TemplateParseException e)
        {
            return ("", $"is not a valid template: {e.Reason}");
        }
    }

    /// <summary>
    /// Reads the old addresses that pages list in their front matter. A relative one is a sibling of the page. The
    /// fallback copies that <c>localize</c> makes of a page have its old addresses under the prefix of their locale,
    /// where they are free.
    /// </summary>
    private void ReadPages(RedirectTable table, IReadOnlyList<VirtualFile> files, Dictionary<string, VirtualFile> byPath, BuildContext build)
    {
        // Every file made from a page has its front matter: its other formats, the pages of a paginated one. The first
        // HTML file replaces the old addresses.
        var pages = new Dictionary<(FPath Source, string Prefix), VirtualFile>();

        foreach (var file in files)
        {
            // Own metadata only: the inputs of the unit cover it, and an address of a folder would be one of all its pages.
            if (!file.Metadata.TryGetOwn(_key, out var node) || node is null
                || file.Metadata.Own["pagination"] is NodeObject pagination && pagination["pageNumber"] is NodeValue<int> { Value: > 0 })
            {
                continue;
            }

            var key = (file.SourcePath ?? file.Path, LocalePrefix(file.Metadata, build.Locales));

            if (!pages.TryGetValue(key, out var page) || !RedirectUrl.IsPage(page.Path.FullName) && RedirectUrl.IsPage(file.Path.FullName))
            {
                pages[key] = file;
            }
        }

        // The pages before the copies: what somebody wrote wins.
        foreach (var ((source, prefix), file) in pages.OrderBy(x => x.Key.Prefix.Length > 0).ThenBy(x => x.Key.Source).ThenBy(x => x.Key.Prefix, StringComparer.Ordinal))
        {
            var node = file.Metadata.Own[_key];
            Node?[] items = node is NodeArray array ? [.. array] : [node];
            var to = RedirectUrl.OfFile(file.Path.FullName);
            var isCopy = prefix.Length > 0;

            for (var i = 0; i < items.Length; i++)
            {
                var index = i;
                RedirectOrigin Origin() => RedirectReader.Locate(build.Source, source, _key, index);

                if (items[i] is not NodeValue<string> { Value: { Length: > 0 } address })
                {
                    if (!isCopy)
                    {
                        table.Errors.Add((Origin(), $"'{_key}' must be an address or a list of addresses"));
                    }

                    continue;
                }

                if (!address.StartsWith('/'))
                {
                    var path = file.Path.FullName;
                    var folder = LocaleSet.NormalizeUrl(isCopy && path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : path).TrimEnd('/');
                    address = CheckLinksStep.Resolve(new FPath(folder.Length == 0 ? "/index.html" : folder), address) ?? "/../" + address;
                }

                if (RedirectUrl.ParsePath(prefix + address, out var from) is { } error)
                {
                    if (!isCopy)
                    {
                        table.Errors.Add((Origin(), $"an address of '{_key}' {error}: '{address}'"));
                    }

                    continue;
                }

                var redirect = new Redirect(RedirectUrl.EncodePath(from), from, RedirectUrl.FileOf(from), to, _status, false, Origin, source);

                if (!isCopy || !byPath.ContainsKey(redirect.File))
                {
                    table.Add(redirect, derived: isCopy);
                }
            }
        }
    }

    /// <summary>
    /// The prefix of the locale of a fallback copy, empty for a page.
    /// </summary>
    private static string LocalePrefix(Metadata metadata, LocaleSet locales)
    {
        return metadata.Own["fallback"] is NodeValue<bool> { Value: true } && metadata.Own["locale"] is NodeValue<string> { Value: var key } && locales.TryGet(key, out var locale)
            ? locale.Prefix
            : "";
    }

    private async ValueTask WritePagesAsync(List<(Redirect Redirect, string File, string To, IReadOnlyList<RedirectFragment> Fragments)> pages, string? siteUrl, Provenance provenance, List<VirtualFile> outputs, StepContext context, CancellationToken ct)
    {
        // For a workflow that sends them through 'minisearch' or a sitemap all the same.
        var metadata = new Metadata(new NodeObject { ["search"] = NodeValue.Create(false), ["sitemap"] = NodeValue.Create(false) }, FPath.Root);
        var template = _template == null ? null : await LoadAsync(_template, context, ct);

        var written = new VirtualFile[pages.Count];

        await ForEachAsync(pages.Count, context, async i =>
        {
            var (redirect, file, to, targets) = pages[i];
            var path = new FPath(file, validate: false);
            var url = RedirectUrl.Relative(file, to);
            var canonical = RedirectUrl.WithoutFragment(RedirectUrl.IsExternal(to) ? to : siteUrl != null ? siteUrl + to : url);
            var fragments = Fragments(targets, x => RedirectUrl.Relative(file, x));

            var content = template == null
                ? FileContent.FromBytes(RedirectStub.Write(to, url, canonical, fragments), isText: true)
                : FileContent.FromText(await RenderAsync(template, new Metadata(new NodeObject
                {
                    ["from"] = NodeValue.Create(RedirectUrl.OfFile(file)),
                    ["to"] = NodeValue.Create(to),
                    ["url"] = NodeValue.Create(url),
                    ["canonical"] = NodeValue.Create(canonical),
                    ["status"] = NodeValue.Create(redirect.Status),
                    ["fragments"] = fragments,
                }, FPath.Root), path, context, ct));

            // Hashed here rather than by the scheduler, one after the other.
            _ = content.Hash;
            written[i] = new VirtualFile(path, content, metadata, null, provenance, sourcePath: redirect.Source);
        }, ct);

        outputs.AddRange(written);
    }

    /// <summary>
    /// The urls of the fragments of an address by name, null without any.
    /// </summary>
    private static NodeObject? Fragments(IReadOnlyList<RedirectFragment> fragments, Func<string, string> url)
    {
        if (fragments.Count == 0)
        {
            return null;
        }

        var result = new NodeObject();

        foreach (var fragment in fragments)
        {
            result[fragment.Name] = NodeValue.Create(url(fragment.To));
        }

        return result;
    }

    private static async ValueTask<LoadedTemplate> LoadAsync(string name, StepContext context, CancellationToken ct)
    {
        return await context.Build.Templates.LoadAsync(new FPath(name), context.Dependencies, ct)
            ?? throw new DouzeException($"template '{name}' not found in '{context.Build.Site.IncludesFolder}'");
    }

    private static async ValueTask<string> RenderAsync(LoadedTemplate template, Metadata model, FPath path, StepContext context, CancellationToken ct)
    {
        var templateContext = context.CreateTemplateContext(new MetadataValue(model), null, ct);
        templateContext.AmbientValues[AmbientKeys.TemplatePath] = template.Path.FullName;
        return await template.Template.Template.RenderAsync(templateContext, OutputEncoders.ForContentType(ContentTypes.FromPath(path)));
    }

    /// <summary>
    /// What the templates of <c>lists</c> see: <c>redirects</c>, in the order a host must try them.
    /// </summary>
    private static Metadata Model(List<Redirect> redirects, string basePath)
    {
        var items = new NodeArray();
        var decodedBasePath = Uri.UnescapeDataString(basePath);

        foreach (var redirect in redirects)
        {
            var to = Target(redirect.To, basePath);

            items.Add(new NodeObject
            {
                ["from"] = NodeValue.Create(basePath + redirect.From),
                ["path"] = NodeValue.Create(decodedBasePath + redirect.Path),
                ["pattern"] = NodeValue.Create(redirect.Pattern != null
                    ? redirect.Pattern.RegexPattern(decodedBasePath)
                    : RedirectUrl.Pattern(decodedBasePath + redirect.Path)),
                ["to"] = NodeValue.Create(to),
                ["rewrite"] = NodeValue.Create(redirect.Pattern != null ? redirect.Pattern.FormatRewrite(basePath) : to),
                ["status"] = NodeValue.Create(redirect.Status),
                ["prefix"] = NodeValue.Create(redirect.IsPrefix),
                ["is_pattern"] = NodeValue.Create(redirect.IsPattern),
            });
        }

        return new Metadata(new NodeObject { ["redirects"] = items }, FPath.Root);
    }

    private static string Target(string to, string basePath) => RedirectUrl.IsExternal(to) ? to : basePath + to;

    /// <summary>
    /// The format of <c>_redirects</c>: <c>/old/ /new/ 301</c>, <c>/a/* /b/:splat 301</c>, <c>/blog/:slug /posts/:slug 301</c>.
    /// </summary>
    private static string Netlify(List<Redirect> redirects, string basePath)
    {
        var builder = new System.Text.StringBuilder();
        List<(RedirectOrigin Origin, string Message)>? errors = null;

        foreach (var redirect in redirects)
        {
            if (redirect.Pattern is { } pattern)
            {
                if (pattern.TryFormatNetlify(basePath, out var rule, out var error))
                {
                    builder.Append(rule).Append(' ').Append(CultureInfo.InvariantCulture, $"{redirect.Status}\n");
                }
                else
                {
                    (errors ??= []).Add((redirect.Origin(), error!));
                }

                continue;
            }

            builder.Append(basePath).Append(redirect.From).Append(redirect.IsPrefix ? "* " : " ")
                .Append(Target(redirect.To, basePath)).Append(redirect.IsPrefix ? ":splat " : " ")
                .Append(CultureInfo.InvariantCulture, $"{redirect.Status}\n");
        }

        if (errors is { Count: > 0 })
        {
            throw new DouzeException(string.Join(Environment.NewLine, errors
                .OrderBy(x => x.Origin.File, StringComparer.Ordinal).ThenBy(x => x.Origin.Line).ThenBy(x => x.Origin.Column).ThenBy(x => x.Message, StringComparer.Ordinal)
                .Select(x => $"{x.Origin}: {x.Message}")));
        }

        return builder.ToString();
    }

    /// <summary>
    /// <c>[{ from, to, status, prefix, pattern, fragments }]</c>, a redirect per line.
    /// </summary>
    private static ReadOnlyMemory<byte> Manifest(List<Redirect> redirects, string basePath)
    {
        var buffer = new ArrayBufferWriter<byte>(64 + redirects.Count * 128);
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        buffer.Write("["u8);

        for (var i = 0; i < redirects.Count; i++)
        {
            buffer.Write(i == 0 ? "\n"u8 : ",\n"u8);
            writer.Reset(buffer);
            writer.WriteStartObject();
            writer.WriteString("from", basePath + redirects[i].From);
            writer.WriteString("to", Target(redirects[i].To, basePath));
            writer.WriteNumber("status", redirects[i].Status);
            writer.WriteBoolean("prefix", redirects[i].IsPrefix);

            if (redirects[i].IsPattern)
            {
                writer.WriteBoolean("pattern", true);
            }

            if (Fragments(redirects[i].Fragments, x => Target(x, basePath)) is { } fragments)
            {
                writer.WritePropertyName("fragments");
                NodeJson.Write(writer, fragments);
            }

            writer.WriteEndObject();
            writer.Flush();
        }

        buffer.Write("\n]\n"u8);
        return buffer.WrittenMemory;
    }

    private static bool IsStatus(int status) => status is 301 or 302 or 307 or 308;

    private FPath OutputPath(string option, string value)
    {
        try
        {
            var path = FPath.Combine(FPath.Root, new FPath(value));
            return path.IsFile ? path : throw Error($"option '{option}' of step '{Name}' must be a file, not '{value}'");
        }
        catch (ArgumentException)
        {
            throw Error($"option '{option}' of step '{Name}' is not a valid path: '{value}'");
        }
    }

    private WorkflowValidationException Error(string message) => new(message, Definition.Location);
}
