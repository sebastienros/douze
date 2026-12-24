using System.Globalization;
using System.Text;

namespace Douze.Bench;

/// <summary>
/// A blog of N posts of about 3 KB with 3 tags each out of M: a paginated post list with excerpts, a paginated page per
/// tag, the list of tags, a page per month, related, previous and next posts in the layout, a full content feed, and
/// a feed per tag. With <c>features</c> false, the same posts without any of the pages, for the cost of the posts alone.
/// The content only depends on N and M, so two generations are identical.
/// </summary>
internal static class BlogSite
{
    private const string PostList = """
        {%- for post in posts %}<article><h2><a href="{{ post.url }}">{{ post.data.title }}</a></h2>{{ post | excerpt }}</article>{% endfor %}
        {% if pagination.page.next %}<a href="{{ pagination.page.next.href }}">Next</a>{% endif %}
        """;

    public static void Generate(string outDir, int posts, int tags, bool features)
    {
        var root = Path.GetFullPath(outDir);

        if (Directory.Exists(root))
        {
            throw new BenchException($"'{root}' exists already: give another folder, or delete it");
        }

        void Write(string path, string content) => SyntheticSite.Write(root, path, content);

        Write("_data/site.yml", "title: Bench blog\nurl: https://example.com\nauthor: Ada\n");
        Write("_data/layout.yml", "base.html\n");
        Write("_includes/base.html", "<!doctype html><html lang=\"en\"><head><title>{{ title }} | {{ site.title }}</title></head><body>{{ content }}</body></html>\n");
        Write("_includes/post.html", "---\nlayout: base.html\n---\n<article><h1>{{ title }}</h1>{{ content }}</article>\n" + (features ? """
            {%- assign topics = tags | terms: "tags" %}{% for t in topics %}<a href="/tags/{{ t.slug }}/">{{ t.label }}</a> {% endfor %}
            {%- assign newer = collections.post | next_item %}{% if newer %}<a href="{{ newer.url }}">{{ newer.data.title }}</a>{% endif %}
            {%- assign older = collections.post | previous_item %}{% if older %}<a href="{{ older.url }}">{{ older.data.title }}</a>{% endif %}
            {%- assign related = collections | related: 3 %}{% for post in related %}<a href="{{ post.url }}">{{ post.data.title }}</a>{% endfor %}
            """ : ""));
        Write("_content/posts/posts.yml", "layout: post.html\ncollection: post\n");

        if (features)
        {
            Write("_includes/post-list.html", PostList);
            Write("_content/blog.html", "---\ntitle: Blog\npagination: { data: collections.post, size: 10, reverse: true, alias: posts }\n---\n{% include 'post-list.html' %}");
            Write("_content/tag.html", "---\ntitle: \"{{ pagination.group.label }}\"\npagination: { data: collections.post, by: tags, size: 10, reverse: true, alias: posts }\npermalink: /tags/{{ pagination.group.slug }}/\n---\n{% include 'post-list.html' %}");
            Write("_content/tags.html", "---\ntitle: Tags\n---\n{% assign tags = collections.post | group_by: 'tags' %}{% for t in tags %}<a href=\"/tags/{{ t.slug }}/\">{{ t.label }}</a> {{ t.size }} {% endfor %}");
            Write("_content/archive.html", "---\ntitle: \"{{ pagination.group.name }}\"\npagination: { data: collections.post, by: date, format: '%Y/%m', reverse: true }\n---\n{% for post in pagination.items %}<a href=\"{{ post.url }}\">{{ post.data.title }}</a>{% endfor %}");
            Write("_content/feed.xml.liquid", "{{ collections.post | feed: 'atom', content: 'full' }}");
            Write("_content/tag-feed.xml.liquid", "---\npagination: { data: collections.post, by: tags }\npermalink: /tags/{{ pagination.group.slug }}/feed.xml\n---\n{{ pagination.items | feed: 'rss' }}");
        }

        for (var i = 0; i < posts; i++)
        {
            var random = new Random(i);
            var date = new DateTime(2016, 1, 1, 8, 0, 0, DateTimeKind.Utc).AddHours(i * 87_600L / posts);
            var body = new StringBuilder();

            body.Append(CultureInfo.InvariantCulture, $"---\ntitle: Post {i}\ndate: {date:yyyy-MM-dd'T'HH:mm:ss'Z'}\ntags: [{string.Join(", ", Enumerable.Range(0, 3).Select(_ => $"tag-{random.Next(tags)}").Distinct())}]\n---\n");
            body.Append(SyntheticSite.Sentence(random, 40)).Append("\n\n<!-- more -->\n\n");

            for (var p = 0; p < 6; p++)
            {
                body.Append(CultureInfo.InvariantCulture, $"## Part {p}\n\n{SyntheticSite.Sentence(random, 70)} [link](/posts/post-{random.Next(posts):D5}/)\n\n");
            }

            Write($"_content/posts/post-{i:D5}.md", body.ToString());
        }

        Console.WriteLine($"blog with {posts} posts and {tags} tags written to {root}");
    }
}
