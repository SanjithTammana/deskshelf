using System.Numerics.Tensors;
using System.Runtime.InteropServices;

namespace DeskShelf.LocalAi;

internal sealed record VectorHit(long EntityId, float Score);

/// <summary>
/// Stage 3 pre-normalized float16 (Half) embedding store with lazy contiguous float32 hot slab.
/// Persisted BLOBs stay compact Half (7.40 MB for 10k x 384d). Active queries unpack once into
/// a contiguous float[] hot slab scanned with TensorPrimitives.Dot&lt;float&gt; (AdvSimd/NEON on ARM64,
/// AVX2/AVX-512 on x64), avoiding per-vector Half-&gt;float conversion overhead. EvictHotSlab()
/// reclaims the float32 slab cleanly on 120 s idle eviction.
/// </summary>
internal sealed class EmbeddingIndex
{
    public const int DefaultDimension = 384; // Matches bge-small-en-v1.5 INT8

    private readonly object _gate = new();
    private readonly int _dim;
    private readonly List<long> _ids = new();
    private readonly List<Half[]> _vectors = new();
    private float[]? _hotSlab;

    public int Dimension => _dim;
    public int Count { get { lock (_gate) return _ids.Count; } }
    public long EstimatedBytes { get { lock (_gate) return (long)_ids.Count * (_dim * sizeof(short) + sizeof(long)); } }
    public long HotSlabBytes { get { lock (_gate) return _hotSlab is null ? 0 : (long)_hotSlab.Length * sizeof(float); } }

    public EmbeddingIndex(int dim = DefaultDimension)
    {
        if (dim < 1) throw new ArgumentOutOfRangeException(nameof(dim));
        _dim = dim;
    }

    /// <summary>L2-normalizes in double/float32 before casting to Half (prevents FP16 overflow and sanitizes NaN/Inf).</summary>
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

    /// <summary>L2-normalizes in double/float32 for hot-slab queries (sanitizes NaN/Inf to zero vector).</summary>
    public static float[] NormalizeToFloat(ReadOnlySpan<float> vec)
    {
        var outVec = new float[vec.Length];
        double normSq = 0.0;
        for (var i = 0; i < vec.Length; i++)
        {
            var v = vec[i];
            if (!float.IsFinite(v)) return outVec;
            normSq += (double)v * v;
        }
        var invNorm = normSq > 1e-12 ? (float)(1.0 / Math.Sqrt(normSq)) : 0.0f;
        for (var i = 0; i < vec.Length; i++)
            outVec[i] = vec[i] * invNorm;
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
            _hotSlab = null;
        }
    }

    /// <summary>Releases the contiguous float32 query slab (e.g. on 120 s AI worker idle eviction) while keeping compact Half vectors.</summary>
    public void EvictHotSlab()
    {
        lock (_gate)
        {
            _hotSlab = null;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _ids.Clear();
            _vectors.Clear();
            _hotSlab = null;
        }
    }

    /// <summary>Top-k scan using contiguous float32 hot slab + TensorPrimitives.Dot&lt;float&gt; + min-heap PriorityQueue.</summary>
    public IReadOnlyList<VectorHit> SearchTopK(ReadOnlySpan<float> queryRaw, int topK)
    {
        if (topK <= 0) return Array.Empty<VectorHit>();
        if (queryRaw.Length != _dim) throw new ArgumentException($"Expected dim {_dim}.", nameof(queryRaw));
        var q = NormalizeToFloat(queryRaw);
        if (IsZeroVector(q)) return Array.Empty<VectorHit>();

        lock (_gate)
        {
            var count = _ids.Count;
            if (count == 0) return Array.Empty<VectorHit>();

            var slabLen = checked(count * _dim);
            var slab = _hotSlab;
            if (slab is null || slab.Length != slabLen)
            {
                slab = new float[slabLen];
                for (var i = 0; i < count; i++)
                {
                    var src = _vectors[i];
                    var offset = i * _dim;
                    for (var d = 0; d < _dim; d++)
                        slab[offset + d] = (float)src[d];
                }
                _hotSlab = slab;
            }

            ReadOnlySpan<float> qSpan = q;
            ReadOnlySpan<float> slabSpan = slab;
            var k = Math.Min(topK, count);
            var heapCap = k < int.MaxValue ? k + 1 : int.MaxValue;
            var heap = new PriorityQueue<long, float>(heapCap);
            for (var i = 0; i < count; i++)
            {
                var score = TensorPrimitives.Dot(qSpan, slabSpan.Slice(i * _dim, _dim));
                if (!float.IsFinite(score)) continue;
                if (heap.Count < k)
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

    /// <summary>Direct float16 (Half) scan retained for A/B benchmarking against the float32 hot slab.</summary>
    public IReadOnlyList<VectorHit> SearchTopKHalf(ReadOnlySpan<float> queryRaw, int topK)
    {
        if (topK <= 0) return Array.Empty<VectorHit>();
        if (queryRaw.Length != _dim) throw new ArgumentException($"Expected dim {_dim}.", nameof(queryRaw));
        var q = NormalizeToHalf(queryRaw);

        lock (_gate)
        {
            if (_ids.Count == 0) return Array.Empty<VectorHit>();
            var k = Math.Min(topK, _ids.Count);
            var heapCap = k < int.MaxValue ? k + 1 : int.MaxValue;
            var heap = new PriorityQueue<long, float>(heapCap);
            for (var i = 0; i < _ids.Count; i++)
            {
                var score = (float)TensorPrimitives.Dot(q, _vectors[i]);
                if (!float.IsFinite(score)) continue;
                if (heap.Count < k)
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

    private static bool IsZeroVector(ReadOnlySpan<float> vec)
    {
        for (var i = 0; i < vec.Length; i++)
            if (vec[i] != 0.0f) return false;
        return true;
    }
}
