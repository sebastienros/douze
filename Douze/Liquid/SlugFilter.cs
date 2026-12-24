using Fluid;
using Fluid.Values;
using System.Globalization;
using System.Text;
using Cysharp.Text;

namespace Douze.Liquid;

internal static class SlugFilter
{
    public static ValueTask<FluidValue> Slugify(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        return StringValue.Create(Slug(input.ToStringValue(context)));
    }

    /// <summary>
    /// The text in lowercase without accents, with a dash for each run of other characters than letters and digits.
    /// </summary>
    public static string Slug(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        using var sb = ZString.CreateStringBuilder();

        var stFormKD = text.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormKD);
        foreach (var t in stFormKD)
        {
            // Allowed symbols
            if (t == '-' || t == '_' || t == '~')
            {
                sb.Append(t);
                continue;
            }

            var uc = CharUnicodeInfo.GetUnicodeCategory(t);
            switch (uc)
            {
                case UnicodeCategory.LowercaseLetter:
                case UnicodeCategory.OtherLetter:
                case UnicodeCategory.DecimalDigitNumber:
                    // Keep letters and digits
                    sb.Append(t);
                    break;
                case UnicodeCategory.NonSpacingMark:
                    // Remove diacritics
                    break;
                default:
                    // Replace all other chars with dash
                    sb.Append('-');
                    break;
            }
        }

        var slug = sb.ToString().Normalize(NormalizationForm.FormC);

        // Simplifies dash groups
        for (var i = 0; i < slug.Length - 1; i++)
        {
            if (slug[i] == '-')
            {
                var j = 0;
                while (i + j + 1 < slug.Length && slug[i + j + 1] == '-')
                {
                    j++;
                }

                if (j > 0)
                {
                    slug = slug.Remove(i + 1, j);
                }
            }
        }

        if (slug.Length > 1000)
        {
            slug = slug[..1000];
        }

        slug = slug.Trim('-', '_', '.');

        return slug;
    }
}
