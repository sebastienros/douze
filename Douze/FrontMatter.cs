using Douze.Nodes;
using Douze.Workflow.Yaml;

namespace Douze;

/// <summary>
/// Splits the YAML (<c>---</c>) or TOML (<c>+++</c>) front matter block from the rest of a file.
/// </summary>
internal static class FrontMatter
{
    private enum Format
    {
        None,
        Yaml,
        Toml,
    }

    /// <summary>
    /// Returns the front matter values (empty when there is no front matter) and the content without the block.
    /// </summary>
    /// <exception cref="YamlSyntaxException">The front matter is not valid YAML; the position is in <paramref name="text"/>.</exception>
    /// <exception cref="TomlSyntaxException">The front matter is not valid TOML; the position is in <paramref name="text"/>.</exception>
    public static (NodeObject Values, string Content) Parse(string text)
    {
        var (rawBlock, content, format, blockStart) = SplitCore(text);

        if (format == Format.None || string.IsNullOrWhiteSpace(rawBlock))
        {
            return (new NodeObject(), content);
        }

        if (format == Format.Toml)
        {
            try
            {
                return (TomlHelper.Parse(rawBlock), content);
            }
            catch (TomlSyntaxException e)
            {
                // The position in the file rather than in the block.
                var startLine = text.AsSpan(0, blockStart).Count('\n');
                throw new TomlSyntaxException(e.Reason, startLine + e.Line, e.Column);
            }
        }

        var frontMatter = rawBlock.Trim();
        Node? node;

        try
        {
            node = YamlHelper.Parse(frontMatter);
        }
        catch (YamlSyntaxException e)
        {
            // The position in the file rather than in the block.
            var start = text.AsSpan(0, text.IndexOf(frontMatter, blockStart, StringComparison.Ordinal)).Count('\n');
            throw new YamlSyntaxException(e.Reason, start + e.Line, e.Column);
        }

        return node switch
        {
            NodeObject values => (values, content),
            null => (new NodeObject(), content),
            _ => throw new DouzeException("the front matter must be a mapping"),
        };
    }

    /// <summary>
    /// Returns the raw front matter (trimmed, empty when there is none) and the content without the block.
    /// </summary>
    public static (string FrontMatter, string Content) Split(string content)
    {
        var (rawBlock, body, format, _) = SplitCore(content);
        return format == Format.None ? ("", content) : (rawBlock.Trim(), body);
    }

    /// <summary>
    /// The strings of the front matter, at any depth, each with its top level key and the line of <paramref name="text"/>
    /// it starts at. None when the front matter is not valid, which <see cref="Parse"/> reports.
    /// </summary>
    public static List<(string Key, string Value, int Line)> Strings(string text)
    {
        var (rawBlock, _, format, blockStart) = SplitCore(text);
        var strings = new List<(string Key, string Value, int Line)>();
        var above = text.AsSpan(0, blockStart).Count('\n');

        try
        {
            if (format == Format.Toml)
            {
                TomlHelper.ReadStrings(rawBlock, (key, value, line) => strings.Add((key, value, above + line)));
            }
            else if (format == Format.Yaml && YamlElement.ParseAll(rawBlock) is [YamlMapping values, ..])
            {
                foreach (var (key, value) in values)
                {
                    Read((key as YamlValue)?.Value ?? "", value);
                }
            }
        }
        catch (Exception e) when (e is YamlSyntaxException or TomlSyntaxException)
        {
            return [];
        }

        return strings;

        void Read(string key, YamlElement element)
        {
            switch (element)
            {
                case YamlValue value:
                    strings.Add((key, value.Value, above + value.Line));
                    break;

                case YamlSequence items:
                    foreach (var item in items)
                    {
                        Read(key, item);
                    }

                    break;

                case YamlMapping entries:
                    foreach (var (_, value) in entries)
                    {
                        Read(key, value);
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// The position in <paramref name="text"/>, 1 based, of the item <paramref name="index"/> of a top level key, or of the
    /// value of the key when it is not a list. Null when the front matter does not have the key or is not valid.
    /// </summary>
    public static (int Line, int Column)? Locate(string text, string key, int index)
    {
        var (rawBlock, _, format, blockStart) = SplitCore(text);
        (int Line, int Column)? position = null;

        try
        {
            if (format == Format.Toml)
            {
                position = TomlHelper.Locate(rawBlock, key, index);
            }
            else if (format == Format.Yaml && YamlElement.ParseAll(rawBlock) is [YamlMapping values, ..]
                && values.FirstOrDefault(x => x.Key is YamlValue { Value: var name } && name == key).Value is { } value)
            {
                var item = value is YamlSequence items && index < items.Count ? items[index] : value;
                position = (item.Line, item.Column);
            }
        }
        catch (Exception e) when (e is YamlSyntaxException or TomlSyntaxException)
        {
            return null;
        }

        return position is var (line, column) ? (text.AsSpan(0, blockStart).Count('\n') + line, column) : null;
    }

    private static (string RawBlock, string Content, Format Format, int BlockStart) SplitCore(string content)
    {
        if (content.Length < 6)
        {
            return ("", content, Format.None, 0);
        }

        var fmStart = 0;

        while (fmStart < content.Length && char.IsWhiteSpace(content[fmStart]))
        {
            fmStart++;
        }

        if (fmStart + 6 > content.Length || (fmStart > 0 && content[fmStart - 1] != '\n'))
        {
            return ("", content, Format.None, 0);
        }

        var remaining = content.AsSpan(fmStart);
        string delimiter;
        Format format;

        if (remaining.StartsWith("---"))
        {
            delimiter = "---";
            format = Format.Yaml;
        }
        else if (remaining.StartsWith("+++"))
        {
            delimiter = "+++";
            format = Format.Toml;
        }
        else
        {
            return ("", content, Format.None, 0);
        }

        int blockStart;

        if (At(fmStart + 3) == '\n')
        {
            blockStart = fmStart + 4;
        }
        else if (At(fmStart + 3) == '\r' && At(fmStart + 4) == '\n')
        {
            blockStart = fmStart + 5;
        }
        else
        {
            return ("", content, Format.None, 0);
        }

        var searchFrom = blockStart;

        while (searchFrom <= content.Length - 3)
        {
            var fmEnd = content.IndexOf(delimiter, searchFrom, StringComparison.Ordinal);

            if (fmEnd == -1)
            {
                return ("", content, Format.None, 0);
            }

            if (content[fmEnd - 1] == '\n' && (At(fmEnd + 3) == '\n' || (At(fmEnd + 3) == '\r' && At(fmEnd + 4) == '\n')))
            {
                int docStart;

                if (fmEnd + 3 >= content.Length)
                {
                    docStart = content.Length;
                }
                else if (content[fmEnd + 3] == '\n')
                {
                    docStart = fmEnd + 4;
                }
                else
                {
                    docStart = fmEnd + 5;
                }

                return (content[blockStart..fmEnd], content[docStart..], format, blockStart);
            }

            searchFrom = fmEnd + 3;
        }

        return ("", content, Format.None, 0);

        char At(int index) => index < content.Length ? content[index] : '\n';
    }
}
