using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Douze.Liquid;
using Douze.Workflow.Yaml;
using Fluid;
using Meziantou.Framework.Language;
using Meziantou.Framework.Language.Css;
using Meziantou.Framework.Language.Ini;
using Meziantou.Framework.Language.Regex;
using Meziantou.Framework.Language.Shell;
using Meziantou.Framework.Language.Toml;
using Meziantou.Framework.RobotsTxt;

namespace Douze.Validation;

/// <summary>
/// A diagnostic of a code sample, at a line and column of the sample (1 based); <paramref name="Column"/> is 0 when only the
/// line is known, <paramref name="Line"/> is 0 when the position is not known. <paramref name="IsWarning"/> marks
/// diagnostics that warn without failing a build under <c>errors: fail</c> (such as unknown CSS at-rules or
/// pseudo-classes, unclosed shell here-documents, or unknown <c>robots.txt</c> directives).
/// </summary>
internal sealed record CodeError(int Line, int Column, string Message, bool IsWarning = false)
{
    public override string ToString() => Line == 0 ? Message : Column == 0 ? $"line {Line}: {Message}" : $"line {Line}, column {Column}: {Message}";
}

/// <summary>
/// The validators of the <c>check-code</c> step: in-process parsers that tell whether a code sample is well formed, by
/// language. Each returns the errors and warnings of a sample, none when it is valid.
/// </summary>
internal static partial class CodeValidators
{
    public const string Yaml = "yaml";
    public const string Json = "json";
    public const string Jsonc = "jsonc";
    public const string Jsonl = "jsonl";
    public const string Xml = "xml";
    public const string Liquid = "liquid";
    public const string Sh = "sh";
    public const string Bash = "bash";
    public const string Zsh = "zsh";
    public const string PowerShell = "powershell";
    public const string Cmd = "cmd";
    public const string Toml = "toml";
    public const string Ini = "ini";
    public const string GitConfig = "gitconfig";
    public const string Css = "css";
    public const string Regex = "regex";
    public const string RegexJs = "regex-js";
    public const string RegexPcre = "regex-pcre";
    public const string Robots = "robots";

    /// <summary>
    /// The validators, in the order of the documentation.
    /// </summary>
    public static readonly ImmutableArray<string> Names =
    [
        Yaml, Json, Jsonc, Jsonl, Xml, Liquid,
        Sh, Bash, Zsh, PowerShell, Cmd,
        Toml, Ini, GitConfig, Css,
        Regex, RegexJs, RegexPcre, Robots,
    ];

    /// <summary>
    /// The fence languages and file extensions that a validator checks without an <c>aliases</c> option.
    /// </summary>
    public static readonly FrozenDictionary<string, string> BuiltInAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["yaml"] = Yaml,
        ["yml"] = Yaml,
        ["json"] = Json,
        ["webmanifest"] = Json,
        ["jsonc"] = Jsonc,
        ["jsonl"] = Jsonl,
        ["ndjson"] = Jsonl,
        ["xml"] = Xml,
        ["svg"] = Xml,
        ["xsl"] = Xml,
        ["xslt"] = Xml,
        ["rss"] = Xml,
        ["atom"] = Xml,
        ["liquid"] = Liquid,
        ["sh"] = Sh,
        ["dash"] = Sh,
        ["bash"] = Bash,
        ["shell"] = Bash,
        ["shellscript"] = Bash,
        ["zsh"] = Zsh,
        ["powershell"] = PowerShell,
        ["pwsh"] = PowerShell,
        ["ps1"] = PowerShell,
        ["psm1"] = PowerShell,
        ["psd1"] = PowerShell,
        ["cmd"] = Cmd,
        ["bat"] = Cmd,
        ["batch"] = Cmd,
        ["toml"] = Toml,
        ["ini"] = Ini,
        ["editorconfig"] = Ini,
        ["gitconfig"] = GitConfig,
        ["gitmodules"] = GitConfig,
        ["css"] = Css,
        ["regex"] = Regex,
        ["regexp"] = Regex,
        ["regex-js"] = RegexJs,
        ["regex-pcre"] = RegexPcre,
        ["robots"] = Robots,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonDocumentOptions JsonStrictOptions = new()
    {
        CommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        AllowDuplicateProperties = false,
    };

    private static readonly JsonDocumentOptions JsoncOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        AllowDuplicateProperties = false,
    };

    private static readonly XmlReaderSettings XmlFragmentSettings = new()
    {
        ConformanceLevel = ConformanceLevel.Fragment,
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
    };

    private static readonly XmlReaderSettings XmlDocumentSettings = new()
    {
        ConformanceLevel = ConformanceLevel.Document,
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
    };

    /// <summary>
    /// Every document of a YAML stream, and the keys of its mappings: a key defined twice in a mapping is an error.
    /// </summary>
    public static IReadOnlyList<CodeError> CheckYaml(string code) => CheckYaml(code, out _);

    /// <param name="code">The YAML text.</param>
    /// <param name="documents">The parsed documents, when there is no syntax error.</param>
    public static IReadOnlyList<CodeError> CheckYaml(string code, out IReadOnlyList<YamlElement>? documents)
    {
        try
        {
            documents = YamlElement.ParseAll(code);
        }
        catch (YamlSyntaxException e)
        {
            documents = null;
            return [new CodeError(e.Line, e.Column, e.Reason)];
        }

        List<CodeError>? errors = null;

        for (var i = 0; i < documents.Count; i++)
        {
            AddDuplicateKeys(documents[i], ref errors);
        }

        return errors is { Count: > 0 } ? errors : [];
    }

    private static void AddDuplicateKeys(YamlElement? node, ref List<CodeError>? errors)
    {
        switch (node)
        {
            case YamlMapping mapping:
                HashSet<string>? keys = mapping.Count > 1 ? new HashSet<string>(mapping.Count, StringComparer.Ordinal) : null;

                foreach (var (key, value) in mapping)
                {
                    // '<<' merges a mapping: it is not a key of the data.
                    if (keys != null && key is YamlValue { Value: var text } && text != "<<" && !keys.Add(text))
                    {
                        (errors ??= []).Add(new CodeError(key.Line, key.Column, $"duplicate key '{text}'"));
                    }

                    AddDuplicateKeys(key, ref errors);
                    AddDuplicateKeys(value, ref errors);
                }

                break;

            case YamlSequence sequence:
                foreach (var item in sequence)
                {
                    AddDuplicateKeys(item, ref errors);
                }

                break;
        }
    }

    /// <summary>
    /// A JSON value; with <paramref name="comments"/> (<c>jsonc</c>), comments and trailing commas are allowed. A
    /// property defined twice in an object is an error.
    /// </summary>
    public static IReadOnlyList<CodeError> CheckJson(string code, bool comments)
    {
        try
        {
            using var _ = JsonDocument.Parse(code, comments ? JsoncOptions : JsonStrictOptions);

            return [];
        }
        catch (JsonException e)
        {
            var message = JsonPosition().Replace(e.Message, "").Trim();
            return e.LineNumber is { } line
                ? [new CodeError((int)line + 1, (int)(e.BytePositionInLine ?? 0) + 1, message)]
                : [new CodeError(0, 0, message)];
        }
    }

    /// <summary>
    /// JSON Lines: a JSON value on every line that is not blank, such as the messages of a protocol.
    /// </summary>
    public static IReadOnlyList<CodeError> CheckJsonLines(string code)
    {
        List<CodeError>? errors = null;
        var lines = code.Split('\n');

        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].AsSpan().Trim().Length > 0)
            {
                var lineErrors = CheckJson(lines[i], comments: false);

                if (lineErrors.Count > 0)
                {
                    errors ??= [];

                    for (var j = 0; j < lineErrors.Count; j++)
                    {
                        var x = lineErrors[j];
                        errors.Add(x with { Line = i + 1, Column = x.Line > 0 ? x.Column : 0 });
                    }
                }
            }
        }

        return errors is { Count: > 0 } ? errors : [];
    }

    /// <summary>
    /// Well-formed XML: a document, or with <paramref name="fragment"/> any sequence of elements and text (a sample
    /// of several elements). A DTD is ignored and nothing is fetched.
    /// </summary>
    public static IReadOnlyList<CodeError> CheckXml(string code, bool fragment)
    {
        try
        {
            using var reader = XmlReader.Create(new StringReader(code), fragment ? XmlFragmentSettings : XmlDocumentSettings);

            while (reader.Read())
            {
            }

            return [];
        }
        catch (XmlException e)
        {
            var message = XmlPosition().Replace(e.Message, "").Trim();
            return [new CodeError(e.LineNumber, e.LinePosition, message)];
        }
    }

    /// <summary>
    /// A Liquid template, parsed with <paramref name="parser"/>: the build's, with Douze's tags and the site's
    /// shortcodes.
    /// </summary>
    public static IReadOnlyList<CodeError> CheckLiquid(string code, FluidParser parser)
    {
        try
        {
            parser.Parse(code);
            return [];
        }
        catch (ParseException e)
        {
            var reason = TemplateLoader.Reason(e);
            return e.Position is { } position ? [new CodeError(position.Line, position.Column, reason)] : [new CodeError(0, 0, reason)];
        }
    }

    /// <summary>
    /// A shell script in <paramref name="dialect"/> (<c>sh</c>, <c>bash</c>, <c>zsh</c>, <c>powershell</c> for
    /// PowerShell 7+, or <c>cmd</c>).
    /// </summary>
    public static IReadOnlyList<CodeError> CheckShell(string code, ShellDialect dialect) =>
        FromDiagnostics(ShellSyntaxTree.ParseText(code, dialect).GetDiagnostics());

    /// <summary>
    /// A TOML 1.1 document (syntax and duplicate keys/tables).
    /// </summary>
    public static IReadOnlyList<CodeError> CheckToml(string code) =>
        FromDiagnostics(TomlSyntaxTree.ParseText(code).GetDiagnostics());

    /// <summary>
    /// An INI file; with <paramref name="git"/> (<c>gitconfig</c>), Git configuration syntax (bare boolean keys,
    /// line continuations, and Git escape sequences).
    /// </summary>
    public static IReadOnlyList<CodeError> CheckIni(string code, bool git = false) =>
        FromDiagnostics(IniSyntaxTree.ParseText(code, git ? IniParseOptions.Git : IniParseOptions.Default).GetDiagnostics());

    /// <summary>
    /// A CSS stylesheet (CSS Syntax Level 3, Nesting, and Selectors Level 4). Syntax errors fail; extensible-CSS
    /// diagnostics (unknown at-rules, unknown pseudo-classes/elements, misplaced <c>@import</c>) are warnings.
    /// </summary>
    public static IReadOnlyList<CodeError> CheckCss(string code) =>
        FromDiagnostics(CssSyntaxTree.ParseText(code).GetDiagnostics());

    /// <summary>
    /// A regular expression pattern in <paramref name="dialect"/> (<c>regex</c> for .NET, <c>regex-js</c> for
    /// JavaScript, <c>regex-pcre</c> for PCRE/Perl).
    /// </summary>
    public static IReadOnlyList<CodeError> CheckRegex(string code, RegexDialect dialect) =>
        FromDiagnostics(RegexSyntaxTree.ParseText(code, dialect).GetDiagnostics());

    /// <summary>
    /// A <c>robots.txt</c> file: malformed lines and invalid <c>Crawl-delay</c> values are errors; unknown directives
    /// are warnings so non-standard directives (e.g. <c>Host</c>, <c>Content-Signal</c>) warn without failing.
    /// </summary>
    public static IReadOnlyList<CodeError> CheckRobots(string code)
    {
        var parseErrors = RobotsFile.Parse(code).ParseErrors;

        if (parseErrors.Count == 0)
        {
            return [];
        }

        var errors = new CodeError[parseErrors.Count];

        for (var i = 0; i < parseErrors.Count; i++)
        {
            var e = parseErrors[i];
            errors[i] = e.Kind switch
            {
                RobotsParseErrorKind.MalformedLine => new CodeError(e.LineNumber, 0, $"malformed robots.txt line '{e.Line}'"),
                RobotsParseErrorKind.InvalidCrawlDelay => new CodeError(e.LineNumber, 0, $"invalid Crawl-delay value '{e.Line}'"),
                RobotsParseErrorKind.UnknownDirective => new CodeError(e.LineNumber, 0, $"unknown robots.txt directive '{e.Line}'", IsWarning: true),
                _ => new CodeError(e.LineNumber, 0, e.ToString()),
            };
        }

        return errors;
    }

    private static IReadOnlyList<CodeError> FromDiagnostics(ImmutableArray<Diagnostic> diagnostics)
    {
        if (diagnostics.IsEmpty)
        {
            return [];
        }

        List<CodeError>? results = null;

        for (var i = 0; i < diagnostics.Length; i++)
        {
            var d = diagnostics[i];

            if (d.Severity is not (DiagnosticSeverity.Error or DiagnosticSeverity.Warning))
            {
                continue;
            }

            var start = d.Location.GetLineSpan().Start;
            (results ??= new List<CodeError>(diagnostics.Length)).Add(
                new CodeError(start.Line + 1, start.Character + 1, d.Message, IsWarning: d.Severity == DiagnosticSeverity.Warning));
        }

        return results is { Count: > 0 } ? results : [];
    }

    // " LineNumber: 0 | BytePositionInLine: 5." at the end of System.Text.Json's messages.
    [GeneratedRegex(@"\s*(Path: \S*\s*\|\s*)?LineNumber: \d+ \| BytePositionInLine: \d+\.?")]
    private static partial Regex JsonPosition();

    // " Line 4, position 3." at the end of XmlReader's messages.
    [GeneratedRegex(@"\s*Line \d+, position \d+\.?$")]
    private static partial Regex XmlPosition();
}
