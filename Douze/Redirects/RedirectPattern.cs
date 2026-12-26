using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Douze.Workflow;
using Meziantou.Framework;

namespace Douze.Redirects;

/// <summary>
/// A compiled WHATWG <see cref="UrlPattern"/> redirect rule (parameterized segments like <c>/blog/:slug</c> and
/// wildcards like <c>/docs/v1/*</c>), with validation, host format conversion, and safe rewriting.
/// </summary>
internal sealed class RedirectPattern
{
    private const string DummyBase = "https://douze.local";

    internal readonly record struct GroupInfo(string Name, bool IsWildcard, bool IsCustomRegex, char Modifier, int CaptureIndex, bool HasAutoPrefix);

    private abstract record FromNode;
    private sealed record FixedNode(string Text) : FromNode;
    private sealed record GroupNode(GroupInfo Info, string? CustomRegex) : FromNode;
    private sealed record BlockNode(ImmutableArray<FromNode> Children, char Modifier) : FromNode;

    private enum TargetSection
    {
        Path,
        Query,
        Fragment,
    }

    private readonly record struct TargetPart(string? EncodedLiteral, GroupInfo? Group, TargetSection Section);

    private readonly ImmutableArray<FromNode> _fromNodes;
    private readonly ImmutableArray<TargetPart> _targetParts;
    private readonly string _origin;

    private RedirectPattern(
        string rawFrom,
        string encodedFrom,
        UrlPattern compiled,
        ImmutableArray<FromNode> fromNodes,
        ImmutableArray<GroupInfo> groups,
        string origin,
        ImmutableArray<TargetPart> targetParts,
        string formattedTo,
        bool isSelfRedirect)
    {
        RawFrom = rawFrom;
        EncodedFrom = encodedFrom;
        Compiled = compiled;
        CanonicalFrom = compiled.Pathname;
        _fromNodes = fromNodes;
        Groups = groups;
        _origin = origin;
        _targetParts = targetParts;
        To = formattedTo;
        IsSelfRedirect = isSelfRedirect;
        HasTargetPlaceholders = targetParts.Any(static x => x.Group != null);
    }

    /// <summary>The pattern as declared in the data file.</summary>
    public string RawFrom { get; }

    /// <summary>The pattern with fixed parts percent-encoded safely for host configurations.</summary>
    public string EncodedFrom { get; }

    /// <summary>The WHATWG canonical pathname pattern string, used to detect duplicate patterns.</summary>
    public string CanonicalFrom { get; }

    /// <summary>The compiled WHATWG <see cref="UrlPattern"/>.</summary>
    public UrlPattern Compiled { get; }

    /// <summary>The capture groups declared in <see cref="RawFrom"/>, in order.</summary>
    public ImmutableArray<GroupInfo> Groups { get; }

    /// <summary>The formatted destination template (normalized wildcards as <c>:0</c>, literals percent-encoded).</summary>
    public string To { get; }

    /// <summary>Whether the destination is an external <c>http(s)://</c> URL.</summary>
    public bool IsExternal => _origin.Length > 0;

    /// <summary>Whether the destination substitutes at least one captured group.</summary>
    public bool HasTargetPlaceholders { get; }

    /// <summary>Whether the pattern redirects directly to itself.</summary>
    public bool IsSelfRedirect { get; }

    /// <summary>
    /// Determines whether an entry without an explicit <c>pattern</c> flag should be parsed as a <see cref="UrlPattern"/>
    /// rather than a literal or simple folder prefix (<c>/a/* -&gt; /b/*</c>).
    /// </summary>
    public static bool LooksLikePattern(string from, string target)
    {
        // A plain folder prefix (/a/* -> /b/*) keeps its existing stub-generating prefix behavior.
        if (from.EndsWith("/*", StringComparison.Ordinal) && target.EndsWith("/*", StringComparison.Ordinal)
            && !HasPatternSyntax(from.AsSpan(0, from.Length - 2))
            && !HasTargetPlaceholder(target.AsSpan(0, target.Length - 2)))
        {
            return false;
        }

        // Any unescaped ':' in 'from' signals parameterized pattern syntax (write %3A or pattern: false for a literal ':').
        if (from.Contains(':'))
        {
            return true;
        }

        // A wildcard '*' in 'from' (outside a simple folder prefix) is a pattern when 'to' references a capture (:0, *)
        // or uses pattern syntax. Plain '/p/*: /r/' or '/a*b/: /new/' stay prefix/literal errors unless 'pattern: true'.
        if (from.Contains('*'))
        {
            var targetRest = StripExternalOrigin(target);
            var end = targetRest.IndexOfAny('?', '#');
            var targetPath = end < 0 ? targetRest : targetRest[..end];
            return targetPath.Contains('*') || HasTargetPlaceholder(targetRest);
        }

        return false;
    }

    /// <summary>
    /// Parses and validates a WHATWG <see cref="UrlPattern"/> redirect rule.
    /// </summary>
    public static bool TryParse(string rawFrom, string rawTarget, string? siteUrl, out RedirectPattern? result, out string? error)
    {
        result = null;
        error = null;

        if (!rawFrom.StartsWith('/') || rawFrom.StartsWith("//", StringComparison.Ordinal))
        {
            error = $"'from' must start with one '/': '{rawFrom}'";
            return false;
        }

        if (rawFrom.Contains('#'))
        {
            error = $"'from' cannot have a fragment: a server and a static file only see the path: '{rawFrom}'";
            return false;
        }

        if (rawFrom.Any(char.IsControl))
        {
            error = $"'from' cannot have a control character: '{rawFrom}'";
            return false;
        }

        if (rawFrom.Contains('%') && !RedirectUrl.HasUtf8Escapes(rawFrom))
        {
            error = $"'from' has an escape that is not UTF-8: '{rawFrom}'";
            return false;
        }

        UrlPattern compiled;

        try
        {
            compiled = UrlPattern.Create(new UrlPatternInit { Pathname = rawFrom });
        }
        catch (Exception e) when (e is UrlPatternException or ArgumentException)
        {
            error = $"'from' is not a valid URL pattern: {e.Message}: '{rawFrom}'";
            return false;
        }

        var groups = ImmutableArray.CreateBuilder<GroupInfo>();
        var groupIndex = 1;
        var unnamedIndex = 0;
        var pos = 0;

        if (!ParseFromNodes(rawFrom, ref pos, inBlock: false, groups, ref groupIndex, ref unnamedIndex, out var fromNodes, out var parseError))
        {
            error = $"'from' is not a valid URL pattern: {parseError}: '{rawFrom}'";
            return false;
        }

        if (CheckFromLiteralSegments(fromNodes) is { } segmentError)
        {
            error = $"'from' {segmentError}: '{rawFrom}'";
            return false;
        }

        var groupList = groups.ToImmutable();
        var groupByName = new Dictionary<string, GroupInfo>(groupList.Length, StringComparer.Ordinal);

        foreach (var group in groupList)
        {
            groupByName[group.Name] = group;
        }

        if (!ParseTarget(rawFrom, rawTarget, siteUrl, groupList, groupByName, out var origin, out var targetParts, out var formattedTo, out var targetError))
        {
            error = targetError;
            return false;
        }

        var encodedFrom = EncodeFromNodes(fromNodes);
        var isSelfRedirect = origin.Length == 0 && IsSamePath(fromNodes, targetParts);

        result = new RedirectPattern(rawFrom, encodedFrom, compiled, fromNodes, groupList, origin, targetParts, formattedTo, isSelfRedirect);
        return true;
    }

    /// <summary>
    /// Matches <paramref name="path"/> against this pattern and expands the target with safe URL encoding.
    /// Returns <see langword="false"/> if the path does not match or the expanded target would be unsafe.
    /// </summary>
    public bool TryRewrite(string path, out string destination)
    {
        destination = "";

        if (string.IsNullOrEmpty(path) || !path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        if (path.Contains('\\') || path.Any(char.IsControl))
        {
            return false;
        }

        var pathOnly = RedirectUrl.PathOf(path);

        if (pathOnly.Contains('%') && !RedirectUrl.HasUtf8Escapes(pathOnly))
        {
            return false;
        }

        var match = Compiled.Match(DummyBase + pathOnly);
        return match != null && TryExpandMatch(match, out destination);
    }

    /// <summary>
    /// Expands a previously matched <see cref="UrlPatternResult"/> into a safely encoded destination URL.
    /// </summary>
    internal bool TryExpandMatch(UrlPatternResult match, out string destination)
    {
        destination = "";
        var groups = match.Pathname.Groups;
        var builder = new StringBuilder(To.Length + 32);

        if (_origin.Length > 0)
        {
            builder.Append(_origin);
        }

        foreach (var part in _targetParts)
        {
            if (part.Group is not { } group)
            {
                builder.Append(part.EncodedLiteral);
                continue;
            }

            if (!groups.TryGetValue(group.Name, out var captured) || captured == null)
            {
                continue;
            }

            if (captured.Contains('%') && !RedirectUrl.HasUtf8Escapes(captured))
            {
                return false;
            }

            var decoded = Uri.UnescapeDataString(captured);

            if (decoded.Contains('\\') || decoded.Any(char.IsControl))
            {
                return false;
            }

            if (part.Section == TargetSection.Path)
            {
                var allowSlash = group.IsWildcard || group.IsCustomRegex || group.Modifier is '+' or '*';
                builder.Append(RedirectUrl.EncodeCapturedPath(captured, allowSlash));
            }
            else
            {
                builder.Append(RedirectUrl.EncodeCapturedQueryOrFragment(captured));
            }
        }

        var expanded = builder.ToString();
        var relative = _origin.Length == 0 ? expanded : expanded[_origin.Length..];
        var expandedPath = RedirectUrl.PathOf(relative);

        if (!expandedPath.StartsWith('/') || expandedPath.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        if (expandedPath.Contains('%') && !RedirectUrl.HasUtf8Escapes(expandedPath))
        {
            return false;
        }

        if (RedirectUrl.CheckPath(Uri.UnescapeDataString(expandedPath)) != null)
        {
            return false;
        }

        destination = expanded;
        return true;
    }

    /// <summary>
    /// Whether this pattern matches <paramref name="path"/> (a decoded or encoded site path starting with <c>/</c>).
    /// </summary>
    public bool IsMatch(string path)
    {
        if (string.IsNullOrEmpty(path) || !path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        return Compiled.IsMatch(DummyBase + RedirectUrl.EncodePath(path));
    }

    /// <summary>
    /// Generates a PCRE/ECMA regular expression (without anchors) matching this pattern, for host list templates
    /// such as nginx and Apache.
    /// </summary>
    public string RegexPattern(string decodedBasePath)
    {
        var builder = new StringBuilder(decodedBasePath.Length + RawFrom.Length + 16);

        if (decodedBasePath.Length > 0)
        {
            builder.Append(RedirectUrl.Pattern(decodedBasePath));
        }

        AppendRegex(_fromNodes, builder);
        return builder.ToString();
    }

    /// <summary>
    /// Formats the destination using 1-based positional backreferences (<c>$1</c>, <c>$2</c>, ...) matching the capture
    /// groups of <see cref="RegexPattern"/>.
    /// </summary>
    public string FormatRewrite(string basePath)
    {
        var builder = new StringBuilder(basePath.Length + To.Length + 8);
        builder.Append(IsExternal ? _origin : basePath);

        foreach (var part in _targetParts)
        {
            if (part.Group is { } group)
            {
                builder.Append('$').Append(group.CaptureIndex.ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                builder.Append(part.EncodedLiteral);
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Formats this pattern rule in Netlify / Cloudflare Pages <c>_redirects</c> syntax
    /// (<c>/blog/:slug /posts/:slug</c>, <c>/docs/v1/* /docs/v2/:splat</c>), or returns an error when the pattern uses
    /// syntax that <c>_redirects</c> cannot express.
    /// </summary>
    public bool TryFormatNetlify(string basePath, out string rule, out string? error)
    {
        rule = "";
        error = null;

        var fromBuilder = new StringBuilder(basePath.Length + EncodedFrom.Length + 8);
        fromBuilder.Append(basePath);

        string? wildcardGroup = null;
        var hasNamedSplat = false;

        for (var i = 0; i < _fromNodes.Length; i++)
        {
            switch (_fromNodes[i])
            {
                case FixedNode fixedNode:
                    fromBuilder.Append(RedirectUrl.EncodePath(Uri.UnescapeDataString(fixedNode.Text)));
                    break;

                case GroupNode groupNode:
                    var info = groupNode.Info;

                    if (info.IsCustomRegex || info.Modifier != '\0')
                    {
                        error = $"'_redirects' cannot express pattern '{RawFrom}': only whole-segment ':name' placeholders and a trailing '/*' are supported";
                        return false;
                    }

                    var precededBySlash = i > 0 && _fromNodes[i - 1] is FixedNode prev && prev.Text.EndsWith('/');
                    var isLast = i == _fromNodes.Length - 1;
                    var followedBySlash = !isLast && _fromNodes[i + 1] is FixedNode next && next.Text.StartsWith('/');

                    if (info.IsWildcard)
                    {
                        if (!isLast || !precededBySlash || wildcardGroup != null)
                        {
                            error = $"'_redirects' cannot express pattern '{RawFrom}': only whole-segment ':name' placeholders and a trailing '/*' are supported";
                            return false;
                        }

                        wildcardGroup = info.Name;
                        fromBuilder.Append('*');
                    }
                    else
                    {
                        if (!precededBySlash || (!isLast && !followedBySlash))
                        {
                            error = $"'_redirects' cannot express pattern '{RawFrom}': only whole-segment ':name' placeholders and a trailing '/*' are supported";
                            return false;
                        }

                        if (info.Name == "splat")
                        {
                            hasNamedSplat = true;
                        }

                        fromBuilder.Append(':').Append(info.Name);
                    }

                    break;

                default:
                    error = $"'_redirects' cannot express pattern '{RawFrom}': only whole-segment ':name' placeholders and a trailing '/*' are supported";
                    return false;
            }
        }

        if (wildcardGroup != null && hasNamedSplat)
        {
            error = $"'_redirects' cannot express pattern '{RawFrom}': ':splat' conflicts with the trailing '/*'";
            return false;
        }

        var toBuilder = new StringBuilder(basePath.Length + To.Length + 8);
        toBuilder.Append(IsExternal ? _origin : basePath);

        foreach (var part in _targetParts)
        {
            if (part.Group is { } group)
            {
                toBuilder.Append(':').Append(group.IsWildcard ? "splat" : group.Name);
            }
            else
            {
                toBuilder.Append(part.EncodedLiteral);
            }
        }

        rule = $"{fromBuilder} {toBuilder}";
        return true;
    }

    /// <summary>
    /// Constructs a concrete sample path matching this pattern for loop and chain checks, when no custom regular
    /// expressions prevent deterministic synthesis.
    /// </summary>
    internal bool TryCreateSamplePath(out string samplePath)
    {
        samplePath = "";

        foreach (var group in Groups)
        {
            if (group.IsCustomRegex)
            {
                return false;
            }
        }

        var builder = new StringBuilder(RawFrom.Length + 16);
        AppendSample(_fromNodes, builder);
        var candidate = builder.ToString();

        if (!candidate.StartsWith('/') || !Compiled.IsMatch(DummyBase + candidate))
        {
            return false;
        }

        samplePath = candidate;
        return true;
    }

    private static void AppendSample(ImmutableArray<FromNode> nodes, StringBuilder builder)
    {
        foreach (var node in nodes)
        {
            switch (node)
            {
                case FixedNode fixedNode:
                    builder.Append(RedirectUrl.EncodePath(Uri.UnescapeDataString(fixedNode.Text)));
                    break;

                case GroupNode groupNode:
                    if (groupNode.Info.HasAutoPrefix)
                    {
                        builder.Append('/');
                    }

                    builder.Append("douze-p").Append(groupNode.Info.CaptureIndex.ToString(CultureInfo.InvariantCulture));
                    break;

                case BlockNode blockNode:
                    AppendSample(blockNode.Children, builder);
                    break;
            }
        }
    }

    private static void AppendRegex(ImmutableArray<FromNode> nodes, StringBuilder builder)
    {
        foreach (var node in nodes)
        {
            switch (node)
            {
                case FixedNode fixedNode:
                    builder.Append(RedirectUrl.Pattern(Uri.UnescapeDataString(fixedNode.Text)));
                    break;

                case BlockNode blockNode:
                    builder.Append("(?:");
                    AppendRegex(blockNode.Children, builder);
                    builder.Append(')');

                    if (blockNode.Modifier != '\0')
                    {
                        builder.Append(blockNode.Modifier);
                    }

                    break;

                case GroupNode groupNode:
                    var info = groupNode.Info;
                    var expr = info.IsWildcard ? ".*" : groupNode.CustomRegex ?? "[^/]+";

                    switch (info.Modifier)
                    {
                        case '\0':
                            if (info.HasAutoPrefix)
                            {
                                builder.Append('/');
                            }

                            builder.Append('(').Append(expr).Append(')');
                            break;

                        case '?':
                            if (info.HasAutoPrefix)
                            {
                                builder.Append("(?:/(").Append(expr).Append("))?");
                            }
                            else
                            {
                                builder.Append('(').Append(expr).Append(")?");
                            }

                            break;

                        case '+':
                            if (info.HasAutoPrefix)
                            {
                                builder.Append("(?:/((?:").Append(expr).Append(")(?:/(?:").Append(expr).Append("))*))");
                            }
                            else
                            {
                                builder.Append("((?:").Append(expr).Append(")+)");
                            }

                            break;

                        case '*':
                            if (info.HasAutoPrefix)
                            {
                                builder.Append("(?:/((?:").Append(expr).Append(")(?:/(?:").Append(expr).Append("))*))?");
                            }
                            else
                            {
                                builder.Append("((?:").Append(expr).Append(")*)");
                            }

                            break;
                    }

                    break;
            }
        }
    }

    private static bool ParseFromNodes(
        string pattern,
        ref int pos,
        bool inBlock,
        ImmutableArray<GroupInfo>.Builder groups,
        ref int captureIndex,
        ref int unnamedIndex,
        out ImmutableArray<FromNode> nodes,
        out string? error)
    {
        var list = ImmutableArray.CreateBuilder<FromNode>();
        var fixedText = new StringBuilder();
        error = null;

        while (pos < pattern.Length)
        {
            var c = pattern[pos];

            if (c == '}' && inBlock)
            {
                pos++;
                FlushFixed();
                nodes = list.ToImmutable();
                return true;
            }

            if (c == '\\')
            {
                if (pos + 1 >= pattern.Length)
                {
                    error = "trailing escape '\\'";
                    nodes = [];
                    return false;
                }

                fixedText.Append(pattern[pos + 1]);
                pos += 2;
                continue;
            }

            if (c == '{')
            {
                FlushFixed();
                pos++;

                if (!ParseFromNodes(pattern, ref pos, inBlock: true, groups, ref captureIndex, ref unnamedIndex, out var children, out error))
                {
                    nodes = [];
                    return false;
                }

                var modifier = TryReadModifier(pattern, ref pos);
                list.Add(new BlockNode(children, modifier));
                continue;
            }

            if (c == ':')
            {
                var nameStart = pos + 1;

                if (nameStart >= pattern.Length || !IsNameStart(pattern[nameStart]))
                {
                    error = "missing parameter name after ':'";
                    nodes = [];
                    return false;
                }

                var nameEnd = nameStart + 1;

                while (nameEnd < pattern.Length && IsNameContinue(pattern[nameEnd]))
                {
                    nameEnd++;
                }

                var name = pattern[nameStart..nameEnd];
                pos = nameEnd;

                string? customRegex = null;

                if (pos < pattern.Length && pattern[pos] == '(')
                {
                    if (!ReadBalancedRegex(pattern, ref pos, out customRegex, out error))
                    {
                        nodes = [];
                        return false;
                    }
                }

                var modifier = TryReadModifier(pattern, ref pos);
                var hasAutoPrefix = PeelAutoPrefix(fixedText, modifier, inBlock);
                FlushFixed();

                var info = new GroupInfo(name, IsWildcard: false, IsCustomRegex: customRegex != null, modifier, captureIndex++, hasAutoPrefix);
                groups.Add(info);
                list.Add(new GroupNode(info, customRegex));
                continue;
            }

            if (c == '(')
            {
                if (!ReadBalancedRegex(pattern, ref pos, out var customRegex, out error))
                {
                    nodes = [];
                    return false;
                }

                var modifier = TryReadModifier(pattern, ref pos);
                var hasAutoPrefix = PeelAutoPrefix(fixedText, modifier, inBlock);
                FlushFixed();

                var name = (unnamedIndex++).ToString(CultureInfo.InvariantCulture);
                var info = new GroupInfo(name, IsWildcard: false, IsCustomRegex: true, modifier, captureIndex++, hasAutoPrefix);
                groups.Add(info);
                list.Add(new GroupNode(info, customRegex));
                continue;
            }

            if (c == '*')
            {
                pos++;
                var modifier = TryReadModifier(pattern, ref pos);
                var hasAutoPrefix = PeelAutoPrefix(fixedText, modifier, inBlock);
                FlushFixed();

                var name = (unnamedIndex++).ToString(CultureInfo.InvariantCulture);
                var info = new GroupInfo(name, IsWildcard: true, IsCustomRegex: false, modifier, captureIndex++, hasAutoPrefix);
                groups.Add(info);
                list.Add(new GroupNode(info, CustomRegex: null));
                continue;
            }

            fixedText.Append(c);
            pos++;
        }

        if (inBlock)
        {
            error = "unclosed '{' group";
            nodes = [];
            return false;
        }

        FlushFixed();
        nodes = list.ToImmutable();
        return true;

        void FlushFixed()
        {
            if (fixedText.Length > 0)
            {
                list.Add(new FixedNode(fixedText.ToString()));
                fixedText.Clear();
            }
        }
    }

    private static bool PeelAutoPrefix(StringBuilder fixedText, char modifier, bool inBlock)
    {
        if (modifier != '\0' && !inBlock && fixedText.Length > 0 && fixedText[^1] == '/')
        {
            fixedText.Length--;
            return true;
        }

        return false;
    }

    private static char TryReadModifier(string pattern, ref int pos)
    {
        if (pos < pattern.Length && pattern[pos] is '?' or '*' or '+')
        {
            return pattern[pos++];
        }

        return '\0';
    }

    private static bool ReadBalancedRegex(string pattern, ref int pos, out string regex, out string? error)
    {
        regex = "";
        error = null;

        // Caller guarantees pattern[pos] == '('.
        var start = pos + 1;
        var depth = 1;
        var inCharClass = false;
        pos++;

        while (pos < pattern.Length && depth > 0)
        {
            var c = pattern[pos];

            if (c == '\\')
            {
                pos += 2;
                continue;
            }

            if (c == '[' && !inCharClass)
            {
                inCharClass = true;
            }
            else if (c == ']' && inCharClass)
            {
                inCharClass = false;
            }
            else if (!inCharClass)
            {
                if (c == '(')
                {
                    depth++;
                }
                else if (c == ')')
                {
                    depth--;

                    if (depth == 0)
                    {
                        regex = pattern[start..pos];
                        pos++;
                        return true;
                    }
                }
            }

            pos++;
        }

        error = "unclosed '(' regular expression group";
        return false;
    }

    private static string? CheckFromLiteralSegments(ImmutableArray<FromNode> nodes)
    {
        // Substitute each group with a safe placeholder token and check fixed path segments for '..', '.', '//', or '\'.
        var builder = new StringBuilder();
        AppendSubstituted(nodes, builder);
        return RedirectUrl.CheckPath(Uri.UnescapeDataString(builder.ToString()));

        static void AppendSubstituted(ImmutableArray<FromNode> items, StringBuilder sb)
        {
            foreach (var item in items)
            {
                switch (item)
                {
                    case FixedNode fixedNode:
                        sb.Append(fixedNode.Text);
                        break;

                    case GroupNode groupNode:
                        if (groupNode.Info.HasAutoPrefix)
                        {
                            sb.Append('/');
                        }

                        sb.Append('x');
                        break;

                    case BlockNode blockNode:
                        AppendSubstituted(blockNode.Children, sb);
                        break;
                }
            }
        }
    }

    private static bool ParseTarget(
        string rawFrom,
        string rawTarget,
        string? siteUrl,
        ImmutableArray<GroupInfo> groups,
        Dictionary<string, GroupInfo> groupByName,
        out string origin,
        out ImmutableArray<TargetPart> parts,
        out string formattedTo,
        out string? error)
    {
        origin = "";
        parts = [];
        formattedTo = "";
        error = null;

        var value = rawTarget;

        if (siteUrl != null && value.StartsWith(siteUrl, StringComparison.OrdinalIgnoreCase)
            && (value.Length == siteUrl.Length || value[siteUrl.Length] is '/' or '?' or '#'))
        {
            value = value[siteUrl.Length..];
            value = value.StartsWith('/') ? value : "/" + value;
        }

        string rest;

        if (RedirectUrl.IsExternal(value))
        {
            if (RedirectUrl.ParseExternalOrigin(value, out origin, out rest) is { } originError)
            {
                error = $"'to' {originError}: '{rawTarget}'";
                return false;
            }
        }
        else
        {
            if (!value.StartsWith('/') || value.StartsWith("//", StringComparison.Ordinal))
            {
                error = $"'to' must start with one '/', 'https://' or 'http://': '{rawTarget}'";
                return false;
            }

            rest = value;
        }

        if (rest.Contains('\\') || rest.Any(char.IsControl))
        {
            error = $"'to' cannot have a backslash or a control character: '{rawTarget}'";
            return false;
        }

        var wildcards = groups.Where(static g => g.IsWildcard).ToArray();
        var wildcardCursor = 0;
        var list = ImmutableArray.CreateBuilder<TargetPart>();
        var literal = new StringBuilder();
        var pathCheck = new StringBuilder();
        var section = TargetSection.Path;
        var groupNames = groups.Select(static g => ":" + g.Name).ToArray();

        for (var i = 0; i < rest.Length;)
        {
            var c = rest[i];

            if (c == '?' && section == TargetSection.Path)
            {
                FlushLiteral();
                list.Add(new TargetPart("?", null, TargetSection.Query));
                section = TargetSection.Query;
                i++;
                continue;
            }

            if (c == '#' && section != TargetSection.Fragment)
            {
                FlushLiteral();
                list.Add(new TargetPart("#", null, TargetSection.Fragment));
                section = TargetSection.Fragment;
                i++;
                continue;
            }

            if (c == ':' && i + 1 < rest.Length && (IsNameStart(rest[i + 1]) || char.IsAsciiDigit(rest[i + 1])))
            {
                var start = i + 1;
                var end = start + 1;

                if (char.IsAsciiDigit(rest[start]))
                {
                    while (end < rest.Length && char.IsAsciiDigit(rest[end]))
                    {
                        end++;
                    }
                }
                else
                {
                    while (end < rest.Length && IsNameContinue(rest[end]))
                    {
                        end++;
                    }
                }

                var name = rest[start..end];

                if (!groupByName.TryGetValue(name, out var group))
                {
                    var suggestion = groupNames.Length > 0 ? WorkflowValidationException.Suggest(":" + name, groupNames) : "";
                    error = $"'to' references unknown parameter ':{name}' (not in '{rawFrom}'){suggestion}";
                    return false;
                }

                FlushLiteral();
                list.Add(new TargetPart(null, group, section));

                if (section == TargetSection.Path)
                {
                    pathCheck.Append('x');
                }

                i = end;
                continue;
            }

            if (c == '*' && section == TargetSection.Path)
            {
                if (wildcardCursor >= wildcards.Length)
                {
                    error = $"'to' has '*' without a matching '*' in 'from': '{rawTarget}'";
                    return false;
                }

                FlushLiteral();
                list.Add(new TargetPart(null, wildcards[wildcardCursor++], TargetSection.Path));
                pathCheck.Append('x');
                i++;
                continue;
            }

            literal.Append(c);

            if (section == TargetSection.Path)
            {
                pathCheck.Append(c);
            }

            i++;
        }

        FlushLiteral();

        var checkedPath = pathCheck.ToString();

        if (checkedPath.Contains('%') && !RedirectUrl.HasUtf8Escapes(checkedPath))
        {
            error = $"'to' has an escape that is not UTF-8: '{rawTarget}'";
            return false;
        }

        if (RedirectUrl.CheckPath(Uri.UnescapeDataString(checkedPath)) is { } pathError)
        {
            error = $"'to' {pathError}: '{rawTarget}'";
            return false;
        }

        parts = list.ToImmutable();

        var formatted = new StringBuilder(origin.Length + rest.Length + 8);
        formatted.Append(origin);

        foreach (var part in parts)
        {
            if (part.Group is { } group)
            {
                formatted.Append(':').Append(group.Name);
            }
            else
            {
                formatted.Append(part.EncodedLiteral);
            }
        }

        formattedTo = formatted.ToString();
        return true;

        void FlushLiteral()
        {
            if (literal.Length > 0)
            {
                var text = literal.ToString();
                list.Add(new TargetPart(RedirectUrl.EncodeTargetLiteral(text, inPath: section == TargetSection.Path), null, section));
                literal.Clear();
            }
        }
    }

    private static string EncodeFromNodes(ImmutableArray<FromNode> nodes)
    {
        var builder = new StringBuilder();
        Append(nodes, builder);
        return builder.ToString();

        static void Append(ImmutableArray<FromNode> items, StringBuilder sb)
        {
            foreach (var item in items)
            {
                switch (item)
                {
                    case FixedNode fixedNode:
                        foreach (var c in RedirectUrl.EncodePath(Uri.UnescapeDataString(fixedNode.Text)))
                        {
                            if (c is '(' or ')' or '+')
                            {
                                sb.Append('\\');
                            }

                            sb.Append(c);
                        }

                        break;

                    case BlockNode blockNode:
                        sb.Append('{');
                        Append(blockNode.Children, sb);
                        sb.Append('}');

                        if (blockNode.Modifier != '\0')
                        {
                            sb.Append(blockNode.Modifier);
                        }

                        break;

                    case GroupNode groupNode:
                        var info = groupNode.Info;

                        if (info.HasAutoPrefix)
                        {
                            sb.Append('/');
                        }

                        if (info.IsWildcard)
                        {
                            sb.Append('*');
                        }
                        else if (char.IsAsciiDigit(info.Name[0]))
                        {
                            sb.Append('(').Append(groupNode.CustomRegex).Append(')');
                        }
                        else
                        {
                            sb.Append(':').Append(info.Name);

                            if (groupNode.CustomRegex != null)
                            {
                                sb.Append('(').Append(groupNode.CustomRegex).Append(')');
                            }
                        }

                        if (info.Modifier != '\0')
                        {
                            sb.Append(info.Modifier);
                        }

                        break;
                }
            }
        }
    }

    private static bool IsSamePath(ImmutableArray<FromNode> fromNodes, ImmutableArray<TargetPart> targetParts)
    {
        var fromTokens = new List<(bool IsGroup, string Value)>();

        if (!FlattenFrom(fromNodes, fromTokens))
        {
            return false;
        }

        var toTokens = new List<(bool IsGroup, string Value)>();

        foreach (var part in targetParts)
        {
            if (part.Section != TargetSection.Path)
            {
                break;
            }

            if (part.Group is { } group)
            {
                toTokens.Add((true, group.Name));
            }
            else if (part.EncodedLiteral is { Length: > 0 } text)
            {
                AppendLiteral(toTokens, Uri.UnescapeDataString(text));
            }
        }

        if (fromTokens.Count != toTokens.Count)
        {
            return false;
        }

        for (var i = 0; i < fromTokens.Count; i++)
        {
            if (fromTokens[i] != toTokens[i])
            {
                return false;
            }
        }

        return true;

        static bool FlattenFrom(ImmutableArray<FromNode> nodes, List<(bool IsGroup, string Value)> tokens)
        {
            foreach (var node in nodes)
            {
                switch (node)
                {
                    case FixedNode fixedNode:
                        AppendLiteral(tokens, Uri.UnescapeDataString(fixedNode.Text));
                        break;

                    case GroupNode groupNode:
                        if (groupNode.Info.HasAutoPrefix)
                        {
                            AppendLiteral(tokens, "/");
                        }

                        tokens.Add((true, groupNode.Info.Name));
                        break;

                    case BlockNode blockNode:
                        if (blockNode.Modifier != '\0')
                        {
                            return false;
                        }

                        if (!FlattenFrom(blockNode.Children, tokens))
                        {
                            return false;
                        }

                        break;
                }
            }

            return true;
        }

        static void AppendLiteral(List<(bool IsGroup, string Value)> tokens, string text)
        {
            if (tokens.Count > 0 && !tokens[^1].IsGroup)
            {
                tokens[^1] = (false, tokens[^1].Value + text);
            }
            else
            {
                tokens.Add((false, text));
            }
        }
    }

    private static bool HasPatternSyntax(ReadOnlySpan<char> value)
    {
        return value.IndexOfAny([':', '*', '{', '}']) >= 0;
    }

    private static bool HasTargetPlaceholder(ReadOnlySpan<char> value)
    {
        for (var i = 0; i < value.Length - 1; i++)
        {
            if (value[i] == ':' && (IsNameStart(value[i + 1]) || char.IsAsciiDigit(value[i + 1])))
            {
                return true;
            }
        }

        return false;
    }

    private static ReadOnlySpan<char> StripExternalOrigin(string value)
    {
        if (!RedirectUrl.IsExternal(value))
        {
            return value;
        }

        var start = value.IndexOf("//", StringComparison.Ordinal) + 2;
        var end = value.AsSpan(start).IndexOfAny("/?#");
        return end < 0 ? ReadOnlySpan<char>.Empty : value.AsSpan(start + end);
    }

    private static bool IsNameStart(char c) => char.IsAsciiLetter(c) || c is '_' or '$';

    private static bool IsNameContinue(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '$';
}
