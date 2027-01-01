using DeskShelf.Policies;

namespace DeskShelf.LocalAi;

internal sealed record HybridSearchResult(IReadOnlyList<RetrievalHit> Hits, bool UsedVectorFusion, bool UsedReranker);

/// <summary>
/// Stage 3 RRF (k=60) hybrid ranker with Patchwork/Harmonia (arXiv:2505.07833) slow/fast routing:
/// - Gracefully degrades identically to Stage 2 when vectors/reranker are disabled or missing.
/// - Skips expensive reranker when top BM25 confidence clears the fast-path threshold.
/// </summary>
internal sealed class HybridRanker
{
    public const int RrfK = 60;
    public const double FastPathConfidenceGap = 0.008;

    public static HybridSearchResult Fuse(
        IReadOnlyList<RetrievalHit> stage2Hits,
        IReadOnlyList<VectorHit>? vectorHits,
        bool stage3Enabled,
        int topK = 10,
        Func<IReadOnlyList<RetrievalHit>, IReadOnlyList<RetrievalHit>>? optionalReranker = null)
    {
        if (!stage3Enabled || vectorHits is null || vectorHits.Count == 0)
            return new HybridSearchResult(stage2Hits.Take(topK).ToList(), UsedVectorFusion: false, UsedReranker: false);

        var byId = new Dictionary<long, (RetrievalHit Base, double Fused)>();
        for (var i = 0; i < stage2Hits.Count; i++)
        {
            var h = stage2Hits[i];
            byId[h.EntityId] = (h, 1.0 / (RrfK + i + 1));
        }

        for (var i = 0; i < vectorHits.Count; i++)
        {
            var v = vectorHits[i];
            var vr = 1.0 / (RrfK + i + 1);
            if (byId.TryGetValue(v.EntityId, out var cur))
                byId[v.EntityId] = (cur.Base, cur.Fused + vr);
        }

        var merged = byId.Values
            .OrderByDescending(x => x.Fused)
            .Select(x => x.Base with { Score = x.Fused })
            .Take(topK)
            .ToList();

        // Patchwork slow/fast routing: skip optional reranker if top-1 strongly beats top-2.
        var shouldRerank = optionalReranker is not null &&
                           merged.Count >= 2 &&
                           (merged[0].Score - merged[1].Score) < FastPathConfidenceGap;

        if (shouldRerank)
        {
            var reranked = optionalReranker!(merged);
            return new HybridSearchResult(reranked.Take(topK).ToList(), UsedVectorFusion: true, UsedReranker: true);
        }

        return new HybridSearchResult(merged, UsedVectorFusion: true, UsedReranker: false);
    }
}
