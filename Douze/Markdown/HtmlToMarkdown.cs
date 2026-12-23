using System.Net;
using System.Text;

namespace Douze.Markdown;

/// <summary>
/// Converts HTML to Markdown for the Markdown twins of pages: the output of shortcodes and includes, HTML blocks, HTML
/// pages. What a reader sees is kept: headings, paragraphs, lists, tables, quotes, asides, code with its language,
/// links and images; elements without a Markdown form are their content. Scripts, styles, navigation, buttons and hidden
/// elements are dropped.
/// </summary>
/// <remarks>
/// A forgiving tree builder, not an HTML parser: a fragment may close elements it did not open (<c>&lt;/div&gt;</c>
/// after a blank line of a Markdown page) or leave some open.
/// </remarks>
internal static class HtmlToMarkdown
{
    // Deeper elements are flattened: rendering is recursive.
    private const int MaxDepth = 200;

    private static readonly HashSet<string> Void = ["area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr"];

    private static readonly HashSet<string> RawText = ["script", "style", "textarea", "title"];

    private static readonly HashSet<string> Dropped =
        ["script", "style", "noscript", "template", "svg", "canvas", "button", "select", "textarea", "nav", "head", "title", "dialog", "object", "map"];

    // Inline elements without a Markdown form nor a meaning of their own for a reader.
    private static readonly HashSet<string> Transparent =
        ["span", "small", "mark", "u", "ins", "big", "font", "abbr", "time", "label", "q", "cite", "dfn", "var", "samp", "data", "bdi", "bdo", "nobr", "wbr", "center", "tt", "picture", "source"];

    private static readonly HashSet<string> Blocks =
        ["address", "article", "aside", "blockquote", "body", "dd", "details", "div", "dl", "dt", "fieldset", "figcaption", "figure", "footer", "form",
         "h1", "h2", "h3", "h4", "h5", "h6", "header", "hr", "html", "li", "main", "ol", "p", "pre", "section", "summary", "table", "tbody", "td", "tfoot",
         "th", "thead", "tr", "ul", "iframe", "video", "audio"];

    internal sealed class Element(string name)
    {
        public string Name { get; } = name;

        public Dictionary<string, string> Attributes { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Elements, and strings (texts, entities decoded).</summary>
        public List<object> Children { get; } = [];

        public string? this[string attribute] => Attributes.GetValueOrDefault(attribute);

        public bool HasClass(string name) => (this["class"] ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains(name, StringComparer.Ordinal);

        public bool IsDropped => Dropped.Contains(Name) || Attributes.ContainsKey("hidden") || this["aria-hidden"] == "true" || HasClass("sr-only") || HasClass("heading-anchor");
    }

    /// <summary>
    /// Whether the tags of an inline element are left out of Markdown, its content kept.
    /// </summary>
    public static bool IsTransparent(string name) => Transparent.Contains(name) || Blocks.Contains(name);

    /// <summary>
    /// Whether a line that starts with a tag of this name starts a block of HTML.
    /// </summary>
    public static bool IsBlock(string name) => Blocks.Contains(name);

    /// <summary>
    /// The element of a tag alone, <c>&lt;a href="x"&gt;</c>; null for a comment or a closing tag.
    /// </summary>
    public static Element? ParseTag(string tag) => Parse(tag).Children is [Element element] ? element : null;

    /// <summary>
    /// Returns the Markdown of <paramref name="html"/>, without blank lines around it; empty when nothing is visible.
    /// For a whole document, that of its <c>&lt;main&gt;</c>, else of its body.
    /// </summary>
    /// <param name="html">A document or a fragment.</param>
    /// <param name="asides">The markup of the asides, rendered as quotes.</param>
    public static string Convert(string html, AsideOptions asides)
    {
        var root = Parse(html);
        return new Renderer(asides).Blocks((Find(root, "main") ?? root).Children, tight: false);
    }

    /// <summary>
    /// Escapes the characters of <paramref name="text"/> that would be Markdown or HTML.
    /// </summary>
    public static string Escape(string text)
    {
        StringBuilder? builder = null;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];

            var escape = c switch
            {
                '\\' => i + 1 < text.Length && char.IsAsciiLetterOrDigit(text[i + 1]) is false && !char.IsWhiteSpace(text[i + 1]),
                '`' or '[' or ']' => true,
                '*' => !(IsSpace(text, i - 1) && IsSpace(text, i + 1)),
                '<' => i + 1 < text.Length && (char.IsAsciiLetter(text[i + 1]) || text[i + 1] is '/' or '!' or '?'),
                '_' => !(IsWord(text, i - 1) && IsWord(text, i + 1)),
                '~' => i + 1 < text.Length && text[i + 1] == '~',
                '&' => IsEntity(text, i),
                _ => false,
            };

            if (escape)
            {
                (builder ??= new StringBuilder(text.Length + 8).Append(text, 0, i)).Append('\\');
            }

            builder?.Append(c);
        }

        return builder?.ToString() ?? text;

        static bool IsSpace(string text, int i) => i < 0 || i >= text.Length || char.IsWhiteSpace(text[i]);
        static bool IsWord(string text, int i) => i >= 0 && i < text.Length && char.IsLetterOrDigit(text[i]);

        static bool IsEntity(string text, int i)
        {
            var end = text.IndexOf(';', i);
            return end > i + 1 && end - i < 12 && text.AsSpan(i + 1, end - i - 1).TrimStart('#').IndexOfAnyExceptInRange('0', 'z') < 0;
        }
    }

    /// <summary>
    /// A url as the destination of a link.
    /// </summary>
    public static string Destination(string url)
    {
        return url.AsSpan().IndexOfAny(" ()<>") < 0 ? url : "<" + url.Replace("<", "%3C").Replace(">", "%3E") + ">";
    }

    /// <summary>
    /// A code fence longer than any in <paramref name="code"/>.
    /// </summary>
    private static string Fence(string code, char c, int minimum)
    {
        var (longest, run) = (0, 0);

        foreach (var x in code)
        {
            run = x == c ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        return new string(c, longest >= minimum ? longest + 1 : minimum);
    }

    private static Element? Find(Element element, string name)
    {
        foreach (var child in element.Children)
        {
            if (child is Element e && (e.Name == name ? e : Find(e, name)) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static Element Parse(string html)
    {
        var root = new Element("");
        var stack = new List<Element> { root };
        var i = 0;

        while (i < html.Length)
        {
            var open = html.IndexOf('<', i);

            // '<' alone is text.
            while (open >= 0 && !(open + 1 < html.Length && (char.IsAsciiLetter(html[open + 1]) || html[open + 1] is '/' or '!' or '?')))
            {
                open = html.IndexOf('<', open + 1);
            }

            var end = open < 0 ? html.Length : open;

            if (end > i)
            {
                stack[^1].Children.Add(WebUtility.HtmlDecode(html[i..end]));
            }

            if (open < 0)
            {
                break;
            }

            if (html[open + 1] is '!' or '?')
            {
                var comment = string.CompareOrdinal(html, open, "<!--", 0, 4) == 0;
                var close = html.IndexOf(comment ? "-->" : ">", open + (comment ? 4 : 2), StringComparison.Ordinal);
                i = close < 0 ? html.Length : close + (comment ? 3 : 1);
                continue;
            }

            var closing = html[open + 1] == '/';
            var start = open + (closing ? 2 : 1);
            var nameEnd = start;

            while (nameEnd < html.Length && !char.IsWhiteSpace(html[nameEnd]) && html[nameEnd] is not ('>' or '/'))
            {
                nameEnd++;
            }

            var element = new Element(html[start..nameEnd].ToLowerInvariant());
            i = ReadAttributes(html, nameEnd, element, out var selfClosing);

            if (closing)
            {
                var match = stack.FindLastIndex(x => x.Name == element.Name);

                if (match > 0)
                {
                    stack.RemoveRange(match, stack.Count - match);
                }

                continue;
            }

            AutoClose(stack, element.Name);
            stack[^1].Children.Add(element);

            if (RawText.Contains(element.Name))
            {
                var close = html.IndexOf("</" + element.Name, i, StringComparison.OrdinalIgnoreCase);
                var tagEnd = close < 0 ? -1 : html.IndexOf('>', close);
                i = tagEnd < 0 ? html.Length : tagEnd + 1;
            }
            else if (!Void.Contains(element.Name) && !(selfClosing && !Blocks.Contains(element.Name)) && stack.Count < MaxDepth)
            {
                stack.Add(element);
            }
        }

        return root;
    }

    /// <summary>
    /// Closes the elements that <paramref name="name"/> ends without a closing tag.
    /// </summary>
    private static void AutoClose(List<Element> stack, string name)
    {
        switch (name)
        {
            case "li":
                Close(["li"], ["ul", "ol"]);
                break;
            case "dt" or "dd":
                Close(["dt", "dd"], ["dl"]);
                break;
            case "td" or "th":
                Close(["td", "th"], ["tr", "table"]);
                break;
            case "tr":
                Close(["tr"], ["table"]);
                break;
            case "tbody" or "thead" or "tfoot":
                Close(["tbody", "thead", "tfoot"], ["table"]);
                break;
        }

        if (stack[^1].Name == "p" && Blocks.Contains(name))
        {
            stack.RemoveAt(stack.Count - 1);
        }

        void Close(ReadOnlySpan<string> names, ReadOnlySpan<string> limits)
        {
            for (var i = stack.Count - 1; i > 0 && !limits.Contains(stack[i].Name); i--)
            {
                if (names.Contains(stack[i].Name))
                {
                    stack.RemoveRange(i, stack.Count - i);
                    return;
                }
            }
        }
    }

    private static int ReadAttributes(string html, int i, Element element, out bool selfClosing)
    {
        selfClosing = false;

        while (i < html.Length && html[i] != '>')
        {
            if (char.IsWhiteSpace(html[i]) || html[i] == '/')
            {
                selfClosing = html[i] == '/' || selfClosing && char.IsWhiteSpace(html[i]);
                i++;
                continue;
            }

            selfClosing = false;
            var start = i++;

            while (i < html.Length && !char.IsWhiteSpace(html[i]) && html[i] is not ('=' or '>' or '/'))
            {
                i++;
            }

            var name = html[start..i];
            var next = i;

            while (next < html.Length && char.IsWhiteSpace(html[next]))
            {
                next++;
            }

            if (next >= html.Length || html[next] != '=')
            {
                element.Attributes.TryAdd(name, "");
                continue;
            }

            i = next + 1;

            while (i < html.Length && char.IsWhiteSpace(html[i]))
            {
                i++;
            }

            int end;

            if (i < html.Length && html[i] is '"' or '\'')
            {
                end = html.IndexOf(html[i], i + 1);
                end = end < 0 ? html.Length : end;
                element.Attributes.TryAdd(name, WebUtility.HtmlDecode(html[(i + 1)..end]));
                i = Math.Min(end + 1, html.Length);
                continue;
            }

            end = i;

            while (end < html.Length && !char.IsWhiteSpace(html[end]) && html[end] != '>')
            {
                end++;
            }

            element.Attributes.TryAdd(name, WebUtility.HtmlDecode(html[i..end]));
            i = end;
        }

        return Math.Min(i + 1, html.Length);
    }

    private sealed class Renderer(AsideOptions asides)
    {
        /// <summary>
        /// The blocks of <paramref name="nodes"/>, separated by blank lines, or by line ends in a tight list item.
        /// </summary>
        public string Blocks(IEnumerable<object> nodes, bool tight)
        {
            var blocks = new List<string>();
            var inline = new List<object>();
            Collect(nodes);
            Flush();
            return string.Join(tight ? "\n" : "\n\n", blocks);

            void Collect(IEnumerable<object> nodes)
            {
                foreach (var node in nodes)
                {
                    if (node is not Element element)
                    {
                        inline.Add(node);
                    }
                    else if (element.IsDropped)
                    {
                        // Nothing.
                    }
                    else if (HtmlToMarkdown.Blocks.Contains(element.Name))
                    {
                        Flush();
                        Block(element);
                    }
                    else if (element.Name != "a" && HasBlocks(element))
                    {
                        // An inline or unknown element (a custom element) around blocks.
                        Collect(element.Children);
                    }
                    else
                    {
                        inline.Add(element);
                    }
                }
            }

            void Flush()
            {
                Add(StartOfLine(Inline(inline).Trim()));
                inline.Clear();
            }

            void Add(string block)
            {
                if (block.Length > 0)
                {
                    blocks.Add(block);
                }
            }

            void Block(Element element)
            {
                if (AsideTitle(element) is { } title)
                {
                    var content = Blocks(element.Children, tight: false);
                    Add(Quote($"**{Escape(title)}**" + (content.Length > 0 ? "\n\n" + content : "")));
                    return;
                }

                switch (element.Name)
                {
                    case ['h', >= '1' and <= '6' and var level]:
                        var heading = OneLine(element);
                        Add(heading.Length == 0 ? "" : new string('#', level - '0') + " " + heading);
                        break;

                    case "hr":
                        Add("---");
                        break;

                    case "pre":
                        Add(Code(element));
                        break;

                    case "blockquote":
                        Add(Quote(Blocks(element.Children, tight: false)));
                        break;

                    case "ul" or "ol":
                        Add(List(element));
                        break;

                    case "dl":
                        Add(Definitions(element));
                        break;

                    case "table":
                        Add(Table(element));
                        break;

                    case "summary":
                        var summary = OneLine(element).Replace("**", "");
                        Add(summary.Length == 0 ? "" : $"**{summary}**");
                        break;

                    case "iframe" or "video" or "audio":
                        var source = element["src"] ?? Find(element, "source")?["src"];
                        var label = element["title"] ?? element["aria-label"] ?? (element.Name == "iframe" ? "Embedded page" : element.Name == "video" ? "Video" : "Audio");
                        Add(string.IsNullOrWhiteSpace(source) ? "" : $"[{Escape(label)}]({Destination(source)})");
                        break;

                    default:
                        Collect(element.Children);
                        Flush();
                        break;
                }
            }
        }

        /// <summary>
        /// The title of an aside as the Markdown pipeline writes it: <c>Tip</c>, <c>Tip: Before you start</c>.
        /// </summary>
        private string? AsideTitle(Element element)
        {
            if (element["aria-label"] is not { Length: > 0 } label || !element.HasClass(asides.Class))
            {
                return null;
            }

            return asides.Kinds.FirstOrDefault(x => element.HasClass($"{asides.Class}--{x}")) is { } kind ? AsideTitle(asides, kind, label) : label;
        }

        public static string AsideTitle(AsideOptions asides, string kind, string? title)
        {
            var name = asides.Title(kind);
            return title == null || title == name ? name : $"{name}: {title}";
        }

        private static bool HasBlocks(Element element)
        {
            return element.Children.Any(x => x is Element { IsDropped: false } child && (HtmlToMarkdown.Blocks.Contains(child.Name) || HasBlocks(child)));
        }

        private static string Quote(string text) => string.Join('\n', text.Split('\n').Select(x => x.Length == 0 ? ">" : "> " + x));

        private static string Indent(string text, int width) => text.Replace("\n", "\n" + new string(' ', width)).Replace("\n" + new string(' ', width) + "\n", "\n\n");

        private string List(Element list)
        {
            var items = new List<Element>();

            foreach (var child in list.Children.OfType<Element>().Where(x => !x.IsDropped))
            {
                if (child.Name == "li")
                {
                    items.Add(child);
                }
                else if (child.Name is "ul" or "ol" && items.Count > 0)
                {
                    // A list next to the item it belongs to, not in it: browsers show it all the same.
                    var item = new Element("li");
                    item.Children.AddRange([.. items[^1].Children, child]);
                    items[^1] = item;
                }
                else
                {
                    var item = new Element("li");
                    item.Children.Add(child);
                    items.Add(item);
                }
            }

            var tight = !items.Any(x => x.Children.Any(y => y is Element { Name: "p" or "pre" or "blockquote" or "table" or "div" or "aside" }));
            var number = list.Name == "ol" ? int.TryParse(list["start"], out var first) ? first : 1 : (int?)null;
            var lines = new List<string>();

            foreach (var item in items)
            {
                var marker = number is { } n ? $"{n}. " : "- ";
                number++;
                lines.Add(marker + Indent(Blocks(item.Children, tight), marker.Length));
            }

            return string.Join(tight ? "\n" : "\n\n", lines).TrimEnd();
        }

        private string Definitions(Element list)
        {
            var lines = new List<string>();

            foreach (var item in Items(list))
            {
                if (item.Name == "dt")
                {
                    lines.Add($"- **{OneLine(item)}**");
                }
                else if (Blocks(item.Children, tight: false) is { Length: > 0 } text)
                {
                    var simple = !text.Contains('\n') && lines.Count > 0 && lines[^1].EndsWith("**", StringComparison.Ordinal);

                    if (simple)
                    {
                        lines[^1] += ": " + text;
                    }
                    else
                    {
                        lines.Add((lines.Count > 0 ? "\n  " : "- ") + Indent(text, 2) + "\n");
                    }
                }
            }

            return string.Join('\n', lines).TrimEnd();

            // A <div> may group the terms.
            static IEnumerable<Element> Items(Element element) =>
                element.Children.OfType<Element>().Where(x => !x.IsDropped).SelectMany(x => x.Name is "dt" or "dd" ? [x] : Items(x));
        }

        private string Table(Element table)
        {
            var rows = Rows(table).Select(x => x.Children.OfType<Element>().Where(c => c.Name is "td" or "th" && !c.IsDropped).Select(c => OneLine(c, "<br>").Replace("|", "\\|")).ToList()).Where(x => x.Count > 0).ToList();

            if (rows.Count == 0)
            {
                return "";
            }

            var columns = rows.Max(x => x.Count);
            var lines = new List<string>();

            // Without a header, the first row is one: a Markdown table needs it.
            for (var i = 0; i < rows.Count; i++)
            {
                lines.Add("| " + string.Join(" | ", rows[i].Concat(Enumerable.Repeat("", columns - rows[i].Count))) + " |");

                if (i == 0)
                {
                    lines.Add("|" + string.Concat(Enumerable.Repeat("---|", columns)));
                }
            }

            var caption = table.Children.OfType<Element>().FirstOrDefault(x => x.Name == "caption");
            return (caption == null ? "" : OneLine(caption) + "\n\n") + string.Join('\n', lines);

            static IEnumerable<Element> Rows(Element element) =>
                element.Children.OfType<Element>().Where(x => !x.IsDropped).SelectMany(x => x.Name == "tr" ? [x] : x.Name is "thead" or "tbody" or "tfoot" ? Rows(x) : []);
        }

        private static string Code(Element pre)
        {
            var builder = new StringBuilder();
            Text(pre, builder);
            var code = builder.ToString().ReplaceLineEndings("\n").TrimEnd('\n');

            // HTML drops the first line end of a <pre>.
            code = code.StartsWith('\n') ? code[1..] : code;

            if (code.Trim().Length == 0)
            {
                return "";
            }

            var inner = pre.Children.OfType<Element>().FirstOrDefault(x => x.Name == "code");
            var language = pre["data-lang"] ?? Language(pre) ?? (inner == null ? null : inner["data-lang"] ?? Language(inner)) ?? (pre.HasClass("mermaid") ? "mermaid" : "");
            var fence = Fence(code, '`', 3);
            return $"{fence}{MarkdownCleaner.FenceInfo(language, pre["data-meta"])}\n{code}\n{fence}";

            static string? Language(Element element) => (element["class"] ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.StartsWith("language-", StringComparison.Ordinal) ? x[9..] : x.StartsWith("lang-", StringComparison.Ordinal) ? x[5..] : null).FirstOrDefault(x => x is { Length: > 0 });

            static void Text(Element element, StringBuilder builder)
            {
                foreach (var child in element.Children)
                {
                    switch (child)
                    {
                        case string text:
                            builder.Append(text);
                            break;
                        case Element { Name: "br" }:
                            builder.Append('\n');
                            break;
                        case Element { IsDropped: false } e:
                            Text(e, builder);

                            // A line of highlighted code as a block.
                            if (e.Name == "div" && builder.Length > 0 && builder[^1] != '\n')
                            {
                                builder.Append('\n');
                            }

                            break;
                    }
                }
            }
        }

        /// <summary>
        /// The content of an element that must be on one line: a heading, a table cell.
        /// </summary>
        private string OneLine(Element element, string lineBreak = " ") => Inline(element.Children).Trim().Replace("\\\n", lineBreak).Replace('\n', ' ');

        /// <summary>
        /// Inline content: white space collapsed, a block among it separated by a space.
        /// </summary>
        private string Inline(IEnumerable<object> nodes)
        {
            var builder = new StringBuilder();

            foreach (var node in nodes)
            {
                if (node is string text)
                {
                    Append(Collapse(Escape(text)));
                }
                else if (node is Element { IsDropped: false } element)
                {
                    var block = HtmlToMarkdown.Blocks.Contains(element.Name);

                    if (block)
                    {
                        Append(" ");
                    }

                    Append(InlineElement(element));

                    if (block)
                    {
                        Append(" ");
                    }
                }
            }

            return builder.ToString();

            void Append(string text)
            {
                if (text.Length > 0 && text[0] == ' ' && (builder.Length == 0 || builder[^1] is ' ' or '\n'))
                {
                    text = builder.Length == 0 ? text : text[1..];
                }

                // Not an image.
                if (text.Length > 0 && text[0] == '[' && builder.Length > 0 && builder[^1] == '!')
                {
                    builder.Insert(builder.Length - 1, '\\');
                }

                builder.Append(text);
            }
        }

        private string InlineElement(Element element)
        {
            switch (element.Name)
            {
                case "br":
                    return "\\\n";

                case "strong" or "b":
                    return Wrap(Inline(element.Children), "**", "**");

                case "em" or "i" or "cite" or "dfn":
                    return Wrap(Inline(element.Children), "*", "*");

                case "del" or "s":
                    return Wrap(Inline(element.Children), "~~", "~~");

                // Markdown has no form for these: readers know the elements.
                case "kbd" or "sub" or "sup":
                    return Wrap(Inline(element.Children), $"<{element.Name}>", $"</{element.Name}>");

                case "code" or "samp" or "tt":
                    var builder = new StringBuilder();
                    PlainText(element, builder);
                    var code = Collapse(builder.ToString());

                    if (code.Trim().Length == 0)
                    {
                        return code;
                    }

                    var fence = Fence(code, '`', 1);
                    var pad = code[0] == '`' || code[^1] == '`' ? " " : "";
                    return fence + pad + code + pad + fence;

                case "a":
                    var text = Inline(element.Children);
                    var label = text.Trim();
                    var href = element["href"];
                    return label.Length == 0 ? "" : string.IsNullOrWhiteSpace(href) ? text : Wrap(text.Replace("\\\n", " "), "[", $"]({Destination(href.Trim())})");

                case "img":
                    // An empty alt is a decoration.
                    var alt = element["alt"];
                    var src = element["src"] ?? element["data-src"];
                    return alt == "" || string.IsNullOrWhiteSpace(src) || src.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? "" : $"![{Escape(Collapse(alt ?? ""))}]({Destination(src.Trim())})";

                case "input":
                    return string.Equals(element["type"], "checkbox", StringComparison.OrdinalIgnoreCase) ? element["checked"] != null ? "[x]" : "[ ]" : "";

                default:
                    return Inline(element.Children);
            }
        }

        private static void PlainText(Element element, StringBuilder builder)
        {
            foreach (var child in element.Children)
            {
                if (child is string text)
                {
                    builder.Append(text);
                }
                else if (child is Element { IsDropped: false } e)
                {
                    PlainText(e, builder);
                }
            }
        }

        /// <summary>
        /// <paramref name="text"/> between two marks, its spaces left outside.
        /// </summary>
        private static string Wrap(string text, string start, string end)
        {
            var trimmed = text.Trim();

            if (trimmed.Length == 0)
            {
                return text.Length == 0 ? "" : " ";
            }

            return (char.IsWhiteSpace(text[0]) ? " " : "") + start + trimmed + end + (char.IsWhiteSpace(text[^1]) ? " " : "");
        }

        private static string Collapse(string text)
        {
            var builder = new StringBuilder(text.Length);

            foreach (var c in text)
            {
                // Not U+00A0, which a page uses to keep words together.
                if (c is ' ' or '\t' or '\n' or '\r' or '\f')
                {
                    if (builder.Length == 0 || builder[^1] != ' ')
                    {
                        builder.Append(' ');
                    }
                }
                else
                {
                    builder.Append(c);
                }
            }

            return builder.ToString();
        }

        /// <summary>
        /// Escapes what would start a block at the start of the lines of a paragraph: <c># </c>, <c>- </c>, <c>1. </c>...
        /// </summary>
        private static string StartOfLine(string text)
        {
            return string.Join('\n', text.Split('\n').Select(line =>
            {
                line = line.TrimStart(' ');
                var digits = 0;

                while (digits < line.Length && char.IsAsciiDigit(line[digits]))
                {
                    digits++;
                }

                if (digits is > 0 and < 10 && digits < line.Length && line[digits] is '.' or ')' && (digits + 1 == line.Length || line[digits + 1] == ' '))
                {
                    return line[..digits] + "\\" + line[digits..];
                }

                var starts = line.Length > 0 && (line[0] switch
                {
                    '>' or '|' => true,
                    '+' or '-' => line.Length == 1 || line[1] == ' ' || line.AsSpan().Trim('-').IsEmpty,
                    '#' => line.AsSpan().TrimStart('#') is var rest && (rest.IsEmpty || rest[0] == ' '),
                    '=' => line.AsSpan().Trim('=').IsEmpty,
                    ':' => line.StartsWith(":::", StringComparison.Ordinal),
                    _ => false,
                });

                return starts ? "\\" + line : line;
            }));
        }
    }

    /// <summary>
    /// The title of an aside of a kind, with its own title or without: <c>Tip: Before you start</c>, <c>Tip</c>.
    /// </summary>
    public static string AsideTitle(AsideOptions asides, string kind, string? title) => Renderer.AsideTitle(asides, kind, title);
}
