namespace Douze.Sitemap;

/// <summary>
/// A page of a sitemap: its absolute, percent-encoded url, the optional values of the protocol, already formatted, and
/// its translations, itself included, shared by all of them.
/// </summary>
internal sealed class SitemapEntry(string location)
{
    public string Location { get; } = location;

    public string? LastModified { get; set; }

    public string? ChangeFrequency { get; set; }

    public string? Priority { get; set; }

    public IReadOnlyList<(string Language, string Location)>? Alternates { get; set; }
}
