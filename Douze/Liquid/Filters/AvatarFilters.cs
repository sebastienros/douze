using System.Net;
using Douze.Highlighting;
using Douze.Workflow;
using Fluid;
using Fluid.Values;
using Meziantou.Framework;
using Meziantou.Framework.VectorGraphics;

namespace Douze.Liquid.Filters;

/// <summary>
/// Filter that generates deterministic SVG initial avatars via <c>Meziantou.Framework.Avatar</c>: <c>avatar</c>.
/// Useful for rendering author/contributor badges (such as from the <c>git</c> step) without external requests.
/// </summary>
internal static class AvatarFilters
{
    public static void Register(TemplateOptionsBuilder builder)
    {
        builder.AddFilter("avatar", Avatar);
    }

    /// <summary>
    /// <c>{{ "John Doe" | avatar: size: 48, shape: "rounded", label: "John Doe" }}</c>:
    /// generates a deterministic inline SVG avatar with 1-2 grapheme initials and a hash-selected color pair.
    /// </summary>
    public static ValueTask<FluidValue> Avatar(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        if (input.IsNil())
        {
            return ValueTask.FromResult<FluidValue>(StringValue.Empty);
        }

        var name = input.ToStringValue(context);
        var options = new AvatarOptions();

        var sizeArg = GetArg(arguments, "size", positionalIndex: 0);
        if (sizeArg is { Type: not FluidValues.Nil })
        {
            var number = sizeArg.ToNumberValue(context);
            if (number < 1 || number > 2048 || number != decimal.Truncate(number))
            {
                throw new DouzeException("avatar 'size' must be an integer between 1 and 2048");
            }

            options.Size = (int)number;
        }

        if (arguments["shape"] is { Type: not FluidValues.Nil } shapeArg)
        {
            var shape = shapeArg.ToStringValue(context).ToLowerInvariant();
            options.Shape = shape switch
            {
                "round" or "circle" => AvatarShape.Round,
                "square" => AvatarShape.Square,
                "rounded" or "rounded-square" or "roundedsquare" => AvatarShape.RoundedSquare,
                _ => throw new DouzeException($"unknown avatar shape '{shape}'; expected 'round', 'square' or 'rounded'"),
            };
        }

        if (arguments["bigram"] is { Type: not FluidValues.Nil } bigramArg)
        {
            options.Bigram = bigramArg.ToStringValue(context);
        }

        if (arguments["label"] is { Type: not FluidValues.Nil } labelArg)
        {
            options.AccessibleLabel = labelArg.ToStringValue(context);
        }

        if (arguments["decorative"] is { Type: not FluidValues.Nil } decArg)
        {
            options.IsDecorative = decArg.ToBooleanValue(context);
        }

        var bgArg = arguments["background"] is { Type: not FluidValues.Nil } b ? b : arguments["bg"];
        var fgArg = arguments["foreground"] is { Type: not FluidValues.Nil } f ? f : arguments["fg"];

        if (!bgArg.IsNil() || !fgArg.IsNil())
        {
            if (bgArg.IsNil())
            {
                throw new DouzeException("avatar 'foreground' requires 'background'");
            }

            var bgText = bgArg.ToStringValue(context);
            if (!SceneColor.TryParse(bgText, out var bgColor))
            {
                throw new DouzeException($"avatar 'background' is not a valid color: '{bgText}'");
            }

            string fgHex;
            if (!fgArg.IsNil())
            {
                var fgText = fgArg.ToStringValue(context);
                if (!SceneColor.TryParse(fgText, out var fgColor))
                {
                    throw new DouzeException($"avatar 'foreground' is not a valid color: '{fgText}'");
                }

                fgHex = fgColor.ToHexRgb();
            }
            else
            {
                var parsed = Color.Parse(bgColor.ToHexRgb());
                fgHex = Color.Contrast(parsed, Color.Black) >= Color.Contrast(parsed, Color.White) ? "#000000" : "#ffffff";
            }

            options.Palette.Clear();
            options.Palette.Add(new AvatarColorPair(bgColor.ToHexRgb(), fgHex));
        }

        string svg;
        try
        {
            svg = AvatarGenerator.CreateSvg(name, options);
        }
        catch (ArgumentException e)
        {
            throw new DouzeException($"avatar: {e.Message}");
        }

        svg = svg.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);

        if (arguments["class"] is { Type: not FluidValues.Nil } classArg)
        {
            var cssClass = classArg.ToStringValue(context);
            if (cssClass.Length > 0 && svg.StartsWith("<svg", StringComparison.Ordinal))
            {
                svg = $"<svg class=\"{WebUtility.HtmlEncode(cssClass)}\"{svg["<svg".Length..]}";
            }
        }

        return ValueTask.FromResult<FluidValue>(StringValue.Create(svg, encode: false));
    }

    private static FluidValue? GetArg(FilterArguments arguments, string name, int positionalIndex)
    {
        if (arguments[name] is { Type: not FluidValues.Nil } named)
        {
            return named;
        }

        var positionalCount = arguments.Count - arguments.Names.Count();
        if (positionalIndex < positionalCount)
        {
            var pos = arguments.At(positionalIndex);
            if (!pos.IsNil())
            {
                return pos;
            }
        }

        return null;
    }
}
