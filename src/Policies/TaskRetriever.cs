using System.Text.Json;
using DeskShelf.Context;

namespace DeskShelf.Policies;

internal sealed record RetrievalHit(long EntityId, string Title, string CanonicalKey, double Score, double Bm25RankScore, double EdgeBoost, double FtrlBoost);

/// <summary>
/// Stage 2 Task-to-Environment Retriever (zero-LLM):
/// SQLite FTS5 BM25 + 1-hop bi-temporal workflow_edges + lazy active-day decayed FTRL-Proximal
/// fused with Reciprocal Rank Fusion (RRF, k=60), respecting Maru ia_overrides.
/// </summary>
internal sealed class TaskRetriever
{
    public const int RrfK = 60;
    private readonly LazyFtrl _ftrl = new();

    public LazyFtrl Ftrl => _ftrl;

    public IReadOnlyList<RetrievalHit> Retrieve(
        ContextDb db,
        string query,
        int activeDay,
        int topK = 10,
        IAOverrideStore? iaStore = null)
    {
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<RetrievalHit>();

        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (iaStore is not null)
        {
            foreach (var r in iaStore.ActiveRules())
            {
                if (HasJsonBoolTrue(r.ValueJson, "exclude") && r.Primitive == IaPrimitive.Partition)
                    excluded.Add(r.TargetKey);
                else if (HasJsonBoolTrue(r.ValueJson, "pin") && r.Primitive == IaPrimitive.Order)
                    pinned.Add(r.TargetKey);
            }
        }

        // Sanitize FTS5 query tokens safely (avoid syntax injection from quotes/operators).
        var tokens = Tokenize(query);
        if (tokens.Count == 0) return Array.Empty<RetrievalHit>();
        var ftsQuery = string.Join(" OR ", tokens.Select(t => $"\"{t}\""));

        IReadOnlyList<(long EntityId, string Title, string CanonicalKey, double Bm25)> ftsHits;
        try { ftsHits = db.SearchFts(ftsQuery, limit: 100); }
        catch { return Array.Empty<RetrievalHit>(); }

        var scored = new Dictionary<long, RetrievalHit>();
        for (var i = 0; i < ftsHits.Count; i++)
        {
            var h = ftsHits[i];
            if (excluded.Contains(h.CanonicalKey)) continue;
            var rrf = 1.0 / (RrfK + i + 1);
            var ftrlScore = _ftrl.PredictProb(BuildFeatures(tokens, h.CanonicalKey), activeDay);
            var pinBoost = pinned.Contains(h.CanonicalKey) ? 0.5 : 0.0;
            var total = rrf + 0.02 * ftrlScore + pinBoost;
            if (!scored.TryGetValue(h.EntityId, out var existing) || total > existing.Score)
                scored[h.EntityId] = new RetrievalHit(h.EntityId, h.Title, h.CanonicalKey, total, rrf, 0.0, ftrlScore);
        }

        // 1-hop bi-temporal workflow_edges expansion from top 3 FTS seeds with active-day decay.
        var seedIds = scored.Values.OrderByDescending(x => x.Bm25RankScore).Take(3).Select(x => x.EntityId).ToList();
        var neighborBoosts = new Dictionary<long, double>();
        foreach (var seedId in seedIds)
        {
            IReadOnlyList<(long DstId, double Weight, int LastActiveDay)> neighbors;
            try { neighbors = db.GetActiveWorkflowNeighbors(seedId, 5); }
            catch { continue; }
            foreach (var n in neighbors)
            {
                if (!scored.ContainsKey(n.DstId)) continue;
                var delta = Math.Max(0, activeDay - n.LastActiveDay);
                var decayed = Math.Max(0.0, n.Weight) * Math.Pow(0.96, delta);
                if (!neighborBoosts.TryGetValue(n.DstId, out var prev) || decayed > prev)
                    neighborBoosts[n.DstId] = decayed;
            }
        }
        if (neighborBoosts.Count > 0)
        {
            var maxBoost = Math.Max(1e-6, neighborBoosts.Values.Max());
            foreach (var (eid, rawBoost) in neighborBoosts)
            {
                var cur = scored[eid];
                var norm = rawBoost / maxBoost;
                scored[eid] = cur with { Score = cur.Score + 0.03 * norm, EdgeBoost = norm };
            }
        }

        return scored.Values
            .OrderByDescending(x => x.Score)
            .Take(Math.Clamp(topK, 1, 50))
            .ToList();
    }

    internal static List<string> BuildFeatures(List<string> queryTokens, string canonicalKey)
    {
        var feats = new List<string>(queryTokens.Count + 1);
        foreach (var tok in queryTokens) feats.Add(tok + "::" + canonicalKey);
        feats.Add("bias");
        return feats;
    }

    private static bool HasJsonBoolTrue(string json, string propName)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty(propName, out var prop) &&
                   prop.ValueKind == JsonValueKind.True;
        }
        catch { return false; }
    }

    internal static List<string> Tokenize(string text)
    {
        var outList = new List<string>();
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var isWord = i < text.Length && char.IsLetterOrDigit(text[i]);
            if (isWord && start < 0) start = i;
            else if (!isWord && start >= 0)
            {
                if (i - start >= 2) outList.Add(text[start..i].ToLowerInvariant());
                start = -1;
            }
        }
        return outList.Distinct().Take(16).ToList();
    }
}

/// <summary>
/// Lazy active-day decayed FTRL-Proximal (McMahan KDD '13):
/// O(nnz(x)) per update/score — decay gamma^(Delta t) is applied ONLY to touched features.
/// </summary>
internal sealed class LazyFtrl
{
    private readonly double _alpha;
    private readonly double _beta;
    private readonly double _l1;
    private readonly double _l2;
    private readonly double _dailyDecay;

    private sealed class FeatureState
    {
        public double Z;
        public double N;
        public int LastDay;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, FeatureState> _weights = new(StringComparer.Ordinal);

    public LazyFtrl(double alpha = 0.1, double beta = 1.0, double l1 = 0.01, double l2 = 1.0, double dailyDecay = 0.96)
    {
        _alpha = alpha;
        _beta = beta;
        _l1 = l1;
        _l2 = l2;
        _dailyDecay = dailyDecay;
    }

    public int TrackedFeatureCount { get { lock (_gate) return _weights.Count; } }

    public double WeightOf(string feature, int currentDay)
    {
        lock (_gate) return WeightOfCore(feature, currentDay);
    }

    private double WeightOfCore(string feature, int currentDay)
    {
        if (!_weights.TryGetValue(feature, out var st)) return 0.0;
        ApplyLazyDecay(st, currentDay);
        if (Math.Abs(st.Z) <= _l1) return 0.0;
        return -(st.Z - Math.Sign(st.Z) * _l1) / ((_beta + Math.Sqrt(st.N)) / _alpha + _l2);
    }

    public double PredictProb(IReadOnlyList<string> features, int currentDay)
    {
        lock (_gate)
        {
            var logit = 0.0;
            for (var i = 0; i < features.Count; i++)
                logit += WeightOfCore(features[i], currentDay);
            return Sigmoid(logit);
        }
    }

    public void Update(IReadOnlyList<string> features, double label, int currentDay)
    {
        lock (_gate)
        {
            var logit = 0.0;
            for (var i = 0; i < features.Count; i++) logit += WeightOfCore(features[i], currentDay);
            var p = Sigmoid(logit);
            var g = p - Math.Clamp(label, 0.0, 1.0);
            for (var i = 0; i < features.Count; i++)
            {
                var f = features[i];
                if (!_weights.TryGetValue(f, out var st))
                {
                    st = new FeatureState { LastDay = currentDay };
                    _weights[f] = st;
                }
                else
                {
                    ApplyLazyDecay(st, currentDay);
                }
                var w = Math.Abs(st.Z) <= _l1 ? 0.0 : -(st.Z - Math.Sign(st.Z) * _l1) / ((_beta + Math.Sqrt(st.N)) / _alpha + _l2);
                var sigma = (Math.Sqrt(st.N + g * g) - Math.Sqrt(st.N)) / _alpha;
                st.Z += g - sigma * w;
                st.N += g * g;
            }
        }
    }

    private void ApplyLazyDecay(FeatureState st, int currentDay)
    {
        var delta = currentDay - st.LastDay;
        if (delta <= 0) return;
        var factor = Math.Pow(_dailyDecay, delta);
        st.Z *= factor;
        st.N *= factor;
        st.LastDay = currentDay;
    }

    private static double Sigmoid(double x)
    {
        x = Math.Clamp(x, -20.0, 20.0);
        return 1.0 / (1.0 + Math.Exp(-x));
    }

    public const int StateVersion = 1;
    private sealed record FtrlStateDto(int Version, Dictionary<string, double[]> Weights);

    public void Reset()
    {
        lock (_gate) _weights.Clear();
    }

    public byte[] ExportState()
    {
        lock (_gate)
        {
            var map = new Dictionary<string, double[]>(_weights.Count, StringComparer.Ordinal);
            foreach (var (k, st) in _weights) map[k] = new[] { st.Z, st.N, st.LastDay };
            return JsonSerializer.SerializeToUtf8Bytes(new FtrlStateDto(StateVersion, map));
        }
    }

    public bool TryImportState(ReadOnlySpan<byte> blob)
    {
        try
        {
            var dto = JsonSerializer.Deserialize<FtrlStateDto>(blob);
            if (dto is null || dto.Version != StateVersion || dto.Weights is null) return false;
            var next = new Dictionary<string, FeatureState>(dto.Weights.Count, StringComparer.Ordinal);
            foreach (var (k, arr) in dto.Weights)
            {
                if (arr is null || arr.Length != 3 || !double.IsFinite(arr[0]) || !double.IsFinite(arr[1]) || arr[1] < 0 || !double.IsFinite(arr[2]) || arr[2] < 0 || arr[2] > 100_000)
                    return false;
                next[k] = new FeatureState { Z = arr[0], N = arr[1], LastDay = (int)arr[2] };
            }
            lock (_gate)
            {
                _weights.Clear();
                foreach (var (k, v) in next) _weights[k] = v;
            }
            return true;
        }
        catch { return false; }
    }
}
