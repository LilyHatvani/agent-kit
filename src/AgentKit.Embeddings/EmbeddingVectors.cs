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

    /// <summary>The cosine similarity of two unit vectors of one length: their dot product, -1 to 1.</summary>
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

    /// <summary>SHA-256 of the text as UTF-8: equal for equal texts, so a host knows a vector is stale without keeping the text twice.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is null.</exception>
    public static byte[] TextHash(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return SHA256.HashData(Encoding.UTF8.GetBytes(text));
    }
}
