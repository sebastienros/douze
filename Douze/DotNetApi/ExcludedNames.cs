using System.IO.Enumeration;
using Douze.ApiReference;

namespace Douze.DotNetApi;

/// <summary>
/// The namespaces and types that an API reference leaves out, by patterns of their names, where <c>*</c> matches any
/// text: what a pattern matches is left out with all that is under it, the namespaces and types of a namespace and the
/// nested types of a type. A generic type is named with its type parameters, as in an <c>api:</c> link, or without.
/// </summary>
internal sealed class ExcludedNames(IEnumerable<string> patterns)
{
    private readonly string[] _patterns = [.. patterns.Select(ApiLinks.Key)];

    /// <param name="name">A name as documentation comment IDs have it: <c>Contoso.Bag`1.Entry`1</c>.</param>
    public bool Contains(string name)
    {
        if (_patterns.Length == 0)
        {
            return false;
        }

        // Contoso, Contoso.Bag`1, Contoso.Bag`1.Entry`1.
        for (var end = name.IndexOf('.'); ; end = name.IndexOf('.', end + 1))
        {
            var part = end < 0 ? name : name[..end];
            var plain = ApiLinks.WithoutArity(part);

            if (_patterns.Any(x => FileSystemName.MatchesSimpleExpression(x, part) || FileSystemName.MatchesSimpleExpression(x, plain)))
            {
                return true;
            }

            if (end < 0)
            {
                return false;
            }
        }
    }
}
