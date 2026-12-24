using System.IO.Hashing;
using System.Text;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Workflow;

/// <summary>
/// A hash does not depend on whether the input fits the buffer: cached results are keyed by it.
/// </summary>
public class HashWriterTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(200)]
    [InlineData(HashWriter.BufferSize)]
    [InlineData(HashWriter.BufferSize + 1)]
    [InlineData(20_000)]
    public void SameAsTheHashOfTheBytes(int length)
    {
        var text = string.Concat(Enumerable.Repeat("aé漢😀", length / 4 + 1))[..length];
        var bytes = Encoding.UTF8.GetBytes(text);

        Assert.Equal(Hash128.Of(bytes), Hash128.OfText(text));

        var writer = new HashWriter(stackalloc byte[64]);
        var expected = new XxHash128();
        Span<byte> hash = stackalloc byte[16];

        for (var i = 0; i < 5; i++)
        {
            writer.Append((byte)i);
            writer.Append(text);
            writer.Append(new Hash128((ulong)i, 7));
            expected.Append([(byte)i]);
            expected.Append(bytes);
            new Hash128((ulong)i, 7).WriteTo(hash);
            expected.Append(hash);
        }

        Assert.Equal(Hash128.FromUInt128(expected.GetCurrentHashAsUInt128()), writer.ToHash());
    }
}
