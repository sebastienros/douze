using System.Diagnostics.CodeAnalysis;
using Douze.Liquid.Filters;
using Douze.Liquid.Tags;
using Fluid;
using Fluid.Ast;
using Parlot.Fluent;

namespace Douze.Liquid;

/// <summary>
/// The Liquid configuration of the workflow engine.
/// </summary>
internal static class LiquidOptions
{
    /// <param name="loader">The templates of the build.</param>
    /// <param name="date">The date of the build (<c>--date</c>), which <c>now</c> is; the current time when it is null.</param>
    /// <param name="timeZone">The time zone of the site: of <c>now</c>, and of dates without one. UTC when it is null.</param>
    public static TemplateOptions Create(TemplateLoader loader, DateTimeOffset? date = null, TimeZoneInfo? timeZone = null)
    {
        var builder = new TemplateOptionsBuilder().AddFilter("slug", SlugFilter.Slugify);

        DataFilters.Register(builder);
        OutputFilters.Register(builder);
        LocaleFilters.Register(builder);
        NavigationFilters.Register(builder);
        CollectionFilters.Register(builder);
        TaxonomyFilters.Register(builder);
        FeedFilters.Register(builder);

        builder = builder
            .WithJsonSerializerOptions(DouzeJsonContext.Default.Options)
            .WithFileProvider(loader)                 // {% include %} / {% render %} from the includes folders
            .WithTemplateCache(loader)                // includes are parsed once per content hash
            .AddValueConverter(NodeValues.Convert)    // Node -> FluidValue, Metadata -> MetadataValue
            .WithDefaultFileExtension(".liquid")
            .WithTimeZone(timeZone ?? TimeZoneInfo.Utc);   // Fluid's default is the machine's

        HtmlFilters.Register(builder);
        MarkdownFilters.Register(builder);
        ImageFilters.Register(builder);
        BundleFilters.Register(builder);
        AvatarFilters.Register(builder);
        AssetFilters.Register(builder);

        if (date is { } now)
        {
            builder.WithNow(() => now);
        }

        return builder.Build();
    }

    /// <summary>
    /// A parser whose errors carry line and column, with Douze's tags. The shortcodes of a site are registered on it by
    /// <see cref="ShortcodeRegistry.ScanAsync"/>.
    /// </summary>
    /// <remarks>
    /// Parlot (2.3) reads the <c>Parser</c> property of its <c>SkipWhiteSpace</c> parsers by reflection when a parser
    /// first runs, which native AOT trims away: the dependency keeps it.
    /// </remarks>
    /// <param name="liquidTag">Whether <c>{% liquid %}</c> is a tag. Off by default, as in Fluid: with it, every tag of
    /// every template takes longer to parse, whether or not a template uses it.</param>
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, "Parlot.Fluent.SkipWhiteSpace`1", "Parlot")]
    public static DouzeParser CreateParser(bool liquidTag = false)
    {
#pragma warning disable FLUID001 // statement locations are what gives errors a line and a column
        var parser = new DouzeParser(new FluidParserOptions { TrackStatementLocations = true, AllowLiquidTag = liquidTag });
#pragma warning restore FLUID001

        MarkdownTags.Register(parser);
        DiagnosticTags.Register(parser);
        ImageTag.Register(parser);
        IconTag.Register(parser);

        return parser;
    }

    /// <summary>
    /// The parser of the templates of a site. Without <c>site.liquid-tag</c>, a <c>{% liquid %}</c> is an error that
    /// names the setting.
    /// </summary>
    public static DouzeParser CreateParser(SiteOptions site)
    {
        var parser = CreateParser(site.LiquidTag);

        if (!site.LiquidTag)
        {
            parser.RegisteredTags["liquid"] = Parsers.Always<Statement?>().Error<Statement>("the 'liquid' tag is off: set 'liquid-tag: true' in the 'site' section of douze.yml");
        }

        return parser;
    }
}
