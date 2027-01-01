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
/// Targeted path-aware Focus Shield friction gradient (Cox '16, Kovacs CSCW '18 / CHI '19 / CHI '21,
/// one sec PNAS '23 / CHI '24). Explicitly separates temporary auto-rebound pauses from modifying
/// permanent default rules.
/// </summary>
internal sealed class FocusShieldPolicy
{
    private readonly List<FocusRule> _rules = new();
    private long _reboundAtUnixSec;

    public long ReboundAtUnixSec => _reboundAtUnixSec;
    public IReadOnlyList<FocusRule> Rules => _rules;

    public void SetRules(IEnumerable<FocusRule> rules)
    {
        _rules.Clear();
        _rules.AddRange(rules);
    }

    /// <summary>Temporary pause with explicit auto-rebound timestamp — NEVER alters DefaultEnabled.</summary>
    public long PauseTemporarily(long nowUnixSec, int minutes)
    {
        var clamped = Math.Clamp(minutes, 2, 120);
        _reboundAtUnixSec = nowUnixSec + clamped * 60L;
        return _reboundAtUnixSec;
    }

    public FocusDecision Evaluate(string urlOrDomain, long nowUnixSec, int priorVisitsThisSession)
    {
        if (string.IsNullOrWhiteSpace(urlOrDomain)) return new FocusDecision(FocusAction.Allow, null, null);
        if (urlOrDomain.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
            urlOrDomain.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase))
            return new FocusDecision(FocusAction.Allow, null, null);

        var matched = _rules.FirstOrDefault(r =>
            r.DefaultEnabled && urlOrDomain.Contains(r.DomainOrPath, StringComparison.OrdinalIgnoreCase));
        if (matched is null) return new FocusDecision(FocusAction.Allow, null, null);

        if (nowUnixSec < _reboundAtUnixSec)
            return new FocusDecision(FocusAction.Allow, "Paused temporarily — auto-rebounds soon.", _reboundAtUnixSec);

        // Friction gradient escalation
        if (priorVisitsThisSession == 0)
            return new FocusDecision(FocusAction.AmbientBadge, matched.Rationale, null);
        if (priorVisitsThisSession <= 2)
            return new FocusDecision(FocusAction.Peek2mFriction, matched.Rationale, null);
        return new FocusDecision(FocusAction.StrictBlock, matched.Rationale, null);
    }
}
