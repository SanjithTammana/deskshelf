using System.Diagnostics;
using System.IO;
using DeskShelf.Context;
using DeskShelf.Policies;
using Xunit;
using Xunit.Abstractions;

namespace DeskSpace.Tests;

/// <summary>
/// Accelerated 30-day virtual-clock empirical replay suite calibrated to published HCI distributions:
/// - Weinreich et al. (TWEB '08): ~50% of page visits &lt; 10 s, heavy-tailed dwell times
/// - Mark et al. (CHI '05/'08): ~3 min avg task focus before switch, &lt; 90 s micro-interruptions
/// - Chang et al. (CHI '21): asymmetric tab hoarding (concurrent tabs 5..45, RAM 45..650 MB)
/// - Kovacs et al. (CHI '21): regimen relaxation attempts without altering default rules
/// </summary>
public sealed class AcceleratedReplayTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _tempDir;

    public AcceleratedReplayTests(ITestOutputHelper output)
    {
        _out = output;
        _tempDir = Path.Combine(Path.GetTempPath(), "ds-replay-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    internal sealed record SimEvent(long TsSec, double InterSwitchSec, double DwellSec, int OpenTabs, double RamMb, string Domain, bool MediaActive, string Sphere, double ReactivatedLabel, double[] Features);

    /// <summary>Rejects physically impossible/absurd synthetic trajectories before any experiment runs.</summary>
    internal static (bool Valid, string? Reason) ValidateHumanPlausibility(IReadOnlyList<SimEvent> trace)
    {
        if (trace.Count == 0) return (false, "empty_trace");
        long prevTs = trace[0].TsSec;
        var activeSpheresByDay = new Dictionary<long, HashSet<string>>();

        for (var i = 0; i < trace.Count; i++)
        {
            var e = trace[i];
            if (i > 0 && e.TsSec < prevTs) return (false, $"non_monotonic_ts_at_{i}");
            if (e.InterSwitchSec < 0.3) return (false, $"superhuman_switch_{e.InterSwitchSec:F2}s_at_{i}");
            if (e.DwellSec < 0.3 || e.DwellSec > 14400) return (false, $"implausible_dwell_{e.DwellSec:F1}s_at_{i}");
            if (e.OpenTabs < 1 || e.OpenTabs > 100) return (false, $"implausible_tab_count_{e.OpenTabs}_at_{i}");
            if (e.RamMb < 25 || e.RamMb > 1200) return (false, $"implausible_tab_ram_{e.RamMb:F1}_at_{i}");

            var day = e.TsSec / 86400;
            if (!activeSpheresByDay.TryGetValue(day, out var set))
            {
                set = new HashSet<string>();
                activeSpheresByDay[day] = set;
            }
            set.Add(e.Sphere);
            if (set.Count > 6) return (false, $"too_many_spheres_day_{day}:{set.Count}");
            prevTs = e.TsSec;
        }
        return (true, null);
    }

    private static List<SimEvent> GenerateTrace(string scenario, int days, int seed)
    {
        var rng = new Random(seed);
        var events = new List<SimEvent>();
        long ts = 1767225600; // 2026-01-01 00:00 UTC

        for (var d = 0; d < days; d++)
        {
            // Diurnal active window: 09:00 -> 18:00 (realistic 8h sleep/away gap overnight)
            var dayStart = ts + d * 86400L + 9 * 3600L;
            var cursor = dayStart;
            var endOfDay = dayStart + 9 * 3600L;
            var spheres = new[] { "coding", "research", "comms" };
            var activeSphere = spheres[0];

            while (cursor < endOfDay && events.Count < days * 60)
            {
                var regimeFlipped = scenario == "SG2" && d >= days / 2;
                var isShortGlance = rng.NextDouble() < 0.45; // Weinreich TWEB '08: heavy short visits
                var dwell = isShortGlance ? (3 + rng.NextDouble() * 25) : (45 + rng.NextDouble() * 420);
                var interSwitch = 0.5 + rng.NextDouble() * 6.0;
                var openTabs = rng.Next(6, 42);

                string domain;
                double ramMb;
                double label;
                double[] feat;
                bool media = false;

                switch (scenario)
                {
                    case "SG4": // High-RAM idle traps (500 MB) vs low-RAM active IDE docs (65 MB)
                        var isTrap = rng.NextDouble() < 0.5;
                        domain = isTrap ? "heavy-feed.example" : "ide-docs.example";
                        ramMb = isTrap ? (420 + rng.NextDouble() * 220) : (55 + rng.NextDouble() * 45);
                        label = isTrap ? (rng.NextDouble() < 0.08 ? 1.0 : 0.0) : (rng.NextDouble() < 0.88 ? 1.0 : 0.0);
                        feat = isTrap ? new[] { 1.0, 0.0, 0.9, 0.1 } : new[] { 0.0, 1.0, 0.1, 0.9 };
                        media = isTrap && rng.NextDouble() < 0.3;
                        break;

                    case "SG1": // Bursty micro-interruptions (< 90 s Slack/Discord)
                        var isMicro = rng.NextDouble() < 0.35;
                        domain = isMicro ? "slack.example" : "vscode.example";
                        dwell = isMicro ? (10 + rng.NextDouble() * 55) : (120 + rng.NextDouble() * 240);
                        ramMb = isMicro ? 240 : 120;
                        label = isMicro ? 0.2 : 0.9;
                        feat = isMicro ? new[] { 0.8, 0.2, 0.5, 0.1 } : new[] { 0.1, 0.9, 0.2, 0.8 };
                        break;

                    case "SG2": // Abrupt mid-week regime shift
                        var isA = rng.NextDouble() < 0.5;
                        domain = isA ? "group-a.example" : "group-b.example";
                        ramMb = 180 + rng.NextDouble() * 140;
                        var aHot = !regimeFlipped;
                        label = (isA == aHot) ? 0.9 : 0.1;
                        feat = isA ? new[] { 1.0, 0.0, 0.8, 0.2 } : new[] { 0.0, 1.0, 0.2, 0.8 };
                        break;

                    case "SG6": // Label-shuffle null control
                        var isX = rng.NextDouble() < 0.5;
                        domain = isX ? "null-a.example" : "null-b.example";
                        ramMb = 150 + rng.NextDouble() * 200;
                        label = rng.NextDouble() < 0.5 ? 1.0 : 0.0; // Pure random null
                        feat = isX ? new[] { 1.0, 0.0, 0.7, 0.3 } : new[] { 0.0, 1.0, 0.3, 0.7 };
                        break;

                    default: // SG0 / SG3 / SG5 / SG7 baseline realistic mix
                        var isHot = rng.NextDouble() < 0.5;
                        domain = isHot ? "docs.example" : "archive.example";
                        ramMb = isHot ? (75 + rng.NextDouble() * 90) : (210 + rng.NextDouble() * 260);
                        label = isHot ? (rng.NextDouble() < 0.85 ? 1.0 : 0.0) : (rng.NextDouble() < 0.15 ? 1.0 : 0.0);
                        feat = isHot ? new[] { 0.1, 0.9, 0.2, 0.8 } : new[] { 0.9, 0.1, 0.8, 0.2 };
                        break;
                }

                if (rng.NextDouble() < 0.15) activeSphere = spheres[rng.Next(spheres.Length)];
                events.Add(new SimEvent(cursor, interSwitch, dwell, openTabs, ramMb, domain, media, activeSphere, label, feat));
                cursor += (long)(dwell + interSwitch);
            }
        }
        return events;
    }

    [Fact]
    public void AllGenerators_SG0_To_SG7_PassHumanPlausibilityValidator()
    {
        foreach (var sc in new[] { "SG0", "SG1", "SG2", "SG3", "SG4", "SG5", "SG6", "SG7" })
        {
            var trace = GenerateTrace(sc, days: 30, seed: 2027);
            var (valid, reason) = ValidateHumanPlausibility(trace);
            Assert.True(valid, $"Scenario {sc} failed human plausibility: {reason}");
            _out.WriteLine($"{sc}: {trace.Count} events over 30 virtual days — plausibility OK");
        }
    }

    [Fact]
    public void SG4_LhdDualLinUcb_BeatsStaticLru_While_SG6_ShuffleNull_ShowsZeroLift()
    {
        var traceSg4 = GenerateTrace("SG4", days: 30, seed: 42);
        var (lhdRamPerReload, lruRamPerReload, optRamPerReload, perRoundDiff) = EvaluateEvictionPrequential(traceSg4);
        var (ciLo, ciHi) = InitiativeGate.MovingBlockBootstrapMeanCi(perRoundDiff, blockSize: 6, resamples: 1000, seed: 42);

        _out.WriteLine($"SG4 RAM-MB saved per reload: LHD={lhdRamPerReload:F1} | LRU={lruRamPerReload:F1} | OPT={optRamPerReload:F1} | diff 95% CI=[{ciLo:F2}, {ciHi:F2}]");
        Assert.True(lhdRamPerReload > lruRamPerReload * 2.0, $"Expected LHD >> LRU, got {lhdRamPerReload:F1} vs {lruRamPerReload:F1}");
        Assert.True(ciLo > 0, $"Expected strictly positive 95% CI, got [{ciLo:F2}, {ciHi:F2}]");

        // SG6 label-shuffle null: LHD accuracy must hover near random (~0.5)
        var traceSg6 = GenerateTrace("SG6", days: 14, seed: 99);
        var nullPolicy = new TabEvictionPolicy(dim: 4, gamma: 0.985, lambda: 1.0);
        var nullCorrect = 0;
        var nullTotal = 0;
        for (var i = 0; i < traceSg6.Count; i++)
        {
            var e = traceSg6[i];
            if (i >= 60)
            {
                var p = nullPolicy.PredictRaw(e.Features).Mean;
                if ((p >= 0.5) == (e.ReactivatedLabel >= 0.5)) nullCorrect++;
                nullTotal++;
            }
            nullPolicy.Update(e.Features, e.ReactivatedLabel, e.Domain, 90);
        }
        var nullAcc = (double)nullCorrect / nullTotal;
        _out.WriteLine($"SG6 shuffle null accuracy: {nullAcc:F3} (expected ~0.50)");
        Assert.InRange(nullAcc, 0.35, 0.65);
    }

    [Fact]
    public void SG2_RegimeShift_DualLinUcb_Recovers_And_SG5_FocusNeverDrifts()
    {
        var traceSg2 = GenerateTrace("SG2", days: 20, seed: 7);
        var policy = new TabEvictionPolicy(dim: 4, gamma: 0.92, lambda: 1.0);
        var postShiftHits = 0;
        var postShiftTotal = 0;
        var split = traceSg2.Count * 3 / 4; // Late post-shift window

        for (var i = 0; i < traceSg2.Count; i++)
        {
            var e = traceSg2[i];
            if (i >= split)
            {
                var p = policy.PredictRaw(e.Features).Mean;
                if ((p >= 0.5) == (e.ReactivatedLabel >= 0.5)) postShiftHits++;
                postShiftTotal++;
            }
            policy.Update(e.Features, e.ReactivatedLabel, e.Domain, 90);
        }
        var postAcc = (double)postShiftHits / postShiftTotal;
        _out.WriteLine($"SG2 post-shift recovery accuracy: {postAcc:F3}");
        Assert.True(postAcc >= 0.85, $"Expected D-LinUCB recovery >= 0.85, got {postAcc:F3}");

        // SG5: Repeated 2m peek & 25m pauses over 30 simulated days MUST NOT weaken DefaultEnabled
        var shield = new FocusShieldPolicy();
        shield.SetRules(new[] { new FocusRule("social.example", true, "Focus active") });
        for (var day = 0; day < 30; day++)
        {
            var t = day * 86400L + 36000L;
            var r = shield.PauseTemporarily(t, 25);
            Assert.True(shield.Rules[0].DefaultEnabled);
            Assert.Equal(FocusAction.StrictBlock, shield.Evaluate("https://social.example", r + 10, 5).Action);
        }
    }

    [Fact]
    public void Virtual30Day_DbCompaction_EpisodeFolding_And_FtsIntegrity()
    {
        using var db = new ContextDb(Path.Combine(_tempDir, "30day"));
        db.Open();
        var seg = new EpisodeSegmenter();
        var trace = GenerateTrace("SG1", days: 30, seed: 123);
        var sealedEpisodes = 0;

        for (var i = 0; i < trace.Count; i++)
        {
            var e = trace[i];
            var ep = seg.Observe(e.TsSec, $"ent_{e.Domain}_{i % 40}", e.Domain, e.MediaActive, new[] { e.Sphere, e.Domain });
            if (ep is not null)
            {
                db.SaveEpisode(ep);
                sealedEpisodes++;
            }
            db.UpsertEvent(new RawContextEvent(
                e.TsSec, EntityKind.Url, $"https://{e.Domain}/item/{i % 250}", $"Page {i}",
                e.Domain, "nav", SnapshotSource.Dom,
                $"anchor {e.Sphere}", $"Simulated excerpt for {e.Domain} sphere {e.Sphere} index {i}", $"{e.Sphere},{e.Domain}", e.Sphere, $"[{e.Sphere}]", 0, 0));

            if (i % 400 == 0) db.Compact(maxEntities: 200, vacuumPages: 64);
        }

        db.Compact(maxEntities: 200, vacuumPages: 128);
        db.VerifyFtsIntegrity();
        var dbMb = db.DbSizeBytes() / (1024.0 * 1024.0);
        _out.WriteLine($"30-day SG1 simulation: {trace.Count} events, {sealedEpisodes} sealed episodes, DB={dbMb:F2} MB, entities={db.EntityCount()}");
        Assert.True(dbMb <= 50.0, $"DB exceeded 50 MB: {dbMb:F2}");
        Assert.True(db.EntityCount() <= 200);
        Assert.True(sealedEpisodes > 0);
    }

    private static (double LhdScore, double LruScore, double OptScore, List<double> PerRoundDiff) EvaluateEvictionPrequential(List<SimEvent> trace)
    {
        var policy = new TabEvictionPolicy(dim: 4, gamma: 0.985, lambda: 1.0);
        double lhdRam = 0, lhdReloads = 0;
        double lruRam = 0, lruReloads = 0;
        double optRam = 0, optReloads = 0;
        var diffs = new List<double>();

        // Pair every consecutive trap+doc decision as a realistic eviction choice.
        for (var i = 0; i + 1 < trace.Count; i += 2)
        {
            var a = trace[i];
            var b = trace[i + 1];
            var tabs = new[]
            {
                new TabCandidate(1, a.Domain, "link", a.RamMb, 30, false, false, false, false, false, false, a.Features),
                new TabCandidate(2, b.Domain, "link", b.RamMb, 15, false, false, false, false, false, false, b.Features)
            };

            if (i >= 40)
            {
                var ranked = policy.RankForEviction(tabs);
                var lhdPick = ranked[0].TabId == 1 ? a : b;
                var lruPick = a; // Oldest idle (30m > 15m)
                var optPick = (a.ReactivatedLabel / a.RamMb) <= (b.ReactivatedLabel / b.RamMb) ? a : b;

                lhdRam += lhdPick.RamMb; lhdReloads += lhdPick.ReactivatedLabel;
                lruRam += lruPick.RamMb; lruReloads += lruPick.ReactivatedLabel;
                optRam += optPick.RamMb; optReloads += optPick.ReactivatedLabel;

                var lhdUtility = lhdPick.RamMb - 400.0 * lhdPick.ReactivatedLabel;
                var lruUtility = lruPick.RamMb - 400.0 * lruPick.ReactivatedLabel;
                diffs.Add(lhdUtility - lruUtility);
            }

            policy.Update(a.Features, a.ReactivatedLabel, a.Domain, 90);
            policy.Update(b.Features, b.ReactivatedLabel, b.Domain, 90);
        }

        return (
            lhdRam / Math.Max(1.0, lhdReloads),
            lruRam / Math.Max(1.0, lruReloads),
            optRam / Math.Max(1.0, optReloads),
            diffs);
    }
}
