using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Douze.Workflow.Cache;

/// <summary>
/// Where to cut a large text that the cache stores in pieces, each by its hash: a text that changed in one place (the
/// search index after an edit of a page) shares the other pieces with its previous version. A cut depends on the bytes
/// just before it only, not on its position, so that the cuts after an insertion are the same.
/// </summary>
internal static class ContentPieces
{
    /// <summary>
    /// The length from which a text is stored in pieces: a smaller one costs less to store again than to cut.
    /// </summary>
    public const int MinLength = 1 << 20;

    /// <summary>
    /// The least and the most bytes of a piece, but for the last one. They have 80 KB on average.
    /// </summary>
    public const int MinPiece = 16 << 10;
    public const int MaxPiece = 256 << 10;

    // The bytes that decide of a cut: each shifts the hash by one bit.
    private const int Window = 64;

    // A cut where the 16 high bits are 0: every 64 KB on average, after the first MinPiece bytes.
    private const ulong CutMask = 0xFFFFUL << 48;

    private static readonly ulong[] s_gear = CreateGear();

    /// <summary>
    /// The length of the first piece of <paramref name="data"/>.
    /// </summary>
    public static int NextLength(ReadOnlySpan<byte> data)
    {
        if (data.Length <= MinPiece)
        {
            return data.Length;
        }

        ref var dataRef = ref MemoryMarshal.GetReference(data);
        ref var gearRef = ref MemoryMarshal.GetArrayDataReference(s_gear);
        var hash = 0UL;

        for (nuint i = MinPiece - Window; i < MinPiece; i++)
        {
            hash = (hash << 1) + Unsafe.Add(ref gearRef, (nuint)Unsafe.Add(ref dataRef, i));
        }

        var end = (nuint)Math.Min(data.Length, MaxPiece);

        for (nuint i = MinPiece; i < end; i++)
        {
            if ((hash & CutMask) == 0)
            {
                return (int)i;
            }

            hash = (hash << 1) + Unsafe.Add(ref gearRef, (nuint)Unsafe.Add(ref dataRef, i));
        }

        return (int)end;
    }

    /// <summary>
    /// A random number for each byte, the same in every build (SplitMix64).
    /// </summary>
    private static ulong[] CreateGear()
    {
        var gear = new ulong[256];
        var state = 0x446F757A65UL;

        for (var i = 0; i < gear.Length; i++)
        {
            var z = state += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            gear[i] = z ^ (z >> 31);
        }

        return gear;
    }
}
