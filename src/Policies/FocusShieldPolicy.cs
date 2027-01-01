namespace DeskShelf.Policies;

internal enum FocusAction
{
    Allow,
    AmbientBadge,
    Peek2mFriction,
    StrictBlock
}

internal sealed record FocusRule(string DomainOrPath, bool DefaultEnabled, string Rationale);

internal sealed record FocusDecision(FocusAction Action, string? Rationale, long? ReboundAtUnixSec);

/// <summary>
/// Thread-safe targeted path-aware Focus Shield friction gradient (Cox '16, Kovacs CSCW '18 / CHI '19 / CHI '21,
/// one sec PNAS '23 / CHI '24). Explicitly separates temporary auto-rebound pauses from modifying
/// permanent default rules.
/// </summary>
internal sealed class FocusShieldPolicy
{
    private readonly object _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly List<FocusRule> _rules = new();
    private long _reboundAtUnixSec;

    public FocusShieldPolicy(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public long ReboundAtUnixSec { get { lock (_gate) return _reboundAtUnixSec; } }
    public IReadOnlyList<FocusRule> Rules { get { lock (_gate) return _rules.ToList(); } }

    public void SetRules(IEnumerable<FocusRule> rules)
    {
        lock (_gate)
        {
            _rules.Clear();
            foreach (var r in rules)
            {
                if (_rules.Count >= 50) break;
                if (r is not null && !string.IsNullOrWhiteSpace(r.DomainOrPath))
                    _rules.Add(r);
            }
        }
    }

    /// <summary>Temporary pause with explicit auto-rebound timestamp — NEVER alters DefaultEnabled.</summary>
    public long PauseTemporarily(long nowUnixSec, int minutes)
    {
        var clamped = Math.Clamp(minutes, 2, 120);
        lock (_gate)
        {
            _reboundAtUnixSec = nowUnixSec + clamped * 60L;
            return _reboundAtUnixSec;
        }
    }

    private static string ExtractNormalizedHost(string urlOrDomain)
    {
        var raw = urlOrDomain.Trim();
        if (raw.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(raw, UriKind.Absolute, out var uri))
            return uri.Host.ToLowerInvariant().TrimStart('.').StartsWith("www.", StringComparison.Ordinal)
                ? uri.Host.ToLowerInvariant()[4..]
                : uri.Host.ToLowerInvariant();
        var slash = raw.IndexOfAny(new[] { '/', '?', '#' });
        if (slash >= 0) raw = raw[..slash];
        var colon = raw.IndexOf(':');
        if (colon >= 0) raw = raw[..colon];
        raw = raw.Trim().ToLowerInvariant().TrimStart('.');
        return raw.StartsWith("www.", StringComparison.Ordinal) ? raw[4..] : raw;
    }

    public FocusDecision Evaluate(string urlOrDomain, long nowUnixSec, int priorVisitsThisSession)
    {
        if (string.IsNullOrWhiteSpace(urlOrDomain)) return new FocusDecision(FocusAction.Allow, null, null);
        var host = ExtractNormalizedHost(urlOrDomain);
        if (host.Length == 0 || host is "localhost" or "127.0.0.1" or "::1")
            return new FocusDecision(FocusAction.Allow, null, null);

        lock (_gate)
        {
            var matched = _rules.FirstOrDefault(r =>
            {
                if (!r.DefaultEnabled) return false;
                var ruleHost = ExtractNormalizedHost(r.DomainOrPath);
                return ruleHost.Length > 0 &&
                       (host.Equals(ruleHost, StringComparison.OrdinalIgnoreCase) ||
                        host.EndsWith("." + ruleHost, StringComparison.OrdinalIgnoreCase));
            });
            if (matched is null) return new FocusDecision(FocusAction.Allow, null, null);

            if (nowUnixSec < _reboundAtUnixSec)
                return new FocusDecision(FocusAction.Allow, "Paused temporarily — auto-rebounds soon.", _reboundAtUnixSec);

            if (priorVisitsThisSession == 0)
                return new FocusDecision(FocusAction.AmbientBadge, matched.Rationale, null);
            if (priorVisitsThisSession <= 2)
                return new FocusDecision(FocusAction.Peek2mFriction, matched.Rationale, null);
            return new FocusDecision(FocusAction.StrictBlock, matched.Rationale, null);
        }
    }

    public const int StateVersion = 1;
    private sealed record FocusStateDto(int Version, FocusRule[] Rules, long ReboundAtUnixSec);

    public void Reset()
    {
        lock (_gate)
        {
            _rules.Clear();
            _reboundAtUnixSec = 0;
        }
    }

    public byte[] ExportState()
    {
        lock (_gate)
            return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new FocusStateDto(StateVersion, _rules.ToArray(), _reboundAtUnixSec));
    }

    public bool TryImportState(ReadOnlySpan<byte> blob)
    {
        try
        {
            var dto = System.Text.Json.JsonSerializer.Deserialize<FocusStateDto>(blob);
            var now = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
            if (dto is null || dto.Version != StateVersion || dto.Rules is null || dto.Rules.Length > 50 || dto.ReboundAtUnixSec < 0 || dto.ReboundAtUnixSec > now + 7200 + 300)
                return false;
            lock (_gate)
            {
                _rules.Clear();
                foreach (var r in dto.Rules)
                    if (r is not null && !string.IsNullOrWhiteSpace(r.DomainOrPath)) _rules.Add(r);
                _reboundAtUnixSec = dto.ReboundAtUnixSec;
            }
            return true;
        }
        catch { return false; }
    }
}
