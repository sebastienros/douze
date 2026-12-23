using System.Globalization;
using Douze.Assets;
using Fluid;
using Fluid.Ast;
using Fluid.Values;

namespace Douze.Liquid;

/// <summary>
/// Gives the asset filters their position: Fluid does not tell a filter where it is, and an unknown asset is an error
/// of the template that names it. When a template that uses them is parsed, each of these filters gets an argument that
/// templates cannot write, with the line and column of its statement and the path of the include it is in.
/// </summary>
internal static class FilterPositions
{
    private const string Argument = "$position";
    private const string Prefix = "asset_";

    /// <summary>
    /// The template, with the positions of its asset filters. <paramref name="path"/>: the path of an include, whose
    /// renders do not tell it, or null.
    /// </summary>
    public static IFluidTemplate Add(IFluidTemplate template, string text, string? path)
    {
        return text.Contains(Prefix, StringComparison.Ordinal) ? new Rewriter(text, path).VisitTemplate(template) : template;
    }

    /// <summary>
    /// The error of a filter, at its position when it is known.
    /// </summary>
    public static Exception Error(FilterArguments arguments, TemplateContext context, string message)
    {
        if (arguments[Argument] is not StringValue position)
        {
            return new DouzeException(message);
        }

        var parts = position.ToStringValue(context).Split('\n');
        return new TemplateRenderException(
            parts.Length > 2 ? parts[2] : Tags.TagRendering.TemplatePath(context),
            int.Parse(parts[0], CultureInfo.InvariantCulture),
            int.Parse(parts[1], CultureInfo.InvariantCulture),
            message);
    }

    private sealed class Rewriter(string text, string? path) : AstRewriter
    {
        private int _offset = -1;

        public override Statement Visit(Statement statement)
        {
            // Fluid visits the else of a loop that has none.
            if (statement is null)
            {
                return null!;
            }

            var outer = _offset;

#pragma warning disable FLUID001 // the parser records them (LiquidOptions.CreateParser)
            if (statement.SourceOffset >= 0)
            {
                _offset = statement.SourceOffset;
            }
#pragma warning restore FLUID001

            try
            {
                return base.Visit(statement);
            }
            finally
            {
                _offset = outer;
            }
        }

        protected override Expression VisitFilterExpression(FilterExpression filterExpression)
        {
            var expression = base.VisitFilterExpression(filterExpression);

            if (_offset < 0 || expression is not FilterExpression filter || !filter.Name.StartsWith(Prefix, StringComparison.Ordinal))
            {
                return expression;
            }

            // The name of the filter in its statement, when the statement has only one.
            var index = text.IndexOf(filter.Name, _offset, StringComparison.Ordinal);
            var (line, column) = AssetUrl.Position(text, index >= 0 ? index : _offset);
            var position = string.Create(CultureInfo.InvariantCulture, $"{line}\n{column}{(path == null ? "" : "\n" + path)}");

            return new FilterExpression(filter.Input, filter.Name, [.. filter.Parameters, new FilterArgument(Argument, new LiteralExpression(StringValue.Create(position)))]);
        }
    }
}
