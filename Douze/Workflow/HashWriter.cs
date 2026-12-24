using System.IO.Hashing;
using System.Text;

namespace Douze.Workflow;

/// <summary>
/// Computes an XxHash128 of what is appended, in a buffer of the caller (<c>stackalloc</c>) while it fits: a hasher
/// object, a few hundred bytes, is allocated for longer inputs only. A build computes millions of hashes of a few values.
/// </summary>
internal ref struct HashWriter(Span<byte> buffer)
{
    /// <summary>
    /// A buffer size that holds most texts, nodes and lists of hashes.
    /// </summary>
    public const int BufferSize = 512;

    private readonly Span<byte> _buffer = buffer;
    private int _length;
    private XxHash128? _hash;

    public void Append(scoped ReadOnlySpan<byte> data)
    {
        if (_hash == null)
        {
            if (data.TryCopyTo(_buffer[_length..]))
            {
                _length += data.Length;
                return;
            }

            Spill();
        }

        _hash!.Append(data);
    }

    public void Append(byte value) => Append([value]);

    /// <summary>
    /// Appends the 16 bytes of <paramref name="value"/>.
    /// </summary>
    public void Append(Hash128 value)
    {
        Span<byte> bytes = stackalloc byte[16];
        value.WriteTo(bytes);
        Append(bytes);
    }

    /// <summary>
    /// Appends the UTF-8 bytes of <paramref name="text"/>.
    /// </summary>
    public void Append(string text)
    {
        if (_hash == null)
        {
            if (Encoding.UTF8.TryGetBytes(text, _buffer[_length..], out var written))
            {
                _length += written;
                return;
            }

            Spill();
        }

        Hash128.AppendText(_hash!, text);
    }

    public readonly Hash128 ToHash()
    {
        return Hash128.FromUInt128(_hash?.GetCurrentHashAsUInt128() ?? XxHash128.HashToUInt128(_buffer[.._length]));
    }

    private void Spill()
    {
        _hash = new XxHash128();
        _hash.Append(_buffer[.._length]);
    }
}
