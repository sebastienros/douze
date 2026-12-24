using System.Collections.Immutable;
using Douze.Markdown;
using Douze.Nodes;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: headings</c>. Gives every heading of an HTML file an id, in one pass over the whole page so that the
/// headings of the page, of shortcodes and of includes share one set of ids: an existing <c>id</c> is kept, the others
/// are GitHub style slugs of their text (<see cref="Slugger"/>), <c>-1</c>, <c>-2</c>... for duplicates. Sets
/// <c>headings</c> (every heading: <c>depth</c>, <c>text</c>, <c>id</c>), <c>toc</c> (the headings of
/// <c>with.levels</c>, default <c>[2, 3]</c>, nested in <c>children</c>) and <c>page.heading</c> (the text of the first
/// <c>h1</c>). <c>with.anchors: true</c> appends an anchor link to each heading (<c>with.anchor-class</c>,
/// <c>with.anchor-label</c>, the screen reader text, where <c>{text}</c> is the heading's; <c>with.anchor-html</c>: the
/// visible content); with <c>with.wrapper-class</c> the heading
/// and its anchor are wrapped in <c>&lt;div class="&lt;wrapper&gt; level-hN"&gt;</c> instead, the anchor after the heading.
/// The text of a heading, and so its slug, leaves out the elements with a class of <c>with.ignore-classes</c>.
/// </summary>
internal sealed class HeadingsStep : Step, IMapStep
{
    private static readonly GlobSet HtmlFiles = GlobSet.Parse(["**/*.html"]);

    private readonly bool _anchors;
    private readonly string _encodedAnchorClass;
    private readonly string _anchorLabel;
    private readonly string _anchorHtml;
    private readonly string? _encodedWrapperClass;
    private readonly IReadOnlyList<string> _skipClasses;   // elements with these classes are not the page's content (components)
    private readonly IReadOnlyList<string> _ignoreClasses; // elements with these classes are not part of a heading's text (badges)
    private readonly int _levelMask;

    public HeadingsStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "anchors", "anchor-class", "anchor-label", "anchor-html", "wrapper-class", "levels", "skip-classes", "ignore-classes");

        _anchors = options.GetBool("anchors");
        _encodedAnchorClass = HeadingScanner.EncodeAttribute(options.GetString("anchor-class", "heading-anchor")!);
        _anchorLabel = options.GetString("anchor-label", "Link to this heading")!;
        _anchorHtml = options.GetString("anchor-html", "#")!;
        _encodedWrapperClass = options.GetString("wrapper-class") is { } wrapper ? HeadingScanner.EncodeAttribute(wrapper) : null;
        _skipClasses = options.GetStrings("skip-classes");
        _ignoreClasses = options.GetStrings("ignore-classes");

        foreach (var level in ReadLevels(definition))
        {
            _levelMask |= 1 << level;
        }
    }

    public override StepShape NativeShape => StepShape.Map;

    public override GlobSet DefaultMatch => HtmlFiles;

    // Reads the content and the own 'page' (recorded).
    public override bool RecordsOwnReads => true;

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        var html = await file.Content.ReadTextAsync(ct);
        var headings = HeadingScanner.Scan(html, _skipClasses, _ignoreClasses);

        if (headings.Count == 0)
        {
            return FileList.Of(file);
        }

        // Ids the page sets itself are reserved first, so that a generated one never takes them.
        var scope = new Slugger.Scope();

        for (var i = 0; i < headings.Count; i++)
        {
            if (headings[i].Id != null)
            {
                scope.Reserve(headings[i].Id!);
            }
        }

        var ids = new string[headings.Count];
        string? title = null;

        for (var i = 0; i < headings.Count; i++)
        {
            var heading = headings[i];
            ids[i] = heading.Id ?? scope.Unique(Slugger.Slug(heading.Text));

            if (title == null && heading.Depth == 1)
            {
                title = heading.Text;
            }
        }

        var wrapper = _encodedWrapperClass;

        // Without a wrapper class the anchor is appended inside the heading; with one, the heading and the anchor are
        // wrapped in <div class="<wrapper> level-hN">, the anchor after the heading (the markup of documentation themes).
        var rewritten = HeadingScanner.Rewrite(
            html,
            headings,
            (_, i) => ids[i],
            (x, i) => _anchors && wrapper == null ? Anchor(x, ids[i]) : null,
            wrapper != null ? (x, _) => $"<div class=\"{wrapper} level-h{x.Depth}\">" : null,
            wrapper != null ? (x, i) => $"{(_anchors ? Anchor(x, ids[i]) : "")}</div>" : null);

        string Anchor(Heading x, string id) => $"<a class=\"{_encodedAnchorClass}\" href=\"#{HeadingScanner.EncodeAttribute(id)}\"><span aria-hidden=\"true\">{_anchorHtml}</span><span class=\"sr-only\">{HeadingScanner.EncodeAttribute(_anchorLabel.Replace("{text}", x.Text))}</span></a>";

        var all = new NodeArray();

        for (var i = 0; i < headings.Count; i++)
        {
            all.Add(new NodeObject
            {
                ["depth"] = NodeValue.Create(headings[i].Depth),
                ["text"] = NodeValue.Create(headings[i].Text),
                ["id"] = NodeValue.Create(ids[i]),
            });
        }

        var toc = Toc(headings, ids);

        context.Dependencies.RecordOwn("page");

        var metadata = file.Metadata.With(own =>
        {
            own["headings"] = all;
            own["toc"] = toc;

            if (title != null)
            {
                // page is shared with other files: replaced, not changed.
                var page = own["page"] is NodeObject existing ? existing.ShallowClone() : new NodeObject();
                page["heading"] = NodeValue.Create(title);
                own["page"] = page;
            }
        });

        return FileList.Of(file.With(Name, content: FileContent.FromText(rewritten), metadata: metadata));
    }

    /// <summary>
    /// The headings of <see cref="_levelMask"/> as a tree: a heading is a child of the closest previous one of a lower
    /// depth.
    /// </summary>
    private NodeArray Toc(List<Heading> headings, string[] ids)
    {
        var root = new List<Entry>();
        var stack = new Stack<Entry>();

        for (var i = 0; i < headings.Count; i++)
        {
            var heading = headings[i];

            if ((_levelMask & (1 << heading.Depth)) == 0)
            {
                continue;
            }

            while (stack.Count > 0 && stack.Peek().Depth >= heading.Depth)
            {
                stack.Pop();
            }

            var entry = new Entry(heading.Depth, heading.Text, ids[i]);
            (stack.Count > 0 ? stack.Peek().Children : root).Add(entry);
            stack.Push(entry);
        }

        return ToNodes(root);

        static NodeArray ToNodes(List<Entry> entries)
        {
            var array = new NodeArray();

            foreach (var entry in entries)
            {
                array.Add(new NodeObject
                {
                    ["depth"] = NodeValue.Create(entry.Depth),
                    ["text"] = NodeValue.Create(entry.Text),
                    ["id"] = NodeValue.Create(entry.Id),
                    ["children"] = ToNodes(entry.Children),
                });
            }

            return array;
        }
    }

    private ImmutableArray<int> ReadLevels(StepDefinition definition)
    {
        if (definition.With["levels"] is not { } levels)
        {
            return [2, 3];
        }

        var items = levels is NodeArray array ? array.ToList() : [levels];
        var result = new List<int>();

        foreach (var item in items)
        {
            int? level = item switch
            {
                NodeValue<int> i => i.Value,
                NodeValue<long> l => (int)Math.Clamp(l.Value, 0, 7),
                NodeValue<decimal> m when m.Value == decimal.Truncate(m.Value) => (int)Math.Clamp(m.Value, 0, 7),
                NodeValue<string> s when int.TryParse(s.Value, System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => null,
            };

            if (level is not (>= 1 and <= 6))
            {
                throw new WorkflowValidationException($"option 'levels' of step '{Name}' must be a list of heading levels from 1 to 6", definition.Location);
            }

            result.Add(level.Value);
        }

        return [.. result.Distinct().Order()];
    }

    private sealed record Entry(int Depth, string Text, string Id)
    {
        public List<Entry> Children { get; } = [];
    }
}
