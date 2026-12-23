using Douze.Assets;
using Xunit;

namespace Douze.Tests.Assets;

public class SourceMapTests
{
    // Two lines: columns 0, 5, 20 (then 24 as 20 + 4), and 0, 8.
    private const string Map = """{"version":3,"sources":["a.scss"],"sourcesContent":["x"],"names":[],"mappings":"AAAA,KAAK,eAAe,IAAI;AACpB,QAAQ"}""";

    private static int[][] Columns(string mappings) => [.. mappings.Split(';').Select(line =>
    {
        var column = 0;
        return line.Split(',').Select(x => column += First(x)).ToArray();
    })];

    private static int First(string segment)
    {
        const string Digits = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        var (value, shift) = (0, 0);

        foreach (var c in segment)
        {
            var digit = Digits.IndexOf(c);
            value |= (digit & 31) << shift;
            shift += 5;

            if ((digit & 32) == 0)
            {
                break;
            }
        }

        return (value & 1) != 0 ? -(value >> 1) : value >> 1;
    }

    [Fact]
    public void ColumnsMoveWithTheReplacedText()
    {
        var map = SourceMap.Parse(Map);
        Assert.Equal([[0, 5, 20, 24], [0, 8]], Columns(map.Mappings));

        // 10 characters longer at column 8 of the first line (length 4), 3 shorter at column 2 of the second.
        map.Shift([new MapEdit(0, 8, 4, 14), new MapEdit(1, 2, 5, 2)]);

        Assert.Equal([[0, 5, 30, 34], [0, 5]], Columns(map.Mappings));

        // The other fields are kept.
        Assert.StartsWith("AAAA,KAAK,", map.Mappings);
    }

    [Fact]
    public void AMappingInsideTheReplacedTextMovesToItsStart()
    {
        var map = SourceMap.Parse(Map);
        map.Shift([new MapEdit(0, 18, 4, 40)]);
        Assert.Equal([[0, 5, 18, 60], [0, 8]], Columns(map.Mappings));
    }

    [Fact]
    public void RoundTrips()
    {
        Assert.Equal("""{"version":3,"file":"a.css","sources":["a.scss"],"sourcesContent":["x"],"names":[],"mappings":"AAAA,KAAK,eAAe,IAAI;AACpB,QAAQ"}""", SourceMap.Parse(Map).ToJson("a.css"));
    }
}
