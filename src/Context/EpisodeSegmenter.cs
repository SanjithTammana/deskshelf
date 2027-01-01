using System.Text.Json;

namespace DeskShelf.Context;

/// <summary>
/// Hybrid episode segmenter: tiered 180 s / 600 s AFK + &lt; 90 s micro-interruption folding
/// + bounded K=120 BOCPD (30 s bins, Beta(1,3) domain-switch likelihood, h=1/30, 2-bin refractory,
/// lag l=2, trigger 0.65) + SWISH sphere linking (Jaccard &gt;= 0.30 within 24 h).
/// </summary>
internal sealed class EpisodeSegmenter
{
    public const int BinSeconds = 30;
    public const int MaxRunLength = 120; // K = 120 (60 min max; O(K) time, ~2 KB RAM)
    public const double HazardRate = 1.0 / 30.0;
    public const int RefractoryBins = 2; // 60 s cooldown
    public const int LagBins = 2;
    public const double TriggerThreshold = 0.65;
    public const double Alpha0 = 1.0;
    public const double Beta0 = 3.0;
    public const int MicroInterruptionMaxSec = 90;
    public const int AfkGeneralSec = 180;
    public const int AfkMediaSec = 600;
    public const double SwishJaccardMin = 0.30;
    public const long SwishLookbackSec = 24 * 3600;

    private readonly object _gate = new();
    private readonly double[] _runProbs = new double[MaxRunLength + 1];
    private readonly double[] _nextProbs = new double[MaxRunLength + 1];
    private readonly double[] _alpha = new double[MaxRunLength + 1];
    private readonly double[] _beta = new double[MaxRunLength + 1];

    private readonly List<string> _microSwitches = new();
    private readonly HashSet<string> _activeEntities = new(StringComparer.Ordinal);
    private readonly HashSet<string> _activeTokens = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SealedSummary> _recentSealed = new();

    private long _activeStartTs;
    private long _lastEventTs;
    private long _lastBinTs;
    private string _activeBoundarySrc = BoundarySource.Bocpd;
    private string? _activeLabel;
    private string? _lastDomain;
    private long _currentEpisodeId;
    private long? _continuedFromId;
    private int _binsSinceSplit;
    private int _binSwitches;
    private int _binEvents;
    private string? _excursionDomain;
    private long _excursionStartTs;
    private string? _preExcursionDomain;

    private sealed record SealedSummary(long Id, long EndedAt, HashSet<string> Entities, HashSet<string> Tokens);

    public bool HasActiveEpisode
    {
        get { lock (_gate) return _activeStartTs > 0; }
    }

    public string? ActiveLabel
    {
        get { lock (_gate) return _activeLabel; }
    }

    public int MicroSwitchCount
    {
        get { lock (_gate) return _microSwitches.Count; }
    }

    public double LastChangepointProb { get; private set; }

    public EpisodeSegmenter()
    {
        ResetRunLength();
    }

    /// <summary>Ingests one activity observation; returns a newly sealed episode if a boundary fired.</summary>
    public Episode? Observe(long tsUnixSec, string entityKey, string domainOrExe, bool mediaOrMeetingActive, IEnumerable<string>? tokens = null)
    {
        lock (_gate)
        {
            Episode? sealedEp = null;

            // 1. Tiered AFK split (180 s general / 600 s media or meeting).
            var afkCap = mediaOrMeetingActive ? AfkMediaSec : AfkGeneralSec;
            if (_activeStartTs > 0 && tsUnixSec - _lastEventTs >= afkCap)
            {
                sealedEp = SealCore(_lastEventTs, BoundarySource.Afk);
            }

            if (_activeStartTs == 0)
            {
                StartNewCore(tsUnixSec, BoundarySource.Bocpd, null, domainOrExe, entityKey, tokens);
                return sealedEp;
            }

            // 2. Micro-interruption folding (< 90 s excursion returning to prior domain folds instead of splitting).
            if (!string.Equals(domainOrExe, _lastDomain, StringComparison.OrdinalIgnoreCase))
            {
                if (_excursionDomain is null)
                {
                    _preExcursionDomain = _lastDomain;
                    _excursionDomain = domainOrExe;
                    _excursionStartTs = tsUnixSec;
                }
                else if (string.Equals(domainOrExe, _preExcursionDomain, StringComparison.OrdinalIgnoreCase) &&
                         tsUnixSec - _excursionStartTs < MicroInterruptionMaxSec)
                {
                    _microSwitches.Add(_excursionDomain);
                    if (_microSwitches.Count > 32) _microSwitches.RemoveAt(0);
                    _excursionDomain = null;
                    _preExcursionDomain = null;
                    _lastEventTs = tsUnixSec;
                    return sealedEp;
                }
                else if (tsUnixSec - _excursionStartTs >= MicroInterruptionMaxSec)
                {
                    _binSwitches++;
                    _lastDomain = _excursionDomain;
                    _excursionDomain = domainOrExe;
                    _excursionStartTs = tsUnixSec;
                }
                else
                {
                    _binSwitches++;
                }
            }
            else if (_excursionDomain is not null && tsUnixSec - _excursionStartTs < MicroInterruptionMaxSec)
            {
                _microSwitches.Add(_excursionDomain);
                if (_microSwitches.Count > 32) _microSwitches.RemoveAt(0);
                _excursionDomain = null;
                _preExcursionDomain = null;
            }

            _binEvents++;
            _lastEventTs = tsUnixSec;
            _activeEntities.Add(entityKey);
            if (tokens is not null)
                foreach (var t in tokens) _activeTokens.Add(t);

            // 3. Advance 30 s BOCPD bin(s) while elapsed >= BinSeconds.
            while (tsUnixSec - _lastBinTs >= BinSeconds)
            {
                var switched = _binEvents > 0 && _binSwitches > 0 ? 1 : 0;
                _lastBinTs += BinSeconds;
                _binEvents = 0;
                _binSwitches = 0;
                var cpProb = StepBocpd(switched);
                LastChangepointProb = cpProb;
                if (cpProb >= TriggerThreshold && _binsSinceSplit > RefractoryBins && _activeLabel is null)
                {
                    sealedEp = SealCore(_lastBinTs, BoundarySource.Bocpd);
                    StartNewCore(_lastBinTs, BoundarySource.Bocpd, null, domainOrExe, entityKey, tokens);
                    break;
                }
            }

            return sealedEp;
        }
    }

    /// <summary>Direct single-bin BOCPD tick (exposed for deterministic O(K) verification).</summary>
    public double StepBocpd(int switched)
    {
        var obs = switched != 0 ? 1.0 : 0.0;
        Array.Clear(_nextProbs, 0, _nextProbs.Length);

        var hazardActive = _binsSinceSplit >= RefractoryBins ? HazardRate : 0.0;
        var growthSum = 0.0;
        var cpMass = 0.0;

        for (var r = 0; r <= MaxRunLength; r++)
        {
            var pr = _runProbs[r];
            if (pr < 1e-12) continue;

            // Beta-Bernoulli posterior predictive probability.
            var p1 = _alpha[r] / (_alpha[r] + _beta[r]);
            var pred = obs > 0.5 ? p1 : (1.0 - p1);

            var nextR = Math.Min(r + 1, MaxRunLength);
            var growth = pr * pred * (1.0 - hazardActive);
            var cp = pr * pred * hazardActive;

            _nextProbs[nextR] += growth;
            cpMass += cp;
            growthSum += growth;
        }

        _nextProbs[0] += cpMass;

        // Normalize probabilities.
        var total = growthSum + cpMass;
        if (total <= 0)
        {
            ResetRunLength();
            return 0;
        }
        for (var r = 0; r <= MaxRunLength; r++) _runProbs[r] = _nextProbs[r] / total;

        // Shift conjugate sufficient statistics right by 1 bin.
        for (var r = MaxRunLength; r >= 1; r--)
        {
            _alpha[r] = _alpha[r - 1] + obs;
            _beta[r] = _beta[r - 1] + (1.0 - obs);
        }
        _alpha[0] = Alpha0;
        _beta[0] = Beta0;
        _binsSinceSplit++;

        // Lagged changepoint probability mass over [0..LagBins].
        var lagged = 0.0;
        for (var r = 0; r <= Math.Min(LagBins, MaxRunLength); r++) lagged += _runProbs[r];
        return lagged;
    }

    /// <summary>Gold-labeled Focus/Workspace start overrides boundary source immediately.</summary>
    public Episode? StartGoldEpisode(long tsUnixSec, string boundarySrc, string label, string? initialEntity = null)
    {
        lock (_gate)
        {
            Episode? prev = _activeStartTs > 0 ? SealCore(tsUnixSec, boundarySrc) : null;
            StartNewCore(tsUnixSec, boundarySrc, label, label, initialEntity ?? label, new[] { label.ToLowerInvariant() });
            return prev;
        }
    }

    public Episode? SealActiveEpisode(long tsUnixSec, string? boundarySrc = null)
    {
        lock (_gate)
        {
            if (_activeStartTs == 0) return null;
            return SealCore(tsUnixSec, boundarySrc ?? _activeBoundarySrc);
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _activeStartTs = 0;
            _lastEventTs = 0;
            _lastBinTs = 0;
            _activeLabel = null;
            _lastDomain = null;
            _excursionDomain = null;
            _preExcursionDomain = null;
            _microSwitches.Clear();
            _activeEntities.Clear();
            _activeTokens.Clear();
            _recentSealed.Clear();
            _continuedFromId = null;
            _binEvents = 0;
            _binSwitches = 0;
            LastChangepointProb = 0;
            ResetRunLength();
        }
    }

    private void StartNewCore(long ts, string boundarySrc, string? label, string domain, string entityKey, IEnumerable<string>? tokens)
    {
        _currentEpisodeId++;
        _activeStartTs = ts;
        _lastEventTs = ts;
        _lastBinTs = ts;
        _activeBoundarySrc = boundarySrc;
        _activeLabel = label;
        _lastDomain = domain;
        _excursionDomain = null;
        _preExcursionDomain = null;
        _microSwitches.Clear();
        _activeEntities.Clear();
        _activeTokens.Clear();
        _activeEntities.Add(entityKey);
        if (tokens is not null)
            foreach (var t in tokens) _activeTokens.Add(t);
        _continuedFromId = FindSwishContinuation(ts);
        _binEvents = 1;
        _binSwitches = 0;
        ResetRunLength();
    }

    private Episode SealCore(long endedAt, string boundarySrc)
    {
        var ep = new Episode(
            Id: 0,
            StartedAt: _activeStartTs,
            EndedAt: Math.Max(_activeStartTs, endedAt),
            BoundarySrc: _activeLabel is not null ? _activeBoundarySrc : boundarySrc,
            ContinuedFromId: _continuedFromId,
            ExplicitTaskLabel: _activeLabel,
            MicroSwitchesJson: JsonSerializer.Serialize(_microSwitches),
            TokensJson: JsonSerializer.Serialize(_activeTokens.Take(64)),
            EntityIdsJson: JsonSerializer.Serialize(_activeEntities.Take(64)),
            TransitionSeqJson: "[]",
            Receipt: TextBounds.Clip($"{_activeLabel ?? _lastDomain ?? "episode"} ({_activeEntities.Count} items)", TextBounds.ReceiptMax));

        _recentSealed.Add(new SealedSummary(_currentEpisodeId, endedAt, new HashSet<string>(_activeEntities), new HashSet<string>(_activeTokens, StringComparer.OrdinalIgnoreCase)));
        // Prune old sealed summaries beyond 24 h lookback.
        _recentSealed.RemoveAll(s => endedAt - s.EndedAt > SwishLookbackSec);
        if (_recentSealed.Count > 64) _recentSealed.RemoveRange(0, _recentSealed.Count - 64);

        _activeStartTs = 0;
        _activeLabel = null;
        _microSwitches.Clear();
        _activeEntities.Clear();
        _activeTokens.Clear();
        _excursionDomain = null;
        _preExcursionDomain = null;
        ResetRunLength();
        return ep;
    }

    private long? FindSwishContinuation(long nowTs)
    {
        long? bestId = null;
        var bestJaccard = SwishJaccardMin;
        foreach (var s in _recentSealed)
        {
            if (nowTs - s.EndedAt > SwishLookbackSec) continue;
            var j = Jaccard(_activeEntities, s.Entities);
            var jt = _activeTokens.Count > 0 && s.Tokens.Count > 0 ? Jaccard(_activeTokens, s.Tokens) : 0.0;
            var score = Math.Max(j, jt);
            if (score >= bestJaccard)
            {
                bestJaccard = score;
                bestId = s.Id;
            }
        }
        return bestId;
    }

    private static double Jaccard<T>(HashSet<T> a, HashSet<T> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        var inter = 0;
        foreach (var x in a)
            if (b.Contains(x)) inter++;
        var union = a.Count + b.Count - inter;
        return union == 0 ? 0 : (double)inter / union;
    }

    private void ResetRunLength()
    {
        Array.Clear(_runProbs, 0, _runProbs.Length);
        _runProbs[0] = 1.0;
        for (var r = 0; r <= MaxRunLength; r++)
        {
            _alpha[r] = Alpha0;
            _beta[r] = Beta0;
        }
        _binsSinceSplit = 0;
    }
}
