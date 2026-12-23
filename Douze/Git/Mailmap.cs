namespace Douze.Git;

/// <summary>
/// The <c>.mailmap</c> of a repository: the proper name and email of the names and emails found in its commits. Douze
/// applies it itself, since Git does not apply it to co-authors, and a change of the file then needs no new
/// <c>git log</c>.
/// </summary>
internal sealed class Mailmap
{
    public static readonly Mailmap Empty = new();

    // By lowercase email, then by lowercase name ("" for any name).
    private readonly Dictionary<string, Dictionary<string, (string? Name, string? Email)>> _entries = new(StringComparer.Ordinal);

    /// <summary>
    /// Parses lines of <c>Proper Name &lt;proper@email&gt; Commit Name &lt;commit@email&gt;</c>, where the proper name, the first
    /// email and the commit name may be missing. A line of another form is ignored, as Git does.
    /// </summary>
    public static Mailmap Parse(string text)
    {
        var map = new Mailmap();

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();

            if (line.Length == 0 || line[0] == '#' || !TryRead(line, out var name, out var email, out var rest))
            {
                continue;
            }

            string? properEmail = null;
            var commitName = "";

            if (TryRead(rest, out var secondName, out var secondEmail, out _))
            {
                properEmail = email;
                commitName = secondName;
                email = secondEmail;
            }

            var key = email.ToLowerInvariant();

            if (!map._entries.TryGetValue(key, out var names))
            {
                map._entries[key] = names = new(StringComparer.Ordinal);
            }

            var nameKey = commitName.ToLowerInvariant();
            names.TryGetValue(nameKey, out var previous);
            names[nameKey] = (name.Length > 0 ? name : previous.Name, properEmail ?? previous.Email);
        }

        return map;
    }

    private static bool TryRead(string text, out string name, out string email, out string rest)
    {
        var start = text.IndexOf('<');
        var end = start < 0 ? -1 : text.IndexOf('>', start);

        if (end < 0)
        {
            (name, email, rest) = ("", "", "");
            return false;
        }

        name = text[..start].Trim();
        email = text[(start + 1)..end].Trim();
        rest = text[(end + 1)..];
        return true;
    }

    public (string Name, string Email) Map(string name, string email)
    {
        if (!_entries.TryGetValue(email.ToLowerInvariant(), out var names)
            || (!names.TryGetValue(name.ToLowerInvariant(), out var entry) && !names.TryGetValue("", out entry)))
        {
            return (name, email);
        }

        return (entry.Name ?? name, entry.Email ?? email);
    }
}
