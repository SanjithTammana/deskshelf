namespace DeskShelf.Policies;

internal sealed record TabCandidate(
    int TabId,
    string Domain,
    string OpenerType,
    double RamMb,
    double IdleMinutes,
    bool IsActive,
    bool IsPinned,
    bool IsAudible,
    bool HasDirtyForm,
    bool IsNonDiscardableChallenge,
    bool MatchesActiveIdeProject,
    double[] Features,
    bool InHotParallelThread = false);

internal sealed record TabEvictionScore(int TabId, bool Eligible, string? VetoReason, double PredictedReactivate, double LhdDensity);

/// <summary>
/// Stage 2 Learned Tab-Sleep Eviction:
/// 1. Hard DiscardEligibilityPolicy vetoes FIRST.
/// 2. Dual-matrix D-LinUCB (V_t with gamma, V_tilde_t with gamma^2, exact Cholesky solve — NEVER
///    rank-1 Sherman-Morrison on a discounted matrix).
/// 3. Ranks eligible tabs by LHD hit density: P(reactivate within W) / max(1, ramMb), with
///    GL-Cache domain cold-start priors and Chapelle censoring horizon H for delayed feedback.
/// </summary>
internal sealed class TabEvictionPolicy
{
    public const double DefaultGamma = 0.985;
    public const double DefaultLambda = 1.0;
    public const double CensoringHorizonMinutes = 60.0;

    private readonly object _gate = new();
    private readonly int _dim;
    private readonly double _gamma;
    private readonly double _lambda;
    private readonly double[] _v;      // V_t = gamma * V_{t-1} + x x^T + lambda * I
    private readonly double[] _vTilde; // V_tilde_t = gamma^2 * V_tilde_{t-1} + x x^T + lambda * I
    private readonly double[] _b;      // b_t = gamma * b_{t-1} + r_t * x
    private readonly Dictionary<string, (double Hits, double Total)> _groupPriors = new(StringComparer.OrdinalIgnoreCase);

    public int Dimension => _dim;

    public TabEvictionPolicy(int dim = 6, double gamma = DefaultGamma, double lambda = DefaultLambda)
    {
        if (dim is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(dim));
        if (!double.IsFinite(gamma) || gamma <= 0.0 || gamma > 1.0) throw new ArgumentOutOfRangeException(nameof(gamma));
        if (!double.IsFinite(lambda) || lambda <= 0.0) throw new ArgumentOutOfRangeException(nameof(lambda));
        _dim = dim;
        _gamma = gamma;
        _lambda = lambda;
        _v = new double[dim * dim];
        _vTilde = new double[dim * dim];
        _b = new double[dim];
        for (var i = 0; i < dim; i++)
        {
            _v[i * dim + i] = lambda;
            _vTilde[i * dim + i] = lambda;
        }
    }

    public static string? GetHardVeto(TabCandidate tab)
    {
        if (tab.IsActive) return "active";
        if (tab.IsPinned) return "pinned";
        if (tab.IsAudible) return "audible";
        if (tab.HasDirtyForm) return "dirty_form";
        if (tab.IsNonDiscardableChallenge) return "anti_bot_challenge";
        return null;
    }

    /// <summary>Computes exact Cholesky-solved theta = V_t^-1 b_t and dual variance x^T V_t^-1 V_tilde_t V_t^-1 x.</summary>
    public (double Mean, double Variance) PredictRaw(ReadOnlySpan<double> x)
    {
        if (x.Length != _dim) throw new ArgumentException($"Expected feature dim {_dim}.", nameof(x));
        for (var i = 0; i < _dim; i++)
            if (!double.IsFinite(x[i])) return (0.35, 1.0);

        lock (_gate)
        {
            var l = CholeskyFactor(_v, _dim);
            var theta = CholeskySolve(l, _b, _dim);

            var mean = 0.0;
            for (var i = 0; i < _dim; i++) mean += theta[i] * x[i];

            // Compute u = V_t^-1 x, then variance = u^T V_tilde_t u.
            var xArr = x.ToArray();
            var u = CholeskySolve(l, xArr, _dim);
            var varSum = 0.0;
            for (var i = 0; i < _dim; i++)
            {
                var rowDot = 0.0;
                var rowOff = i * _dim;
                for (var j = 0; j < _dim; j++) rowDot += _vTilde[rowOff + j] * u[j];
                varSum += u[i] * rowDot;
            }
            return (double.IsFinite(mean) ? mean : 0.35, double.IsFinite(varSum) ? Math.Max(0.0, varSum) : 1.0);
        }
    }

    public bool Update(ReadOnlySpan<double> x, double reactivated01, string domain, double elapsedMinutesSinceSleep = CensoringHorizonMinutes)
    {
        if (x.Length != _dim) throw new ArgumentException($"Expected feature dim {_dim}.", nameof(x));
        if (!double.IsFinite(reactivated01) || !double.IsFinite(elapsedMinutesSinceSleep)) return false;
        for (var i = 0; i < _dim; i++)
            if (!double.IsFinite(x[i])) return false;

        // Chapelle delayed-feedback guard: negative labels count only after censoring horizon H.
        var y = Math.Clamp(reactivated01, 0.0, 1.0);
        if (y < 0.5 && elapsedMinutesSinceSleep < CensoringHorizonMinutes) return false;

        lock (_gate)
        {
            // Discount both matrices explicitly (dual-matrix D-LinUCB, Russac et al. NeurIPS '19).
            var g2 = _gamma * _gamma;
            for (var i = 0; i < _dim; i++)
            {
                var off = i * _dim;
                for (var j = 0; j < _dim; j++)
                {
                    var reg = i == j ? (1.0 - _gamma) * _lambda : 0.0;
                    var reg2 = i == j ? (1.0 - g2) * _lambda : 0.0;
                    _v[off + j] = _gamma * _v[off + j] + x[i] * x[j] + reg;
                    _vTilde[off + j] = g2 * _vTilde[off + j] + x[i] * x[j] + reg2;
                }
                _b[i] = _gamma * _b[i] + y * x[i];
            }

            // Update GL-Cache domain group cold-start prior.
            if (!string.IsNullOrEmpty(domain))
            {
                _groupPriors.TryGetValue(domain, out var prev);
                _groupPriors[domain] = (prev.Hits + y, prev.Total + 1.0);
            }
        }
        return true;
    }

    public double GetGroupPrior(string domain)
    {
        if (string.IsNullOrEmpty(domain)) return 0.35;
        lock (_gate)
        {
            if (!_groupPriors.TryGetValue(domain, out var st))
                return 0.35; // Weak neutral cold-start prior
            return (st.Hits + 1.0) / (st.Total + 3.0);
        }
    }

    public IReadOnlyList<TabEvictionScore> RankForEviction(IReadOnlyList<TabCandidate> tabs)
    {
        var list = new List<TabEvictionScore>(tabs.Count);
        foreach (var tab in tabs)
        {
            var veto = GetHardVeto(tab);
            if (veto is not null)
            {
                list.Add(new TabEvictionScore(tab.TabId, false, veto, 1.0, double.PositiveInfinity));
                continue;
            }
            var (mean, variance) = PredictRaw(tab.Features);
            var prior = GetGroupPrior(tab.Domain);
            var ideBoost = tab.MatchesActiveIdeProject ? 0.25 : 0.0;
            var parallelBoost = tab.InHotParallelThread ? 0.20 : 0.0;
            // Conservative optimistic term keeps high-uncertainty tabs slightly safer from premature sleep (F-C12).
            var ucbBoost = 0.05 * Math.Sqrt(variance);
            var pReact = Math.Clamp(0.55 * mean + 0.45 * prior + ideBoost + parallelBoost + ucbBoost, 0.01, 0.99);
            var safeRam = double.IsFinite(tab.RamMb) && tab.RamMb > 1.0 ? tab.RamMb : 1.0;
            // LHD hit density: lower = better candidate to sleep first; map NaN to PositiveInfinity (never evict first).
            var lhd = double.IsFinite(pReact) ? pReact / safeRam : double.PositiveInfinity;
            list.Add(new TabEvictionScore(tab.TabId, true, null, pReact, lhd));
        }

        // Eligible tabs sorted ascending by LHD hit density (lowest cost per MB freed first); vetoed last.
        return list
            .OrderByDescending(x => x.Eligible)
            .ThenBy(x => x.LhdDensity)
            .ToList();
    }

    private static double[] CholeskyFactor(double[] a, int n)
    {
        var l = new double[n * n];
        for (var i = 0; i < n; i++)
        {
            for (var j = 0; j <= i; j++)
            {
                var sum = a[i * n + j];
                for (var k = 0; k < j; k++) sum -= l[i * n + k] * l[j * n + k];
                if (i == j)
                {
                    if (sum <= 1e-12) sum = 1e-12;
                    l[i * n + j] = Math.Sqrt(sum);
                }
                else
                {
                    l[i * n + j] = sum / l[j * n + j];
                }
            }
        }
        return l;
    }

    private static double[] CholeskySolve(double[] l, double[] b, int n)
    {
        var y = new double[n];
        for (var i = 0; i < n; i++)
        {
            var sum = b[i];
            for (var k = 0; k < i; k++) sum -= l[i * n + k] * y[k];
            y[i] = sum / l[i * n + i];
        }
        var x = new double[n];
        for (var i = n - 1; i >= 0; i--)
        {
            var sum = y[i];
            for (var k = i + 1; k < n; k++) sum -= l[k * n + i] * x[k];
            x[i] = sum / l[i * n + i];
        }
        return x;
    }

    public const int StateVersion = 1;

    private sealed record PolicyStateDto(int Version, int Dim, double Gamma, double Lambda, double[] V, double[] VTilde, double[] B, Dictionary<string, double[]> Priors);

    public void Reset()
    {
        lock (_gate)
        {
            Array.Clear(_v);
            Array.Clear(_vTilde);
            Array.Clear(_b);
            for (var i = 0; i < _dim; i++)
            {
                _v[i * _dim + i] = _lambda;
                _vTilde[i * _dim + i] = _lambda;
            }
            _groupPriors.Clear();
        }
    }

    public byte[] ExportState()
    {
        lock (_gate)
        {
            var priors = new Dictionary<string, double[]>(_groupPriors.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, (hits, total)) in _groupPriors) priors[k] = new[] { hits, total };
            var dto = new PolicyStateDto(StateVersion, _dim, _gamma, _lambda, (double[])_v.Clone(), (double[])_vTilde.Clone(), (double[])_b.Clone(), priors);
            return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(dto);
        }
    }

    /// <summary>Validates version, dimensions, finiteness, and positive diagonals before mutating live state (P-RT-1).</summary>
    public bool TryImportState(ReadOnlySpan<byte> blob)
    {
        try
        {
            var dto = System.Text.Json.JsonSerializer.Deserialize<PolicyStateDto>(blob);
            if (dto is null || dto.Version != StateVersion || dto.Dim != _dim) return false;
            if (dto.V is null || dto.VTilde is null || dto.B is null) return false;
            var n2 = _dim * _dim;
            if (dto.V.Length != n2 || dto.VTilde.Length != n2 || dto.B.Length != _dim) return false;
            if (!AllFinite(dto.V) || !AllFinite(dto.VTilde) || !AllFinite(dto.B)) return false;
            for (var i = 0; i < _dim; i++)
            {
                if (dto.V[i * _dim + i] <= 0.0 || dto.VTilde[i * _dim + i] <= 0.0) return false;
                for (var j = i + 1; j < _dim; j++)
                {
                    if (Math.Abs(dto.V[i * _dim + j] - dto.V[j * _dim + i]) > 1e-6) return false;
                    if (Math.Abs(dto.VTilde[i * _dim + j] - dto.VTilde[j * _dim + i]) > 1e-6) return false;
                }
            }
            if (!IsStrictlyPositiveDefinite(dto.V, _dim) || !IsStrictlyPositiveDefinite(dto.VTilde, _dim))
                return false;

            var priors = new Dictionary<string, (double Hits, double Total)>(StringComparer.OrdinalIgnoreCase);
            if (dto.Priors is not null)
            {
                foreach (var (k, pair) in dto.Priors)
                {
                    if (pair is null || pair.Length != 2 || !double.IsFinite(pair[0]) || !double.IsFinite(pair[1]) || pair[1] < 0)
                        return false;
                    priors[k] = (pair[0], pair[1]);
                }
            }

            lock (_gate)
            {
                Array.Copy(dto.V, _v, n2);
                Array.Copy(dto.VTilde, _vTilde, n2);
                Array.Copy(dto.B, _b, _dim);
                _groupPriors.Clear();
                foreach (var (k, v) in priors) _groupPriors[k] = v;
            }
            return true;
        }
        catch { return false; }
    }

    private static bool AllFinite(double[] arr)
    {
        for (var i = 0; i < arr.Length; i++)
            if (!double.IsFinite(arr[i])) return false;
        return true;
    }

    private static bool IsStrictlyPositiveDefinite(double[] a, int n)
    {
        var l = new double[n * n];
        for (var i = 0; i < n; i++)
        {
            for (var j = 0; j <= i; j++)
            {
                var sum = a[i * n + j];
                for (var k = 0; k < j; k++) sum -= l[i * n + k] * l[j * n + k];
                if (i == j)
                {
                    if (!double.IsFinite(sum) || sum <= 1e-12) return false;
                    l[i * n + j] = Math.Sqrt(sum);
                }
                else
                {
                    l[i * n + j] = sum / l[j * n + j];
                }
            }
        }
        return true;
    }
}
