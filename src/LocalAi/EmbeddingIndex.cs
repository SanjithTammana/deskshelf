using System.Numerics.Tensors;
using System.Runtime.InteropServices;

namespace DeskShelf.LocalAi;

internal sealed record VectorHit(long EntityId, float Score);

/// <summary>
/// Stage 3 pre-normalized float16 (Half) embedding store &amp; scan.
/// Uses .NET 10 TensorPrimitives.Dot&lt;Half&gt; (AVX2/AVX-512 on x64, AdvSimd/NEON on ARM64)
/// on write-time L2-normalized vectors (~3x less arithmetic than CosineSimilarity&lt;Half&gt;)
/// and a bounded PriorityQueue for O(N log k) top-k selection.
/// </summary>
internal sealed class EmbeddingIndex
{
    public const int DefaultDimension = 384; // Matches bge-small-en-v1.5 INT8

    private readonly object _gate = new();
    private readonly int _dim;
    private readonly List<long> _ids = new();
    private readonly List<Half[]> _vectors = new();

    public int Dimension => _dim;
    public int Count { get { lock (_gate) return _ids.Count; } }
    public long EstimatedBytes { get { lock (_gate) return (long)_ids.Count * (_dim * sizeof(short) + sizeof(long)); } }

    public EmbeddingIndex(int dim = DefaultDimension)
    {
        if (dim < 1) throw new ArgumentOutOfRangeException(nameof(dim));
        _dim = dim;
    }

    /// <summary>L2-normalizes in float32 before casting to Half (prevents FP16 overflow and sanitizes NaN/Inf).</summary>
    public static Half[] NormalizeToHalf(ReadOnlySpan<float> vec)
    {
        var outVec = new Half[vec.Length];
        double normSq = 0.0;
        for (var i = 0; i < vec.Length; i++)
        {
            var v = vec[i];
            if (!float.IsFinite(v)) return outVec;
            normSq += (double)v * v;
        }
        var invNorm = normSq > 1e-12 ? (float)(1.0 / Math.Sqrt(normSq)) : 0.0f;
        for (var i = 0; i < vec.Length; i++)
            outVec[i] = (Half)(vec[i] * invNorm);
        return outVec;
    }

    public static byte[] ToBlob(ReadOnlySpan<Half> halfVec) =>
        MemoryMarshal.AsBytes(halfVec).ToArray();

    public static Half[] FromBlob(ReadOnlySpan<byte> blob)
    {
        if (blob.Length % sizeof(short) != 0)
            throw new ArgumentException("Embedding blob length must be a multiple of 2 bytes.", nameof(blob));
        var shorts = MemoryMarshal.Cast<byte, Half>(blob);
        return shorts.ToArray();
    }

    public void AddOrUpdate(long entityId, ReadOnlySpan<float> rawVector)
    {
        if (rawVector.Length != _dim) throw new ArgumentException($"Expected dim {_dim}.", nameof(rawVector));
        var normalized = NormalizeToHalf(rawVector);
        lock (_gate)
        {
            var idx = _ids.IndexOf(entityId);
            if (idx >= 0) _vectors[idx] = normalized;
            else { _ids.Add(entityId); _vectors.Add(normalized); }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _ids.Clear();
            _vectors.Clear();
        }
    }

    /// <summary>Top-k scan using pre-normalized TensorPrimitives.Dot&lt;Half&gt; + min-heap PriorityQueue.</summary>
    public IReadOnlyList<VectorHit> SearchTopK(ReadOnlySpan<float> queryRaw, int topK)
    {
        if (topK <= 0) return Array.Empty<VectorHit>();
        if (queryRaw.Length != _dim) throw new ArgumentException($"Expected dim {_dim}.", nameof(queryRaw));
        var q = NormalizeToHalf(queryRaw);

        lock (_gate)
        {
            if (_ids.Count == 0) return Array.Empty<VectorHit>();
            var heap = new PriorityQueue<long, float>(topK + 1);
            for (var i = 0; i < _ids.Count; i++)
            {
                var score = (float)TensorPrimitives.Dot(q, _vectors[i]);
                if (!float.IsFinite(score)) continue;
                if (heap.Count < topK)
                {
                    heap.Enqueue(_ids[i], score);
                }
                else if (heap.TryPeek(out _, out var worst) && score > worst)
                {
                    heap.Dequeue();
                    heap.Enqueue(_ids[i], score);
                }
            }

            var results = new List<VectorHit>(heap.Count);
            while (heap.TryDequeue(out var id, out var score))
                results.Add(new VectorHit(id, score));
            results.Reverse();
            return results;
        }
    }
}
