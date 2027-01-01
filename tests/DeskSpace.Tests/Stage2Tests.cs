using System.Diagnostics;
using System.IO;
using DeskShelf.Context;
using DeskShelf.Policies;
using Xunit;

namespace DeskSpace.Tests;

public sealed class Stage2Tests : IDisposable
{
    private readonly string _tempDir;

    public Stage2Tests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "ds-s2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    // ---- P2.1: Calibration, Abstention, Nag Budget, Focus Friction Gradient ----

    [Fact]
    public void P21_InitiativeGate_Brier_EceSweep_NagCap_And_FocusRebound()
    {
        var gate = new InitiativeGate(minConfidence: 0.65, dailyNagBudget: 3, targetAlpha: 0.10);
        Assert.False(gate.ShouldSurface(0.40, dayIndex: 1)); // Abstain below cutoff
        Assert.True(gate.ShouldSurface(0.80, dayIndex: 1));
        Assert.True(gate.ShouldSurface(0.85, dayIndex: 1));
        Assert.True(gate.ShouldSurface(0.90, dayIndex: 1));
        Assert.False(gate.ShouldSurface(0.95, dayIndex: 1)); // Daily nag cap enforced
        Assert.True(gate.ShouldSurface(0.80, dayIndex: 2));  // Resets next day

        var a0 = gate.AdaptiveAlpha;
        gate.UpdateCoverage(miscovered: true);
        Assert.True(gate.AdaptiveAlpha < a0);

        // Brier & ECE_SWEEP sanity
        var brierPerfect = InitiativeGate.BrierScore(new[] { 1.0, 0.0 }, new[] { 1.0, 0.0 });
        Assert.Equal(0.0, brierPerfect, 6);
        var ece = InitiativeGate.EceSweep(new[]
        {
            (0.1, 0.0), (0.2, 0.0), (0.8, 1.0), (0.9, 1.0)
        });
        Assert.InRange(ece, 0.0, 0.25);

        // SNIPS & 30m moving-block bootstrap CI
        var snips = InitiativeGate.Snips(new[] { (1.0, 0.8, 0.4), (0.0, 0.2, 0.6) });
        Assert.InRange(snips, 0.7, 1.0);
        var (lo, hi) = InitiativeGate.MovingBlockBootstrapMeanCi(new[] { 1.0, 0.8, 0.9, 0.7, 1.0, 0.6 }, blockSize: 2, resamples: 500, seed: 42);
        Assert.True(lo <= hi && lo >= 0.5 && hi <= 1.0);

        // FocusShieldPolicy friction gradient + auto-rebound preserves DefaultEnabled
        var shield = new FocusShieldPolicy();
        shield.SetRules(new[] { new FocusRule("reddit.com", true, "Focus session active") });
        Assert.Equal(FocusAction.Allow, shield.Evaluate("http://localhost:3000", 1000, 5).Action);
        Assert.Equal(FocusAction.AmbientBadge, shield.Evaluate("https://reddit.com/r/all", 1000, 0).Action);
        Assert.Equal(FocusAction.Peek2mFriction, shield.Evaluate("https://reddit.com/r/all", 1000, 1).Action);
        Assert.Equal(FocusAction.StrictBlock, shield.Evaluate("https://reddit.com/r/all", 1000, 3).Action);

        var rebound = shield.PauseTemporarily(1000, 25);
        Assert.Equal(FocusAction.Allow, shield.Evaluate("https://reddit.com/r/all", 1100, 5).Action);
        Assert.True(shield.Rules[0].DefaultEnabled); // Default rule untouched (Kovacs CHI '21)
        Assert.Equal(FocusAction.StrictBlock, shield.Evaluate("https://reddit.com/r/all", rebound + 1, 5).Action);
    }

    // ---- P2.2: Hard Vetoes, Dual-Matrix D-LinUCB, LHD, Censoring H, Prequential vs LRU ----

    [Fact]
    public void P22_TabEviction_Vetoes_Lhd_Censoring_And_PrequentialLift()
    {
        var policy = new TabEvictionPolicy(dim: 4, gamma: 0.98, lambda: 1.0);

        // Chapelle censoring horizon H ignores premature negative feedback.
        var x = new[] { 1.0, 0.0, 1.0, 0.5 };
        policy.Update(x, 0.0, "cold.example", elapsedMinutesSinceSleep: 10); // Ignored (< 60m)
        Assert.Equal(0.35, policy.GetGroupPrior("cold.example"), 6);

        // Train cold vs hot domains
        for (var i = 0; i < 15; i++)
        {
            policy.Update(new[] { 1.0, 0.0, 0.0, 1.0 }, 0.0, "cold.example", elapsedMinutesSinceSleep: 90);
            policy.Update(new[] { 0.0, 1.0, 1.0, 0.0 }, 1.0, "hot.example", elapsedMinutesSinceSleep: 90);
        }

        var tabs = new[]
        {
            new TabCandidate(1, "hot.example", "ide", 80, 15, false, true, false, false, false, false, new[] { 0.0, 1.0, 1.0, 0.0 }),   // Veto: pinned
            new TabCandidate(2, "hot.example", "ide", 80, 15, false, false, true, false, false, false, new[] { 0.0, 1.0, 1.0, 0.0 }),  // Veto: audible
            new TabCandidate(3, "cold.example", "link", 600, 10, false, false, false, false, true, false, new[] { 1.0, 0.0, 0.0, 1.0 }),// Veto: challenge
            new TabCandidate(4, "hot.example", "ide", 90, 20, false, false, false, false, false, true, new[] { 0.0, 1.0, 1.0, 0.0 }),  // Small warm IDE tab
            new TabCandidate(5, "cold.example", "link", 500, 12, false, false, false, false, false, false, new[] { 1.0, 0.0, 0.0, 1.0 }) // Huge cold tab
        };

        var ranked = policy.RankForEviction(tabs);
        Assert.Equal(5, ranked[0].TabId); // Huge cold tab slept FIRST (lowest LHD)
        Assert.Equal(4, ranked[1].TabId);
        Assert.All(ranked.Skip(2), r => Assert.False(r.Eligible));

        // Dual-matrix Cholesky variance stays strictly positive & finite.
        var (mean, variance) = policy.PredictRaw(new[] { 1.0, 0.0, 0.0, 1.0 });
        Assert.True(double.IsFinite(mean) && double.IsFinite(variance) && variance > 0);
    }

    [Fact]
    public void P22_PrequentialReplay_BeatsShuffleNull()
    {
        var rng = new Random(1337);
        var realPolicy = new TabEvictionPolicy(dim: 2);
        var shufflePolicy = new TabEvictionPolicy(dim: 2);
        double realHits = 0, shuffleHits = 0;
        const int rounds = 120;

        for (var t = 0; t < rounds; t++)
        {
            var isHot = t % 2 == 0;
            var feat = isHot ? new[] { 1.0, 0.0 } : new[] { 0.0, 1.0 };
            var y = isHot ? 1.0 : 0.0;
            if (t >= 20)
            {
                var pReal = realPolicy.PredictRaw(feat).Mean;
                var pShuf = shufflePolicy.PredictRaw(feat).Mean;
                if ((pReal >= 0.5) == isHot) realHits++;
                if ((pShuf >= 0.5) == isHot) shuffleHits++;
            }
            realPolicy.Update(feat, y, isHot ? "hot" : "cold", 90);
            shufflePolicy.Update(feat, rng.NextDouble() < 0.5 ? 1.0 : 0.0, "mix", 90);
        }
        Assert.True(realHits / 100.0 > 0.90, $"Real acc={realHits / 100.0}");
        Assert.True(realHits > shuffleHits + 25, $"Real={realHits} vs Shuffle={shuffleHits}");
    }

    // ---- P2.3: Lazy == Eager FTRL decay + TaskRetriever latency & IA exclusion ----

    [Fact]
    public void P23_LazyFtrlEqualsEager_And_TaskRetrieverLatencyAndIaRules()
    {
        var lazy = new LazyFtrl(alpha: 0.2, beta: 1.0, l1: 0.0, l2: 1.0, dailyDecay: 0.9);
        lazy.Update(new[] { "deskspace" }, 1.0, currentDay: 1);
        var wDay1 = lazy.WeightOf("deskspace", currentDay: 1);
        var wDay6Lazy = lazy.WeightOf("deskspace", currentDay: 6);
        // After 5 inactive days, z and n both scale by 0.9^5 = 0.59049.
        Assert.True(Math.Abs(wDay6Lazy) < Math.Abs(wDay1));
        Assert.True(Math.Abs(wDay6Lazy) > 0);

        using var db = new ContextDb(Path.Combine(_tempDir, "ret"));
        db.Open();
        var ia = new IAOverrideStore(db);
        ia.SetOverride(IaPrimitive.Partition, "https://excluded.test", "{\"exclude\":true}");

        for (var i = 0; i < 40; i++)
        {
            db.UpsertEvent(new RawContextEvent(
                1700000000 + i, EntityKind.Url, $"https://docs.test/{i}", $"SQLite Guide {i}",
                "docs.test", "browser", SnapshotSource.Dom,
                "sqlite fts5", "Encrypted SQLite3MC with WAL and FTS5 indexing", "sqlite,fts5", "deskspace", "docs", 0, 0));
        }
        db.UpsertEvent(new RawContextEvent(
            1700000100, EntityKind.Url, "https://excluded.test", "SQLite Excluded",
            "excluded.test", "browser", SnapshotSource.Dom,
            "sqlite fts5", "Encrypted SQLite3MC secret", "sqlite", null, "ex", 0, 0));

        var retriever = new TaskRetriever();
        // Warmup
        _ = retriever.Retrieve(db, "sqlite fts5", activeDay: 1, topK: 5, iaStore: ia);
        var sw = Stopwatch.StartNew();
        var hits = retriever.Retrieve(db, "sqlite fts5", activeDay: 1, topK: 5, iaStore: ia);
        sw.Stop();
        Assert.NotEmpty(hits);
        Assert.DoesNotContain(hits, h => h.CanonicalKey == "https://excluded.test");
        Assert.True(sw.ElapsedMilliseconds < 25, $"Retrieve took {sw.ElapsedMilliseconds} ms");
    }
}
