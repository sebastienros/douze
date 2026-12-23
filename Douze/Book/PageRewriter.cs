using System.Buffers;
using System.Collections.Frozen;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Douze.FileSystems;
using Douze.Markdown;
using Douze.Workflow.Steps;

namespace Douze.Book;

/// <summary>
/// Rewrites the HTML of a page for a book, in one forward pass over its tags: the combined page (HTML) or a document of
/// an EPUB (XHTML).
/// </summary>
/// <remarks>
/// <para>Both formats: elements are balanced (a tag left open on a page does not swallow the next pages), buttons,
/// comments, event handlers and the elements of the skipped classes are removed, players and frames become links,
/// <c>details</c> are open, urls are resolved from the site's root since the content moves to another path, and links to
/// the site are left to the assembly (<see cref="SlotKind.Link"/>).</para>
/// <para>HTML: every id, and every reference to one, gets the prefix of the page; headings are lowered to the depth of
/// the page in the sidebar.</para>
/// <para>XHTML: well-formed markup (void elements closed, attributes quoted, entities decoded, namespaces of SVG and
/// MathML), without scripts, form controls, obsolete presentational markup, or images an EPUB cannot hold.</para>
/// </remarks>
internal sealed partial class PageRewriter
{
    /// <summary>
    /// Part of the keys of the cached pages: change it when the output changes.
    /// </summary>
    public const string Version = "2";

    private static readonly FrozenDictionary<string, string> Names = Set(
        "a", "abbr", "article", "aside", "b", "blockquote", "br", "button", "caption", "circle", "code", "col", "colgroup", "dd", "del", "details",
        "div", "dl", "dt", "em", "figcaption", "figure", "g", "h1", "h2", "h3", "h4", "h5", "h6", "hr", "i", "img", "input",
        "ins", "kbd", "li", "mark", "math", "ol", "p", "path", "picture", "pre", "rect", "s", "samp", "section", "small", "source", "span",
        "strong", "sub", "summary", "sup", "svg", "table", "tbody", "td", "text", "tfoot", "th", "thead", "tr", "u", "ul", "use", "var").ToFrozenDictionary(x => x, StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> KnownNames = Names.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string> Void = Set("area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr");

    // Start tags that end an open paragraph.
    private static readonly FrozenSet<string> ClosesParagraph = Set(
        "address", "article", "aside", "blockquote", "center", "details", "dir", "div", "dl", "dd", "dt", "fieldset", "figcaption", "figure",
        "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6", "header", "hgroup", "hr", "li", "main", "menu", "nav", "ol", "p", "pre",
        "search", "section", "summary", "table", "ul");

    // Elements that an end tag, or an implied one, does not look beyond.
    private static readonly FrozenSet<string> Scopes = Set("table", "td", "th", "caption", "svg", "math", "foreignObject");

    private static readonly FrozenSet<string> Removed = Set("button", "head", "template", "noscript", "canvas", "object", "embed", "applet");

    private static readonly FrozenSet<string> RemovedFromXhtml = Set("script", "style", "select", "textarea", "datalist", "dialog", "link", "meta", "base", "track");

    private static readonly FrozenSet<string> UnwrappedInXhtml = Set("form", "fieldset", "picture", "legend", "label", "output", "slot");

    private static readonly FrozenDictionary<string, string> Replaced = new Dictionary<string, string>
    {
        ["center"] = "div",
        ["font"] = "span",
        ["tt"] = "code",
        ["strike"] = "s",
        ["big"] = "span",
        ["acronym"] = "abbr",
        ["nobr"] = "span",
        ["dir"] = "ul",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static FrozenSet<string> Set(params string[] names) => names.ToFrozenSet(StringComparer.Ordinal);

    // Name: as the end tag names it. Emitted: the name written, null when the tags are not. Before: what the page had
    // before an element that is removed, restored when it ends.
    private readonly record struct Element(string Name, string? Emitted, bool Foreign, State? Before = null);

    private sealed record State(int Output, int Slots, int Ids, bool HasTitle, bool HasSvg, bool HasMath);

    private readonly record struct SourceAttribute(int NameStart, int NameEnd, int ValueStart, int ValueEnd);

    private readonly string _html;
    private readonly FPath _path;
    private readonly bool _xhtml;
    private readonly string _prefix;
    private readonly int _shift;
    private readonly IReadOnlySet<string> _skipClasses;
    private readonly StringBuilder _output;
    private readonly List<Element> _open = [];
    private readonly List<SourceAttribute> _attributes = [];
    private readonly List<Slot> _slots = [];
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private readonly List<string> _idList = [];
    private HashSet<string>? _allIds;
    private bool _inImage;
    private bool _hasTitle, _hasSvg, _hasMath;

    private PageRewriter(string html, FPath path, bool xhtml, string prefix, int shift, IReadOnlySet<string> skipClasses)
    {
        (_html, _path, _xhtml, _prefix, _shift, _skipClasses) = (html, path, xhtml, prefix, shift, skipClasses);
        _output = new StringBuilder(html.Length + html.Length / 8);
    }

    /// <param name="html">The content of the page.</param>
    /// <param name="path">The output path of the page, which its relative urls are resolved from.</param>
    /// <param name="xhtml">Whether to write XHTML for an EPUB, or HTML for the combined page.</param>
    /// <param name="prefix">The prefix of the ids.</param>
    /// <param name="shift">How many levels the headings are lowered.</param>
    /// <param name="skipClasses">The classes whose elements are removed.</param>
    public static BookPage Rewrite(string html, FPath path, bool xhtml, string prefix, int shift, IReadOnlySet<string> skipClasses)
    {
        return new PageRewriter(html, path, xhtml, prefix, shift, skipClasses).Run();
    }

    private BookPage Run()
    {
        var i = 0;

        while (i < _html.Length)
        {
            var next = _html.IndexOf('<', i);

            if (next < 0)
            {
                Text(_html.AsSpan(i));
                break;
            }

            Text(_html.AsSpan(i, next - i));
            i = Markup(next);
        }

        CloseTo(0);
        return Finish();
    }

    /// <summary>
    /// Encodes the output, the offsets of the slots becoming offsets of bytes.
    /// </summary>
    private BookPage Finish()
    {
        var text = _output.ToString();
        var body = new byte[Encoding.UTF8.GetByteCount(text)];
        var slots = new Slot[_slots.Count];
        var (chars, bytes) = (0, 0);

        for (var i = 0; i < slots.Length; i++)
        {
            bytes += Encoding.UTF8.GetBytes(text.AsSpan(chars, _slots[i].Offset - chars), body.AsSpan(bytes));
            chars = _slots[i].Offset;
            slots[i] = _slots[i] with { Offset = bytes };
        }

        Encoding.UTF8.GetBytes(text.AsSpan(chars), body.AsSpan(bytes));
        return new BookPage(body, slots, _ids, _hasTitle, _hasSvg, _hasMath);
    }

    /// <summary>
    /// Rewrites the markup at <paramref name="i"/>, a <c>&lt;</c>, and returns the offset after it.
    /// </summary>
    private int Markup(int i)
    {
        if (string.CompareOrdinal(_html, i, "<!--", 0, 4) == 0)
        {
            var end = _html.IndexOf("-->", i + 4, StringComparison.Ordinal);
            return end < 0 ? _html.Length : end + 3;
        }

        if (string.CompareOrdinal(_html, i, "<![CDATA[", 0, 9) == 0)
        {
            var end = _html.IndexOf("]]>", i, StringComparison.Ordinal);
            var content = _html.AsSpan(i + 9, (end < 0 ? _html.Length : end) - i - 9);

            if (_xhtml)
            {
                Escape(content, attribute: false);
            }
            else
            {
                _output.Append("<![CDATA[").Append(content).Append("]]>");
            }

            return end < 0 ? _html.Length : end + 3;
        }

        if (i + 1 < _html.Length && _html[i + 1] is '!' or '?')
        {
            var end = _html.IndexOf('>', i);
            return end < 0 ? _html.Length : end + 1;
        }

        if (i + 2 < _html.Length && _html[i + 1] == '/' && char.IsAsciiLetter(_html[i + 2]))
        {
            var nameEnd = NameEnd(i + 2);
            EndTag(Name(_html.AsSpan(i + 2, nameEnd - i - 2)));
            var end = _html.IndexOf('>', nameEnd);
            return end < 0 ? _html.Length : end + 1;
        }

        if (i + 1 < _html.Length && char.IsAsciiLetter(_html[i + 1]))
        {
            return StartTag(i);
        }

        _output.Append("&lt;");
        return i + 1;
    }

    private bool Foreign => _open.Count > 0 && _open[^1].Foreign;

    private int NameEnd(int i)
    {
        while (i < _html.Length && !char.IsWhiteSpace(_html[i]) && _html[i] is not ('>' or '/'))
        {
            i++;
        }

        return i;
    }

    // The names of SVG are case sensitive in XHTML; those of HTML are not.
    private string Name(ReadOnlySpan<char> name)
    {
        if (KnownNames.TryGetValue(name, out var known))
        {
            return known;
        }

        return Foreign ? name.ToString() : name.ToString().ToLowerInvariant();
    }

    private int StartTag(int start)
    {
        var nameEnd = NameEnd(start + 1);
        var name = Name(_html.AsSpan(start + 1, nameEnd - start - 1));
        var i = ReadAttributes(nameEnd, out var selfClosing);
        var foreign = Foreign;
        var isVoid = !foreign && Void.Contains(name);

        var removed = !foreign && (Removed.Contains(name) || _xhtml && RemovedFromXhtml.Contains(name)) || HasSkippedClass();

        if (removed)
        {
            if (!foreign)
            {
                ImpliedEndTags(name);
            }

            if (isVoid || foreign && selfClosing)
            {
                return i;
            }

            if (name is "script" or "style" or "textarea" or "iframe")
            {
                return AfterEndTag(name, i);
            }

            // Read like any other element, so that it ends where HTML ends it, then what it wrote is taken back.
            _open.Add(new Element(name, null, foreign || name is "svg" or "math", new State(_output.Length, _slots.Count, _idList.Count, _hasTitle, _hasSvg, _hasMath)));
            return i;
        }

        if (!foreign)
        {
            switch (name)
            {
                case "html" or "body":
                    return i;
                case "iframe" or "video" or "audio":
                    return Player(name, i);
                case "source" when _xhtml:
                    return i;
                case "input" when _xhtml:
                    Checkbox();
                    return i;
            }

            ImpliedEndTags(name);
        }

        if (_xhtml && (name == "img" || foreign && name == "image"))
        {
            Image(name);
            // An image has no content; the end tag of an SVG one is ignored.
            return i;
        }

        var emitted = Emitted(name, foreign, out var level);
        var entersForeign = name is "svg" or "math" || foreign && name != "foreignObject";

        if (emitted != null)
        {
            _output.Append('<').Append(emitted);
            Attributes(name, foreign, level);
            var closed = isVoid || foreign && selfClosing;
            _output.Append(closed && (_xhtml || foreign) ? "/>" : ">");

            if (closed)
            {
                return i;
            }
        }

        if (!foreign && name is "script" or "style" or "textarea" or "title" || foreign && name is "style" or "script")
        {
            return RawText(name, foreign, i);
        }

        _open.Add(new Element(name, emitted, entersForeign));

        // The content of an HTML element that is written as self closing is what follows it.
        return i;
    }

    /// <summary>
    /// The name an element is written with, or null when only its content is; the level of a heading beyond 6.
    /// </summary>
    private string? Emitted(string name, bool foreign, out int level)
    {
        level = 0;

        if (name == "svg")
        {
            _hasSvg = true;
        }
        else if (name == "math")
        {
            _hasMath = true;
        }

        if (foreign)
        {
            return IsXmlName(name) && !(_xhtml && name == "script") ? name : null;
        }

        if (name.Length == 2 && name[0] == 'h' && name[1] is >= '1' and <= '6')
        {
            _hasTitle |= name[1] == '1';
            level = name[1] - '0' + _shift;
            return _shift == 0 ? name : "h" + (char)('0' + Math.Min(level, 6));
        }

        if (!_xhtml)
        {
            return name;
        }

        // Custom elements have no meaning without their script.
        return UnwrappedInXhtml.Contains(name) || name.Contains('-') || !IsXmlName(name) ? null : Replaced.GetValueOrDefault(name, name);
    }

    /// <summary>
    /// Ends the elements that HTML ends when <paramref name="name"/> starts.
    /// </summary>
    private void ImpliedEndTags(string name)
    {
        if (ClosesParagraph.Contains(name))
        {
            Close("p");
        }

        switch (name)
        {
            case "li":
                Close("li", "ul", "ol", "menu", "dir");
                break;
            case "dt" or "dd":
                Close("dt", "dl");
                Close("dd", "dl");
                break;
            case "option":
                Close("option", "select");
                break;
            case "td" or "th":
                CloseCell();
                break;
            case "tr":
                CloseInTable("caption");
                CloseInTable("colgroup");
                CloseCell();
                CloseInTable("tr");
                break;
            case "colgroup":
                CloseInTable("caption");
                CloseInTable("colgroup");
                break;
            case "thead" or "tbody" or "tfoot":
                CloseInTable("caption");
                CloseInTable("colgroup");
                CloseCell();
                CloseInTable("tr");
                CloseInTable("thead");
                CloseInTable("tbody");
                CloseInTable("tfoot");
                break;
        }
    }

    // Closes the innermost open element of a name, unless a scope is in between.
    private void Close(string name, params ReadOnlySpan<string> scopes)
    {
        for (var i = _open.Count - 1; i >= 0; i--)
        {
            var open = _open[i].Name;

            if (open == name)
            {
                CloseTo(i);
                return;
            }

            if (Scopes.Contains(open) || scopes.Contains(open))
            {
                return;
            }
        }
    }

    private void CloseCell()
    {
        CloseInTable("td");
        CloseInTable("th");
    }

    private void CloseInTable(string name)
    {
        for (var i = _open.Count - 1; i >= 0 && _open[i].Name != "table"; i--)
        {
            if (_open[i].Name == name)
            {
                CloseTo(i);
                return;
            }
        }
    }

    private void EndTag(string name)
    {
        for (var i = _open.Count - 1; i >= 0; i--)
        {
            var open = _open[i].Name;

            // Inside a foreignObject, whose content is HTML, the end tag of the element itself is lowercase here.
            if (open.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                CloseTo(i);
                return;
            }

            // An end tag that closes nothing is dropped; those of a table look through its cells.
            if (Scopes.Contains(open) && !(open is "td" or "th" or "caption" && name is "table" or "tr" or "tbody" or "thead" or "tfoot"))
            {
                return;
            }
        }
    }

    private void CloseTo(int count)
    {
        for (var i = _open.Count - 1; i >= count; i--)
        {
            if (_open[i].Emitted is { } name)
            {
                _output.Append("</").Append(name).Append('>');
            }
            else if (_open[i].Before is { } before)
            {
                _output.Length = before.Output;
                _slots.RemoveRange(before.Slots, _slots.Count - before.Slots);
                _ids.ExceptWith(_idList.Skip(before.Ids));
                _idList.RemoveRange(before.Ids, _idList.Count - before.Ids);
                (_hasTitle, _hasSvg, _hasMath) = (before.HasTitle, before.HasSvg, before.HasMath);
            }
        }

        _open.RemoveRange(count, _open.Count - count);
    }

    private int RawText(string name, bool foreign, int i)
    {
        var close = _html.IndexOf("</" + name, i, StringComparison.OrdinalIgnoreCase);
        var end = close < 0 ? _html.Length : close;
        var content = _html.AsSpan(i, end - i);

        if (_xhtml && foreign && name == "script")
        {
            // Dropped with its tags.
        }
        else if (name == "style" && _prefix.Length > 0)
        {
            _output.Append(PrefixSelectors(content.ToString()));
            _output.Append("</style>");
        }
        else
        {
            if (_xhtml)
            {
                Escape(content, attribute: false);
            }
            else
            {
                _output.Append(content);
            }

            _output.Append("</").Append(name).Append('>');
        }

        return AfterEndTag(name, i);
    }

    /// <summary>
    /// The offset after the first end tag of an element whose content is text, or the end of the page.
    /// </summary>
    private int AfterEndTag(string name, int i)
    {
        var close = _html.IndexOf("</" + name, i, StringComparison.OrdinalIgnoreCase);
        var end = close < 0 ? -1 : _html.IndexOf('>', close);
        return end < 0 ? _html.Length : end + 1;
    }

    /// <summary>
    /// Prefixes the <c>#id</c>s of a stylesheet that are ids of the page: the stylesheet of an inline SVG names its root.
    /// </summary>
    private string PrefixSelectors(string css)
    {
        // A stylesheet often comes before the ids it names.
        if (_allIds == null)
        {
            var anchors = new List<string>();
            LinkScanner.Scan(_html, [], anchors);
            _allIds = anchors.ToHashSet(StringComparer.Ordinal);
        }

        var builder = new StringBuilder(css.Length);
        var position = 0;

        for (var i = css.IndexOf('#'); i >= 0; i = css.IndexOf('#', i + 1))
        {
            var end = i + 1;

            while (end < css.Length && (char.IsLetterOrDigit(css[end]) || css[end] is '-' or '_'))
            {
                end++;
            }

            if (_allIds.Contains(css[(i + 1)..end]))
            {
                builder.Append(css, position, i + 1 - position).Append(_prefix);
                position = i + 1;
            }
        }

        return builder.Append(css, position, css.Length - position).ToString();
    }

    /// <summary>
    /// Replaces a frame or a player, which paper and most readers cannot show, by a link to what it shows.
    /// </summary>
    private int Player(string name, int i)
    {
        var end = AfterEndTag(name, i);
        var url = Value("src");

        if (url == null)
        {
            var source = _html.IndexOf("<source", i, end - i, StringComparison.OrdinalIgnoreCase);

            if (source >= 0)
            {
                ReadAttributes(source + "<source".Length, out _);
                url = Value("src");
            }
        }

        if (!string.IsNullOrWhiteSpace(url) && !_open.Exists(x => x.Name == "a"))
        {
            _output.Append("<a class=\"book-media\"");
            Link("href", url);
            _output.Append('>');
            Escape(url.StartsWith("//", StringComparison.Ordinal) ? "https:" + url : url, attribute: false);
            _output.Append("</a>");
        }

        return end;
    }

    private void Checkbox()
    {
        if (string.Equals(Value("type"), "checkbox", StringComparison.OrdinalIgnoreCase))
        {
            _output.Append(Value("checked") != null ? '\u2611' : '\u2610');
        }
    }

    private void Image(string name)
    {
        var url = Value(name == "img" ? "src" : "href") ?? Value("xlink:href") ?? "";
        var mark = _output.Length;
        _inImage = true;
        Attributes(name, foreign: name == "image", level: 0);
        _inImage = false;
        var attributes = _output.ToString(mark, _output.Length - mark);
        _output.Length = mark;

        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || url.StartsWith('#'))
        {
            _output.Append('<').Append(name).Append(name == "img" ? " src=\"" : " href=\"");
            Escape(url, attribute: true);
            _output.Append('"').Append(attributes).Append("/>");
            return;
        }

        var path = IsAbsolute(url) ? url : ResolvePath(url, out _, out _) ?? url;
        _slots.Add(new Slot(SlotKind.Image, _output.Length, path, name == "img" ? Value("alt") ?? "" : "", $"{name}{attributes}"));
    }

    private int ReadAttributes(int i, out bool selfClosing)
    {
        _attributes.Clear();
        selfClosing = false;

        while (i < _html.Length)
        {
            var c = _html[i];

            if (c == '>')
            {
                return i + 1;
            }

            if (char.IsWhiteSpace(c) || c == '/')
            {
                selfClosing = c == '/';
                i++;
                continue;
            }

            selfClosing = false;
            var nameStart = i;
            i++;

            while (i < _html.Length && !char.IsWhiteSpace(_html[i]) && _html[i] is not ('=' or '>' or '/'))
            {
                i++;
            }

            var nameEnd = i;
            var after = i;

            while (after < _html.Length && char.IsWhiteSpace(_html[after]))
            {
                after++;
            }

            if (after >= _html.Length || _html[after] != '=')
            {
                _attributes.Add(new SourceAttribute(nameStart, nameEnd, 0, 0));
                continue;
            }

            i = after + 1;

            while (i < _html.Length && char.IsWhiteSpace(_html[i]))
            {
                i++;
            }

            if (i < _html.Length && _html[i] is '"' or '\'')
            {
                var close = _html.IndexOf(_html[i], i + 1);
                close = close < 0 ? _html.Length : close;
                _attributes.Add(new SourceAttribute(nameStart, nameEnd, i + 1, close));
                i = close + 1;
            }
            else
            {
                var valueStart = i;

                while (i < _html.Length && !char.IsWhiteSpace(_html[i]) && _html[i] != '>')
                {
                    i++;
                }

                _attributes.Add(new SourceAttribute(nameStart, nameEnd, valueStart, i));
            }
        }

        return _html.Length;
    }

    private ReadOnlySpan<char> NameOf(SourceAttribute x) => _html.AsSpan(x.NameStart, x.NameEnd - x.NameStart);

    private ReadOnlySpan<char> RawValueOf(SourceAttribute x) => _html.AsSpan(x.ValueStart, x.ValueEnd - x.ValueStart);

    /// <summary>
    /// The decoded value of an attribute of the current tag, or null.
    /// </summary>
    private string? Value(string name)
    {
        foreach (var attribute in _attributes)
        {
            if (NameOf(attribute).Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return Decode(RawValueOf(attribute));
            }
        }

        return null;
    }

    private bool HasSkippedClass()
    {
        foreach (var attribute in _attributes)
        {
            if (NameOf(attribute).Equals("class", StringComparison.OrdinalIgnoreCase))
            {
                var value = RawValueOf(attribute);

                foreach (var range in value.SplitAny(" \t\r\n"))
                {
                    foreach (var skipped in _skipClasses)
                    {
                        if (value[range].Equals(skipped, StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }
                }

                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Writes the attributes of the current tag.
    /// </summary>
    private void Attributes(string element, bool foreign, int level)
    {
        if (_xhtml)
        {
            if (element is "svg" or "math")
            {
                _output.Append(element == "svg" ? " xmlns=\"http://www.w3.org/2000/svg\"" : " xmlns=\"http://www.w3.org/1998/Math/MathML\"");
            }
            else if (!foreign && _open.Count > 0 && _open[^1].Name == "foreignObject")
            {
                _output.Append(" xmlns=\"http://www.w3.org/1999/xhtml\"");
            }
        }

        // The attributes of SVG are case sensitive, those of its root too.
        foreign |= element is "svg" or "math";

        if (level > 6)
        {
            _output.Append(" aria-level=\"").Append(level).Append('"');
        }

        if (element == "details" && Value("open") == null)
        {
            _output.Append(" open=\"\"");
        }

        if (element == "a" && !foreign && Value("name") is { Length: > 0 } anchor && Value("id") == null)
        {
            Id(anchor);
        }

        for (var i = 0; i < _attributes.Count; i++)
        {
            var name = NameOf(_attributes[i]);

            // HTML keeps the first of two attributes with the same name.
            if (!IsRepeated(i, name))
            {
                Attribute(element, foreign, name, RawValueOf(_attributes[i]));
            }
        }
    }

    private bool IsRepeated(int index, ReadOnlySpan<char> name)
    {
        for (var i = 0; i < index; i++)
        {
            if (NameOf(_attributes[i]).Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void Attribute(string element, bool foreign, ReadOnlySpan<char> source, ReadOnlySpan<char> raw)
    {
        Span<char> buffer = stackalloc char[32];

        if (source.Length > buffer.Length || foreign)
        {
            Copy(source, raw, foreign);
            return;
        }

        var name = buffer[..source.ToLowerInvariant(buffer)];

        if (name.StartsWith("on"))
        {
            return;
        }

        switch (name)
        {
            case "id":
                Id(Decode(raw));
                return;
            case "name" when element == "a":
                return;
            case "href" when element is "a" or "area":
                Link("href", Decode(raw).Trim());
                return;
            case "loading" or "decoding" or "fetchpriority" when element == "img":
                // A lazy image may not be loaded yet when the page is printed.
                return;
            case "src" or "srcset" or "sizes" when _xhtml:
                // The source of an image is in its slot.
                return;
            case "src" or "href" or "poster" or "data-src":
                Write(name, Absolute(Decode(raw).Trim()));
                return;
            case "srcset":
                Write(name, Srcset(Decode(raw)));
                return;
            case "for" or "headers" or "list" or "aria-labelledby" or "aria-describedby" or "aria-controls" or "aria-owns" or "aria-details" or "aria-flowto" or "aria-activedescendant" or "aria-errormessage":
                References(name.ToString(), Decode(raw));
                return;
        }

        if (_xhtml && Obsolete(element, name, raw))
        {
            return;
        }

        Copy(name, raw, foreign);
    }

    /// <summary>
    /// Whether an attribute is presentational markup that XHTML rejects; alignment is written as a style.
    /// </summary>
    private bool Obsolete(string element, ReadOnlySpan<char> name, ReadOnlySpan<char> raw)
    {
        switch (name)
        {
            case "align":
                if (raw is "left" or "center" or "right" or "justify" && element != "table" && Value("style") == null)
                {
                    _output.Append(" style=\"text-align: ").Append(raw).Append('"');
                }

                return true;
            case "valign" or "bgcolor" or "background" or "border" or "cellpadding" or "cellspacing" or "frameborder" or "clear" or "nowrap" or "compact"
                or "hspace" or "vspace" or "color" or "face" or "size" or "noshade" or "autofocus" or "is" or "slot" or "xmlns":
                return true;
            case "type" when element is "ul" or "li":
                return true;
            case "width" or "height" when element is not ("img" or "svg"):
                return true;
            default:
                return false;
        }
    }

    private void Copy(ReadOnlySpan<char> name, ReadOnlySpan<char> raw, bool foreign)
    {
        if (foreign)
        {
            switch (name)
            {
                case "id":
                    Id(Decode(raw));
                    return;
                case "href" or "xlink:href" when _inImage:
                    return;
                case "href" or "xlink:href":
                    var url = Decode(raw).Trim();

                    if (_open.Count > 0 && url.StartsWith('#'))
                    {
                        Write(name, "#" + _prefix + MapId(url[1..]));
                    }
                    else if (_xhtml)
                    {
                        Link(name.ToString(), url);
                    }
                    else
                    {
                        Write(name, Absolute(url));
                    }

                    return;
                case "aria-labelledby" or "aria-describedby":
                    References(name.ToString(), Decode(raw));
                    return;
            }
        }

        if (_xhtml && (name.StartsWith("on") || name.StartsWith("xmlns") || name.Contains(':') && name is not ("xml:lang" or "xml:space" or "xlink:title") || !IsXmlName(name)))
        {
            return;
        }

        if (raw.Contains("url(", StringComparison.OrdinalIgnoreCase))
        {
            var included = true;
            var value = CssUrl().Replace(Decode(raw), match =>
            {
                var url = match.Groups[2].Value.Trim();

                if (url.StartsWith('#'))
                {
                    return $"url(#{_prefix}{url[1..]})";
                }

                // A file named by a style is not part of the EPUB.
                included &= !_xhtml || url.StartsWith("data:", StringComparison.OrdinalIgnoreCase);
                return $"url({match.Groups[1].Value}{Absolute(url)}{match.Groups[1].Value})";
            });

            if (included)
            {
                Write(name, value);
            }

            return;
        }

        _output.Append(' ').Append(name);

        if (raw.Length > 0 || _xhtml)
        {
            _output.Append("=\"");
            AttributeValue(raw);
            _output.Append('"');
        }
    }

    private void AttributeValue(ReadOnlySpan<char> raw)
    {
        if (raw.IndexOfAny("&\"<") < 0)
        {
            _output.Append(raw);
        }
        else if (_xhtml)
        {
            Escape(Decode(raw), attribute: true);
        }
        else
        {
            _output.Append(raw.ToString().Replace("\"", "&quot;", StringComparison.Ordinal));
        }
    }

    private void Write(ReadOnlySpan<char> name, string value)
    {
        _output.Append(' ').Append(name).Append("=\"");
        Escape(value, attribute: true);
        _output.Append('"');
    }

    /// <summary>
    /// Writes an id, unless the page has it already: a link to it leads to the first one.
    /// </summary>
    private void Id(string id)
    {
        id = MapId(id);

        if (id.Length > 0 && _ids.Add(id))
        {
            _idList.Add(id);
            Write("id", _prefix + id);
        }
    }

    /// <summary>
    /// An id without whitespace, which XML does not allow.
    /// </summary>
    internal static string MapId(string id)
    {
        id = id.Trim();
        return id.AsSpan().IndexOfAny(" \t\r\n") < 0 ? id : string.Join('-', id.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
    }

    private void References(string name, string value)
    {
        // The attributes of an image of an EPUB are written with its slot, which cannot hold others.
        if (_inImage)
        {
            return;
        }

        var ids = value.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

        if (_xhtml)
        {
            // A reference to an id that was removed is not valid: the ids are known at the end of the page.
            _slots.Add(new Slot(SlotKind.Refs, _output.Length, name, string.Join(' ', ids), ""));
        }
        else
        {
            Write(name, string.Join(' ', ids.Select(x => _prefix + x)));
        }
    }

    private void Link(string name, string url)
    {
        if (url.StartsWith("//", StringComparison.Ordinal))
        {
            url = "https:" + url;
        }

        if (IsAbsolute(url))
        {
            if (url.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (_xhtml)
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                {
                    return;
                }

                // Characters a url cannot have (a space) are escaped, the others are kept as written.
                url = Uri.IsWellFormedUriString(url, UriKind.Absolute) ? url : uri.AbsoluteUri;
            }

            Write(name, url);
        }
        else if (ResolvePath(url, out var query, out var fragment) is { } path)
        {
            _slots.Add(new Slot(SlotKind.Link, _output.Length, path, query, fragment));
        }
        else if (!_xhtml)
        {
            Write(name, url);
        }
    }

    /// <summary>
    /// The path of a url of the site from its root, decoded (the page's own for a fragment), its query with its
    /// <c>?</c> and its decoded fragment; null when the url leaves the site.
    /// </summary>
    private string? ResolvePath(string url, out string query, out string fragment)
    {
        var hash = url.IndexOf('#');
        fragment = hash < 0 ? "" : MapId(Uri.UnescapeDataString(url[(hash + 1)..]));
        var rest = hash < 0 ? url : url[..hash];
        var mark = rest.IndexOf('?');
        query = mark < 0 ? "" : rest[mark..];
        var path = mark < 0 ? rest : rest[..mark];

        return path.Length == 0 ? _path.FullName : CheckLinksStep.Resolve(_path, Uri.UnescapeDataString(path));
    }

    private string Absolute(string url)
    {
        if (url.Length == 0 || url[0] is '/' or '#' || IsAbsolute(url))
        {
            return url.StartsWith("//", StringComparison.Ordinal) ? "https:" + url : url;
        }

        return ResolvePath(url, out var query, out var fragment) is { } path ? EncodePath(path) + query + (fragment.Length > 0 ? "#" + fragment : "") : url;
    }

    private string Srcset(string value)
    {
        if (value.Contains("data:", StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }

        // A candidate is a url, up to whitespace, which may have commas, then a descriptor up to a comma.
        var candidates = new List<string>();

        for (var i = 0; i < value.Length;)
        {
            while (i < value.Length && (char.IsWhiteSpace(value[i]) || value[i] == ','))
            {
                i++;
            }

            var start = i;

            while (i < value.Length && !char.IsWhiteSpace(value[i]))
            {
                i++;
            }

            var url = value[start..i].TrimEnd(',');
            var descriptor = i;

            if (url.Length == i - start)
            {
                var comma = value.IndexOf(',', i);
                i = comma < 0 ? value.Length : comma;
            }

            if (url.Length > 0)
            {
                candidates.Add((Absolute(url) + " " + value[descriptor..i].Trim()).TrimEnd());
            }
        }

        return string.Join(", ", candidates);
    }

    /// <summary>
    /// A <c>url()</c> of CSS: its quote, then its url.
    /// </summary>
    [GeneratedRegex("""url\(\s*(["']?)(.*?)\1\s*\)""", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    internal static partial Regex CssUrl();

    internal static string EncodePath(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    /// <summary>
    /// Whether a url has a scheme.
    /// </summary>
    internal static bool IsAbsolute(string url)
    {
        for (var i = 0; i < url.Length; i++)
        {
            var c = url[i];

            if (c == ':')
            {
                return i > 0;
            }

            if (!char.IsAsciiLetter(c) && !(i > 0 && (char.IsAsciiDigit(c) || c is '+' or '-' or '.')))
            {
                return false;
            }
        }

        return false;
    }

    private void Text(ReadOnlySpan<char> text)
    {
        if (_xhtml)
        {
            Escape(text.Contains('&') ? Decode(text) : text, attribute: false);
        }
        else
        {
            _output.Append(text);
        }
    }

    private void Escape(ReadOnlySpan<char> text, bool attribute) => Escape(_output, text, attribute);

    /// <summary>
    /// Writes text for HTML and XML, without the characters XML does not allow.
    /// </summary>
    internal static void Escape(StringBuilder output, ReadOnlySpan<char> text, bool attribute)
    {
        while (text.IndexOfAny(Escaped) is var i and >= 0)
        {
            output.Append(text[..i]);

            switch (text[i])
            {
                case '&':
                    output.Append("&amp;");
                    break;
                case '<':
                    output.Append("&lt;");
                    break;
                case '>':
                    output.Append("&gt;");
                    break;
                case '"':
                    output.Append(attribute ? "&quot;" : "\"");
                    break;
            }

            text = text[(i + 1)..];
        }

        output.Append(text);
    }

    // The characters of markup, and those that XML does not allow.
    private static readonly SearchValues<char> Escaped = SearchValues.Create(
        "&<>\"\ufffe\uffff" + string.Concat(Enumerable.Range(0, 32).Select(x => (char)x).Where(x => x is not ('\t' or '\n' or '\r'))));

    /// <summary>
    /// Decodes the character references of HTML, all of its named ones included.
    /// </summary>
    internal static string Decode(ReadOnlySpan<char> text)
    {
        if (!text.Contains('&'))
        {
            return text.ToString();
        }

        var builder = new StringBuilder(text.Length);

        while (text.Length > 0)
        {
            var i = text.IndexOf('&');

            if (i < 0)
            {
                builder.Append(text);
                break;
            }

            builder.Append(text[..i]);
            text = text[i..];
            var end = text.IndexOf(';');

            if (end is > 1 and < 40)
            {
                var name = text[1..end];
                var decoded = name[0] == '#' ? WebUtility.HtmlDecode(text[..(end + 1)].ToString()) : Markdig.Helpers.EntityHelper.DecodeEntity(name);

                if (decoded != null)
                {
                    builder.Append(decoded);
                    text = text[(end + 1)..];
                    continue;
                }
            }

            builder.Append('&');
            text = text[1..];
        }

        return builder.ToString();
    }

    private static bool IsXmlName(ReadOnlySpan<char> name)
    {
        if (name.Length == 0 || !(char.IsAsciiLetter(name[0]) || name[0] == '_'))
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or ':'))
            {
                return false;
            }
        }

        return true;
    }
}
