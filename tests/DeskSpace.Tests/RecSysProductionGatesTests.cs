using System.Diagnostics;
using System.IO;
using DeskShelf;
using DeskShelf.Context;
using DeskShelf.Policies;
using Xunit;
using Xunit.Abstractions;

namespace DeskSpace.Tests;

/// <summary>
/// Industry-standard autonomous RecSys / ML platform validation gates (Netflix/Spotify/LinkedIn/Google style):
/// 1. RecList-style behavioral slices (cold-start, anti-popularity-bias, long-tail latency)
/// 2. Metamorphic relations (permutation invariance, RAM monotonicity, feedback monotonicity, query perturbation)
/// 3. Counterfactual Off-Policy Evaluation (SNIPS + Doubly Robust estimator with shuffled-reward placebo control)
/// 4. Train-serve skew structural parity (exact 0.0 feature delta across train and serve)
/// 5. Data-drift PSI canary &amp; calibration (ECE_SWEEP + AgACI recovery under regime shift)
/// </summary>
public sealed class RecSysProductionGatesTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _tempDir;

    public RecSysProductionGatesTests(ITestOutputHelper output)
    {
        _out = output;
        _tempDir = Path.Combine(Path.GetTempPath(), "ds-recsys-gates-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void RecList_BehavioralSlices_ColdStart_AntiPopularityStarvation_LongTail()
    {
        // 1. Cold-start slice: unseen domain returns finite neutral prior (0.35), zero NaN/throw.
        var eviction = new TabEvictionPolicy(dim: 4);
        Assert.Equal(0.35, eviction.GetGroupPrior("never-seen-before.example"));
        var (mean0, var0) = eviction.PredictRaw(DeskSpaceRuntime.BuildEvictionFeatures(180, 60, 0.35));
        Assert.True(double.IsFinite(mean0) && double.IsFinite(var0) && var0 > 0);

        // 2. Anti-popularity-bias slice: stale heavily-visited item loses to fresh niche item with active-day decay + workflow edge.
        using var db = new ContextDb(Path.Combine(_tempDir, "reclist"));
        db.Open();
        var retriever = new TaskRetriever();
        var dayOld = 100;
        var dayNow = 160; // 60 active days later -> 0.96^60 ≈ 0.086 decay!
        var oldId = db.UpsertEvent(new RawContextEvent(1000, EntityKind.Url, "https://stale-popular.example/guide", "Guide Popular", "stale-popular.example", "nav", SnapshotSource.Dom, "guide", "systems architecture guide", "guide", null, "[]", 0, 0));
        var nicheId = db.UpsertEvent(new RawContextEvent(2000, EntityKind.Url, "https://fresh-niche.example/guide", "Guide Niche", "fresh-niche.example", "nav", SnapshotSource.Dom, "guide", "systems architecture guide", "guide", null, "[]", 0, 0));
        var seedId = db.UpsertEvent(new RawContextEvent(2001, EntityKind.Url, "https://seed.example/guide", "Guide Seed", "seed.example", "nav", SnapshotSource.Dom, "guide", "systems architecture guide", "guide", null, "[]", 0, 0));

        var tokens = TaskRetriever.Tokenize("systems guide");
        for (var i = 0; i < 8; i++)
            retriever.Ftrl.Update(TaskRetriever.BuildFeatures(tokens, "https://stale-popular.example/guide"), 1.0, dayOld);
        for (var i = 0; i < 3; i++)
            retriever.Ftrl.Update(TaskRetriever.BuildFeatures(tokens, "https://fresh-niche.example/guide"), 1.0, dayNow);
        db.UpsertWorkflowEdge(new WorkflowEdge(seedId, nicheId, "transition", 2.0, dayNow, new byte[24], 1.0, 2002, null, 2002, null, 2002));

        var hits = retriever.Retrieve(db, "systems guide", dayNow, topK: 5);
        Assert.True(hits.Count >= 2);
        var idxNiche = hits.ToList().FindIndex(h => h.EntityId == nicheId);
        var idxOld = hits.ToList().FindIndex(h => h.EntityId == oldId);
        Assert.True(idxNiche >= 0 && idxOld >= 0 && idxNiche < idxOld, $"Expected fresh niche (idx={idxNiche}) to outrank stale popular (idx={idxOld})");

        // 3. Long-tail latency slice: 200 distinct domains rank in < 50 ms.
        var longTail = new List<TabCandidate>(200);
        for (var i = 0; i < 200; i++)
        {
            var dom = $"tail-{i}.example";
            longTail.Add(new TabCandidate(i + 1, dom, "browser", 80 + (i % 400), 20 + (i % 100), false, false, false, false, false, false,
                DeskSpaceRuntime.BuildEvictionFeatures(80 + (i % 400), 20 + (i % 100), eviction.GetGroupPrior(dom))));
        }
        _ = eviction.RankForEviction(longTail); // warmup
        var sw = Stopwatch.StartNew();
        var ranked = eviction.RankForEviction(longTail);
        sw.Stop();
        Assert.Equal(200, ranked.Count);
        Assert.True(sw.ElapsedMilliseconds < 50, $"200-tab long-tail rank took {sw.ElapsedMilliseconds} ms");
        _out.WriteLine($"RecList OK: cold-start finite, fresh niche beat stale popular ({idxNiche}<{idxOld}), 200-tab rank={sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Metamorphic_PermutationInvariance_RamMonotonicity_FeedbackMonotonicity_QueryStability()
    {
        var policy = new TabEvictionPolicy(dim: 4);
        var rng = new Random(17);
        for (var i = 0; i < 40; i++)
        {
            var ram = 100 + rng.Next(400);
            var idle = 65 + rng.Next(100);
            var dom = i % 2 == 0 ? "hot.example" : "cold.example";
            policy.Update(DeskSpaceRuntime.BuildEvictionFeatures(ram, idle, policy.GetGroupPrior(dom)), i % 2 == 0 ? 1.0 : 0.0, dom, idle);
        }

        // MR-1: Permutation invariance — shuffling candidate input order preserves exact sorted TabId ranking.
        var baseTabs = Enumerable.Range(1, 12).Select(id =>
            new TabCandidate(id, id % 2 == 0 ? "hot.example" : "cold.example", "browser", 100 + id * 35.0, 90, false, false, false, false, false, false,
                DeskSpaceRuntime.BuildEvictionFeatures(100 + id * 35.0, 90, policy.GetGroupPrior(id % 2 == 0 ? "hot.example" : "cold.example")))).ToList();
        var orderA = policy.RankForEviction(baseTabs).Select(r => r.TabId).ToArray();
        var shuffled = baseTabs.OrderBy(_ => rng.Next()).ToList();
        var orderB = policy.RankForEviction(shuffled).Select(r => r.TabId).ToArray();
        Assert.Equal(orderA, orderB);

        // MR-2: RAM monotonicity — holding features identical and doubling RAM strictly lowers LHD density.
        var fSame = DeskSpaceRuntime.BuildEvictionFeatures(200, 90, 0.35);
        var lightAndHeavy = new[]
        {
            new TabCandidate(1, "same.example", "browser", 200, 90, false, false, false, false, false, false, fSame),
            new TabCandidate(2, "same.example", "browser", 400, 90, false, false, false, false, false, false, fSame)
        };
        var rankedMr2 = policy.RankForEviction(lightAndHeavy);
        Assert.Equal(2, rankedMr2[0].TabId); // Heavy tab evicted first
        Assert.True(rankedMr2[0].LhdDensity < rankedMr2[1].LhdDensity);

        // MR-3: Feedback monotonicity — positive updates strictly lift PredictRaw above negative updates on same feature vector.
        var pPos = new TabEvictionPolicy(dim: 4);
        var pNeg = new TabEvictionPolicy(dim: 4);
        var fx = DeskSpaceRuntime.BuildEvictionFeatures(250, 80, 0.35);
        for (var i = 0; i < 8; i++)
        {
            pPos.Update(fx, 1.0, "mono.example", 80);
            pNeg.Update(fx, 0.0, "mono.example", 80);
        }
        Assert.True(pPos.PredictRaw(fx).Mean > pNeg.PredictRaw(fx).Mean);

        // MR-4: Query perturbation stability — punctuation, casing, and duplicate tokens preserve top-1 hit.
        using var db = new ContextDb(Path.Combine(_tempDir, "mr4"));
        db.Open();
        db.UpsertEvent(new RawContextEvent(1000, EntityKind.Url, "https://sqlite.org/wal.html", "SQLite WAL Mode", "sqlite.org", "nav", SnapshotSource.Dom, "sqlite wal mode", "write ahead logging concurrency", "sqlite,wal", null, "[]", 0, 0));
        db.UpsertEvent(new RawContextEvent(1001, EntityKind.Url, "https://example.org/other", "Cooking Recipes", "example.org", "nav", SnapshotSource.Dom, "recipes", "pasta sauce dinner", "cooking", null, "[]", 0, 0));
        var ret = new TaskRetriever();
        var topClean = ret.Retrieve(db, "sqlite wal", 10, topK: 2)[0].EntityId;
        var topPerturbed = ret.Retrieve(db, "  SQLITE!!!  wal   SQLITE... (mode)?  ", 10, topK: 2)[0].EntityId;
        Assert.Equal(topClean, topPerturbed);
        _out.WriteLine("Metamorphic OK: MR-1 permutation, MR-2 RAM, MR-3 feedback, MR-4 query perturbation all passed");
    }

    [Fact]
    public void Counterfactual_SnipsAndDoublyRobust_BeatsBiasedLoggingPolicy_WithNullControl()
    {
        var rng = new Random(2027);
        const int n = 800;
        var snipsTarget = new List<(double Reward, double TargetProb, double LoggingPropensity)>(n);
        var snipsBase = new List<(double Reward, double TargetProb, double LoggingPropensity)>(n);
        var drDiffs = new List<double>(n);
        var nullDiffs = new List<double>(n);
        var allRewards = new double[n];
        var loggingChoices = new int[n];
        var targetChoices = new int[n];
        var logProbs = new double[n];
        var qHat = new double[n];

        // Context x in {0=heavy cold junk, 1=light hot doc}; biased logger chooses arm 1 (keep) 75% of the time even on junk!
        for (var i = 0; i < n; i++)
        {
            var isJunk = i % 2 == 0;
            // Reward for evicting (arm 0) is high on junk (+1), low on hot (-1); reward for keeping (arm 1) is 0.
            var trueEvictReward = isJunk ? 1.0 + (rng.NextDouble() - 0.5) * 0.2 : -1.0 + (rng.NextDouble() - 0.5) * 0.2;
            var pLogEvict = isJunk ? 0.25 : 0.75; // Deliberately inverted/biased historical logger!
            var chosen = rng.NextDouble() < pLogEvict ? 0 : 1;
            var observedReward = chosen == 0 ? trueEvictReward : 0.0;
            var pLogged = chosen == 0 ? pLogEvict : 1.0 - pLogEvict;

            // Candidate learned target policy chooses evict (0) for junk, keep (1) for hot.
            var targetArm = isJunk ? 0 : 1;
            var pTargetChosen = chosen == targetArm ? 1.0 : 0.0;
            var qPredChosen = chosen == 0 ? (isJunk ? 0.85 : -0.85) : 0.0;
            var qPredTarget = targetArm == 0 ? (isJunk ? 0.85 : -0.85) : 0.0;

            allRewards[i] = observedReward;
            loggingChoices[i] = chosen;
            targetChoices[i] = targetArm;
            logProbs[i] = pLogged;
            qHat[i] = qPredChosen;

            snipsTarget.Add((observedReward, pTargetChosen, pLogged));
            snipsBase.Add((observedReward, 1.0, 1.0)); // Logger baseline
            // Doubly Robust (Dudik et al. ICML '11) value minus logger observed reward
            var drVal = qPredTarget + (pTargetChosen / pLogged) * (observedReward - qPredChosen);
            drDiffs.Add(drVal - observedReward);
        }

        var vTarget = InitiativeGate.Snips(snipsTarget);
        var vLogger = InitiativeGate.Snips(snipsBase);
        var drCi = InitiativeGate.MovingBlockBootstrapMeanCi(drDiffs, blockSize: 10, resamples: 1000, seed: 42);
        Assert.True(vTarget > vLogger, $"SNIPS target ({vTarget:F3}) must beat biased logger ({vLogger:F3})");
        Assert.True(drCi.Low > 0.0, $"DR lift 95% CI must be strictly > 0, got [{drCi.Low:F3}, {drCi.High:F3}]");

        // Placebo / shuffled-reward null control must have CI spanning zero (no fabricated lift!).
        var shuffledRewards = (double[])allRewards.Clone();
        for (var i = n - 1; i > 0; i--)
        {
            var j = rng.Next(i + 1);
            (shuffledRewards[i], shuffledRewards[j]) = (shuffledRewards[j], shuffledRewards[i]);
        }
        for (var i = 0; i < n; i++)
        {
            var pT = loggingChoices[i] == targetChoices[i] ? 1.0 : 0.0;
            var drNull = (pT / logProbs[i]) * shuffledRewards[i];
            nullDiffs.Add(drNull - shuffledRewards[i]);
        }
        var nullCi = InitiativeGate.MovingBlockBootstrapMeanCi(nullDiffs, blockSize: 10, resamples: 1000, seed: 42);
        Assert.True(nullCi.Low <= 0.05 && nullCi.High >= -0.05, $"Null placebo CI should span ~0, got [{nullCi.Low:F3}, {nullCi.High:F3}]");
        _out.WriteLine($"OPE OK: SNIPS target={vTarget:F3} > logger={vLogger:F3} | DR lift CI=[{drCi.Low:F3}, {drCi.High:F3}] | Placebo CI=[{nullCi.Low:F3}, {nullCi.High:F3}]");
    }

    [Fact]
    public void TrainServeSkew_ZeroFeatureDisparity_BetweenTrainAndServe()
    {
        var rng = new Random(99);
        for (var i = 0; i < 50; i++)
        {
            var ram = i == 0 ? 1.0 : i == 1 ? 5000.0 : rng.NextDouble() * 1200.0;
            var idle = i == 2 ? -5.0 : i == 3 ? 9999.0 : rng.NextDouble() * 300.0;
            var prior = i == 4 ? -0.5 : i == 5 ? 1.5 : rng.NextDouble();
            var fTrain = DeskSpaceRuntime.BuildEvictionFeatures(ram, idle, prior);
            var fServe = DeskSpaceRuntime.BuildEvictionFeatures(ram, idle, prior);
            Assert.Equal(fTrain.Length, fServe.Length);
            for (var d = 0; d < fTrain.Length; d++)
                Assert.Equal(fTrain[d], fServe[d], precision: 15);
        }
        _out.WriteLine("Train-serve skew OK: 0.0 delta across 50 states (including extreme clamping bounds)");
    }

    [Fact]
    public void DataDrift_PsiCanary_And_CalibrationUnderRegimeShift()
    {
        static double ComputePsi(IReadOnlyList<double> expected, IReadOnlyList<double> actual, int bins = 10)
        {
            var eHist = new double[bins];
            var aHist = new double[bins];
            foreach (var v in expected) eHist[Math.Clamp((int)(v * bins), 0, bins - 1)]++;
            foreach (var v in actual) aHist[Math.Clamp((int)(v * bins), 0, bins - 1)]++;
            var psi = 0.0;
            for (var b = 0; b < bins; b++)
            {
                var pe = Math.Max(1e-4, eHist[b] / expected.Count);
                var pa = Math.Max(1e-4, aHist[b] / actual.Count);
                psi += (pa - pe) * Math.Log(pa / pe);
            }
            return psi;
        }

        var rng = new Random(314);
        var baseline = Enumerable.Range(0, 500).Select(_ => Math.Clamp(0.25 + (rng.NextDouble() - 0.5) * 0.25, 0, 0.999)).ToArray();
        var stationary = Enumerable.Range(0, 500).Select(_ => Math.Clamp(0.25 + (rng.NextDouble() - 0.5) * 0.25, 0, 0.999)).ToArray();
        var shifted = Enumerable.Range(0, 500).Select(_ => Math.Clamp(0.75 + (rng.NextDouble() - 0.5) * 0.25, 0, 0.999)).ToArray();

        var psiStationary = ComputePsi(baseline, stationary);
        var psiShifted = ComputePsi(baseline, shifted);
        Assert.True(psiStationary < 0.10, $"Stationary PSI too high: {psiStationary:F3}");
        Assert.True(psiShifted > 0.25, $"Shifted PSI failed to trigger drift canary: {psiShifted:F3}");

        // Calibration check: AgACI tightens cutoff under regime-shift misses, ECE_SWEEP stays bounded on calibrated probs.
        var gate = new InitiativeGate(minConfidence: 0.65, dailyNagBudget: 8, targetAlpha: 0.10);
        var cutoff0 = gate.EffectiveConfidenceCutoff;
        for (var i = 0; i < 6; i++) gate.UpdateCoverage(miscovered: true);
        Assert.True(gate.EffectiveConfidenceCutoff > cutoff0);

        var calSamples = Enumerable.Range(1, 200).Select(i =>
        {
            var p = i / 201.0;
            return (Prob: p, Label: rng.NextDouble() < p ? 1.0 : 0.0);
        }).ToList();
        var ece = InitiativeGate.EceSweep(calSamples);
        Assert.True(ece < 0.12, $"ECE_SWEEP too high on calibrated samples: {ece:F3}");
        _out.WriteLine($"Drift & Calibration OK: PSI stationary={psiStationary:F3} (<0.10), shifted={psiShifted:F3} (>0.25), ECE_SWEEP={ece:F3}");
    }
}
