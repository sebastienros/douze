using System.Collections.Immutable;
using System.Text.Encodings.Web;
using Douze.Icons;
using Douze.Workflow;
using Fluid;
using Fluid.Ast;
using Fluid.Values;
using Parlot.Fluent;
using static Parlot.Fluent.Parsers;

namespace Douze.Liquid.Tags;

/// <summary>
/// <c>{% icon "set:name", class: "...", size: 24 %}</c>: renders an inline SVG icon from an IconifyJSON icon set
/// loaded via <see cref="IconRegistry"/> (with per-build content-hash caching and dependency tracking) or from the
/// compile-time source-generated <c>theme</c> icon set. Additional named arguments become HTML attributes on the
/// <c>&lt;svg&gt;</c> element.
/// </summary>
internal static class IconTag
{
    private static readonly string[] Known = ["class", "size", "width", "height", "title", "from"];

    internal static readonly Parser<IReadOnlyList<IconArgument>> Arguments = CreateArguments();

    internal sealed record IconArgument(string? Name, Expression Value);

    public static void Register(FluidParser parser)
    {
        parser.RegisterParserTag("icon", Arguments, RenderAsync);
    }

    private static Parser<IReadOnlyList<IconArgument>> CreateArguments()
    {
        static bool IsNamePart(char c) => c is '-' or '_';

        var text = Terms.String().Then<Expression>(static x => new LiteralExpression(StringValue.Create(x.ToString())));
        var number = Terms.Decimal().Then<Expression>(static x => new LiteralExpression(NumberValue.Create(x)));

        var member = Terms.Identifier(extraPart: IsNamePart)
            .And(ZeroOrMany(Literals.Char('.').SkipAnd(Literals.Identifier(extraPart: IsNamePart))))
            .Then<Expression>(static x =>
            {
                var first = x.Item1.ToString();

                if (x.Item2.Count == 0)
                {
                    switch (first)
                    {
                        case "true": return new LiteralExpression(BooleanValue.True);
                        case "false": return new LiteralExpression(BooleanValue.False);
                        case "nil" or "null": return new LiteralExpression(NilValue.Instance);
                    }
                }

                return new MemberExpression([new IdentifierSegment(first), .. x.Item2.Select(static s => new IdentifierSegment(s.ToString()))]);
            });

        var value = text.Or(number).Or(member);

        var named = Terms.Identifier(extraPart: IsNamePart).AndSkip(Terms.Char(':')).And(value)
            .Then(static x => new IconArgument(x.Item1.ToString(), x.Item2));

        var positional = value.Then(static x => new IconArgument(null, x));

        return Separated(Terms.Char(','), named.Or(positional));
    }

    private static async ValueTask<Completion> RenderAsync(IReadOnlyList<IconArgument> arguments, IFluidOutput output, TextEncoder encoder, TemplateContext context)
    {
        string? iconRef = null;
        var values = new Dictionary<string, FluidValue>(StringComparer.Ordinal);
        var attributes = ImmutableArray.CreateBuilder<(string Name, string? Value)>();

        foreach (var argument in arguments)
        {
            var value = await argument.Value.EvaluateAsync(context);

            if (argument.Name == null)
            {
                if (iconRef != null)
                {
                    throw new DouzeException("the icon tag takes one icon name ('set:name'); name the other arguments");
                }

                iconRef = value.ToStringValue(context);
            }
            else if (Known.Contains(argument.Name, StringComparer.Ordinal))
            {
                values[argument.Name] = value;
            }
            else if (!value.IsNil() && (value is not BooleanValue || value.ToBooleanValue(context)))
            {
                attributes.Add((argument.Name, value is BooleanValue ? null : value.ToStringValue(context)));
            }
        }

        if (string.IsNullOrEmpty(iconRef))
        {
            throw new DouzeException("the icon tag needs an icon reference: {% icon \"set:name\" %}");
        }

        var fromPath = StringValueOrNull(values, "from", context);
        string setName;
        string iconName;

        var colon = iconRef.IndexOf(':');

        if (colon > 0 && colon < iconRef.Length - 1)
        {
            setName = iconRef[..colon];
            iconName = iconRef[(colon + 1)..];
        }
        else if (!string.IsNullOrEmpty(fromPath))
        {
            setName = "";
            iconName = iconRef;
        }
        else
        {
            throw new DouzeException($"icon '{iconRef}' must be in 'set:name' format (e.g. 'lucide:home'), or specify 'from'");
        }

        var step = TagRendering.Step(context);
        var registry = step?.Build.Icons ?? FallbackRegistry;
        var icon = await registry.GetAsync(setName, iconName, fromPath, step, context.CancellationToken);

        var size = StringValueOrNull(values, "size", context);
        var width = StringValueOrNull(values, "width", context) ?? size;
        var height = StringValueOrNull(values, "height", context) ?? size;
        var cssClass = StringValueOrNull(values, "class", context);
        var title = StringValueOrNull(values, "title", context);

        output.Write(IconRegistry.RenderSvg(icon, cssClass, width, height, title, attributes.ToImmutable()));
        return Completion.Normal;
    }

    private static string? StringValueOrNull(Dictionary<string, FluidValue> values, string name, TemplateContext context)
    {
        return values.TryGetValue(name, out var value) && !value.IsNil() ? value.ToStringValue(context) : null;
    }

    private static readonly IconRegistry FallbackRegistry = new();
}
