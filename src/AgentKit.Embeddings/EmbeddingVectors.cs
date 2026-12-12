using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace AgentKit.Embeddings;

/// <summary>Unit vectors, their cosine similarity, and the hash a host keeps to know when a text changed.</summary>
public static class EmbeddingVectors
{
    /// <summary><paramref name="v"/> scaled to unit length, or null when it has no length or holds a NaN or an infinity.</summary>
    public static float[]? Normalised(ReadOnlySpan<float> v)
    {
        double sum = 0;
        foreach (var x in v) sum += (double)x * x;
        if (sum <= 0 || !double.IsFinite(sum)) return null;
        var scale = 1 / Math.Sqrt(sum);
        var r = new float[v.Length];
        for (var i = 0; i < v.Length; i++) r[i] = (float)(v[i] * scale);
        return r;
    }

    /// <summary>
    /// The dot product of two vectors of one length: their cosine similarity, -1 to 1, when both are unit length (as every
    /// vector the client returns is); for any other vector it is just the dot product. A NaN in either gives NaN. The SIMD
    /// path (used where the hardware has it) and the scalar one add in a different order, so the last bits may differ between
    /// machines: compare with a tolerance, never for equality.
    /// </summary>
    /// <exception cref="ArgumentException">The lengths differ.</exception>
    public static double Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length) throw new ArgumentException("Vectors of different lengths have no cosine similarity.", nameof(b));
        var n = a.Length;
        var sum = 0f;
        var i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var width = Vector<float>.Count;
            var acc = Vector<float>.Zero;
            for (; i <= n - width; i += width) acc += new Vector<float>(a[i..]) * new Vector<float>(b[i..]);
            sum = Vector.Sum(acc);
        }
        for (; i < n; i++) sum += a[i] * b[i];
        return sum;
    }

    /// <summary>
    /// SHA-256 of the text as UTF-8 (32 bytes): equal for equal texts, so a host knows a vector is stale without keeping the
    /// text twice. Stable across platforms and versions. The text is hashed as it is: no line-ending or Unicode
    /// normalisation (<c>"a\r\nb"</c> and <c>"a\nb"</c>, or a composed and a decomposed é, hash differently), and a lone
    /// surrogate is encoded as U+FFFD, so two texts that differ only in which lone surrogate they hold hash alike.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is null.</exception>
    public static byte[] TextHash(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return SHA256.HashData(Encoding.UTF8.GetBytes(text));
    }
}
