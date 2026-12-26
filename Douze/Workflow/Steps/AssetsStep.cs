using System.Buffers;
using System.Text.Json;
using Douze.FileSystems;
using Douze.Nodes;
using Meziantou.Framework.Language;
using Meziantou.Framework.Language.Css;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: assets</c>. Fingerprints static assets as <c>&lt;name&gt;.&lt;hash8&gt;.&lt;ext&gt;</c> under <c>with.output</c>
/// (with <c>with.root</c> stripped), rewrites <c>url(...)</c> and <c>@import</c> references in matching CSS files
/// (<c>with.rewrite</c>, default <c>**/*.css</c>) losslessly in dependency order before computing their hashes,
/// contributes the <c>assets</c> site scope, and optionally emits <c>with.manifest</c> JSON.
/// </summary>
internal sealed class AssetsStep : Step, IReduceStep, IReplayObserver
{
    private const string Version = "1";

    public const string ScopeKey = "assets";
    public const string StrictKey = "__assets_strict";

    private static readonly GlobSet DefaultRewrite = GlobSet.Parse(["**/*.css"]);
    private static readonly SearchValues<char> SchemeTerminators = SearchValues.Create(":/?#");
    private static readonly Metadata StaticAssetMetadata = Metadata.Empty.With(own => own[LiquidStep.OptOutKey] = NodeValue.Create(false));

    private readonly FPath _root;
    private readonly FPath _output;
    private readonly FPath? _manifest;
    private readonly GlobSet _rewrite;
    private readonly bool _strict;
    private BuildContext? _build;

    public AssetsStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "root", "output", "manifest", "rewrite", "strict");

        _root = options.GetString("root") is { } root ? StepPaths.Directory(root) : FPath.Root;
        _output = options.GetString("output") is { } output ? StepPaths.Directory(output) : FPath.Root;
        _manifest = options.GetString("manifest") is { } manifest ? NormalizeFilePath(manifest, definition) : (FPath?)null;
        _rewrite = options.GetGlobs("rewrite", DefaultRewrite)!;
        _strict = options.GetBool("strict", defaultValue: true);
    }

    public override StepShape NativeShape => StepShape.Reduce;

    public override bool ReadsContent => true;

    public override bool ReadsScopes => false;

    public override Hash128 CacheVersion => Hash128.OfText(Version);

    public override ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _build = context;
        return default;
    }

    public bool Replayed(IReadOnlyList<VirtualFile> inputs, IReadOnlyList<VirtualFile> outputs)
    {
        if (_build != null)
        {
            foreach (var output in outputs)
            {
                if (_manifest is { } manifest && output.Path == manifest)
                {
                    continue;
                }

                _build.RegisterAsset(output.Path.FullName, output.Content);
            }
        }

        return true;
    }

    public async ValueTask<StepOutput> ProcessAllAsync(IReadOnlyList<VirtualFile> files, StepContext context, CancellationToken ct)
    {
        var count = files.Count;
        var originalPaths = new FPath[count];
        var originalUrls = new string[count];
        var byOriginalUrl = new Dictionary<string, int>(count, StringComparer.Ordinal);
        var cssIndices = new List<int>();

        for (var i = 0; i < count; i++)
        {
            var file = files[i];
            var relative = StepPaths.StripRoot(file.Path, _root);
            var originalPath = StepPaths.AddPrefix(relative, _output);
            var originalUrl = originalPath.FullName;

            if (!byOriginalUrl.TryAdd(originalUrl, i))
            {
                var existing = files[byOriginalUrl[originalUrl]];
                throw new DouzeException($"duplicate asset url '{originalUrl}' from '{existing.Path}' and '{file.Path}'");
            }

            originalPaths[i] = originalPath;
            originalUrls[i] = originalUrl;

            if (_rewrite.IsMatch(file.Path))
            {
                cssIndices.Add(i);
            }
        }

        // Step 1: Parse all CSS files matching `rewrite` in parallel and collect their asset references.
        var cssTrees = new CssStyleSheetSyntax?[count];
        var dependencies = new HashSet<int>?[count];
        var isCss = new bool[count];

        foreach (var index in cssIndices)
        {
            isCss[index] = true;
        }

        if (cssIndices.Count > 0)
        {
            await context.Build.ForEachAsync(cssIndices.Count, batch: 4, async idx =>
            {
                var i = cssIndices[idx];
                var text = await files[i].Content.ReadTextAsync(ct);
                var root = CssSyntaxTree.ParseText(text).GetRoot();
                cssTrees[i] = root;

                var collector = new CssUrlCollector(originalPaths[i].GetDirectory(), byOriginalUrl);
                collector.Visit(root);

                if (collector.Targets.Count > 0)
                {
                    dependencies[i] = collector.Targets;
                }
            });
        }

        // Step 2: Finalize all non-CSS assets (and collect their fingerprinted names/hashes).
        var finalContents = new FileContent[count];
        var finalHashes = new Hash128[count];
        var finalLengths = new long[count];
        var finalPaths = new FPath[count];
        var finalFileNames = new string[count];

        var nonCssIndices = new List<int>(count - cssIndices.Count);

        for (var i = 0; i < count; i++)
        {
            if (!isCss[i])
            {
                nonCssIndices.Add(i);
            }
        }

        if (nonCssIndices.Count > 0)
        {
            await context.Build.ForEachAsync(nonCssIndices.Count, batch: 16, async idx =>
            {
                var i = nonCssIndices[idx];
                await FinalizeAssetAsync(i, files[i].Content);
            });
        }

        // Step 3: Topologically sort CSS assets into dependency waves (detecting any cycles)
        // and rewrite + hash each wave in parallel once its dependencies are finalized.
        if (cssIndices.Count > 0)
        {
            var waves = BuildCssWaves(cssIndices, isCss, dependencies, originalUrls);

            foreach (var wave in waves)
            {
                await context.Build.ForEachAsync(wave.Count, batch: 4, async idx =>
                {
                    var i = wave[idx];
                    var content = files[i].Content;

                    if (dependencies[i] is { Count: > 0 })
                    {
                        var rewriter = new CssUrlRewriter(originalPaths[i].GetDirectory(), byOriginalUrl, finalFileNames);
                        var rewrittenRoot = (CssStyleSheetSyntax)rewriter.Visit(cssTrees[i]!)!;

                        if (rewriter.Changed)
                        {
                            content = FileContent.FromText(rewrittenRoot.ToFullString());
                        }
                    }

                    await FinalizeAssetAsync(i, content);
                });
            }
        }

        // Step 4: Build outputs, site scope, and optional manifest in deterministic URL order.
        var order = new int[count];

        for (var i = 0; i < count; i++)
        {
            order[i] = i;
        }

        Array.Sort(order, (a, b) => string.CompareOrdinal(originalUrls[a], originalUrls[b]));

        var outputs = new List<VirtualFile>(count + (_manifest.HasValue ? 1 : 0));
        var assetsMap = new NodeObject(count);

        foreach (var i in order)
        {
            var finalUrl = finalPaths[i].FullName;
            var hashHex = finalHashes[i].ToString();
            var length = finalLengths[i];

            var entry = new NodeObject(3)
            {
                ["url"] = NodeValue.Create(finalUrl),
                ["hash"] = NodeValue.Create(hashHex),
                ["length"] = NodeValue.Create(length),
            };

            assetsMap[originalUrls[i]] = entry;
            context.Build.RegisterAsset(finalUrl, finalContents[i]);

            // Fingerprinted asset content is final: mark liquid: false so flowing assets into render does not re-render JSON/txt/xml assets.
            var metadata = files[i].Metadata.TryGetOwn(LiquidStep.OptOutKey, out _)
                ? files[i].Metadata
                : files[i].Metadata.With(own => own[LiquidStep.OptOutKey] = NodeValue.Create(false));

            var outputFile = files[i].With(Name, path: finalPaths[i], content: finalContents[i], metadata: metadata);
            outputs.Add(outputFile);
        }

        if (_manifest is { } manifestPath)
        {
            var manifestBytes = WriteManifestJson(order, originalUrls, finalPaths, finalHashes, finalLengths);
            var manifestFile = VirtualFile.Derived(
                Name,
                files,
                manifestPath,
                FileContent.FromBytes(manifestBytes, isText: true),
                StaticAssetMetadata,
                "application/json");
            outputs.Add(manifestFile);
        }

        var scopeValues = new NodeObject(2)
        {
            [ScopeKey] = assetsMap,
            [StrictKey] = NodeValue.Create(_strict),
        };

        return new StepOutput(FileList.Of(outputs), new SiteScope($"step:{Name}", scopeValues));

        async ValueTask FinalizeAssetAsync(int index, FileContent content)
        {
            await content.EnsureHashAsync(ct);

            long length;

            if (content.Length is { } knownLength)
            {
                length = knownLength;
            }
            else
            {
                await content.LoadAsync(ct);
                length = content.Length!.Value;
            }

            var hash = content.Hash;
            var fingerprinted = FingerprintPath(originalPaths[index], hash);

            finalContents[index] = content;
            finalHashes[index] = hash;
            finalLengths[index] = length;
            finalPaths[index] = fingerprinted;
            finalFileNames[index] = Path.GetFileName(fingerprinted.FullName);
        }
    }

    private static List<List<int>> BuildCssWaves(
        List<int> cssIndices,
        bool[] isCss,
        HashSet<int>?[] dependencies,
        string[] originalUrls)
    {
        // Map CSS-to-CSS dependencies only (non-CSS assets are already finalized).
        var inDegree = new Dictionary<int, int>(cssIndices.Count);
        var dependents = new Dictionary<int, List<int>>(cssIndices.Count);

        foreach (var i in cssIndices)
        {
            inDegree[i] = 0;
        }

        foreach (var i in cssIndices)
        {
            if (dependencies[i] is not { Count: > 0 } deps)
            {
                continue;
            }

            foreach (var dep in deps)
            {
                if (!isCss[dep])
                {
                    continue;
                }

                if (dep == i)
                {
                    throw new DouzeException($"circular asset reference: {originalUrls[i]} -> {originalUrls[i]}");
                }

                inDegree[i]++;

                if (!dependents.TryGetValue(dep, out var list))
                {
                    dependents[dep] = list = [];
                }

                list.Add(i);
            }
        }

        var waves = new List<List<int>>();
        var ready = new List<int>();

        foreach (var i in cssIndices)
        {
            if (inDegree[i] == 0)
            {
                ready.Add(i);
            }
        }

        var processed = 0;

        while (ready.Count > 0)
        {
            waves.Add(ready);
            processed += ready.Count;

            var next = new List<int>();

            foreach (var done in ready)
            {
                if (!dependents.TryGetValue(done, out var list))
                {
                    continue;
                }

                foreach (var dependent in list)
                {
                    if (--inDegree[dependent] == 0)
                    {
                        next.Add(dependent);
                    }
                }
            }

            ready = next;
        }

        if (processed < cssIndices.Count)
        {
            throw new DouzeException($"circular asset reference: {DescribeCycle(cssIndices, isCss, dependencies, inDegree, originalUrls)}");
        }

        return waves;
    }

    private static string DescribeCycle(
        List<int> cssIndices,
        bool[] isCss,
        HashSet<int>?[] dependencies,
        Dictionary<int, int> inDegree,
        string[] originalUrls)
    {
        var state = new Dictionary<int, int>(cssIndices.Count); // 0 = unvisited, 1 = visiting, 2 = visited
        var stack = new List<int>();

        // Deterministic starting order by original URL.
        var remaining = cssIndices.Where(i => inDegree[i] > 0).OrderBy(i => originalUrls[i], StringComparer.Ordinal).ToList();

        foreach (var start in remaining)
        {
            if (state.GetValueOrDefault(start) != 0)
            {
                continue;
            }

            if (FindCycle(start, out var cycle))
            {
                return string.Join(" -> ", cycle.Select(i => originalUrls[i]));
            }
        }

        return string.Join(" -> ", remaining.Select(i => originalUrls[i]));

        bool FindCycle(int node, out List<int> cycle)
        {
            state[node] = 1;
            stack.Add(node);

            if (dependencies[node] is { } deps)
            {
                foreach (var next in deps.Where(d => isCss[d] && inDegree.GetValueOrDefault(d) > 0).OrderBy(d => originalUrls[d], StringComparer.Ordinal))
                {
                    var nextState = state.GetValueOrDefault(next);

                    if (nextState == 1)
                    {
                        var idx = stack.IndexOf(next);
                        cycle = [.. stack.Skip(idx), next];
                        return true;
                    }

                    if (nextState == 0 && FindCycle(next, out cycle))
                    {
                        return true;
                    }
                }
            }

            stack.RemoveAt(stack.Count - 1);
            state[node] = 2;
            cycle = [];
            return false;
        }
    }

    private static FPath FingerprintPath(FPath originalPath, Hash128 hash)
    {
        var hash8 = hash.ToString()[..8];
        var directory = originalPath.GetDirectory();
        var fileName = Path.GetFileName(originalPath.FullName);
        var extension = originalPath.GetExtensionWithDot();
        var stem = extension.Length > 0 ? fileName[..^extension.Length] : fileName;
        var fingerprintedName = extension.Length > 0 ? $"{stem}.{hash8}{extension}" : $"{stem}.{hash8}";

        return FPath.Combine(directory, fingerprintedName);
    }

    private static FPath NormalizeFilePath(string value, StepDefinition definition)
    {
        var trimmed = value.Trim().Trim('/');

        if (trimmed.Length == 0)
        {
            throw new WorkflowValidationException($"option 'manifest' of step '{definition.Name}' must be a file path", definition.Location);
        }

        return new FPath("/" + trimmed);
    }

    private static byte[] WriteManifestJson(
        int[] order,
        string[] originalUrls,
        FPath[] finalPaths,
        Hash128[] finalHashes,
        long[] finalLengths)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();

            foreach (var i in order)
            {
                writer.WriteStartObject(originalUrls[i]);
                writer.WriteString("url", finalPaths[i].FullName);
                writer.WriteString("hash", finalHashes[i].ToString());
                writer.WriteNumber("length", finalLengths[i]);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    /// <summary>
    /// Resolves a CSS URL reference relative to <paramref name="baseDirectory"/> against the assets in the step.
    /// Ignores external URLs (schemes, protocol-relative) and fragment-only references (<c>#id</c>).
    /// </summary>
    private static bool TryResolveAssetUrl(
        string rawUrl,
        FPath baseDirectory,
        Dictionary<string, int> byOriginalUrl,
        out int targetIndex,
        out string pathPart,
        out string suffix)
    {
        targetIndex = -1;
        pathPart = "";
        suffix = "";

        var trimmed = rawUrl.Trim();

        if (trimmed.Length == 0 || trimmed[0] == '#' || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        // Any URI scheme (http:, https:, data:, blob:, etc.) has a ':' before '/', '?', or '#'.
        var schemeEnd = trimmed.AsSpan().IndexOfAny(SchemeTerminators);

        if (schemeEnd > 0 && trimmed[schemeEnd] == ':')
        {
            return false;
        }

        var suffixIndex = trimmed.AsSpan().IndexOfAny('?', '#');
        pathPart = suffixIndex < 0 ? trimmed : trimmed[..suffixIndex];
        suffix = suffixIndex < 0 ? "" : trimmed[suffixIndex..];

        if (pathPart.Length == 0 || pathPart.EndsWith('/'))
        {
            return false;
        }

        var resolved = ResolvePath(baseDirectory, pathPart);

        if (resolved == null)
        {
            return false;
        }

        if (byOriginalUrl.TryGetValue(resolved, out targetIndex))
        {
            return true;
        }

        // Also handle percent-encoded asset paths (e.g., my%20font.woff2).
        if (resolved.Contains('%', StringComparison.Ordinal))
        {
            var unescaped = Uri.UnescapeDataString(resolved);

            if (byOriginalUrl.TryGetValue(unescaped, out targetIndex))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ResolvePath(FPath baseDirectory, string pathPart)
    {
        var combined = pathPart[0] == '/'
            ? pathPart
            : baseDirectory.FullName + pathPart;

        var segments = new List<string>();

        foreach (var rawSegment in combined.Split('/'))
        {
            if (rawSegment.Length == 0 || rawSegment == ".")
            {
                continue;
            }

            if (rawSegment == "..")
            {
                if (segments.Count == 0)
                {
                    return null;
                }

                segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(rawSegment);
        }

        return segments.Count == 0 ? null : "/" + string.Join('/', segments);
    }

    private static string RewriteUrlValue(string pathPart, string suffix, string fingerprintedFileName)
    {
        var lastSlash = pathPart.LastIndexOf('/');
        var prefix = lastSlash < 0 ? "" : pathPart[..(lastSlash + 1)];
        var encodedName = pathPart.Contains('%', StringComparison.Ordinal)
            ? Uri.EscapeDataString(fingerprintedFileName)
            : fingerprintedFileName;

        return string.Concat(prefix, encodedName, suffix);
    }

    /// <summary>
    /// Walks a parsed CSS tree to find every <c>url(...)</c> token/function and <c>@import</c> string
    /// referencing another asset in the step.
    /// </summary>
    private sealed class CssUrlCollector(FPath baseDirectory, Dictionary<string, int> byOriginalUrl) : CssSyntaxWalker
    {
        public HashSet<int> Targets { get; } = [];

        public override void VisitTokenValue(CssTokenValueSyntax node)
        {
            if (node.Token.Kind() == SyntaxKind.UrlToken)
            {
                Record(node.Token.ValueText);
            }

            base.VisitTokenValue(node);
        }

        public override void VisitFunction(CssFunctionSyntax node)
        {
            if (string.Equals(node.Name, "url", StringComparison.OrdinalIgnoreCase)
                && node.Arguments.Count > 0
                && node.Arguments[0] is CssTokenValueSyntax tv
                && tv.Token.Kind() == SyntaxKind.StringToken)
            {
                Record(tv.Token.ValueText);
            }

            base.VisitFunction(node);
        }

        public override void VisitImportPrelude(CssImportPreludeSyntax node)
        {
            if (node.Url is CssTokenValueSyntax tv && tv.Token.Kind() == SyntaxKind.StringToken)
            {
                Record(tv.Token.ValueText);
            }

            base.VisitImportPrelude(node);
        }

        private void Record(string rawUrl)
        {
            if (TryResolveAssetUrl(rawUrl, baseDirectory, byOriginalUrl, out var targetIndex, out _, out _))
            {
                Targets.Add(targetIndex);
            }
        }
    }

    /// <summary>
    /// Losslessly rewrites ONLY the matched <c>url(...)</c> and <c>@import</c> URL tokens in a CSS syntax tree,
    /// preserving all surrounding formatting, comments, quotes, casing, and modern CSS syntax.
    /// </summary>
    private sealed class CssUrlRewriter(FPath baseDirectory, Dictionary<string, int> byOriginalUrl, string[] finalFileNames) : CssSyntaxRewriter
    {
        public bool Changed { get; private set; }

        public override SyntaxToken VisitToken(SyntaxToken token)
        {
            if (token.Kind() == SyntaxKind.UrlToken
                && TryRewrite(token.ValueText, out var newUrl))
            {
                Changed = true;
                var newText = ReplaceUnquotedUrlText(token.Text, newUrl);
                return SyntaxFactory.Token(SyntaxKind.UrlToken, newText, newUrl).WithTriviaFrom(token);
            }

            return base.VisitToken(token);
        }

        public override SyntaxNode? VisitFunction(CssFunctionSyntax node)
        {
            if (string.Equals(node.Name, "url", StringComparison.OrdinalIgnoreCase)
                && node.Arguments.Count > 0
                && node.Arguments[0] is CssTokenValueSyntax tv
                && tv.Token.Kind() == SyntaxKind.StringToken
                && TryRewrite(tv.Token.ValueText, out var newUrl))
            {
                Changed = true;
                var replacement = RewriteStringToken(tv.Token, newUrl);
                var updatedArguments = node.Arguments.Replace(tv, tv.WithToken(replacement));
                return node.WithArguments(updatedArguments);
            }

            return base.VisitFunction(node);
        }

        public override SyntaxNode? VisitImportPrelude(CssImportPreludeSyntax node)
        {
            if (node.Url is CssTokenValueSyntax tv
                && tv.Token.Kind() == SyntaxKind.StringToken
                && TryRewrite(tv.Token.ValueText, out var newUrl))
            {
                Changed = true;
                var replacement = RewriteStringToken(tv.Token, newUrl);
                node = node.WithUrl(tv.WithToken(replacement));

                // Still visit any remaining children (layer/supports/media) while avoiding double-visiting Url.
                var layer = node.Layer != null ? (CssImportLayerSyntax?)Visit(node.Layer) : null;
                var supports = node.Supports != null ? (CssImportSupportsSyntax?)Visit(node.Supports) : null;
                var media = node.Media != null ? (CssMediaQueryListSyntax?)Visit(node.Media) : null;
                return node.Update(node.Url, layer, supports, media);
            }

            return base.VisitImportPrelude(node);
        }

        private bool TryRewrite(string rawUrl, out string newUrl)
        {
            if (TryResolveAssetUrl(rawUrl, baseDirectory, byOriginalUrl, out var targetIndex, out var pathPart, out var suffix))
            {
                newUrl = RewriteUrlValue(pathPart, suffix, finalFileNames[targetIndex]);
                return true;
            }

            newUrl = "";
            return false;
        }

        private static SyntaxToken RewriteStringToken(SyntaxToken token, string newUrl)
        {
            var quote = token.Text.Length > 0 && token.Text[0] == '\'' ? '\'' : '"';
            return SyntaxFactory.StringToken(newUrl, quote).WithTriviaFrom(token);
        }

        private static string ReplaceUnquotedUrlText(string rawTokenText, string newUrl)
        {
            // Preserve the exact `url(` / `URL(` prefix and inner whitespace around the unquoted URL.
            var start = rawTokenText.IndexOf('(');

            if (start < 0)
            {
                return $"url({newUrl})";
            }

            start++;

            while (start < rawTokenText.Length && char.IsWhiteSpace(rawTokenText[start]))
            {
                start++;
            }

            var end = rawTokenText.EndsWith(')') ? rawTokenText.Length - 1 : rawTokenText.Length;

            while (end > start && char.IsWhiteSpace(rawTokenText[end - 1]))
            {
                end--;
            }

            return string.Concat(rawTokenText.AsSpan(0, start), newUrl, rawTokenText.AsSpan(end));
        }
    }
}
