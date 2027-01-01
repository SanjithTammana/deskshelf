namespace DeskShelf.Policies;

/// <summary>
/// Stage 2 Calibrated Initiative Gate &amp; Evaluation Guardrails:
/// - Chow risk-coverage abstention cutoff + conservative daily nag budget.
/// - AgACI/DtACI-style online alpha adaptation under distribution shift.
/// - Brier, ECE_SWEEP (Roelofs AISTATS '22), SNIPS replay, and 30m moving-block bootstrap.
/// </summary>
internal sealed class InitiativeGate
{
    private readonly object _gate = new();
    private readonly double _minConfidence;
    private readonly int _dailyNagBudget;
    private readonly double _targetAlpha;
    private double _adaptiveAlpha;
    private int _currentDay;
    private int _nagsToday;
    private int _labeledCount;

    public double AdaptiveAlpha { get { lock (_gate) return _adaptiveAlpha; } }
    public double EffectiveConfidenceCutoff { get { lock (_gate) return Math.Clamp(_minConfidence + (_targetAlpha - _adaptiveAlpha) * 2.0, 0.40, 0.95); } }
    public int NagsUsedToday { get { lock (_gate) return _nagsToday; } }
    public int LabeledCount { get { lock (_gate) return _labeledCount; } }

    public InitiativeGate(double minConfidence = 0.65, int dailyNagBudget = 8, double targetAlpha = 0.10)
    {
        _minConfidence = minConfidence;
        _dailyNagBudget = dailyNagBudget;
        _targetAlpha = targetAlpha;
        _adaptiveAlpha = targetAlpha;
    }

    public bool ShouldSurface(double confidence, int dayIndex)
    {
        lock (_gate)
        {
            if (dayIndex != _currentDay)
            {
                _currentDay = dayIndex;
                _nagsToday = 0;
            }
            var effectiveCutoff = Math.Clamp(_minConfidence + (_targetAlpha - _adaptiveAlpha) * 2.0, 0.40, 0.95);
            if (double.IsNaN(confidence) || confidence < effectiveCutoff) return false;
            if (_nagsToday >= _dailyNagBudget) return false;
            _nagsToday++;
            return true;
        }
    }

    /// <summary>Online adaptive conformal alpha step (Gibbs &amp; Candes / Zaffran AgACI style).</summary>
    public void UpdateCoverage(bool miscovered, double stepSize = 0.02)
    {
        var err = miscovered ? 1.0 : 0.0;
        lock (_gate)
            _adaptiveAlpha = Math.Clamp(_adaptiveAlpha + stepSize * (_targetAlpha - err), 0.01, 0.50);
    }

    public static double BrierScore(ReadOnlySpan<double> probs, ReadOnlySpan<double> labels)
    {
        if (probs.Length == 0 || probs.Length != labels.Length) throw new ArgumentException("Mismatched spans.");
        var sum = 0.0;
        for (var i = 0; i < probs.Length; i++)
        {
            var d = probs[i] - labels[i];
            sum += d * d;
        }
        return sum / probs.Length;
    }

    /// <summary>ECE_SWEEP (Roelofs AISTATS '22): largest monotonic equal-mass bin count without bias violation.</summary>
    public static double EceSweep(IReadOnlyList<(double Prob, double Label)> items, int maxBins = 20)
    {
        if (items.Count == 0) return 0.0;
        var sorted = items.OrderBy(x => x.Prob).ToList();
        var bestBins = 1;
        var limit = Math.Min(maxBins, Math.Max(1, sorted.Count / 2));
        for (var b = 2; b <= limit; b++)
        {
            if (IsMonotonicBinMeans(sorted, b)) bestBins = b;
            else break;
        }
        return EqualMassEce(sorted, bestBins);
    }

    private static bool IsMonotonicBinMeans(List<(double Prob, double Label)> sorted, int bins)
    {
        var prev = -1.0;
        for (var b = 0; b < bins; b++)
        {
            var lo = b * sorted.Count / bins;
            var hi = (b + 1) * sorted.Count / bins;
            if (hi <= lo) continue;
            var mean = 0.0;
            for (var i = lo; i < hi; i++) mean += sorted[i].Label;
            mean /= (hi - lo);
            if (mean + 1e-9 < prev) return false;
            prev = mean;
        }
        return true;
    }

    private static double EqualMassEce(List<(double Prob, double Label)> sorted, int bins)
    {
        var ece = 0.0;
        for (var b = 0; b < bins; b++)
        {
            var lo = b * sorted.Count / bins;
            var hi = (b + 1) * sorted.Count / bins;
            if (hi <= lo) continue;
            double pSum = 0, ySum = 0;
            for (var i = lo; i < hi; i++) { pSum += sorted[i].Prob; ySum += sorted[i].Label; }
            var cnt = hi - lo;
            ece += ((double)cnt / sorted.Count) * Math.Abs(pSum / cnt - ySum / cnt);
        }
        return ece;
    }

    /// <summary>Self-Normalized Inverse Propensity Scoring (SNIPS, Swaminathan &amp; Joachims '15).</summary>
    public static double Snips(IReadOnlyList<(double Reward, double TargetProb, double LoggingPropensity)> samples)
    {
        double num = 0, den = 0;
        foreach (var s in samples)
        {
            var w = s.TargetProb / Math.Max(1e-6, s.LoggingPropensity);
            num += w * s.Reward;
            den += w;
        }
        return den <= 0 ? 0.0 : num / den;
    }

    /// <summary>Fixed-seed moving-block bootstrap CI (30m blocks respect temporal autocorrelation).</summary>
    public static (double Low, double High) MovingBlockBootstrapMeanCi(IReadOnlyList<double> values, int blockSize, int resamples = 2000, int seed = 42)
    {
        var n = values.Count;
        if (n == 0) return (0, 0);
        var b = Math.Clamp(blockSize, 1, n);
        var rng = new Random(seed);
        var means = new double[resamples];
        for (var r = 0; r < resamples; r++)
        {
            double sum = 0;
            var taken = 0;
            while (taken < n)
            {
                var start = rng.Next(0, n - b + 1);
                for (var k = 0; k < b && taken < n; k++) { sum += values[start + k]; taken++; }
            }
            means[r] = sum / n;
        }
        Array.Sort(means);
        return (means[(int)(0.025 * (resamples - 1))], means[(int)(0.975 * (resamples - 1))]);
    }

    public const int StateVersion = 1;
    private sealed record GateStateDto(int Version, double AdaptiveAlpha, int CurrentDay, int NagsToday, int LabeledCount);

    public void RecordObservation() { lock (_gate) _labeledCount++; }

    public void Reset()
    {
        lock (_gate)
        {
            _adaptiveAlpha = _targetAlpha;
            _currentDay = 0;
            _nagsToday = 0;
            _labeledCount = 0;
        }
    }

    public byte[] ExportState()
    {
        lock (_gate)
            return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new GateStateDto(StateVersion, _adaptiveAlpha, _currentDay, _nagsToday, _labeledCount));
    }

    public bool TryImportState(ReadOnlySpan<byte> blob)
    {
        try
        {
            var dto = System.Text.Json.JsonSerializer.Deserialize<GateStateDto>(blob);
            if (dto is null || dto.Version != StateVersion) return false;
            if (!double.IsFinite(dto.AdaptiveAlpha) || dto.AdaptiveAlpha < 0.01 || dto.AdaptiveAlpha > 0.50 || dto.NagsToday < 0 || dto.LabeledCount < 0)
                return false;
            lock (_gate)
            {
                _adaptiveAlpha = dto.AdaptiveAlpha;
                _currentDay = dto.CurrentDay;
                _nagsToday = dto.NagsToday;
                _labeledCount = dto.LabeledCount;
            }
            return true;
        }
        catch { return false; }
    }
}
