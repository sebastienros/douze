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
    internal static readonly HashSet<string> VoidElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr",
    };

    internal static readonly HashSet<string> RawTextElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "textarea",
    };

    private static readonly HashSet<string> SkippedElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "noscript", "template", "svg", "canvas", "iframe", "button", "select", "textarea",
    };

    private static readonly HashSet<string> BlockElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "address", "article", "aside", "blockquote", "br", "dd", "details", "dialog", "div", "dl", "dt",
        "fieldset", "figcaption", "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6", "header",
        "hgroup", "hr", "li", "main", "nav", "ol", "p", "pre", "section", "summary", "table", "tbody", "td",
        "tfoot", "th", "thead", "tr", "ul",
    };

    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> VoidLookup = VoidElements.GetAlternateLookup<ReadOnlySpan<char>>();
    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> RawTextLookup = RawTextElements.GetAlternateLookup<ReadOnlySpan<char>>();
    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> SkippedLookup = SkippedElements.GetAlternateLookup<ReadOnlySpan<char>>();
    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> BlockLookup = BlockElements.GetAlternateLookup<ReadOnlySpan<char>>();

    private enum ScopeMode
    {
        All,
        BodyTag,
        MainTag,
        SearchBodyAttribute,
    }

    private readonly record struct OpenTag(
        int NameStart,
        int NameLength,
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
        var levelMask = 0;

        for (var l = 0; l < levels.Length; l++)
        {
            var lvl = levels[l];

            if ((uint)lvl <= 6)
            {
                levelMask |= 1 << lvl;
            }
        }

        var hasIgnoreClasses = ignoreClasses.Count > 0;
        var ignoreClassSet = ignoreClasses as HashSet<string>;
        var hasIgnoreLookup = ignoreClassSet != null && ignoreClassSet.TryGetAlternateLookup<ReadOnlySpan<char>>(out _);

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
        var openTags = new List<OpenTag>(32);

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
            if (!TryParseOpenTag(html, lt, out var tagNameStart, out var tagNameLength, out var tagEnd, out var selfClosing, out var hasSearchBody, out var ignored, out var id))
            {
                // Stray '<' in text.
                AppendText(html.AsSpan(lt, 1));
                i = lt + 1;
                continue;
            }

            var tagName = html.AsSpan(tagNameStart, tagNameLength);

            // Raw-text elements (<script>, <style>, <textarea>): skip straight to matching closing tag.
            if (!selfClosing && tagNameLength is 5 or 6 or 8 && RawTextLookup.Contains(tagName))
            {
                i = SkipRawTextElement(html, tagEnd, tagName);
                continue;
            }

            if (BlockLookup.Contains(tagName))
            {
                AppendBoundary();
            }

            var isVoid = selfClosing || VoidLookup.Contains(tagName);
            var openedScope = scopeMode switch
            {
                ScopeMode.SearchBodyAttribute => hasSearchBody,
                ScopeMode.MainTag => tagNameLength == 4 && tagName.Equals("main", StringComparison.OrdinalIgnoreCase),
                ScopeMode.BodyTag => tagNameLength == 4 && tagName.Equals("body", StringComparison.OrdinalIgnoreCase),
                _ => false,
            };

            var openedIgnore = ignored
                || SkippedLookup.Contains(tagName)
                || (scopeMode == ScopeMode.BodyTag && tagNameLength == 3 && tagName.Equals("nav", StringComparison.OrdinalIgnoreCase));

            var openedPre = tagNameLength == 3 && tagName.Equals("pre", StringComparison.OrdinalIgnoreCase);
            // Not the <title> of an SVG.
            var openedTitleTag = htmlTitle is null && ignoreDepth == 0 && tagNameLength == 5 && tagName.Equals("title", StringComparison.OrdinalIgnoreCase);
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

            openTags.Add(new OpenTag(tagNameStart, tagNameLength, openedScope, openedIgnore, openedPre, openedTitleTag, headingLevel));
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
            if (BlockLookup.Contains(closingName))
            {
                AppendBoundary();
            }

            // Search from top of stack (most closing tags match the very top frame).
            var matchIndex = -1;

            for (var idx = openTags.Count - 1; idx >= 0; idx--)
            {
                var frame = openTags[idx];

                if (frame.NameLength == closingName.Length
                    && closingName.Equals(html.AsSpan(frame.NameStart, frame.NameLength), StringComparison.OrdinalIgnoreCase))
                {
                    matchIndex = idx;
                    break;
                }
            }

            if (matchIndex < 0)
            {
                return;
            }

            for (var idx = openTags.Count - 1; idx >= matchIndex; idx--)
            {
                var frame = openTags[idx];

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
            }

            openTags.RemoveRange(matchIndex, openTags.Count - matchIndex);
        }

        void FinishHeading(int level, string? id, string text)
        {
            if (level == 1 && firstH1 is null && text.Length > 0)
            {
                firstH1 = text;
            }

            if ((levelMask & (1 << level)) != 0)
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
            var text = currentText.Length == 0 ? "" : currentText.ToString().Trim();
            var code = currentCode.Length == 0 ? "" : currentCode.ToString().Trim();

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
            out int nameStart,
            out int nameLength,
            out int end,
            out bool selfClosing,
            out bool hasSearchBody,
            out bool ignored,
            out string? id)
        {
            nameStart = 0;
            nameLength = 0;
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

            nameStart = p;
            while (p < source.Length && (char.IsAsciiLetterOrDigit(source[p]) || source[p] is '-' or '_' or ':'))
            {
                p++;
            }

            nameLength = p - nameStart;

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

                switch (attrName.Length)
                {
                    case 2:
                        if (hasValue && attrName.Equals("id", StringComparison.OrdinalIgnoreCase))
                        {
                            id = DecodeIfNeeded(attrValue);
                        }

                        break;

                    case 5:
                        if (hasValue && hasIgnoreClasses && attrName[0] is 'c' or 'C' && attrName.Equals("class", StringComparison.OrdinalIgnoreCase))
                        {
                            if (HasIgnoredClass(attrValue, ignoreClasses, ignoreClassSet, hasIgnoreLookup))
                            {
                                ignored = true;
                            }
                        }

                        break;

                    case 6:
                        if (attrName[0] is 'h' or 'H' && attrName.Equals("hidden", StringComparison.OrdinalIgnoreCase))
                        {
                            // The source of a diagram, which its SVG shows.
                            if ((!hasValue || !attrValue.Equals("false", StringComparison.OrdinalIgnoreCase)) && !source.AsSpan(start).StartsWith(Markdown.RenderedMarkup.SourceTag))
                            {
                                ignored = true;
                            }
                        }

                        break;

                    case 11:
                        if (hasValue && attrName[0] is 'a' or 'A' && attrName.Equals("aria-hidden", StringComparison.OrdinalIgnoreCase))
                        {
                            if (attrValue.Equals("true", StringComparison.OrdinalIgnoreCase))
                            {
                                ignored = true;
                            }
                        }

                        break;

                    case 16:
                        if (attrName[0] is 'd' or 'D' && attrName.Equals("data-search-body", StringComparison.OrdinalIgnoreCase))
                        {
                            hasSearchBody = true;
                        }

                        break;

                    case 18:
                        if (attrName[0] is 'd' or 'D' && attrName.Equals("data-search-ignore", StringComparison.OrdinalIgnoreCase))
                        {
                            // The source of a diagram, which its SVG shows.
                            if ((!hasValue || !attrValue.Equals("false", StringComparison.OrdinalIgnoreCase)) && !source.AsSpan(start).StartsWith(Markdown.RenderedMarkup.SourceTag))
                            {
                                ignored = true;
                            }
                        }

                        break;
                }
            }

            return false;
        }
    }

    private static ScopeMode DetectScopeMode(string html)
    {
        var checkSearchBody = html.Contains("data-search-body", StringComparison.OrdinalIgnoreCase);
        var checkMain = html.Contains("<main", StringComparison.OrdinalIgnoreCase);
        var checkBody = html.Contains("<body", StringComparison.OrdinalIgnoreCase);

        if (!checkSearchBody && !checkMain && !checkBody)
        {
            return ScopeMode.All;
        }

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

                if (tagName.Length is 5 or 6 or 8 && RawTextLookup.Contains(tagName))
                {
                    i = SkipRawTextElement(html, tagEnd, tagName);
                    continue;
                }

                if (checkMain && tagName.Length == 4 && tagName.Equals("main", StringComparison.OrdinalIgnoreCase))
                {
                    if (!checkSearchBody)
                    {
                        return ScopeMode.MainTag;
                    }

                    hasMain = true;
                }
                else if (checkBody && tagName.Length == 4 && tagName.Equals("body", StringComparison.OrdinalIgnoreCase))
                {
                    if (!checkSearchBody && !checkMain)
                    {
                        return ScopeMode.BodyTag;
                    }

                    hasBody = true;
                }

                if (checkSearchBody && p < tagEnd - 1 && html.AsSpan(p, tagEnd - 1 - p).Contains("data-search-body", StringComparison.OrdinalIgnoreCase))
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

    private static int SkipRawTextElement(string html, int start, ReadOnlySpan<char> tagName)
    {
        var needle = tagName.Length switch
        {
            5 => "</style",
            6 => "</script",
            _ => "</textarea",
        };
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

    private static int GetHeadingLevel(ReadOnlySpan<char> tagName)
    {
        return tagName.Length == 2 && (tagName[0] is 'h' or 'H') && tagName[1] is >= '1' and <= '6'
            ? tagName[1] - '0'
            : 0;
    }

    private static bool HasIgnoredClass(ReadOnlySpan<char> classAttr, IReadOnlySet<string> ignoreClasses, HashSet<string>? hashSet, bool hasLookup)
    {
        var p = 0;

        if (hasLookup)
        {
            var lookup = hashSet!.GetAlternateLookup<ReadOnlySpan<char>>();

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

                if (lookup.Contains(classAttr[start..p]))
                {
                    return true;
                }
            }

            return false;
        }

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
        var pos = 0;

        while (pos < text.Length)
        {
            if (char.IsWhiteSpace(text[pos]))
            {
                AppendSpace(target);
                pos++;

                while (pos < text.Length && char.IsWhiteSpace(text[pos]))
                {
                    pos++;
                }
            }
            else
            {
                var start = pos;
                pos++;

                while (pos < text.Length && !char.IsWhiteSpace(text[pos]))
                {
                    pos++;
                }

                target.Append(text[start..pos]);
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
