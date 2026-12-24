namespace Douze.Feeds;

/// <summary>
/// A feed: what the <c>feed</c> filter writes as RSS, Atom or JSON Feed (<see cref="FeedWriter"/>). Every url is
/// absolute; <c>Url</c> is the page the feed is about, <c>FeedUrl</c> the feed itself.
/// </summary>
internal sealed record Feed(string Title, string? Description, string Url, string FeedUrl, string? Language, IReadOnlyList<FeedAuthor> Authors, IReadOnlyList<FeedEntry> Entries);

internal sealed record FeedAuthor(string Name, string? Url);

/// <summary>
/// A post of a feed. <c>Id</c> is a URI that never changes, its url or its <c>guid</c>; <c>Summary</c> (the excerpt) and
/// <c>Content</c> (the whole post) are HTML.
/// </summary>
internal sealed record FeedEntry(string Id, string Url, string Title, DateTimeOffset Date, DateTimeOffset Updated, string? Summary, string? Content, IReadOnlyList<FeedAuthor> Authors, IReadOnlyList<string> Categories);
