using System.Collections.Immutable;
using System.Net;
using System.Text;

namespace Douze.Search;

/// <summary>
/// One searchable section of an HTML page: either the page intro (before the first indexed heading, with
/// <see cref="HeadingId"/> and <see cref="Heading"/> empty) or a section introduced by a heading whose depth is in the
/// configured <c>levels</c>.
/// </summary>
internal readonly record struct ExtractedSection(string? HeadingId, string Heading, string Text, string Code);

/// <summary>
/// The extracted title fallback and sections of an HTML page.
/// </summary>
internal readonly record struct ExtractedPage(string? Title, List<ExtractedSection> Sections);

/// <summary>
/// Extracts searchable text and heading-delimited sections from HTML with a single forward scan (no DOM allocation,
/// AOT safe). Respects <c>data-search-body</c> (else <c>&lt;main&gt;</c>, else <c>&lt;body&gt;</c>, else the full
/// fragment), indexes the hidden source of diagrams (<c>&lt;pre class="mermaid" hidden&gt;</c>) as code, skips <c>data-search-ignore</c>, <c>aria-hidden="true"</c>, <c>hidden</c>, configured CSS classes, and
/// non-content elements, and separates prose text from <c>&lt;pre&gt;</c> code blocks.
/// </summary>
internal static class HtmlSearchExtractor
{
    private static readonly HashSet<string> VoidElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr",
    };

    private static readonly HashSet<string> RawTextElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "textarea",
    };

    private static readonly HashSet<string> SkippedElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "noscript", "template", "svg", "annotation", "canvas", "iframe", "button", "select", "textarea",
    };

    private static readonly HashSet<string> BlockElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "address", "article", "aside", "blockquote", "br", "dd", "details", "dialog", "div", "dl", "dt",
        "fieldset", "figcaption", "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6", "header",
        "hgroup", "hr", "li", "main", "nav", "ol", "p", "pre", "section", "summary", "table", "tbody", "td",
        "tfoot", "th", "thead", "tr", "ul",
    };

    private enum ScopeMode
    {
        All,
        BodyTag,
        MainTag,
        SearchBodyAttribute,
    }

    private readonly record struct OpenTag(
        string Name,
        bool OpenedScope,
        bool OpenedIgnore,
        bool OpenedPre,
        bool OpenedTitleTag,
        int HeadingLevel);

    public static ExtractedPage Extract(
        string html,
        ImmutableArray<int> levels,
        bool indexCode,
        IReadOnlySet<string> ignoreClasses)
    {
        var scopeMode = DetectScopeMode(html);
        var scopeDepth = scopeMode == ScopeMode.All ? 1 : 0;
        var ignoreDepth = 0;
        var preDepth = 0;
        var inHtmlTitle = false;

        var activeHeadingLevel = 0;
        string? activeHeadingId = null;
        var activeHeadingBuffer = new StringBuilder();

        string? htmlTitle = null;
        string? firstH1 = null;
        var htmlTitleBuffer = new StringBuilder();

        var sections = new List<ExtractedSection>();
        string? currentHeadingId = null;
        var currentHeading = "";
        var currentText = new StringBuilder();
        var currentCode = new StringBuilder();

        // Heading hierarchy stack for breadcrumb labels (e.g. "Options › boost").
        var headingStack = new List<(int Depth, string Text)>();
        var openTags = new Stack<OpenTag>();

        var i = 0;
        var len = html.Length;

        while (i < len)
        {
            var lt = html.IndexOf('<', i);

            if (lt < 0)
            {
                AppendText(html.AsSpan(i));
                break;
            }

            if (lt > i)
            {
                AppendText(html.AsSpan(i, lt - i));
            }

            // HTML comment: <!-- ... -->
            if (lt + 3 < len && html[lt + 1] == '!' && html[lt + 2] == '-' && html[lt + 3] == '-')
            {
                var close = html.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                i = close < 0 ? len : close + 3;
                continue;
            }

            // DOCTYPE or processing instruction: <! ... > or <? ... >
            if (lt + 1 < len && html[lt + 1] is '!' or '?')
            {
                var close = html.IndexOf('>', lt + 2);
                i = close < 0 ? len : close + 1;
                continue;
            }

            // Closing tag: </name>
            if (lt + 1 < len && html[lt + 1] == '/')
            {
                var close = html.IndexOf('>', lt + 2);
                if (close < 0)
                {
                    break;
                }

                var nameSpan = html.AsSpan(lt + 2, close - (lt + 2)).Trim();
                if (!nameSpan.IsEmpty)
                {
                    CloseTag(nameSpan);
                }

                i = close + 1;
                continue;
            }

            // Opening tag: <name ...>
            if (!TryParseOpenTag(html, lt, out var tagName, out var tagEnd, out var selfClosing, out var hasSearchBody, out var ignored, out var id))
            {
                // Stray '<' in text.
                AppendText(html.AsSpan(lt, 1));
                i = lt + 1;
                continue;
            }

            // Raw-text elements (<script>, <style>, <textarea>): skip straight to matching closing tag.
            if (!selfClosing && RawTextElements.Contains(tagName))
            {
                i = SkipRawTextElement(html, tagEnd, tagName);
                continue;
            }

            if (BlockElements.Contains(tagName))
            {
                AppendBoundary();
            }

            var isVoid = selfClosing || VoidElements.Contains(tagName);
            var openedScope = scopeMode switch
            {
                ScopeMode.SearchBodyAttribute => hasSearchBody,
                ScopeMode.MainTag => tagName.Equals("main", StringComparison.OrdinalIgnoreCase),
                ScopeMode.BodyTag => tagName.Equals("body", StringComparison.OrdinalIgnoreCase),
                _ => false,
            };

            var openedIgnore = ignored
                || SkippedElements.Contains(tagName)
                || (scopeMode == ScopeMode.BodyTag && tagName.Equals("nav", StringComparison.OrdinalIgnoreCase));

            var openedPre = tagName.Equals("pre", StringComparison.OrdinalIgnoreCase);
            // Not the <title> of an SVG.
            var openedTitleTag = htmlTitle is null && ignoreDepth == 0 && tagName.Equals("title", StringComparison.OrdinalIgnoreCase);
            var headingLevel = (scopeDepth > 0 && ignoreDepth == 0 && preDepth == 0 && activeHeadingLevel == 0)
                ? GetHeadingLevel(tagName)
                : 0;

            if (isVoid)
            {
                i = tagEnd;
                continue;
            }

            if (openedScope)
            {
                scopeDepth++;
            }

            if (openedIgnore)
            {
                ignoreDepth++;
            }

            if (openedPre)
            {
                preDepth++;
            }

            if (openedTitleTag)
            {
                inHtmlTitle = true;
                htmlTitleBuffer.Clear();
            }

            if (headingLevel > 0)
            {
                activeHeadingLevel = headingLevel;
                activeHeadingId = id;
                activeHeadingBuffer.Clear();
            }

            openTags.Push(new OpenTag(tagName, openedScope, openedIgnore, openedPre, openedTitleTag, headingLevel));
            i = tagEnd;
        }

        FlushSection();

        return new ExtractedPage(firstH1 ?? htmlTitle, sections);

        void AppendText(ReadOnlySpan<char> raw)
        {
            if (raw.IsEmpty)
            {
                return;
            }

            if (inHtmlTitle)
            {
                AppendDecoded(htmlTitleBuffer, raw);
                return;
            }

            if (scopeDepth <= 0 || ignoreDepth > 0)
            {
                return;
            }

            if (activeHeadingLevel > 0)
            {
                AppendDecoded(activeHeadingBuffer, raw);
                return;
            }

            if (preDepth > 0)
            {
                if (indexCode)
                {
                    AppendDecoded(currentCode, raw);
                }

                return;
            }

            AppendDecoded(currentText, raw);
        }

        void AppendBoundary()
        {
            if (scopeDepth <= 0 || ignoreDepth > 0)
            {
                return;
            }

            if (activeHeadingLevel > 0)
            {
                AppendSpace(activeHeadingBuffer);
            }
            else if (preDepth > 0)
            {
                if (indexCode)
                {
                    AppendSpace(currentCode);
                }
            }
            else
            {
                AppendSpace(currentText);
            }
        }

        void CloseTag(ReadOnlySpan<char> closingName)
        {
            if (BlockElements.Contains(closingName.ToString()))
            {
                AppendBoundary();
            }

            // Pop until the matching open tag (tolerates unclosed inner tags like <li> or <p>).
            var found = false;

            foreach (var frame in openTags)
            {
                if (closingName.Equals(frame.Name, StringComparison.OrdinalIgnoreCase))
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                return;
            }

            while (openTags.Count > 0)
            {
                var frame = openTags.Pop();

                if (frame.OpenedTitleTag)
                {
                    inHtmlTitle = false;
                    var text = htmlTitleBuffer.ToString().Trim();
                    if (text.Length > 0)
                    {
                        htmlTitle = text;
                    }
                }

                if (frame.HeadingLevel > 0)
                {
                    FinishHeading(frame.HeadingLevel, activeHeadingId, activeHeadingBuffer.ToString().Trim());
                    activeHeadingLevel = 0;
                    activeHeadingId = null;
                    activeHeadingBuffer.Clear();
                }

                if (frame.OpenedPre)
                {
                    preDepth--;
                }

                if (frame.OpenedIgnore)
                {
                    ignoreDepth--;
                }

                if (frame.OpenedScope)
                {
                    scopeDepth--;
                }

                if (closingName.Equals(frame.Name, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
            }
        }

        void FinishHeading(int level, string? id, string text)
        {
            if (level == 1 && firstH1 is null && text.Length > 0)
            {
                firstH1 = text;
            }

            if (levels.Contains(level))
            {
                FlushSection();

                while (headingStack.Count > 0 && headingStack[^1].Depth >= level)
                {
                    headingStack.RemoveAt(headingStack.Count - 1);
                }

                if (text.Length > 0)
                {
                    headingStack.Add((level, text));
                }

                currentHeadingId = string.IsNullOrEmpty(id) ? null : id;
                currentHeading = headingStack.Count switch
                {
                    0 => "",
                    1 => headingStack[0].Text,
                    _ => string.Join(" › ", headingStack.Select(static x => x.Text)),
                };
            }
            else if (level != 1 && text.Length > 0)
            {
                // Headings outside 'levels' (and not the main h1 title) stay in the current section's prose.
                AppendSpace(currentText);
                currentText.Append(text);
                AppendSpace(currentText);
            }
        }

        void FlushSection()
        {
            var text = currentText.ToString().Trim();
            var code = currentCode.ToString().Trim();

            if (currentHeading.Length > 0 || text.Length > 0 || code.Length > 0)
            {
                sections.Add(new ExtractedSection(currentHeadingId, currentHeading, text, code));
            }

            currentText.Clear();
            currentCode.Clear();
        }

        bool TryParseOpenTag(
            string source,
            int start,
            out string name,
            out int end,
            out bool selfClosing,
            out bool hasSearchBody,
            out bool ignored,
            out string? id)
        {
            name = "";
            end = start;
            selfClosing = false;
            hasSearchBody = false;
            ignored = false;
            id = null;

            var p = start + 1;
            if (p >= source.Length || !char.IsAsciiLetter(source[p]))
            {
                return false;
            }

            var nameStart = p;
            while (p < source.Length && (char.IsAsciiLetterOrDigit(source[p]) || source[p] is '-' or '_' or ':'))
            {
                p++;
            }

            name = source[nameStart..p];

            while (p < source.Length)
            {
                while (p < source.Length && char.IsWhiteSpace(source[p]))
                {
                    p++;
                }

                if (p >= source.Length)
                {
                    return false;
                }

                if (source[p] == '>')
                {
                    end = p + 1;
                    return true;
                }

                if (source[p] == '/' && p + 1 < source.Length && source[p + 1] == '>')
                {
                    selfClosing = true;
                    end = p + 2;
                    return true;
                }

                var attrStart = p;
                while (p < source.Length && !char.IsWhiteSpace(source[p]) && source[p] is not '=' and not '>' and not '/')
                {
                    p++;
                }

                if (p == attrStart)
                {
                    p++;
                    continue;
                }

                var attrName = source.AsSpan(attrStart, p - attrStart);

                while (p < source.Length && char.IsWhiteSpace(source[p]))
                {
                    p++;
                }

                ReadOnlySpan<char> attrValue = default;
                var hasValue = false;

                if (p < source.Length && source[p] == '=')
                {
                    p++;
                    while (p < source.Length && char.IsWhiteSpace(source[p]))
                    {
                        p++;
                    }

                    if (p < source.Length && source[p] is '"' or '\'')
                    {
                        var quote = source[p++];
                        var valStart = p;
                        var closeQuote = source.IndexOf(quote, p);
                        if (closeQuote < 0)
                        {
                            return false;
                        }

                        attrValue = source.AsSpan(valStart, closeQuote - valStart);
                        hasValue = true;
                        p = closeQuote + 1;
                    }
                    else
                    {
                        var valStart = p;
                        while (p < source.Length && !char.IsWhiteSpace(source[p]) && source[p] != '>')
                        {
                            p++;
                        }

                        attrValue = source.AsSpan(valStart, p - valStart);
                        hasValue = true;
                    }
                }

                if (attrName.Equals("data-search-body", StringComparison.OrdinalIgnoreCase))
                {
                    hasSearchBody = true;
                }
                else if (attrName.Equals("data-search-ignore", StringComparison.OrdinalIgnoreCase)
                    || attrName.Equals("hidden", StringComparison.OrdinalIgnoreCase))
                {
                    // The source of a diagram, which its SVG shows.
                    if ((!hasValue || !attrValue.Equals("false", StringComparison.OrdinalIgnoreCase)) && !source.AsSpan(start).StartsWith(Markdown.RenderedMarkup.SourceTag))
                    {
                        ignored = true;
                    }
                }
                else if (attrName.Equals("aria-hidden", StringComparison.OrdinalIgnoreCase))
                {
                    if (hasValue && attrValue.Equals("true", StringComparison.OrdinalIgnoreCase))
                    {
                        ignored = true;
                    }
                }
                else if (attrName.Equals("id", StringComparison.OrdinalIgnoreCase) && hasValue)
                {
                    id = DecodeIfNeeded(attrValue);
                }
                else if (attrName.Equals("class", StringComparison.OrdinalIgnoreCase) && hasValue && ignoreClasses.Count > 0)
                {
                    if (HasIgnoredClass(attrValue, ignoreClasses))
                    {
                        ignored = true;
                    }
                }
            }

            return false;
        }
    }

    private static ScopeMode DetectScopeMode(string html)
    {
        var hasMain = false;
        var hasBody = false;
        var i = 0;

        while ((i = html.IndexOf('<', i)) >= 0)
        {
            if (i + 3 < html.Length && html[i + 1] == '!' && html[i + 2] == '-' && html[i + 3] == '-')
            {
                var close = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                i = close < 0 ? html.Length : close + 3;
                continue;
            }

            var p = i + 1;
            if (p < html.Length && char.IsAsciiLetter(html[p]))
            {
                var nameStart = p;
                while (p < html.Length && (char.IsAsciiLetterOrDigit(html[p]) || html[p] is '-' or '_' or ':'))
                {
                    p++;
                }

                var tagName = html.AsSpan(nameStart, p - nameStart);
                var tagEnd = FindTagEnd(html, p);
                if (tagEnd < 0)
                {
                    break;
                }

                if (RawTextElements.Contains(tagName.ToString()))
                {
                    i = SkipRawTextElement(html, tagEnd, tagName.ToString());
                    continue;
                }

                if (tagName.Equals("main", StringComparison.OrdinalIgnoreCase))
                {
                    hasMain = true;
                }
                else if (tagName.Equals("body", StringComparison.OrdinalIgnoreCase))
                {
                    hasBody = true;
                }

                if (p < tagEnd - 1 && html.AsSpan(p, tagEnd - 1 - p).Contains("data-search-body", StringComparison.OrdinalIgnoreCase))
                {
                    if (TagHasAttribute(html.AsSpan(p, tagEnd - 1 - p), "data-search-body"))
                    {
                        return ScopeMode.SearchBodyAttribute;
                    }
                }

                i = tagEnd;
                continue;
            }

            i++;
        }

        return hasMain ? ScopeMode.MainTag
            : hasBody ? ScopeMode.BodyTag
            : ScopeMode.All;
    }

    private static int FindTagEnd(string html, int start)
    {
        var p = start;
        while (p < html.Length)
        {
            var c = html[p];
            if (c == '>')
            {
                return p + 1;
            }

            if (c is '"' or '\'')
            {
                var close = html.IndexOf(c, p + 1);
                if (close < 0)
                {
                    return -1;
                }

                p = close + 1;
                continue;
            }

            p++;
        }

        return -1;
    }

    private static bool TagHasAttribute(ReadOnlySpan<char> attrs, string target)
    {
        var p = 0;
        while (p < attrs.Length)
        {
            while (p < attrs.Length && char.IsWhiteSpace(attrs[p]))
            {
                p++;
            }

            if (p >= attrs.Length || attrs[p] == '/')
            {
                break;
            }

            var start = p;
            while (p < attrs.Length && !char.IsWhiteSpace(attrs[p]) && attrs[p] is not '=' and not '/')
            {
                p++;
            }

            if (attrs[start..p].Equals(target, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            while (p < attrs.Length && char.IsWhiteSpace(attrs[p]))
            {
                p++;
            }

            if (p < attrs.Length && attrs[p] == '=')
            {
                p++;
                while (p < attrs.Length && char.IsWhiteSpace(attrs[p]))
                {
                    p++;
                }

                if (p < attrs.Length && attrs[p] is '"' or '\'')
                {
                    var quote = attrs[p++];
                    var close = attrs[p..].IndexOf(quote);
                    if (close < 0)
                    {
                        break;
                    }

                    p += close + 1;
                }
                else
                {
                    while (p < attrs.Length && !char.IsWhiteSpace(attrs[p]))
                    {
                        p++;
                    }
                }
            }
        }

        return false;
    }

    private static int SkipRawTextElement(string html, int start, string tagName)
    {
        var needle = "</" + tagName;
        var pos = start;

        while ((pos = html.IndexOf(needle, pos, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var after = pos + needle.Length;
            if (after < html.Length && (char.IsWhiteSpace(html[after]) || html[after] == '>'))
            {
                var close = html.IndexOf('>', after);
                return close < 0 ? html.Length : close + 1;
            }

            pos = after;
        }

        return html.Length;
    }

    private static int GetHeadingLevel(string tagName)
    {
        return tagName.Length == 2 && (tagName[0] is 'h' or 'H') && tagName[1] is >= '1' and <= '6'
            ? tagName[1] - '0'
            : 0;
    }

    private static bool HasIgnoredClass(ReadOnlySpan<char> classAttr, IReadOnlySet<string> ignoreClasses)
    {
        var p = 0;
        while (p < classAttr.Length)
        {
            while (p < classAttr.Length && char.IsWhiteSpace(classAttr[p]))
            {
                p++;
            }

            if (p >= classAttr.Length)
            {
                break;
            }

            var start = p;
            while (p < classAttr.Length && !char.IsWhiteSpace(classAttr[p]))
            {
                p++;
            }

            if (ignoreClasses.Contains(classAttr[start..p].ToString()))
            {
                return true;
            }
        }

        return false;
    }

    private static string DecodeIfNeeded(ReadOnlySpan<char> value)
    {
        return value.Contains('&') ? WebUtility.HtmlDecode(value.ToString()) : value.ToString();
    }

    private static void AppendDecoded(StringBuilder target, ReadOnlySpan<char> raw)
    {
        var text = raw.Contains('&') ? WebUtility.HtmlDecode(raw.ToString()).AsSpan() : raw;

        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                AppendSpace(target);
            }
            else
            {
                target.Append(c);
            }
        }
    }

    private static void AppendSpace(StringBuilder target)
    {
        if (target.Length > 0 && target[^1] != ' ')
        {
            target.Append(' ');
        }
    }
}
