using System.Text;
using System.Text.RegularExpressions;
using Douze.FileSystems;

namespace Douze.Workflow;

/// <summary>
/// A glob pattern over virtual paths.
/// <c>*</c> matches anything except <c>/</c>; <c>**</c> matches anything including <c>/</c>; <c>?</c> matches one
/// character except <c>/</c>; <c>{a,b}</c> alternatives (nested allowed); <c>[abc]</c>, <c>[a-z]</c>, <c>[!abc]</c>
/// character classes; <c>\</c> escapes the next character; a leading <c>/</c> is ignored; a leading <c>!</c> negates.
/// Matching is case sensitive and ordinal.
/// </summary>
internal sealed class Glob
{
    private readonly Regex? _regex;

    // What every matching path (without its leading '/') starts and ends with: most paths are rejected without the
    // regular expression, which is interpreted under native AOT. 'prefix/**' matches the folder itself too, without
    // its slash.
    private readonly string _literalPrefix;
    private readonly string _literalSuffix;

    // Fast paths avoiding interpreted Regex in NativeAOT:
    private readonly bool _matchAll;
    private readonly string? _literalBody;       // no wildcards at all
    private readonly string? _folderPrefix;      // "prefix/**" -> matches "prefix" or "prefix/..."
    private readonly string _endingsDirPrefix;   // "" for "**/*..." or "prefix/" for "prefix/**/*..."
    private readonly string[]? _endings;
    private readonly string? _simplePattern;     // pattern with only *, **, ?, literals (no [, {, \)

    private Glob(string pattern, bool negated, Regex? regex, string fixedPrefix, string body)
    {
        Pattern = pattern;
        Negated = negated;
        FixedPrefix = fixedPrefix;
        _literalPrefix = fixedPrefix[1..].TrimEnd('/');
        _literalSuffix = GetLiteralSuffix(body);
        LiteralPath = body.AsSpan().IndexOfAny("*?[{\\") < 0 ? "/" + body : null;

        if (body == "**")
        {
            _matchAll = true;
            _endingsDirPrefix = "";
        }
        else if (LiteralPath != null)
        {
            _literalBody = body;
            _endingsDirPrefix = "";
        }
        else if (TryGetFolderPrefix(body, out var folderPrefix))
        {
            _folderPrefix = folderPrefix;
            _endingsDirPrefix = "";
        }
        else if (TryGetEndings(body, out var endingsDirPrefix, out var endings))
        {
            _endingsDirPrefix = endingsDirPrefix;
            _endings = endings;
        }
        else if (body.AsSpan().IndexOfAny("[{\\") < 0 && !body.Contains("**/**", StringComparison.Ordinal))
        {
            _simplePattern = body;
            _endingsDirPrefix = "";
        }
        else
        {
            _regex = regex;
            _endingsDirPrefix = "";
        }
    }

    public bool Negated { get; }

    /// <summary>
    /// The pattern as written, including any <c>!</c>.
    /// </summary>
    public string Pattern { get; }

    /// <summary>
    /// The literal directory prefix of the pattern, starting and ending with <c>/</c>.
    /// </summary>
    internal string FixedPrefix { get; }

    /// <summary>
    /// Whether the pattern has no wildcard: it matches one path, <see cref="LiteralPath"/>.
    /// </summary>
    internal bool IsLiteral => LiteralPath != null;

    /// <summary>
    /// The path a pattern without wildcard matches, with its leading <c>/</c>; null for the other patterns.
    /// </summary>
    internal string? LiteralPath { get; }

    /// <exception cref="GlobFormatException">The pattern is invalid.</exception>
    public static Glob Parse(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);

        var body = pattern;
        var offset = 0;
        var negated = false;

        if (body.StartsWith('!'))
        {
            negated = true;
            body = body[1..];
            offset++;
        }

        if (body.StartsWith('/'))
        {
            body = body[1..];
            offset++;
        }

        if (body.Length == 0)
        {
            throw new GlobFormatException("empty pattern", offset);
        }

        var regex = new StringBuilder("^");
        new Translator(body, offset, regex).Translate();
        regex.Append('$');

        var compiled = body == "**"
            || body.AsSpan().IndexOfAny("*?[{\\") < 0
            || TryGetFolderPrefix(body, out _)
            || TryGetEndings(body, out _, out _)
            || (body.AsSpan().IndexOfAny("[{\\") < 0 && !body.Contains("**/**", StringComparison.Ordinal))
            ? null
            : new Regex(regex.ToString(), RegexOptions.CultureInvariant | RegexOptions.Singleline);

        return new Glob(pattern, negated, compiled, GetFixedPrefix(body), body);
    }

    /// <summary>
    /// Whether <paramref name="path"/> matches the pattern. The leading <c>/</c> of the path is ignored.
    /// <see cref="Negated"/> is not applied here: it is interpreted by <see cref="GlobSet"/>.
    /// </summary>
    public bool IsMatch(FPath path)
    {
        var value = path.FullName;
        var span = value.StartsWith('/') ? value.AsSpan(1) : value.AsSpan();

        if (_matchAll)
        {
            return true;
        }

        if (_literalBody != null)
        {
            return span.SequenceEqual(_literalBody);
        }

        if (_folderPrefix != null)
        {
            return span.StartsWith(_folderPrefix, StringComparison.Ordinal)
                && (span.Length == _folderPrefix.Length || span[_folderPrefix.Length] == '/');
        }

        if (_endings != null)
        {
            if (_endingsDirPrefix.Length > 0)
            {
                if (!span.StartsWith(_endingsDirPrefix, StringComparison.Ordinal))
                {
                    return false;
                }

                span = span[_endingsDirPrefix.Length..];
            }

            foreach (var ending in _endings)
            {
                if (span.EndsWith(ending, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        if (!span.StartsWith(_literalPrefix, StringComparison.Ordinal)
            || !span.EndsWith(_literalSuffix, StringComparison.Ordinal))
        {
            return false;
        }

        if (_simplePattern != null)
        {
            return MatchSimple(_simplePattern.AsSpan(), span);
        }

        return _regex!.IsMatch(span);
    }

    public override string ToString() => Pattern;

    private static bool TryGetFolderPrefix(string body, out string folderPrefix)
    {
        if (body.Length > 3 && body.EndsWith("/**", StringComparison.Ordinal))
        {
            var prefix = body[..^3];

            if (prefix.AsSpan().IndexOfAny("*?[{\\") < 0)
            {
                folderPrefix = prefix;
                return true;
            }
        }

        folderPrefix = "";
        return false;
    }

    private static bool MatchSimple(ReadOnlySpan<char> pattern, ReadOnlySpan<char> text)
    {
        var pi = 0;
        var ti = 0;

        while (pi < pattern.Length)
        {
            var c = pattern[pi];

            if (c == '*')
            {
                var isDouble = pi + 1 < pattern.Length && pattern[pi + 1] == '*';

                if (!isDouble)
                {
                    pi++;

                    var slash = text[ti..].IndexOf('/');
                    var maxEnd = slash < 0 ? text.Length : ti + slash;

                    if (pi == pattern.Length)
                    {
                        return maxEnd == text.Length;
                    }

                    // Single '*' matches [^/]*
                    for (var k = ti; k <= maxEnd; k++)
                    {
                        if (MatchSimple(pattern[pi..], text[k..]))
                        {
                            return true;
                        }
                    }

                    return false;
                }

                var atSegmentStart = pi == 0 || pattern[pi - 1] == '/';
                var end = pi + 2;
                var atSegmentEnd = end == pattern.Length || pattern[end] == '/';

                if (atSegmentStart && atSegmentEnd)
                {
                    if (end == pattern.Length)
                    {
                        // Leading "**" (trailing "/**" was handled at '/')
                        return true;
                    }

                    // "**/" matches zero or more directory segments
                    var next = pattern[(end + 1)..];

                    if (MatchSimple(next, text[ti..]))
                    {
                        return true;
                    }

                    var search = ti;

                    while (search < text.Length)
                    {
                        var slash = text[search..].IndexOf('/');

                        if (slash < 0)
                        {
                            break;
                        }

                        search += slash + 1;

                        if (MatchSimple(next, text[search..]))
                        {
                            return true;
                        }
                    }

                    return false;
                }

                // "**" inside a segment matches ".*"
                var rest = pattern[end..];

                if (rest.IsEmpty)
                {
                    return true;
                }

                for (var k = ti; k <= text.Length; k++)
                {
                    if (MatchSimple(rest, text[k..]))
                    {
                        return true;
                    }
                }

                return false;
            }

            if (c == '?')
            {
                if (ti >= text.Length || text[ti] == '/')
                {
                    return false;
                }

                pi++;
                ti++;
                continue;
            }

            // "prefix/**" matches "prefix" itself as well as anything beneath "prefix/".
            if (c == '/' && pi + 3 == pattern.Length && pattern[pi + 1] == '*' && pattern[pi + 2] == '*')
            {
                return ti == text.Length || text[ti] == '/';
            }

            if (ti >= text.Length || text[ti] != c)
            {
                return false;
            }

            pi++;
            ti++;
        }

        return ti == text.Length;
    }

    private static string GetFixedPrefix(string body)
    {
        var wildcard = body.AsSpan().IndexOfAny("*?[{\\");
        var literal = wildcard < 0 ? body : body[..wildcard];
        var slash = literal.LastIndexOf('/');

        return slash < 0 ? "/" : "/" + literal[..(slash + 1)];
    }

    /// <summary>
    /// The literal end of the pattern, after its last wildcard, class or alternative (<c>.md</c> for
    /// <c>**/*.md</c>); empty when the pattern escapes a character, or ends with a wildcard.
    /// </summary>
    private static string GetLiteralSuffix(string body)
    {
        if (body.Contains('\\'))
        {
            return "";
        }

        var special = body.AsSpan().LastIndexOfAny("*?]}");
        var suffix = body[(special + 1)..];

        // The slash of '**/' is optional: '**/index.md' matches 'index.md'.
        return special >= 1 && body[special - 1] == '*' && body[special] == '*' && suffix.StartsWith('/') ? suffix[1..] : suffix;
    }

    /// <summary>
    /// The ends a path must have to match <c>[prefix/]**/*</c> followed by a literal without <c>/</c>, or by literals
    /// around one group of literal alternatives (<c>docs/**/*.&#123;md,html&#125;</c>): any path under <c>prefix/</c>
    /// ending with one of them matches, since <c>**/*</c> matches any path beneath it.
    /// </summary>
    private static bool TryGetEndings(string body, out string dirPrefix, out string[] endings)
    {
        string rest;

        if (body.StartsWith("**/*", StringComparison.Ordinal))
        {
            dirPrefix = "";
            rest = body[4..];
        }
        else
        {
            var marker = body.IndexOf("/**/*", StringComparison.Ordinal);

            if (marker <= 0 || body.AsSpan(0, marker).IndexOfAny("*?[{\\") >= 0)
            {
                dirPrefix = "";
                endings = [];
                return false;
            }

            dirPrefix = body[..(marker + 1)]; // includes trailing '/'
            rest = body[(marker + 5)..];
        }

        if (rest.AsSpan().IndexOfAny("*?[]\\/") >= 0)
        {
            dirPrefix = "";
            endings = [];
            return false;
        }

        var open = rest.IndexOf('{');

        if (open < 0)
        {
            if (rest.Contains('}') || rest.Contains(','))
            {
                dirPrefix = "";
                endings = [];
                return false;
            }

            endings = [rest];
            return true;
        }

        var close = rest.IndexOf('}');

        if (close < open || rest.IndexOf('{', open + 1) >= 0 || rest.IndexOf('}', close + 1) >= 0)
        {
            dirPrefix = "";
            endings = [];
            return false;
        }

        var (head, tail) = (rest[..open], rest[(close + 1)..]);

        if (head.Contains(',') || tail.Contains(','))
        {
            dirPrefix = "";
            endings = [];
            return false;
        }

        endings = [.. rest[(open + 1)..close].Split(',').Select(x => head + x + tail)];
        return true;
    }

    private ref struct Translator
    {
        private readonly string _pattern;
        private readonly int _offset;
        private readonly StringBuilder _regex;
        private int _position;
        private int _braceDepth;

        public Translator(string pattern, int offset, StringBuilder regex)
        {
            _pattern = pattern;
            _offset = offset;
            _regex = regex;
        }

        public void Translate()
        {
            while (_position < _pattern.Length)
            {
                var c = _pattern[_position];

                switch (c)
                {
                    case '*':
                        TranslateStar();
                        break;

                    case '?':
                        _regex.Append("[^/]");
                        _position++;
                        break;

                    case '[':
                        TranslateClass();
                        break;

                    case '{':
                        _braceDepth++;
                        _regex.Append("(?:");
                        _position++;
                        break;

                    case '}' when _braceDepth > 0:
                        _braceDepth--;
                        _regex.Append(')');
                        _position++;
                        break;

                    case ',' when _braceDepth > 0:
                        _regex.Append('|');
                        _position++;
                        break;

                    case '}':
                        throw new GlobFormatException("unmatched '}'", _offset + _position);

                    case '\\':
                        if (_position + 1 >= _pattern.Length)
                        {
                            throw new GlobFormatException("trailing escape character", _offset + _position);
                        }

                        _regex.Append(Regex.Escape(_pattern[_position + 1].ToString()));
                        _position += 2;
                        break;

                    default:
                        _regex.Append(Regex.Escape(c.ToString()));
                        _position++;
                        break;
                }
            }

            if (_braceDepth > 0)
            {
                throw new GlobFormatException("unterminated alternative", _offset + _pattern.Length);
            }
        }

        private void TranslateStar()
        {
            var isDouble = _position + 1 < _pattern.Length && _pattern[_position + 1] == '*';

            if (!isDouble)
            {
                _regex.Append("[^/]*");
                _position++;
                return;
            }

            var atSegmentStart = _position == 0 || _pattern[_position - 1] == '/';
            var end = _position + 2;
            var atSegmentEnd = end == _pattern.Length || _pattern[end] == '/';

            if (atSegmentStart && atSegmentEnd)
            {
                if (end == _pattern.Length)
                {
                    if (_position == 0)
                    {
                        // "**": anything
                        _regex.Append(".*");
                    }
                    else
                    {
                        // "prefix/**": the folder itself and anything below it
                        _regex.Length--; // removes the escaped '/'
                        _regex.Append("(?:/.*)?");
                    }

                    _position = end;
                }
                else
                {
                    // "**/" at the start or in the middle: zero or more directories
                    _regex.Append("(?:.*/)?");
                    _position = end + 1;
                }

                return;
            }

            // "**" inside a segment behaves like "*" across separators
            _regex.Append(".*");
            _position = end;
        }

        private void TranslateClass()
        {
            var start = _position;
            _position++;

            var negated = false;

            if (_position < _pattern.Length && (_pattern[_position] == '!' || _pattern[_position] == '^'))
            {
                negated = true;
                _position++;
            }

            var content = new StringBuilder();
            var first = true;

            while (_position < _pattern.Length && (_pattern[_position] != ']' || first))
            {
                var c = _pattern[_position];

                if (c == '\\' && _position + 1 < _pattern.Length)
                {
                    _position++;
                    c = _pattern[_position];
                }

                // '-' between two characters is a range, anything else is literal
                if (c == '-' && !first && _position + 1 < _pattern.Length && _pattern[_position + 1] != ']')
                {
                    content.Append('-');
                }
                else
                {
                    content.Append(c is '\\' or ']' or '[' or '^' or '-' ? "\\" + c : c.ToString());
                }

                first = false;
                _position++;
            }

            if (_position >= _pattern.Length)
            {
                throw new GlobFormatException("unterminated character class", _offset + start);
            }

            _position++; // ']'

            _regex.Append(negated ? "[^/" : "[").Append(content).Append(']');
        }
    }
}

/// <summary>
/// An invalid glob pattern. <see cref="Position"/> is the offending character, in the pattern as written.
/// </summary>
internal sealed class GlobFormatException : FormatException
{
    public GlobFormatException(string message, int position) : base(message)
    {
        Position = position;
    }

    public int Position { get; }
}
